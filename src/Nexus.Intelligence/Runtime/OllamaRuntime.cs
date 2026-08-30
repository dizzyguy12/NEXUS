namespace Nexus.Intelligence.Runtime;

using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nexus.Intelligence.Models;

/// <summary>HTTP integration with the local Ollama service.</summary>
public sealed class OllamaRuntime : IOllamaRuntime
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _http;
    private readonly ILogger<OllamaRuntime> _logger;
    private readonly Uri _endpoint;

    /// <summary>Creates the runtime using the default local Ollama endpoint.</summary>
    public OllamaRuntime(IHttpClientFactory http, ILogger<OllamaRuntime> logger)
        : this(http, logger, IntelligenceDefaults.OllamaEndpoint)
    {
    }

    /// <summary>Creates the runtime using an explicit local endpoint.</summary>
    public OllamaRuntime(IHttpClientFactory http, ILogger<OllamaRuntime> logger, string endpoint)
    {
        _http = http;
        _logger = logger;
        _endpoint = new Uri(endpoint.TrimEnd('/'), UriKind.Absolute);
    }

    /// <inheritdoc />
    public async Task<OllamaHealth> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var checkedUtc = DateTimeOffset.UtcNow;
        var executableFound = FindOllamaExecutable() is not null;

        try
        {
            var models = await ListModelsAsync(cancellationToken);
            var hasSemantic = models.ContainsKey(IntelligenceDefaults.SemanticEmbeddingModel);
            var hasQuery = models.ContainsKey(IntelligenceDefaults.QueryInterpreterModel);
            var state = hasSemantic && hasQuery
                ? IntelligenceRuntimeState.Ready
                : IntelligenceRuntimeState.ModelMissing;

            var message = state == IntelligenceRuntimeState.Ready
                ? "Ollama connected; required Qwen models are present."
                : MissingModelMessage(hasSemantic, hasQuery);

            return new OllamaHealth(
                state,
                executableFound,
                ServiceReachable: true,
                _endpoint.ToString().TrimEnd('/'),
                message,
                Detail: null,
                models,
                checkedUtc);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            var state = executableFound
                ? IntelligenceRuntimeState.Available
                : IntelligenceRuntimeState.RuntimeMissing;
            var message = executableFound
                ? "Ollama is installed, but the local HTTP service is not reachable."
                : "Ollama is not installed or is not on the expected local path.";

            _logger.LogDebug(ex, "Ollama health check failed.");
            return new OllamaHealth(
                state,
                executableFound,
                ServiceReachable: false,
                _endpoint.ToString().TrimEnd('/'),
                message,
                ex.Message,
                new Dictionary<string, OllamaModelInfo>(StringComparer.OrdinalIgnoreCase),
                checkedUtc);
        }
    }

    /// <inheritdoc />
    public async Task<OllamaModelInfo?> GetModelAsync(string model, CancellationToken cancellationToken = default)
    {
        var models = await ListModelsAsync(cancellationToken);
        return models.TryGetValue(model, out var info) ? info : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<float[]>> EmbedAsync(
        string model,
        IReadOnlyList<string> inputs,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count == 0)
        {
            return [];
        }

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        using var client = _http.CreateClient(nameof(OllamaRuntime));
        client.BaseAddress = _endpoint;

        var payload = JsonSerializer.Serialize(new
        {
            model,
            input = inputs.Count == 1 ? (object)inputs[0] : inputs,
            truncate = true,
        }, JsonOptions);

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/api/embed", content, linked.Token);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(linked.Token);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: linked.Token);
        if (!document.RootElement.TryGetProperty("embeddings", out var embeddings)
            || embeddings.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Ollama embedding response did not contain embeddings.");
        }

        var vectors = new List<float[]>();
        foreach (var embedding in embeddings.EnumerateArray())
        {
            if (embedding.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("Ollama returned a malformed embedding vector.");
            }

            var values = new float[embedding.GetArrayLength()];
            var i = 0;
            foreach (var value in embedding.EnumerateArray())
            {
                values[i++] = value.GetSingle();
            }

            ValidateVector(values);
            vectors.Add(values);
        }

        if (vectors.Count != inputs.Count)
        {
            throw new InvalidDataException($"Ollama returned {vectors.Count} embeddings for {inputs.Count} inputs.");
        }

        return vectors;
    }

    /// <inheritdoc />
    public async Task PullAsync(
        string model,
        IProgress<OllamaPullProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);

        using var client = _http.CreateClient(nameof(OllamaRuntime));
        client.BaseAddress = _endpoint;

        // A model pull can legitimately run for many minutes; the caller's cancellation
        // token is the only thing that ends it early.
        client.Timeout = Timeout.InfiniteTimeSpan;

        var payload = JsonSerializer.Serialize(new { model, stream = true }, JsonOptions);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/pull") { Content = content };
        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        string? lastError = null;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.Length == 0)
            {
                continue;
            }

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;

            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
            {
                lastError = error.GetString();
                continue;
            }

            progress?.Report(new OllamaPullProgress(
                GetString(root, "status"),
                root.TryGetProperty("completed", out var completed) && completed.TryGetInt64(out var done) ? done : null,
                root.TryGetProperty("total", out var total) && total.TryGetInt64(out var size) ? size : null));
        }

        if (lastError is { Length: > 0 })
        {
            throw new InvalidOperationException("Ollama could not download " + model + ": " + lastError);
        }

        // Ollama reports success by simply ending the stream, so the result is confirmed
        // by looking the model up rather than trusting the absence of an error.
        if (await GetModelAsync(model, cancellationToken) is null)
        {
            throw new InvalidOperationException(
                "Ollama finished without reporting an error, but " + model + " is not in the local model list.");
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string model, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);

        using var client = _http.CreateClient(nameof(OllamaRuntime));
        client.BaseAddress = _endpoint;

        var payload = JsonSerializer.Serialize(new { model }, JsonOptions);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/api/delete") { Content = content };
        using var response = await client.SendAsync(request, cancellationToken);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // Already gone. Removing something twice is not a failure.
            return;
        }

        response.EnsureSuccessStatusCode();
    }

    /// <inheritdoc />
    public async Task<string> GenerateAsync(
        string model,
        string prompt,
        string? format,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        using var client = _http.CreateClient(nameof(OllamaRuntime));
        client.BaseAddress = _endpoint;

        var payload = JsonSerializer.Serialize(new
        {
            model,
            prompt,
            stream = false,
            think = false,
            format,
            options = new
            {
                temperature = 0,
                num_predict = 320,
            },
        }, JsonOptions);

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/api/generate", content, linked.Token);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(linked.Token);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: linked.Token);
        return document.RootElement.TryGetProperty("response", out var generated)
            ? generated.GetString() ?? string.Empty
            : throw new InvalidDataException("Ollama generation response did not contain response text.");
    }

    private async Task<IReadOnlyDictionary<string, OllamaModelInfo>> ListModelsAsync(CancellationToken cancellationToken)
    {
        using var client = _http.CreateClient(nameof(OllamaRuntime));
        client.BaseAddress = _endpoint;
        using var response = await client.GetAsync("/api/tags", cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        var models = new Dictionary<string, OllamaModelInfo>(StringComparer.OrdinalIgnoreCase);
        if (!document.RootElement.TryGetProperty("models", out var array)
            || array.ValueKind != JsonValueKind.Array)
        {
            return models;
        }

        foreach (var item in array.EnumerateArray())
        {
            var name = GetString(item, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var details = item.TryGetProperty("details", out var detailsElement)
                ? detailsElement
                : default;
            var info = item.TryGetProperty("model_info", out var modelInfo)
                ? modelInfo
                : default;

            models[name] = new OllamaModelInfo(
                name,
                GetString(item, "digest"),
                GetLong(item, "size"),
                GetString(details, "family"),
                GetString(details, "parameter_size"),
                GetString(details, "quantization_level"),
                GetAnyInt(info, "qwen3.context_length", "llama.context_length"),
                GetAnyInt(info, "qwen3.embedding_length", "llama.embedding_length"),
                ReadCapabilities(item));
        }

        return models;
    }

    private static IReadOnlyList<string> ReadCapabilities(JsonElement item)
    {
        if (!item.TryGetProperty("capabilities", out var capabilities)
            || capabilities.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. capabilities.EnumerateArray()
            .Select(c => c.GetString())
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c!)];
    }

    private static string MissingModelMessage(bool hasSemantic, bool hasQuery)
    {
        var missing = new List<string>();
        if (!hasSemantic)
        {
            missing.Add(IntelligenceDefaults.SemanticEmbeddingModel);
        }

        if (!hasQuery)
        {
            missing.Add(IntelligenceDefaults.QueryInterpreterModel);
        }

        return "Missing Ollama model: " + string.Join(", ", missing);
    }

    private static string? FindOllamaExecutable()
    {
        var candidates = new List<string>();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(local))
        {
            candidates.Add(Path.Combine(local, "Programs", "Ollama", "ollama.exe"));
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            candidates.Add(Path.Combine(directory.Trim(), OperatingSystem.IsWindows() ? "ollama.exe" : "ollama"));
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    private static string GetString(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Undefined
            || !element.TryGetProperty(name, out var value))
        {
            return string.Empty;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.ToString();
    }

    private static long GetLong(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Undefined
            || !element.TryGetProperty(name, out var value))
        {
            return 0;
        }

        return value.TryGetInt64(out var parsed) ? parsed : 0;
    }

    private static int? GetAnyInt(JsonElement element, params string[] names)
    {
        if (element.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value)
                && value.TryGetInt32(out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static void ValidateVector(float[] values)
    {
        if (values.Length == 0)
        {
            throw new InvalidDataException("Ollama returned an empty embedding vector.");
        }

        foreach (var value in values)
        {
            if (!float.IsFinite(value))
            {
                throw new InvalidDataException("Ollama returned a NaN or infinite embedding value.");
            }
        }
    }
}
