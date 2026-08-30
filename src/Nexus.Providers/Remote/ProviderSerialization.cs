namespace Nexus.Providers.Remote;

using System.Text.Json;
using System.Text.Json.Serialization;
using Nexus.Core.Model;

/// <summary>
/// Serializes normalized results for the response cache. A deliberately small DTO is used
/// rather than the domain record so that a future change to <see cref="SearchResult"/>
/// cannot make old cache entries undeserializable — a stale entry simply fails to parse
/// and is treated as a miss.
/// </summary>
internal static class ProviderSerialization
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Serializes results to a compact JSON payload.</summary>
    public static string Serialize(IReadOnlyList<SearchResult> results) =>
        JsonSerializer.Serialize(results.Select(CachedResult.From).ToList(), Options);

    /// <summary>
    /// Attempts to read a cached payload. Returns false — a cache miss — for anything
    /// unparseable, which is the only safe interpretation of a corrupt cache entry.
    /// </summary>
    public static bool TryDeserialize(string payload, out IReadOnlyList<SearchResult> results)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<List<CachedResult>>(payload, Options);
            if (parsed is null)
            {
                results = [];
                return false;
            }

            results = parsed.Select(p => p.ToResult()).ToList();
            return true;
        }
        catch (JsonException)
        {
            results = [];
            return false;
        }
    }

    /// <summary>The cache's own representation of a result.</summary>
    private sealed class CachedResult
    {
        public string Id { get; set; } = string.Empty;

        public string SourceId { get; set; } = string.Empty;

        public string SourceName { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string? Subtitle { get; set; }

        public string? Snippet { get; set; }

        public int Kind { get; set; }

        public string? Location { get; set; }

        public string? Extension { get; set; }

        public long? SizeBytes { get; set; }

        public DateTimeOffset? ModifiedUtc { get; set; }

        public string? ThumbnailUri { get; set; }

        public double ProviderScore { get; set; }

        public Dictionary<string, string> Metadata { get; set; } = [];

        public int Capabilities { get; set; }

        public int Preview { get; set; }

        public static CachedResult From(SearchResult result) => new()
        {
            Id = result.Id,
            SourceId = result.SourceId,
            SourceName = result.SourceName,
            Title = result.Title,
            Subtitle = result.Subtitle,
            Snippet = result.Snippet,
            Kind = (int)result.Kind,
            Location = result.Location,
            Extension = result.Extension,
            SizeBytes = result.SizeBytes,
            ModifiedUtc = result.ModifiedUtc,
            ThumbnailUri = result.ThumbnailUri,
            ProviderScore = result.ProviderScore,
            Metadata = new Dictionary<string, string>(result.Metadata),
            Capabilities = (int)result.Capabilities,
            Preview = (int)result.Preview,
        };

        public SearchResult ToResult() => new()
        {
            Id = Id,
            SourceId = SourceId,
            SourceName = SourceName,
            Title = Title,
            Subtitle = Subtitle,
            Snippet = Snippet,
            Kind = (ResultKind)Kind,
            Location = Location,
            Extension = Extension,
            SizeBytes = SizeBytes,
            ModifiedUtc = ModifiedUtc,
            ThumbnailUri = ThumbnailUri,
            ProviderScore = ProviderScore,
            RelevanceScore = ProviderScore,
            Metadata = new Dictionary<string, string>(Metadata, StringComparer.OrdinalIgnoreCase),
            Capabilities = (ResultCapabilities)Capabilities,
            Preview = (PreviewKind)Preview,
            Availability = ResultAvailability.Unverified,
        };
    }
}
