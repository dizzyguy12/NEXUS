// Drives the real NEXUS web search setup service through the whole lifecycle a user
// would: detect, set up, query, stop, verify disconnected, restart, verify reconnected,
// repair. Nothing here re-implements the product; it calls the same service the Settings
// screen calls, so a pass here means the shipped code path works.
//
//   dotnet run -c Release --project build/Nexus.WebGate

using System.IO;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nexus.App.Services;
using Nexus.Core.Settings;
using Nexus.Providers.Remote;

var services = new ServiceCollection();
services.AddHttpClient();
services.AddLogging(b => b.AddConsole().SetMinimumLevel(LogLevel.Warning));
services.AddSingleton<ISettingsService>(new GateSettingsService());
services.AddSingleton<IWebSearchSetupService, WebSearchSetupService>();

await using var provider = services.BuildServiceProvider();
var setup = provider.GetRequiredService<IWebSearchSetupService>();
var httpFactory = provider.GetRequiredService<System.Net.Http.IHttpClientFactory>();

var steps = new List<GateStep>();
var overall = true;

void Record(string name, bool passed, string detail)
{
    steps.Add(new GateStep(name, passed, detail));
    overall &= passed;
    Console.WriteLine($"  [{(passed ? "PASS" : "FAIL")}] {name,-22} {detail}");
}

Console.WriteLine("NEXUS web search release gate");
Console.WriteLine(new string('-', 78));

// ---- 1. Detect -------------------------------------------------------------
var status = await setup.GetStatusAsync();
Console.WriteLine($"  engine   : {status.Engine.DisplayName()} ({status.EngineVersion ?? "unknown version"})");
Console.WriteLine($"  endpoint : {status.Endpoint}");
Console.WriteLine($"  wsl      : {status.WslAvailable}");
Console.WriteLine();

Record("Engine detected", status.Engine != ContainerEngine.None, status.Engine.DisplayName());

// ---- 2. Set up (idempotent: starts an existing service or creates one) ------
var start = await setup.StartAsync(new Progress<string>(m => Console.WriteLine($"      … {m}")));
Record("Set Up / Start", start.Succeeded, start.Message);

// ---- 3. Test connection ----------------------------------------------------
var test = await setup.TestAsync();
Record("Test Connection", test.Succeeded, test.Message);

// ---- 4. A real query through the shipped probe ------------------------------
using (var client = httpFactory.CreateClient("gate"))
{
    var probe = await WebSearchProvider.ProbeSearXngAsync(status.Endpoint, client, CancellationToken.None);
    Record("Real SearXNG query", probe.IsHealthy, probe.Detail ?? probe.Message);
}

// ---- 5. Stop, and confirm NEXUS reports disconnected ------------------------
var stop = await setup.StopAsync();
Record("Stop", stop.Succeeded, stop.Message);

var stopped = await setup.GetStatusAsync();
Record(
    "Reports disconnected",
    !stopped.IsConnected,
    stopped.IsConnected ? "still reporting connected after stop" : stopped.Headline);

// ---- 6. Restart, and confirm it comes back ---------------------------------
var restart = await setup.RestartAsync(new Progress<string>(m => Console.WriteLine($"      … {m}")));
Record("Restart", restart.Succeeded, restart.Message);

var restarted = await setup.GetStatusAsync();
Record(
    "Reports connected",
    restarted.IsConnected,
    restarted.IsConnected ? restarted.Detail ?? restarted.Headline : restarted.Headline);

// ---- 7. Repair rebuilds configuration and container -------------------------
if (Array.Exists(args, a => string.Equals(a, "--include-repair", StringComparison.OrdinalIgnoreCase)))
{
    var repair = await setup.RepairAsync(new Progress<string>(m => Console.WriteLine($"      … {m}")));
    Record("Repair", repair.Succeeded, repair.Message);

    var repaired = await setup.GetStatusAsync();
    Record("Connected after repair", repaired.IsConnected, repaired.Headline);
}
else
{
    Console.WriteLine("  [skip] Repair                  pass --include-repair to rebuild the container");
}

Console.WriteLine();
Console.WriteLine(new string('-', 78));
Console.WriteLine(overall ? "WEB GATE: PASS" : "WEB GATE: FAIL");

var reportPath = Array.IndexOf(args, "--output") is var i && i >= 0 && i + 1 < args.Length
    ? args[i + 1]
    : null;

if (reportPath is { Length: > 0 })
{
    var final = await setup.GetStatusAsync();
    var report = new
    {
        capturedUtc = DateTimeOffset.UtcNow,
        engine = final.Engine.DisplayName(),
        engineVersion = final.EngineVersion,
        endpoint = final.Endpoint,
        connected = final.IsConnected,
        passed = overall,
        steps = steps.Select(s => new { s.Name, s.Passed, s.Detail }),
    };

    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
    await File.WriteAllTextAsync(
        reportPath,
        JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"Wrote {reportPath}");
}

return overall ? 0 : 1;

/// <summary>One recorded gate step.</summary>
internal sealed record GateStep(string Name, bool Passed, string Detail);

/// <summary>
/// Settings held in memory for the duration of the gate, so running it never rewrites the
/// developer's real NEXUS configuration.
/// </summary>
internal sealed class GateSettingsService : ISettingsService
{
    public NexusSettings Current { get; private set; } = new();

    public IReadOnlyList<SettingsIssue> LoadIssues => [];

    public event EventHandler<SettingsChangedEventArgs>? Changed;

    public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task SaveAsync(NexusSettings settings, CancellationToken cancellationToken = default)
    {
        var previous = Current;
        Current = settings;
        Changed?.Invoke(this, new SettingsChangedEventArgs(previous, Current));
        return Task.CompletedTask;
    }

    public Task UpdateAsync(Action<NexusSettings> edit, CancellationToken cancellationToken = default)
    {
        edit(Current);
        return Task.CompletedTask;
    }

    public Task ResetAsync(bool keepOnboarding = true, CancellationToken cancellationToken = default)
    {
        Current = new NexusSettings();
        return Task.CompletedTask;
    }
}
