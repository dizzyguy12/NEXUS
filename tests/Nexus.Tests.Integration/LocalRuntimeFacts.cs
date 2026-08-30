namespace Nexus.Tests.Integration;

using System.Net.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Nexus.Core.Media;
using Nexus.Intelligence.Models;
using Nexus.Intelligence.Runtime;
using Xunit;

/// <summary>
/// Which local AI runtimes and models are actually present on this machine.
///
/// The rule these attributes enforce: an integration test may only be skipped when the
/// thing it needs is genuinely not installed. It is never skipped because it is slow,
/// awkward, or because it once failed. When the runtime is present, the test runs for
/// real and its assertions are enforced.
///
/// Availability is probed once per test run and cached, because these checks reach out to
/// a local service.
/// </summary>
public static class LocalRuntime
{
    private static readonly Lazy<OllamaHealth> OllamaState = new(() =>
    {
        try
        {
            var runtime = new OllamaRuntime(new SimpleHttpClientFactory(), NullLogger<OllamaRuntime>.Instance);
            return runtime.CheckHealthAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            return new OllamaHealth(
                IntelligenceRuntimeState.RuntimeMissing,
                ExecutableFound: false,
                ServiceReachable: false,
                IntelligenceDefaults.OllamaEndpoint,
                "The Ollama health check could not run.",
                ex.Message,
                new Dictionary<string, OllamaModelInfo>(StringComparer.OrdinalIgnoreCase),
                DateTimeOffset.UtcNow);
        }
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Why the local Ollama service is unusable, or null when it is usable.</summary>
    public static string? OllamaUnavailableReason =>
        OllamaState.Value.ServiceReachable
            ? null
            : "The local Ollama service is not running at " + IntelligenceDefaults.OllamaEndpoint
                + ". Start it with 'ollama serve' to run this test.";

    /// <summary>Why a specific Ollama model is unusable, or null when it is present.</summary>
    public static string? OllamaModelUnavailableReason(string model) =>
        OllamaUnavailableReason
        ?? (OllamaState.Value.Models.ContainsKey(model)
            ? null
            : $"The local Ollama model '{model}' is not installed. Run 'ollama pull {model}' to run this test.");

    /// <summary>Why the SigLIP export is unusable, or null when it is present.</summary>
    public static string? SigLipUnavailableReason =>
        Directory.Exists(IntelligenceDefaults.DefaultSigLipDirectory)
            && Directory.Exists(Path.Combine(IntelligenceDefaults.DefaultSigLipDirectory, "onnx"))
            ? null
            : "The SigLIP model is not installed at " + IntelligenceDefaults.DefaultSigLipDirectory
                + ". Install it from the Intelligence screen to run this test.";

    /// <summary>Why the Whisper model is unusable, or null when it is present.</summary>
    public static string? WhisperUnavailableReason =>
        File.Exists(IntelligenceDefaults.DefaultWhisperModelFile)
            ? null
            : "The Whisper Small model is not installed at " + IntelligenceDefaults.DefaultWhisperModelFile
                + ". Install it from the Intelligence screen to run this test.";

    /// <summary>
    /// Why the local SearXNG endpoint is unusable, or null when it answers.
    ///
    /// This is a plain TCP reachability check rather than a full query: the tests that
    /// depend on it are the ones that assert on the HTTP and JSON behaviour, so the gate
    /// only has to answer "is something listening".
    /// </summary>
    public static string? SearXngUnavailableReason => SearXngState.Value;

    private static readonly Lazy<string?> SearXngState = new(() =>
    {
        const string Unavailable =
            "No SearXNG service is listening on http://127.0.0.1:8888. "
            + "Run Set Up Free Web Search to run this test.";

        if (CanConnectToSearXng())
        {
            return null;
        }

        // Windows stops an idle WSL virtual machine, which takes the container with it.
        // Touching WSL wakes it and lets the service's startup entry bring the container
        // back, exactly as the product's own status check does. Only if it still does not
        // answer is the service genuinely absent.
        WakeWsl();

        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (CanConnectToSearXng())
            {
                return null;
            }

            Thread.Sleep(TimeSpan.FromSeconds(1));
        }

        return Unavailable;
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// True when SearXNG actually answers its JSON API.
    ///
    /// A TCP connect is not enough: the WSL port relay accepts connections a second or two
    /// before the service behind it can serve a request, so a socket check would let tests
    /// start against a service that is not ready and fail them for the wrong reason.
    /// </summary>
    private static bool CanConnectToSearXng()
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            using var response = client
                .GetAsync("http://127.0.0.1:8888/search?q=nexus&format=json")
                .GetAwaiter()
                .GetResult();

            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            return body.Contains("\"results\"", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or AggregateException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void WakeWsl()
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "wsl.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                // Entering the default distribution is what actually starts a stopped
                // WSL virtual machine; listing running distributions does not.
                ArgumentList = { "--", "true" },
            });

            process?.WaitForExit(20_000);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // No WSL on this machine is a normal answer, not a failure.
        }
    }

    /// <summary>Why FFmpeg is unusable, or null when it can be run.</summary>
    public static string? FfmpegUnavailableReason =>
        MediaToolchain.Ffmpeg.IsAvailable
            ? null
            : "FFmpeg is not installed. Install it from Diagnostics, or put it on PATH, to run this test.";

    private sealed class SimpleHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = TimeSpan.FromSeconds(5) };
    }
}

/// <summary>A test that needs the local Ollama service and one specific model.</summary>
public sealed class OllamaFactAttribute : FactAttribute
{
    /// <summary>Declares the exact model this test needs.</summary>
    public OllamaFactAttribute(string model) =>
        Skip = LocalRuntime.OllamaModelUnavailableReason(model);
}

/// <summary>A test that needs the locally installed SigLIP export.</summary>
public sealed class SigLipFactAttribute : FactAttribute
{
    /// <summary>Skips only when the model is genuinely absent.</summary>
    public SigLipFactAttribute() => Skip = LocalRuntime.SigLipUnavailableReason;
}

/// <summary>A test that needs the locally installed Whisper Small model.</summary>
public sealed class WhisperFactAttribute : FactAttribute
{
    /// <summary>Skips only when the model is genuinely absent.</summary>
    public WhisperFactAttribute() => Skip = LocalRuntime.WhisperUnavailableReason;
}

/// <summary>A test that needs the local SearXNG web search service.</summary>
public sealed class WebRuntimeFactAttribute : FactAttribute
{
    /// <summary>Skips only when nothing is listening on the local SearXNG endpoint.</summary>
    public WebRuntimeFactAttribute() => Skip = LocalRuntime.SearXngUnavailableReason;
}

/// <summary>A test that needs both a local model and the FFmpeg toolchain.</summary>
public sealed class SigLipVideoFactAttribute : FactAttribute
{
    /// <summary>Skips only when the model or FFmpeg is genuinely absent.</summary>
    public SigLipVideoFactAttribute() =>
        Skip = LocalRuntime.SigLipUnavailableReason ?? LocalRuntime.FfmpegUnavailableReason;
}
