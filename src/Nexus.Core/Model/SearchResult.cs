namespace Nexus.Core.Model;

/// <summary>
/// Capabilities a result exposes. The UI builds its action list and context menu from
/// these flags rather than from type checks, so a new provider can light up the right
/// buttons without the UI learning anything about it.
/// </summary>
[Flags]
public enum ResultCapabilities
{
    /// <summary>No actions available.</summary>
    None = 0,

    /// <summary>Can be opened with its default handler (file, folder or URL).</summary>
    Open = 1 << 0,

    /// <summary>Can be revealed in Windows Explorer.</summary>
    RevealInExplorer = 1 << 1,

    /// <summary>Has a filesystem path worth copying.</summary>
    CopyPath = 1 << 2,

    /// <summary>Has a URL worth copying.</summary>
    CopyUrl = 1 << 3,

    /// <summary>Can be opened in the user's configured code editor.</summary>
    OpenInEditor = 1 << 4,

    /// <summary>Can be pinned to the Saved workspace.</summary>
    Pin = 1 << 5,

    /// <summary>Has a containing folder distinct from the result itself.</summary>
    OpenContainingFolder = 1 << 6,

    /// <summary>The Open-With shell dialog applies.</summary>
    OpenWith = 1 << 7,
}

/// <summary>How the preview panel should render a result.</summary>
public enum PreviewKind
{
    /// <summary>Metadata only.</summary>
    None = 0,

    /// <summary>Render the file as an image.</summary>
    Image,

    /// <summary>Render extracted text or a code excerpt.</summary>
    Text,

    /// <summary>Render media metadata and, when present, a thumbnail.</summary>
    Media,

    /// <summary>Render folder statistics.</summary>
    Folder,

    /// <summary>Render project details and launch actions.</summary>
    Project,

    /// <summary>Render remote metadata: title, snippet, thumbnail, origin.</summary>
    Remote,
}

/// <summary>Whether the underlying resource is currently reachable.</summary>
public enum ResultAvailability
{
    /// <summary>Present and reachable.</summary>
    Available = 0,

    /// <summary>Indexed but the volume is currently disconnected.</summary>
    VolumeOffline,

    /// <summary>Indexed but no longer present on disk.</summary>
    Missing,

    /// <summary>Remote resource whose availability was not verified.</summary>
    Unverified,
}

/// <summary>
/// The single normalized shape every provider returns and every UI surface consumes.
/// No provider-native type (GitHub JSON, <see cref="FileInfo"/>, YouTube items) is ever
/// allowed past the provider boundary.
/// </summary>
public sealed record SearchResult
{
    /// <summary>Stable identity within a response, used for selection and de-duplication.</summary>
    public required string Id { get; init; }

    /// <summary>Identifier of the provider that produced this result.</summary>
    public required string SourceId { get; init; }

    /// <summary>Human-readable provider name, cached so the UI need not resolve providers.</summary>
    public string SourceName { get; init; } = string.Empty;

    /// <summary>Primary line: filename, repository name, page or video title.</summary>
    public required string Title { get; init; }

    /// <summary>Secondary line: directory path, domain, channel or repository owner.</summary>
    public string? Subtitle { get; init; }

    /// <summary>Matched text excerpt or description.</summary>
    public string? Snippet { get; init; }

    /// <summary>Normalized category.</summary>
    public ResultKind Kind { get; init; } = ResultKind.Unknown;

    /// <summary>Absolute filesystem path, or absolute URL for remote results.</summary>
    public string? Location { get; init; }

    /// <summary>Lower-case extension without a leading dot, when applicable.</summary>
    public string? Extension { get; init; }

    /// <summary>Size in bytes when known.</summary>
    public long? SizeBytes { get; init; }

    /// <summary>Creation timestamp when known.</summary>
    public DateTimeOffset? CreatedUtc { get; init; }

    /// <summary>Last modification or publication timestamp when known.</summary>
    public DateTimeOffset? ModifiedUtc { get; init; }

    /// <summary>Local path or remote URL of a thumbnail image.</summary>
    public string? ThumbnailUri { get; init; }

    /// <summary>Line number of a content match, for code results.</summary>
    public int? MatchLine { get; init; }

    /// <summary>Raw score as reported by the originating provider, before normalization.</summary>
    public double ProviderScore { get; init; }

    /// <summary>Textual relevance computed by the NEXUS ranking layer.</summary>
    public double RelevanceScore { get; init; }

    /// <summary>Final blended score used for ordering. Assigned by the ranker.</summary>
    public double FinalScore { get; init; }

    /// <summary>
    /// Semantic similarity contribution in [0,1], or 0 when no semantic evidence applied.
    /// Recorded separately from <see cref="FinalScore"/> so the interface can explain
    /// exactly why a result moved.
    /// </summary>
    public double SemanticScore { get; init; }

    /// <summary>Provider-specific extras (stars, duration, language, project type…).</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Actions the UI may offer for this result.</summary>
    public ResultCapabilities Capabilities { get; init; } = ResultCapabilities.None;

    /// <summary>How the preview panel should render this result.</summary>
    public PreviewKind Preview { get; init; } = PreviewKind.None;

    /// <summary>Reachability of the underlying resource.</summary>
    public ResultAvailability Availability { get; init; } = ResultAvailability.Available;

    /// <summary>Identifier of the associated project when one was detected.</summary>
    public long? ProjectId { get; init; }

    /// <summary>Set when the user has pinned this result.</summary>
    public bool IsPinned { get; init; }

    /// <summary>
    /// Other providers that returned the same resource. Populated by de-duplication so
    /// the UI can show "also found via N sources" instead of repeating the row.
    /// </summary>
    public IReadOnlyList<string> AlsoFoundIn { get; init; } = [];

    /// <summary>Convenience accessor for a metadata value.</summary>
    public string? Meta(string key) => Metadata.TryGetValue(key, out var v) ? v : null;
}

/// <summary>Well-known metadata keys, kept in one place so providers and UI agree.</summary>
public static class ResultMetadataKeys
{
    /// <summary>GitHub star count.</summary>
    public const string Stars = "stars";

    /// <summary>Primary programming language.</summary>
    public const string Language = "language";

    /// <summary>Repository full name, e.g. <c>owner/repo</c>.</summary>
    public const string Repository = "repository";

    /// <summary>Video duration, formatted for display.</summary>
    public const string Duration = "duration";

    /// <summary>Publishing channel or author.</summary>
    public const string Channel = "channel";

    /// <summary>View count, formatted for display.</summary>
    public const string Views = "views";

    /// <summary>Host name of a web result.</summary>
    public const string Domain = "domain";

    /// <summary>Detected project type label.</summary>
    public const string ProjectType = "projectType";

    /// <summary>Number of files inside an archive.</summary>
    public const string ArchiveEntryCount = "archiveEntries";

    /// <summary>Name of the archive member that matched the query.</summary>
    public const string ArchiveMatch = "archiveMatch";

    /// <summary>Browser family that supplied the result.</summary>
    public const string Browser = "browser";

    /// <summary>Browser profile that supplied the result.</summary>
    public const string BrowserProfile = "browserProfile";

    /// <summary>Visit count for a browser history entry.</summary>
    public const string VisitCount = "visitCount";

    /// <summary>Media codec name.</summary>
    public const string Codec = "codec";

    /// <summary>Frame rate, formatted for display.</summary>
    public const string FrameRate = "fps";

    /// <summary>Media artist or author tag.</summary>
    public const string Artist = "artist";

    /// <summary>Image or video width.</summary>
    public const string Width = "width";

    /// <summary>Image or video height.</summary>
    public const string Height = "height";

    /// <summary>Reason a result was surfaced, used by the Discover workspace.</summary>
    public const string DiscoverReason = "discoverReason";

    /// <summary>Deterministic resource category such as Tutorial, Asset or Repository.</summary>
    public const string ResourceType = "resourceType";

    /// <summary>Normalized resource format such as FBX, BLEND, ZIP or VIDEO.</summary>
    public const string ResourceFormat = "resourceFormat";

    /// <summary>Known access state such as Free or Unknown.</summary>
    public const string ResourceAccess = "resourceAccess";

    /// <summary>Collection name for a saved resource result.</summary>
    public const string Collection = "collection";

    /// <summary>Collection row identifier for a saved resource result.</summary>
    public const string CollectionId = "collectionId";

    /// <summary>Comma-separated resource tags.</summary>
    public const string Tags = "tags";

    /// <summary>Provider/source this saved resource originally came from.</summary>
    public const string OriginalSource = "originalSource";

    /// <summary>Canonical URL/path used for duplicate detection.</summary>
    public const string NormalizedUrl = "normalizedUrl";

    /// <summary>True when local OCR produced searchable text for the result.</summary>
    public const string OcrMatch = "ocrMatch";

    /// <summary>OCR engine that produced searchable text.</summary>
    public const string OcrEngine = "ocrEngine";

    /// <summary>Mean OCR confidence reported by the engine.</summary>
    public const string OcrConfidence = "ocrConfidence";

    /// <summary>Human-readable match reason such as SEMANTIC MATCH or VISUAL MATCH.</summary>
    public const string MatchReason = "matchReason";

    /// <summary>Cosine similarity for semantic/vector matches. This is not a probability.</summary>
    public const string SemanticSimilarity = "semanticSimilarity";

    /// <summary>Cosine similarity for SigLIP visual matches. This is not a probability.</summary>
    public const string VisualSimilarity = "visualSimilarity";

    /// <summary>FTS score for local Whisper transcript matches.</summary>
    public const string TranscriptScore = "transcriptScore";

    /// <summary>Model id that produced an intelligence match.</summary>
    public const string IntelligenceModel = "intelligenceModel";

    /// <summary>Chunk identifier for an intelligence match.</summary>
    public const string ChunkId = "chunkId";

    /// <summary>Content type attached to an intelligence match.</summary>
    public const string ContentType = "contentType";

    /// <summary>Timestamp attached to transcript or video-frame matches.</summary>
    public const string Timestamp = "timestamp";
}
