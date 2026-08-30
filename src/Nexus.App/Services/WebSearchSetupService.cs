namespace Nexus.App.Services;

using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Nexus.Core;
using Nexus.Core.Settings;
using Nexus.Providers.Remote;

/// <summary>A container engine NEXUS can drive to run a local SearXNG.</summary>
public enum ContainerEngine
{
    /// <summary>No usable engine was found.</summary>
    None = 0,

    /// <summary>Docker Desktop or Docker Engine.</summary>
    Docker,

    /// <summary>Podman.</summary>
    Podman,

    /// <summary>Podman running inside a Windows Subsystem for Linux distribution.</summary>
    WslPodman,

    /// <summary>Docker running inside a Windows Subsystem for Linux distribution.</summary>
    WslDocker,
}

/// <summary>Helpers for reasoning about which engines run inside WSL.</summary>
public static class ContainerEngines
{
    /// <summary>True when the engine is hosted by a WSL distribution rather than Windows.</summary>
    public static bool RunsInsideWsl(this ContainerEngine engine) =>
        engine is ContainerEngine.WslPodman or ContainerEngine.WslDocker;

    /// <summary>The command name for an engine, without any WSL wrapper.</summary>
    public static string CommandName(this ContainerEngine engine) => engine switch
    {
        ContainerEngine.Docker or ContainerEngine.WslDocker => "docker",
        ContainerEngine.Podman or ContainerEngine.WslPodman => "podman",
        _ => throw new ArgumentOutOfRangeException(nameof(engine)),
    };

    /// <summary>A short human-readable name for the status panel.</summary>
    public static string DisplayName(this ContainerEngine engine) => engine switch
    {
        ContainerEngine.Docker => "Docker",
        ContainerEngine.Podman => "Podman",
        ContainerEngine.WslPodman => "Podman (Windows Subsystem for Linux)",
        ContainerEngine.WslDocker => "Docker (Windows Subsystem for Linux)",
        _ => "None",
    };
}

/// <summary>Where the local web search setup currently stands.</summary>
public enum WebSetupState
{
    /// <summary>Web search has not been set up.</summary>
    NotConfigured = 0,

    /// <summary>A working SearXNG answered NEXUS.</summary>
    Connected,

    /// <summary>Configured, but the endpoint did not answer correctly.</summary>
    NotResponding,

    /// <summary>Nothing is running and no container engine is available to start one.</summary>
    EngineMissing,

    /// <summary>An operation is running.</summary>
    Working,
}

/// <summary>Everything the Web setup panel needs to render one honest status.</summary>
/// <param name="State">Current state.</param>
/// <param name="Headline">One-line status for the user.</param>
/// <param name="Detail">Technical detail, shown only under technical details.</param>
/// <param name="Endpoint">Endpoint that was probed.</param>
/// <param name="Engine">Container engine NEXUS found, if any.</param>
/// <param name="EngineVersion">Version banner of that engine.</param>
/// <param name="ContainerRunning">True when the NEXUS SearXNG container is up.</param>
/// <param name="WslAvailable">True when WSL is present, which Docker Desktop needs on Windows.</param>
/// <param name="WslDetail">Plain-language WSL status detail.</param>
/// <param name="CheckedUtc">When this snapshot was taken.</param>
public sealed record WebSetupStatus(
    WebSetupState State,
    string Headline,
    string? Detail,
    string Endpoint,
    ContainerEngine Engine,
    string? EngineVersion,
    bool ContainerRunning,
    bool WslAvailable,
    string? WslDetail,
    DateTimeOffset CheckedUtc)
{
    /// <summary>True when web search will actually return results.</summary>
    public bool IsConnected => State == WebSetupState.Connected;

    /// <summary>True when NEXUS can offer to set web search up automatically.</summary>
    public bool CanSetUpAutomatically => Engine != ContainerEngine.None;
}

/// <summary>Result of one setup action.</summary>
/// <param name="Succeeded">Whether the action achieved what it promised.</param>
/// <param name="Message">Plain-language outcome.</param>
/// <param name="Detail">Technical detail for diagnostics.</param>
public sealed record WebSetupResult(bool Succeeded, string Message, string? Detail = null);

/// <summary>
/// Sets up free local web search without asking the user to understand containers.
///
/// The rule this service exists to enforce: web search is only ever reported connected
/// after NEXUS has performed a real request to the endpoint and received valid SearXNG
/// JSON. Having Internet access, having Docker installed, or having a container that
/// claims to be running are all insufficient on their own.
/// </summary>
public interface IWebSearchSetupService
{
    /// <summary>Default local endpoint NEXUS sets up.</summary>
    string DefaultEndpoint { get; }

    /// <summary>Inspects the endpoint and the machine, without changing anything.</summary>
    Task<WebSetupStatus> GetStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>Performs a real request to the endpoint and reports what came back.</summary>
    Task<WebSetupResult> TestAsync(CancellationToken cancellationToken = default);

    /// <summary>Creates or starts the local SearXNG container and waits for it to answer.</summary>
    Task<WebSetupResult> StartAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Stops the local SearXNG container.</summary>
    Task<WebSetupResult> StopAsync(CancellationToken cancellationToken = default);

    /// <summary>Stops then starts the local SearXNG container.</summary>
    Task<WebSetupResult> RestartAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Recreates the container and its configuration from scratch.</summary>
    Task<WebSetupResult> RepairAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Container-backed implementation of the local web search setup flow.</summary>
public sealed class WebSearchSetupService : IWebSearchSetupService
{
    private const string ContainerName = "nexus-searxng";
    private const string ImageName = "docker.io/searxng/searxng:latest";
    private const int HostPort = 8888;

    /// <summary>
    /// Where the SearXNG configuration lives when the engine runs inside WSL.
    ///
    /// A Windows path cannot be bind-mounted by a Linux container engine, so the
    /// WSL-hosted engines keep their configuration on the distribution's own filesystem.
    /// </summary>
    private const string WslConfigurationDirectory = "/etc/nexus-searxng";

    /// <summary>Name of the systemd unit that brings the container back after a restart.</summary>
    private const string WslServiceUnit = "nexus-searxng.service";

    /// <summary>
    /// How long a status check waits for a container the engine reports as running.
    /// Short, because this runs while someone is looking at the Settings screen.
    /// </summary>
    private static readonly TimeSpan WakeGrace = TimeSpan.FromSeconds(20);

    /// <summary>How long to keep polling for the endpoint after starting the container.</summary>
    private static readonly TimeSpan StartupBudget = TimeSpan.FromSeconds(90);

    /// <summary>Budget for a single engine command such as "docker ps".</summary>
    private static readonly TimeSpan CommandBudget = TimeSpan.FromMinutes(10);

    private readonly ISettingsService _settings;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<WebSearchSetupService> _logger;

    /// <summary>Distribution the WSL-hosted engine was found in, once detected.</summary>
    private string? _wslDistribution;

    /// <summary>Creates the setup service.</summary>
    public WebSearchSetupService(
        ISettingsService settings,
        IHttpClientFactory http,
        ILogger<WebSearchSetupService> logger)
    {
        _settings = settings;
        _http = http;
        _logger = logger;
    }

    /// <inheritdoc />
    public string DefaultEndpoint => "http://localhost:" + HostPort.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Directory holding the SearXNG configuration NEXUS manages.</summary>
    public static string ConfigurationDirectory =>
        Path.Combine(NexusPaths.ComponentDirectory, "searxng");

    /// <inheritdoc />
    public async Task<WebSetupStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var endpoint = ResolveEndpoint();
        var wsl = await GetWslStatusAsync(cancellationToken);

        // The engine is detected before the endpoint is probed, and this order matters.
        // Windows stops an idle WSL virtual machine, which takes the container with it.
        // Talking to the engine wakes the machine and lets its startup entry bring the
        // container back, so probing first would report a disconnection that only our own
        // check had caused.
        var engine = await DetectEngineAsync(cancellationToken);
        var running = engine.Engine != ContainerEngine.None
            && await IsContainerRunningAsync(engine.Engine, cancellationToken);

        var probe = await ProbeEndpointAsync(endpoint, running, cancellationToken);

        if (probe.IsHealthy)
        {
            return new WebSetupStatus(
                WebSetupState.Connected,
                "Web search is working.",
                probe.Message,
                endpoint,
                engine.Engine,
                engine.Version,
                running,
                wsl.IsAvailable,
                wsl.Detail,
                DateTimeOffset.UtcNow);
        }

        if (running)
        {
            return new WebSetupStatus(
                WebSetupState.NotResponding,
                "The local web search service is running but is not answering yet.",
                probe.Detail ?? probe.Message,
                endpoint,
                engine.Engine,
                engine.Version,
                true,
                wsl.IsAvailable,
                wsl.Detail,
                DateTimeOffset.UtcNow);
        }

        if (engine.Engine == ContainerEngine.None)
        {
            return new WebSetupStatus(
                WebSetupState.EngineMissing,
                "Web search is not set up.",
                DescribeMissingEngine(wsl),
                endpoint,
                ContainerEngine.None,
                null,
                false,
                wsl.IsAvailable,
                wsl.Detail,
                DateTimeOffset.UtcNow);
        }

        return new WebSetupStatus(
            WebSetupState.NotConfigured,
            "Web search is not set up.",
            $"{engine.Engine} is available. NEXUS can set up free web search for you.",
            endpoint,
            engine.Engine,
            engine.Version,
            false,
            wsl.IsAvailable,
            wsl.Detail,
            DateTimeOffset.UtcNow);
    }

    /// <inheritdoc />
    public async Task<WebSetupResult> TestAsync(CancellationToken cancellationToken = default)
    {
        var engine = await DetectEngineAsync(cancellationToken);
        var running = engine.Engine != ContainerEngine.None
            && await IsContainerRunningAsync(engine.Engine, cancellationToken);

        var probe = await ProbeEndpointAsync(ResolveEndpoint(), running, cancellationToken);
        return new WebSetupResult(probe.IsHealthy, probe.Message, probe.Detail);
    }

    /// <summary>
    /// Probes the endpoint, allowing a short grace period when the engine says the
    /// container is up.
    ///
    /// A container that has just been revived after its host woke needs a moment before
    /// it accepts connections. Waiting briefly in that one case avoids reporting a
    /// disconnection that is about to resolve itself, while an endpoint with nothing
    /// behind it still fails immediately.
    /// </summary>
    private async Task<SearXngProbeResult> ProbeEndpointAsync(
        string endpoint,
        bool containerRunning,
        CancellationToken cancellationToken)
    {
        using var client = _http.CreateClient("web-setup");
        var probe = await WebSearchProvider.ProbeSearXngAsync(endpoint, client, cancellationToken);

        if (probe.IsHealthy || !containerRunning)
        {
            return probe;
        }

        var deadline = DateTimeOffset.UtcNow + WakeGrace;
        while (!probe.IsHealthy && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            probe = await WebSearchProvider.ProbeSearXngAsync(endpoint, client, cancellationToken);
        }

        return probe;
    }

    /// <inheritdoc />
    public async Task<WebSetupResult> StartAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var endpoint = ResolveEndpoint();
        using (var client = _http.CreateClient("web-setup"))
        {
            var existing = await WebSearchProvider.ProbeSearXngAsync(endpoint, client, cancellationToken);
            if (existing.IsHealthy)
            {
                await EnableWebProviderAsync(endpoint, cancellationToken);
                return new WebSetupResult(true, "Web search is connected.", existing.Message);
            }
        }

        var engine = await DetectEngineAsync(cancellationToken);
        if (engine.Engine == ContainerEngine.None)
        {
            return new WebSetupResult(
                false,
                "Web search needs a local container engine before NEXUS can set it up.",
                "NEXUS can use an existing SearXNG endpoint, Docker Engine/Desktop, or Podman. Install Docker or Podman from its official source, approve Windows elevation if requested, then choose Set up free web search again.");
        }

        await WriteConfigurationAsync(engine.Engine, overwrite: false, cancellationToken);

        // An existing container is simply started again; only a missing one is created.
        // That keeps the user's SearXNG data and avoids re-pulling the image.
        progress?.Report("Checking for an existing service...");
        var containerExists = await ContainerExistsAsync(engine.Engine, cancellationToken);
        if (containerExists)
        {
            progress?.Report("Starting the local web search service...");
            var start = await RunEngineAsync(engine.Engine, ["start", ContainerName], cancellationToken);
            if (start.ExitCode != 0)
            {
                return new WebSetupResult(
                    false, "The local web search service could not be started.", start.Error);
            }
        }
        else
        {
            if (!TryReserveLoopbackPort(endpoint, out var portDetail))
            {
                return new WebSetupResult(
                    false,
                    "The local web search port is already in use.",
                    portDetail);
            }

            progress?.Report("Downloading the web search service (this happens once)...");
            var pull = await RunEngineAsync(engine.Engine, ["pull", ImageName], cancellationToken);
            if (pull.ExitCode != 0)
            {
                return new WebSetupResult(
                    false, "The web search service could not be downloaded.", pull.Error);
            }

            progress?.Report("Creating the local web search service...");
            var create = await RunEngineAsync(engine.Engine, BuildRunArguments(engine.Engine), cancellationToken);
            if (create.ExitCode != 0)
            {
                // Storage left behind by an abrupt shutdown is the common cause and is
                // recoverable, so it is named rather than left as raw engine output.
                var hint = LooksLikeStaleStorage(create.Error)
                    ? "Leftover data from a previous run is blocking it. Choose Repair to clear it and try again."
                    : null;

                return new WebSetupResult(
                    false,
                    "The local web search service could not be created."
                        + (hint is null ? string.Empty : " " + hint),
                    create.Error.Trim());
            }
        }

        progress?.Report("Waiting for web search to answer...");
        var healthy = await WaitForHealthyAsync(progress, cancellationToken);

        if (healthy.Succeeded)
        {
            // Only worth arranging once the service actually works; a startup entry for a
            // container that never answered would just fail quietly every reboot.
            var autostart = await EnableWslAutostartAsync(engine.Engine, cancellationToken);
            if (autostart is { Length: > 0 })
            {
                _logger.LogWarning("Web search will not start automatically after a restart: {Reason}", autostart);
                return healthy with
                {
                    Detail = "Web search is running, but it will not start automatically after you restart Windows. "
                        + autostart,
                };
            }
        }

        return healthy;
    }

    /// <inheritdoc />
    public async Task<WebSetupResult> StopAsync(CancellationToken cancellationToken = default)
    {
        var engine = await DetectEngineAsync(cancellationToken);
        if (engine.Engine == ContainerEngine.None)
        {
            return new WebSetupResult(
                false,
                "NEXUS could not find Docker or Podman on this computer.",
                "If you configured a SearXNG endpoint that NEXUS does not manage, stop it with the tool that started it.");
        }

        // Disabled first so a race with a restart cannot bring it straight back up.
        await DisableWslAutostartAsync(engine.Engine, cancellationToken);

        var stop = await RunEngineAsync(engine.Engine, ["stop", ContainerName], cancellationToken);
        if (stop.ExitCode == 0)
        {
            return new WebSetupResult(true, "Local web search stopped.");
        }

        // The engine can report a non-zero exit for a container that did in fact stop -
        // cleaning up an overlay filesystem inside a virtual machine is a common example.
        // What matters to the user is whether it is still running, so that is what is
        // checked before calling this a failure.
        if (!await IsContainerRunningAsync(engine.Engine, cancellationToken))
        {
            _logger.LogInformation(
                "The container engine reported an error while stopping web search, but it is no longer running: {Error}",
                stop.Error.Trim());
            return new WebSetupResult(true, "Local web search stopped.", stop.Error.Trim());
        }

        return new WebSetupResult(false, "The local web search service could not be stopped.", stop.Error.Trim());
    }

    /// <inheritdoc />
    public async Task<WebSetupResult> RestartAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await StopAsync(cancellationToken);
        return await StartAsync(progress, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<WebSetupResult> RepairAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var engine = await DetectEngineAsync(cancellationToken);
        if (engine.Engine == ContainerEngine.None)
        {
            return new WebSetupResult(
                false,
                "Web search repair needs Docker or Podman.",
                "Install Docker or Podman from its official source, or repair the external SearXNG endpoint outside NEXUS.");
        }

        progress?.Report("Removing the existing web search service...");
        await DisableWslAutostartAsync(engine.Engine, cancellationToken);
        await RunEngineAsync(engine.Engine, ["rm", "--force", ContainerName], cancellationToken);

        // A container removed while its filesystem was still mounted - which is what an
        // abrupt shutdown produces - leaves storage behind that blocks the name from
        // being reused. Repair is the button that is supposed to get past exactly that.
        progress?.Report("Clearing leftover data...");
        await RunEngineAsync(engine.Engine, ["rm", "--storage", ContainerName], cancellationToken);
        await RunEngineAsync(engine.Engine, ["system", "prune", "--force"], cancellationToken);

        progress?.Report("Rewriting the web search configuration...");
        await WriteConfigurationAsync(engine.Engine, overwrite: true, cancellationToken);

        return await StartAsync(progress, cancellationToken);
    }

    private async Task<WebSetupResult> WaitForHealthyAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var endpoint = ResolveEndpoint();
        var deadline = DateTimeOffset.UtcNow + StartupBudget;
        SearXngProbeResult? last = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using (var client = _http.CreateClient("web-setup"))
            {
                last = await WebSearchProvider.ProbeSearXngAsync(endpoint, client, cancellationToken);
            }

            if (last.IsHealthy)
            {
                await EnableWebProviderAsync(endpoint, cancellationToken);
                return new WebSetupResult(true, "Web search is connected.", last.Message);
            }

            progress?.Report("Waiting for web search to answer...");
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
        }

        // The container may be up while the service inside is still unusable. NEXUS says
        // so rather than reporting success it cannot demonstrate.
        return new WebSetupResult(
            false,
            "The web search service started but did not answer in time.",
            last?.Detail ?? last?.Message);
    }

    private async Task EnableWebProviderAsync(string endpoint, CancellationToken cancellationToken)
    {
        await _settings.UpdateAsync(settings =>
        {
            settings.Providers.WebBackend = WebSearchBackend.SearXng;
            settings.Providers.Web.Enabled = true;
            settings.Providers.Web.Options["searxngEndpoint"] = endpoint;
        }, cancellationToken);
    }

    private string ResolveEndpoint()
    {
        var configured = _settings.Current.Providers.Web.Options
            .TryGetValue("searxngEndpoint", out var value) ? value : null;
        return string.IsNullOrWhiteSpace(configured) ? DefaultEndpoint : configured.TrimEnd('/');
    }

    /// <summary>
    /// Builds the container creation command.
    ///
    /// The published port stays on 127.0.0.1 for both hosting styles. A WSL2 loopback
    /// port is relayed to the Windows loopback address automatically, so binding to the
    /// distribution's own loopback is both sufficient and tighter than exposing the
    /// container on every interface of the WSL virtual machine.
    /// </summary>
    private IReadOnlyList<string> BuildRunArguments(ContainerEngine engine) =>
    [
        "run",
        "-d",
        "--name",
        ContainerName,

        // NEXUS owns this container name. Replacing rather than failing means a previous
        // run that was interrupted between removing a container and releasing its storage
        // cannot leave web search permanently unable to start.
        "--replace",
        "--restart",
        "unless-stopped",
        "-p",
        "127.0.0.1:" + HostPort.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":8080",
        "-v",
        ResolveConfigurationDirectory(engine) + ":/etc/searxng:rw",
        "-e",
        "SEARXNG_BASE_URL=" + DefaultEndpoint + "/",
        ImageName,
    ];

    /// <summary>
    /// Makes the container come back on its own after the machine restarts.
    ///
    /// This is not optional polish. Shutting Windows down stops the WSL virtual machine,
    /// and the engine's own <c>--restart unless-stopped</c> policy is not enough on its
    /// own: podman's shipped restart unit only revives containers marked <c>always</c>,
    /// which would also override a user who deliberately pressed Stop. A dedicated unit
    /// gives the behaviour people expect from both buttons - Stop stays stopped, and a
    /// running service survives a reboot.
    /// </summary>
    private async Task<string?> EnableWslAutostartAsync(ContainerEngine engine, CancellationToken cancellationToken)
    {
        if (!engine.RunsInsideWsl())
        {
            return null;
        }

        var enginePath = await RunInWslAsync(["which", engine.CommandName()], cancellationToken);
        var binary = enginePath.Output.Trim();
        if (enginePath.ExitCode != 0 || binary.Length == 0)
        {
            return "Could not locate the container engine inside the Linux environment.";
        }

        var unit = string.Join(
            "\n",
            "[Unit]",
            "Description=NEXUS local web search (SearXNG)",
            "Wants=network-online.target",
            "After=network-online.target",
            string.Empty,
            "[Service]",
            "Type=oneshot",
            "RemainAfterExit=yes",
            "ExecStart=" + binary + " start " + ContainerName,
            "ExecStop=" + binary + " stop " + ContainerName,
            "TimeoutStartSec=120",
            string.Empty,
            "[Install]",
            "WantedBy=default.target",
            string.Empty);

        var staged = Path.Combine(Path.GetTempPath(), "nexus-searxng-unit-" + Guid.NewGuid().ToString("N") + ".service");
        try
        {
            await File.WriteAllTextAsync(staged, unit, cancellationToken);

            var translated = await RunInWslAsync(["wslpath", "-a", staged.Replace('\\', '/')], cancellationToken);
            var source = translated.Output.Trim();
            if (translated.ExitCode != 0 || source.Length == 0)
            {
                return "Could not hand the startup entry to the Linux environment.";
            }

            var copy = await RunInWslAsync(
                ["cp", source, "/etc/systemd/system/" + WslServiceUnit], cancellationToken);
            if (copy.ExitCode != 0)
            {
                return "Could not install the startup entry. " + copy.Error.Trim();
            }

            await RunInWslAsync(["systemctl", "daemon-reload"], cancellationToken);
            var enable = await RunInWslAsync(["systemctl", "enable", WslServiceUnit], cancellationToken);
            return enable.ExitCode == 0
                ? null
                : "Could not enable the startup entry. " + enable.Error.Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
        finally
        {
            try
            {
                if (File.Exists(staged))
                {
                    File.Delete(staged);
                }
            }
            catch (IOException)
            {
                // A leftover file in the temp directory is harmless.
            }
        }
    }

    /// <summary>
    /// Stops the container from coming back after a restart. Called when the user stops
    /// web search, so Stop means stopped rather than stopped-until-the-next-reboot.
    /// </summary>
    private async Task DisableWslAutostartAsync(ContainerEngine engine, CancellationToken cancellationToken)
    {
        if (!engine.RunsInsideWsl())
        {
            return;
        }

        await RunInWslAsync(["systemctl", "disable", WslServiceUnit], cancellationToken);
    }

    /// <summary>
    /// Recognises the container engine's way of saying that a previous container's
    /// storage is still present and is blocking the name from being reused.
    /// </summary>
    private static bool LooksLikeStaleStorage(string engineError) =>
        engineError.Contains("already in use", StringComparison.OrdinalIgnoreCase)
        || engineError.Contains("removing storage", StringComparison.OrdinalIgnoreCase)
        || engineError.Contains("directory not empty", StringComparison.OrdinalIgnoreCase);

    /// <summary>Configuration directory in whichever filesystem the engine can mount.</summary>
    private static string ResolveConfigurationDirectory(ContainerEngine engine) =>
        engine.RunsInsideWsl() ? WslConfigurationDirectory : ConfigurationDirectory;

    /// <summary>
    /// Writes the SearXNG configuration NEXUS needs: the JSON result format, which is off
    /// by default upstream, and a locally generated secret so no shipped key is reused.
    /// </summary>
    private async Task WriteConfigurationAsync(
        ContainerEngine engine,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        if (!engine.RunsInsideWsl())
        {
            WriteConfiguration(overwrite);
            return;
        }

        // The engine lives in a Linux filesystem NEXUS cannot write to directly. The
        // document is staged in the Windows temp directory and copied across with an
        // argument list, so no shell ever sees the file contents or the paths.
        var existing = await RunInWslAsync(["test", "-f", WslConfigurationDirectory + "/settings.yml"], cancellationToken);
        if (existing.ExitCode == 0 && !overwrite)
        {
            return;
        }

        var staged = Path.Combine(Path.GetTempPath(), "nexus-searxng-" + Guid.NewGuid().ToString("N") + ".yml");
        try
        {
            await File.WriteAllTextAsync(staged, BuildConfigurationDocument(), cancellationToken);

            var translated = await RunInWslAsync(["wslpath", "-a", staged.Replace('\\', '/')], cancellationToken);
            var source = translated.Output.Trim();
            if (translated.ExitCode != 0 || source.Length == 0)
            {
                throw new InvalidOperationException(
                    "NEXUS could not hand the web search configuration to the Linux environment. "
                    + translated.Error.Trim());
            }

            var makeDirectory = await RunInWslAsync(["mkdir", "-p", WslConfigurationDirectory], cancellationToken);
            if (makeDirectory.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    "NEXUS could not create the web search configuration folder. " + makeDirectory.Error.Trim());
            }

            var copy = await RunInWslAsync(
                ["cp", source, WslConfigurationDirectory + "/settings.yml"], cancellationToken);
            if (copy.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    "NEXUS could not write the web search configuration. " + copy.Error.Trim());
            }
        }
        finally
        {
            try
            {
                if (File.Exists(staged))
                {
                    File.Delete(staged);
                }
            }
            catch (IOException)
            {
                // A leftover file in the temp directory is harmless.
            }
        }
    }

    private static void WriteConfiguration(bool overwrite = false)
    {
        Directory.CreateDirectory(ConfigurationDirectory);
        var settingsPath = Path.Combine(ConfigurationDirectory, "settings.yml");

        if (File.Exists(settingsPath) && !overwrite)
        {
            return;
        }

        File.WriteAllText(settingsPath, BuildConfigurationDocument());
    }

    /// <summary>
    /// Builds the SearXNG configuration NEXUS needs: the JSON result format, which is off
    /// by default upstream, and a freshly generated secret so no shipped key is ever
    /// reused across installations.
    /// </summary>
    private static string BuildConfigurationDocument()
    {
        var secret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .ToLowerInvariant();

        return new StringBuilder()
            .AppendLine("# Generated by NEXUS. Bound to localhost only.")
            .AppendLine("use_default_settings: true")
            .AppendLine()
            .AppendLine("server:")
            .AppendLine("  bind_address: \"0.0.0.0\"")
            .AppendLine("  port: 8080")
            .AppendLine("  secret_key: \"" + secret + "\"")
            .AppendLine("  limiter: false")
            .AppendLine("  image_proxy: false")
            .AppendLine()
            .AppendLine("search:")
            .AppendLine("  formats:")
            .AppendLine("    - html")
            .AppendLine("    - json")
            .AppendLine()
            // A self-hosted instance searches from a household address rather than a search
            // company's, so the largest engines rate-limit it or demand a CAPTCHA and SearXNG
            // suspends them for a while. When that happens to all of the defaults at once, a
            // search returns nothing. Bing is off by default and holds up well under exactly
            // those conditions, so it is enabled here as a fallback that keeps results coming.
            .AppendLine("engines:")
            .AppendLine("  - name: bing")
            .AppendLine("    disabled: false")
            .ToString();
    }

    /// <summary>
    /// Finds an engine NEXUS can drive.
    ///
    /// A native Windows engine is preferred because it is one process hop rather than
    /// two. Failing that, an engine already installed inside a WSL distribution is used:
    /// Windows 11 machines frequently have WSL2 already, and going through it needs no
    /// administrator rights at all, whereas installing Docker Desktop does.
    /// </summary>
    private async Task<(ContainerEngine Engine, string? Version)> DetectEngineAsync(CancellationToken cancellationToken)
    {
        foreach (var candidate in new[] { ContainerEngine.Docker, ContainerEngine.Podman })
        {
            var result = await RunEngineAsync(candidate, ["version", "--format", "{{.Server.Version}}"], cancellationToken);
            if (result.ExitCode == 0 && result.Output.Trim().Length > 0)
            {
                return (candidate, result.Output.Trim());
            }
        }

        foreach (var distribution in await ListWslDistributionsAsync(cancellationToken))
        {
            foreach (var candidate in new[] { ContainerEngine.WslPodman, ContainerEngine.WslDocker })
            {
                _wslDistribution = distribution;
                var result = await RunEngineAsync(candidate, ["version", "--format", "{{.Client.Version}}"], cancellationToken);
                if (result.ExitCode == 0 && result.Output.Trim().Length > 0)
                {
                    return (candidate, result.Output.Trim() + " in " + distribution);
                }
            }
        }

        _wslDistribution = null;
        return (ContainerEngine.None, null);
    }

    /// <summary>
    /// Lists installed WSL distributions, newest-registered last.
    ///
    /// <c>wsl.exe --list --quiet</c> writes UTF-16 to stdout, which arrives here as text
    /// interleaved with NUL characters, so those are stripped before the names are read.
    /// </summary>
    private async Task<IReadOnlyList<string>> ListWslDistributionsAsync(CancellationToken cancellationToken)
    {
        var result = await RunProcessAsync("wsl.exe", ["--list", "--quiet"], cancellationToken);
        if (result.ExitCode != 0)
        {
            return [];
        }

        return [.. result.Output
            .Replace("\0", string.Empty, StringComparison.Ordinal)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(name => name.Length > 0)
            .Take(8)];
    }

    private static string DescribeMissingEngine(WslProbe wsl)
    {
        var engineDetail = "NEXUS could not find Docker or Podman. Install Docker Desktop or Podman from its official source to let NEXUS create the local SearXNG service.";
        return string.IsNullOrWhiteSpace(wsl.Detail)
            ? engineDetail
            : engineDetail + " " + wsl.Detail;
    }

    private async Task<bool> ContainerExistsAsync(ContainerEngine engine, CancellationToken cancellationToken)
    {
        var result = await RunEngineAsync(
            engine, ["ps", "-a", "--filter", "name=^/?" + ContainerName + "$", "--format", "{{.Names}}"], cancellationToken);
        return result.ExitCode == 0 && result.Output.Contains(ContainerName, StringComparison.Ordinal);
    }

    private async Task<bool> IsContainerRunningAsync(ContainerEngine engine, CancellationToken cancellationToken)
    {
        var result = await RunEngineAsync(
            engine, ["ps", "--filter", "name=^/?" + ContainerName + "$", "--format", "{{.Names}}"], cancellationToken);
        return result.ExitCode == 0 && result.Output.Contains(ContainerName, StringComparison.Ordinal);
    }

    private async Task<WslProbe> GetWslStatusAsync(CancellationToken cancellationToken)
    {
        var result = await RunProcessAsync("wsl.exe", ["--status"], cancellationToken);
        var detail = (result.Output + Environment.NewLine + result.Error).Trim();
        if (detail.Contains("reboot", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("restart", StringComparison.OrdinalIgnoreCase))
        {
            return new WslProbe(false, "Windows Subsystem for Linux reports that Windows must be restarted before it is usable.");
        }

        if (result.ExitCode == 0)
        {
            return new WslProbe(true, string.IsNullOrWhiteSpace(detail) ? "WSL is available." : detail);
        }

        if (detail.Contains("not recognized", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("The system cannot find", StringComparison.OrdinalIgnoreCase))
        {
            return new WslProbe(false, "Windows Subsystem for Linux is not available on this computer.");
        }

        return new WslProbe(false, string.IsNullOrWhiteSpace(detail) ? "Windows Subsystem for Linux is not available." : detail);
    }

    private static bool TryReserveLoopbackPort(string endpoint, out string? detail)
    {
        detail = null;
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || !uri.IsLoopback
            || uri.Port <= 0)
        {
            return true;
        }

        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, uri.Port);
            listener.Start();
            return true;
        }
        catch (SocketException ex)
        {
            detail = $"Port {uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)} on 127.0.0.1 is already in use. Stop the other service or change the SearXNG address, then try Repair. {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Runs one engine command, transparently routing through WSL when the engine lives
    /// inside a distribution. Arguments are passed as a list the whole way down, so no
    /// shell ever re-parses them.
    /// </summary>
    private Task<ProcessResult> RunEngineAsync(
        ContainerEngine engine,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        if (!engine.RunsInsideWsl())
        {
            return RunProcessAsync(engine.CommandName(), arguments, cancellationToken);
        }

        if (_wslDistribution is not { Length: > 0 } distribution)
        {
            return Task.FromResult(new ProcessResult(-1, string.Empty, "No WSL distribution has been selected."));
        }

        List<string> wslArguments = ["-d", distribution, "--", engine.CommandName()];
        wslArguments.AddRange(arguments);
        return RunProcessAsync("wsl.exe", wslArguments, cancellationToken);
    }

    /// <summary>Runs a plain command inside the selected WSL distribution.</summary>
    private Task<ProcessResult> RunInWslAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        if (_wslDistribution is not { Length: > 0 } distribution)
        {
            return Task.FromResult(new ProcessResult(-1, string.Empty, "No WSL distribution has been selected."));
        }

        List<string> wslArguments = ["-d", distribution, "--"];
        wslArguments.AddRange(arguments);
        return RunProcessAsync("wsl.exe", wslArguments, cancellationToken);
    }

    /// <summary>
    /// Runs an external tool with an argument list rather than a command string, so a
    /// path containing spaces or quotes can never be reinterpreted as extra arguments.
    /// </summary>
    private async Task<ProcessResult> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(CommandBudget);

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return new ProcessResult(-1, string.Empty, "Could not start " + fileName + ".");
            }

            var output = process.StandardOutput.ReadToEndAsync(budget.Token);
            var error = process.StandardError.ReadToEndAsync(budget.Token);
            await process.WaitForExitAsync(budget.Token);

            return new ProcessResult(process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new ProcessResult(-1, string.Empty, fileName + " did not finish in time.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // "Not installed" is the normal answer here, not an error worth surfacing.
            _logger.LogDebug(ex, "{Tool} is not available.", fileName);
            return new ProcessResult(-1, string.Empty, ex.Message);
        }
    }

    private readonly record struct ProcessResult(int ExitCode, string Output, string Error);

    private readonly record struct WslProbe(bool IsAvailable, string? Detail);
}
