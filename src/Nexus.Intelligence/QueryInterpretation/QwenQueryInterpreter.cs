namespace Nexus.Intelligence.QueryInterpretation;

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Nexus.Core.Model;
using Nexus.Core.Settings;
using Nexus.Intelligence.Runtime;
using Nexus.Search;

/// <summary>Qwen3-4B Ollama query interpreter constrained to NEXUS search syntax.</summary>
public sealed class QwenQueryInterpreter : IQueryInterpreter
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ISettingsService _settings;
    private readonly IOllamaRuntime _ollama;
    private readonly QueryParser _parser;
    private readonly ILogger<QwenQueryInterpreter> _logger;

    /// <summary>Creates the interpreter.</summary>
    public QwenQueryInterpreter(
        ISettingsService settings,
        IOllamaRuntime ollama,
        QueryParser parser,
        ILogger<QwenQueryInterpreter> logger)
    {
        _settings = settings;
        _ollama = ollama;
        _parser = parser;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<QueryInterpretationResult> InterpretAsync(string input, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return new QueryInterpretationResult(false, string.Empty, "Empty query.");
        }

        var intelligence = _settings.Current.Intelligence;
        if (!intelligence.Enabled || !intelligence.QueryInterpreter.Enabled)
        {
            return new QueryInterpretationResult(false, input, "Query interpretation is disabled.");
        }

        try
        {
            var health = await _ollama.CheckHealthAsync(cancellationToken);
            if (!health.ServiceReachable || !health.Models.ContainsKey(IntelligenceDefaults.QueryInterpreterModel))
            {
                return new QueryInterpretationResult(
                    false,
                    input,
                    health.ServiceReachable
                        ? $"Missing Ollama model {IntelligenceDefaults.QueryInterpreterModel}."
                        : health.Message,
                    health.Detail);
            }

            var raw = await _ollama.GenerateAsync(
                IntelligenceDefaults.QueryInterpreterModel,
                BuildPrompt(input),
                "json",
                TimeSpan.FromSeconds(45),
                cancellationToken);

            var structured = JsonSerializer.Deserialize<StructuredQuery>(raw, JsonOptions);
            if (structured is null)
            {
                return new QueryInterpretationResult(false, input, "Qwen returned empty JSON.", raw);
            }

            var visible = BuildVisibleQuery(structured);
            if (visible.Length == 0)
            {
                return new QueryInterpretationResult(false, input, "Qwen returned no usable NEXUS query fields.", raw);
            }

            var parsed = _parser.Parse(visible);
            if (parsed.IsEmpty)
            {
                return new QueryInterpretationResult(false, input, "Qwen output did not validate as a NEXUS query.", raw);
            }

            return new QueryInterpretationResult(true, visible, "Interpreted query", raw);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(ex, "Query interpretation failed.");
            return new QueryInterpretationResult(false, input, "Query interpretation failed; using original search.", ex.Message);
        }
    }

    private static string BuildPrompt(string input) => $$"""
        You are NEXUS query interpreter. Return JSON only. Do not answer the search.
        You may only fill these fields:
        {
          "text": "free text terms",
          "sources": ["local|browser|saved|github|youtube|web|semantic|visual|transcript"],
          "types": ["document|image|video|audio|code|project|repository|resource|folder|archive|data|fbx|blend|zip|pdf|docx|pptx|xlsx"],
          "project": "project name or null",
          "modified": "today|yesterday|this-week|last-month|last-year|7d|3w|6m or null",
          "created": "today|yesterday|this-week|last-month|last-year|7d|3w|6m or null",
          "path": ["path words"],
          "exclude": ["excluded plain terms"],
          "mode": "all|local|web|code|media|documents|projects|resources or null"
        }
        Never include shell commands, file operations, automation, or prose.
        User request: {{JsonSerializer.Serialize(input)}}
        """;

    private static string BuildVisibleQuery(StructuredQuery query)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            parts.Add(CleanPlainText(query.Text));
        }

        foreach (var source in SafeValues(query.Sources).Select(QueryParser.NormalizeSource).Where(IsAllowedSource))
        {
            parts.Add("source:" + source);
        }

        foreach (var type in SafeValues(query.Types))
        {
            var value = CleanToken(type);
            if (value.Length == 0)
            {
                continue;
            }

            parts.Add(FileKindMap.IsKnownExtension(value) ? "ext:" + value.TrimStart('.') : "type:" + value);
        }

        if (!string.IsNullOrWhiteSpace(query.Project))
        {
            parts.Add("project:" + QuoteIfNeeded(query.Project));
        }

        AddDate(parts, "modified", query.Modified);
        AddDate(parts, "created", query.Created);

        foreach (var fragment in SafeValues(query.Path))
        {
            parts.Add("path:" + QuoteIfNeeded(fragment));
        }

        foreach (var excluded in SafeValues(query.Exclude))
        {
            var clean = CleanPlainText(excluded);
            if (clean.Length > 0)
            {
                parts.Add("-" + QuoteIfNeeded(clean));
            }
        }

        if (!string.IsNullOrWhiteSpace(query.Mode))
        {
            var mode = CleanToken(query.Mode);
            if (IsAllowedMode(mode))
            {
                parts.Add("mode:" + mode);
            }
        }

        return string.Join(' ', parts.Where(p => p.Length > 0));
    }

    private static void AddDate(List<string> parts, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var cleaned = CleanToken(value).Replace("_", "-", StringComparison.Ordinal);
        cleaned = cleaned switch
        {
            "last-month" or "past-month" or "month" => "last-month",
            "last-week" or "past-week" or "week" or "this-week" => "this-week",
            "year" or "past-year" or "last-year" => "last-year",
            _ => cleaned,
        };

        if (QueryParser.ParseDateRange(cleaned) is not null)
        {
            parts.Add(name + ":" + cleaned);
        }
    }

    private static IEnumerable<string> SafeValues(IReadOnlyList<string>? values) =>
        values ?? [];

    private static string CleanToken(string value) =>
        new(value.Trim().ToLowerInvariant()
            .Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.')
            .ToArray());

    private static string CleanPlainText(string value)
    {
        var cleaned = new string(value
            .Where(ch => !char.IsControl(ch) && ch is not ':' and not ';' and not '|' and not '&')
            .ToArray()).Trim();
        return cleaned.Length > 160 ? cleaned[..160] : cleaned;
    }

    private static string QuoteIfNeeded(string value)
    {
        var cleaned = CleanPlainText(value);
        if (cleaned.Length == 0)
        {
            return string.Empty;
        }

        return cleaned.Contains(' ', StringComparison.Ordinal)
            ? "\"" + cleaned.Replace("\"", string.Empty, StringComparison.Ordinal) + "\""
            : cleaned;
    }

    private static bool IsAllowedSource(string source) =>
        source is "local" or "browser" or "saved" or "github" or "youtube" or "web" or "semantic" or "visual" or "transcript";

    private static bool IsAllowedMode(string mode) =>
        mode is "all" or "local" or "web" or "code" or "media" or "documents" or "projects" or "resources";

    private sealed class StructuredQuery
    {
        public string? Text { get; set; }

        public IReadOnlyList<string>? Sources { get; set; }

        public IReadOnlyList<string>? Types { get; set; }

        public string? Project { get; set; }

        public string? Modified { get; set; }

        public string? Created { get; set; }

        public IReadOnlyList<string>? Path { get; set; }

        public IReadOnlyList<string>? Exclude { get; set; }

        public string? Mode { get; set; }
    }
}
