namespace Nexus.Core.Model;

using Nexus.Core.Query;
using Nexus.Core.Text;

/// <summary>Deterministic category for a curated or discovered resource.</summary>
public enum ResourceType
{
    /// <summary>No useful category could be determined.</summary>
    Unknown = 0,

    /// <summary>A direct downloadable file or package.</summary>
    Download,

    /// <summary>A directly usable asset, such as an FBX, BLEND, BVH or GLB file.</summary>
    Asset,

    /// <summary>An archive that contains or likely contains usable assets.</summary>
    AssetPack,

    /// <summary>A source-control repository.</summary>
    Repository,

    /// <summary>A tutorial, how-to or walkthrough.</summary>
    Tutorial,

    /// <summary>Official or structured documentation.</summary>
    Documentation,

    /// <summary>A reference page, article or video that is useful but not a tutorial.</summary>
    Reference,

    /// <summary>A tool, service or application page.</summary>
    Tool,

    /// <summary>A general website.</summary>
    Website,

    /// <summary>A video whose instructional intent is not known.</summary>
    Video,

    /// <summary>An article or post.</summary>
    Article,

    /// <summary>A local file saved as a resource.</summary>
    LocalFile,

    /// <summary>A detected project root.</summary>
    Project,
}

/// <summary>Normalized format for resources and resource filters.</summary>
public enum ResourceFormat
{
    /// <summary>Unknown or not applicable.</summary>
    Unknown = 0,

    /// <summary>Autodesk FBX.</summary>
    Fbx,

    /// <summary>Blender scene.</summary>
    Blend,

    /// <summary>Biovision hierarchy animation.</summary>
    Bvh,

    /// <summary>glTF JSON.</summary>
    Gltf,

    /// <summary>Binary glTF.</summary>
    Glb,

    /// <summary>Wavefront OBJ.</summary>
    Obj,

    /// <summary>STL mesh.</summary>
    Stl,

    /// <summary>ZIP archive.</summary>
    Zip,

    /// <summary>RAR archive.</summary>
    Rar,

    /// <summary>7-Zip archive.</summary>
    SevenZip,

    /// <summary>PDF document.</summary>
    Pdf,

    /// <summary>Word document.</summary>
    Docx,

    /// <summary>Video media.</summary>
    Video,

    /// <summary>Image media.</summary>
    Image,

    /// <summary>Source code or repository content.</summary>
    Code,
}

/// <summary>Known access state. Unknown is the default when pricing/license cannot be trusted.</summary>
public enum ResourceAccess
{
    /// <summary>Access or pricing was not determined.</summary>
    Unknown = 0,

    /// <summary>The source metadata or deterministic title/domain rule explicitly indicates free access.</summary>
    Free,
}

/// <summary>Sort orders supported by the Resources workspace.</summary>
public enum ResourceSort
{
    /// <summary>Manual collection order.</summary>
    Manual = 0,

    /// <summary>Alphabetical by title.</summary>
    Name,

    /// <summary>Newest saved first.</summary>
    RecentlyAdded,

    /// <summary>Most recently opened first.</summary>
    RecentlyOpened,

    /// <summary>Grouped by resource type.</summary>
    Type,

    /// <summary>Grouped by domain.</summary>
    Domain,
}

/// <summary>A user-created collection of saved resources.</summary>
public sealed class ResourceCollection
{
    /// <summary>Database identifier.</summary>
    public long Id { get; set; }

    /// <summary>User-facing name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Optional description.</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>Creation timestamp.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Last update timestamp.</summary>
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Manual sidebar order.</summary>
    public int SortOrder { get; set; }

    /// <summary>Whether the user pinned this collection.</summary>
    public bool IsPinned { get; set; }

    /// <summary>Optional icon key from the NEXUS icon set.</summary>
    public string? IconKey { get; set; }
}

/// <summary>A saved URL, local file or project resource.</summary>
public sealed class SavedResource
{
    /// <summary>Database identifier.</summary>
    public long Id { get; set; }

    /// <summary>Collection context for workspace reads; null when unassigned or shown globally.</summary>
    public long? CollectionId { get; set; }

    /// <summary>Primary display title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Original URL or local path exactly as saved.</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Canonical URL/path used for duplicate detection.</summary>
    public string NormalizedUrl { get; set; } = string.Empty;

    /// <summary>Host/domain for URLs; empty for local paths.</summary>
    public string Domain { get; set; } = string.Empty;

    /// <summary>User notes.</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>User-editable tags.</summary>
    public IReadOnlyList<string> Tags { get; set; } = [];

    /// <summary>Resource category. Manual values override classifier values.</summary>
    public ResourceType ResourceType { get; set; } = ResourceType.Unknown;

    /// <summary>Normalized format.</summary>
    public ResourceFormat Format { get; set; } = ResourceFormat.Unknown;

    /// <summary>Known access state.</summary>
    public ResourceAccess Access { get; set; } = ResourceAccess.Unknown;

    /// <summary>Original provider family such as web, github, youtube, browser or local.</summary>
    public string? OriginalSource { get; set; }

    /// <summary>Original provider identifier where available.</summary>
    public string? OriginalProviderId { get; set; }

    /// <summary>Original normalized result id where available.</summary>
    public string? OriginalResultId { get; set; }

    /// <summary>Creation timestamp.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Last update timestamp.</summary>
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Last time the user opened this saved resource.</summary>
    public DateTimeOffset? LastOpenedAt { get; set; }

    /// <summary>Whether the user marked this resource as favorite.</summary>
    public bool IsFavorite { get; set; }

    /// <summary>Optional custom icon key.</summary>
    public string? CustomIcon { get; set; }

    /// <summary>Optional thumbnail or cache reference.</summary>
    public string? ThumbnailRef { get; set; }

    /// <summary>Collection names this resource belongs to.</summary>
    public IReadOnlyList<string> CollectionNames { get; set; } = [];

    /// <summary>Provider metadata that is safe to persist locally.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Outcome when saving a resource with duplicate handling.</summary>
public enum ResourceSaveOutcome
{
    /// <summary>A new saved resource row was created.</summary>
    Created = 0,

    /// <summary>An existing normalized URL was added to the requested collection.</summary>
    ExistingAddedToCollection,

    /// <summary>The resource was already in the requested collection.</summary>
    AlreadyInCollection,
}

/// <summary>Result returned by the resource store after a save operation.</summary>
/// <param name="Resource">The created or existing saved resource.</param>
/// <param name="Outcome">How duplicate handling resolved the save.</param>
public sealed record ResourceSaveResult(SavedResource Resource, ResourceSaveOutcome Outcome);

/// <summary>Deterministic type/format/access classification.</summary>
/// <param name="Type">Resource category.</param>
/// <param name="Format">Resource format.</param>
/// <param name="Access">Known access state.</param>
public sealed record ResourceClassification(ResourceType Type, ResourceFormat Format, ResourceAccess Access);

/// <summary>URL and path normalization used by collections and duplicate detection.</summary>
public static class ResourceUrlNormalizer
{
    private static readonly HashSet<string> TrackingParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "utm_source", "utm_medium", "utm_campaign", "utm_term", "utm_content", "utm_id",
        "gclid", "fbclid", "msclkid", "mc_cid", "mc_eid", "igshid", "ref", "ref_src",
        "referrer", "source", "spm", "_ga", "yclid", "dclid", "wt_mc", "at_medium",
    };

    /// <summary>Returns a canonical URL/path without discarding the original value.</summary>
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return NormalizeHttp(uri);
        }

        return NormalizePath(trimmed);
    }

    /// <summary>Extracts a domain/host from an absolute URL.</summary>
    public static string Domain(string? value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var host = uri.Host.ToLowerInvariant();
            return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
        }

        return string.Empty;
    }

    /// <summary>Derives a non-AI display title from a URL or path.</summary>
    public static string DeriveTitle(string value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var tail = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            if (!string.IsNullOrWhiteSpace(tail))
            {
                return CleanTitle(Uri.UnescapeDataString(tail));
            }

            return Domain(value);
        }

        var name = Path.GetFileName(value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return string.IsNullOrWhiteSpace(name) ? value : name;
    }

    private static string NormalizeHttp(Uri uri)
    {
        var scheme = uri.Scheme.ToLowerInvariant();
        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal))
        {
            host = host[4..];
        }

        var port = uri.IsDefaultPort ? string.Empty : ":" + uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        path = path.Length == 0 ? "/" : path.TrimEnd('/');
        if (path.Length == 0)
        {
            path = "/";
        }

        var query = string.Empty;
        if (uri.Query.Length > 1)
        {
            var kept = uri.Query[1..]
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(pair =>
                {
                    var eq = pair.IndexOf('=', StringComparison.Ordinal);
                    var name = eq < 0 ? pair : pair[..eq];
                    return !TrackingParameters.Contains(Uri.UnescapeDataString(name));
                })
                .OrderBy(pair => pair, StringComparer.Ordinal)
                .ToList();

            if (kept.Count > 0)
            {
                query = "?" + string.Join('&', kept);
            }
        }

        return scheme + "://" + host + port + path + query;
    }

    private static string NormalizePath(string path)
    {
        var value = path.Replace('/', '\\');
        if (value.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            value = @"\\" + value[8..];
        }
        else if (value.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            value = value[4..];
        }

        return value.TrimEnd('\\').ToLowerInvariant();
    }

    private static string CleanTitle(string value)
    {
        var noExtension = Path.GetFileNameWithoutExtension(value);
        return noExtension
            .Replace('-', ' ')
            .Replace('_', ' ')
            .Trim();
    }
}

/// <summary>Rule-based resource classifier. It never calls AI, embeddings or cloud services.</summary>
public static class ResourceClassifier
{
    private static readonly HashSet<string> TutorialSignals = new(StringComparer.OrdinalIgnoreCase)
    {
        "tutorial", "how to", "how-to", "guide", "walkthrough", "lesson", "course", "breakdown",
    };

    private static readonly HashSet<string> DocumentationHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "docs.unrealengine.com", "dev.epicgames.com", "docs.unity3d.com", "developer.blender.org",
        "docs.blender.org", "learn.microsoft.com", "developer.mozilla.org", "docs.github.com",
    };

    private static readonly Dictionary<string, ResourceFormat> ExtensionFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fbx"] = ResourceFormat.Fbx,
        ["blend"] = ResourceFormat.Blend,
        ["blend1"] = ResourceFormat.Blend,
        ["bvh"] = ResourceFormat.Bvh,
        ["gltf"] = ResourceFormat.Gltf,
        ["glb"] = ResourceFormat.Glb,
        ["obj"] = ResourceFormat.Obj,
        ["stl"] = ResourceFormat.Stl,
        ["zip"] = ResourceFormat.Zip,
        ["rar"] = ResourceFormat.Rar,
        ["7z"] = ResourceFormat.SevenZip,
        ["pdf"] = ResourceFormat.Pdf,
        ["docx"] = ResourceFormat.Docx,
        ["mp4"] = ResourceFormat.Video,
        ["mkv"] = ResourceFormat.Video,
        ["mov"] = ResourceFormat.Video,
        ["webm"] = ResourceFormat.Video,
        ["avi"] = ResourceFormat.Video,
        ["png"] = ResourceFormat.Image,
        ["jpg"] = ResourceFormat.Image,
        ["jpeg"] = ResourceFormat.Image,
        ["webp"] = ResourceFormat.Image,
        ["gif"] = ResourceFormat.Image,
        ["cs"] = ResourceFormat.Code,
        ["cpp"] = ResourceFormat.Code,
        ["h"] = ResourceFormat.Code,
        ["py"] = ResourceFormat.Code,
        ["js"] = ResourceFormat.Code,
        ["ts"] = ResourceFormat.Code,
        ["html"] = ResourceFormat.Code,
        ["css"] = ResourceFormat.Code,
    };

    /// <summary>Returns a deterministic classification for a result.</summary>
    public static ResourceClassification Classify(SearchResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        var manualType = TryParseResourceType(result.Meta(ResultMetadataKeys.ResourceType), out var mt) && mt != ResourceType.Unknown
            ? mt
            : (ResourceType?)null;
        var manualFormat = TryParseResourceFormat(result.Meta(ResultMetadataKeys.ResourceFormat), out var mf) && mf != ResourceFormat.Unknown
            ? mf
            : (ResourceFormat?)null;
        var manualAccess = TryParseResourceAccess(result.Meta(ResultMetadataKeys.ResourceAccess), out var ma)
            ? ma
            : (ResourceAccess?)null;

        var location = result.Location ?? string.Empty;
        var host = ResourceUrlNormalizer.Domain(location);
        var text = TextNormalizer.Normalize(string.Join(' ', result.Title, result.Subtitle, result.Snippet, host));
        var extension = BestExtension(result, location);
        var format = manualFormat ?? FormatFromExtension(extension);
        if (format is ResourceFormat.Unknown)
        {
            format = FormatFromKind(result.Kind);
        }
        var type = manualType ?? TypeFromSignals(result, host, text, extension, format);
        var access = manualAccess ?? AccessFromSignals(text);

        return new ResourceClassification(type, format, access);
    }

    /// <summary>Returns a copy with resource metadata populated.</summary>
    public static SearchResult Enrich(SearchResult result)
    {
        var classification = Classify(result);
        var metadata = new Dictionary<string, string>(result.Metadata, StringComparer.OrdinalIgnoreCase)
        {
            [ResultMetadataKeys.ResourceType] = TypeLabel(classification.Type),
            [ResultMetadataKeys.ResourceFormat] = FormatLabel(classification.Format),
            [ResultMetadataKeys.ResourceAccess] = AccessLabel(classification.Access),
        };

        if (result.Location is { Length: > 0 } location)
        {
            metadata[ResultMetadataKeys.NormalizedUrl] = ResourceUrlNormalizer.Normalize(location);
            var domain = ResourceUrlNormalizer.Domain(location);
            if (domain.Length > 0)
            {
                metadata.TryAdd(ResultMetadataKeys.Domain, domain);
            }
        }

        return result with { Metadata = metadata };
    }

    /// <summary>True when a result satisfies every resource-specific filter.</summary>
    public static bool MatchesFilters(SearchResult result, SearchQuery query)
    {
        var classification = Classify(result);
        if (query.ResourceFormats.Count > 0 && !query.ResourceFormats.Contains(classification.Format))
        {
            return false;
        }

        if (query.ResourceTypes.Count > 0 && !query.ResourceTypes.Contains(classification.Type))
        {
            return false;
        }

        if (query.ResourceAccesses.Count > 0 && !query.ResourceAccesses.Contains(classification.Access))
        {
            return false;
        }

        return true;
    }

    /// <summary>Parses a resource type token.</summary>
    public static bool TryParseResourceType(string? value, out ResourceType type)
    {
        type = ResourceType.Unknown;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        type = value.Trim().ToLowerInvariant()
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal) switch
        {
            "download" or "downloads" => ResourceType.Download,
            "asset" or "assets" => ResourceType.Asset,
            "assetpack" or "pack" or "archive" => ResourceType.AssetPack,
            "repo" or "repos" or "repository" or "repositories" or "github" => ResourceType.Repository,
            "tutorial" or "tutorials" or "howto" or "guide" => ResourceType.Tutorial,
            "doc" or "docs" or "documentation" => ResourceType.Documentation,
            "reference" or "references" => ResourceType.Reference,
            "tool" or "tools" or "app" => ResourceType.Tool,
            "website" or "web" or "site" or "page" => ResourceType.Website,
            "video" or "videos" => ResourceType.Video,
            "article" or "articles" or "post" => ResourceType.Article,
            "local" or "localfile" or "file" => ResourceType.LocalFile,
            "project" or "projects" => ResourceType.Project,
            "unknown" => ResourceType.Unknown,
            _ => ResourceType.Unknown,
        };

        return type != ResourceType.Unknown || value.Trim().Equals("unknown", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Parses a resource format token.</summary>
    public static bool TryParseResourceFormat(string? value, out ResourceFormat format)
    {
        format = ResourceFormat.Unknown;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var token = value.Trim().TrimStart('.').ToLowerInvariant().Replace("-", string.Empty, StringComparison.Ordinal);
        format = token switch
        {
            "fbx" => ResourceFormat.Fbx,
            "blend" or "blender" => ResourceFormat.Blend,
            "bvh" => ResourceFormat.Bvh,
            "gltf" => ResourceFormat.Gltf,
            "glb" => ResourceFormat.Glb,
            "obj" => ResourceFormat.Obj,
            "stl" => ResourceFormat.Stl,
            "zip" => ResourceFormat.Zip,
            "rar" => ResourceFormat.Rar,
            "7z" or "sevenzip" => ResourceFormat.SevenZip,
            "pdf" => ResourceFormat.Pdf,
            "docx" or "word" => ResourceFormat.Docx,
            "video" => ResourceFormat.Video,
            "image" or "img" => ResourceFormat.Image,
            "code" or "source" => ResourceFormat.Code,
            "unknown" => ResourceFormat.Unknown,
            _ => FormatFromExtension(token),
        };

        return format != ResourceFormat.Unknown || token == "unknown";
    }

    /// <summary>Parses an access token.</summary>
    public static bool TryParseResourceAccess(string? value, out ResourceAccess access)
    {
        access = ResourceAccess.Unknown;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        access = value.Trim().ToLowerInvariant() switch
        {
            "free" => ResourceAccess.Free,
            "unknown" => ResourceAccess.Unknown,
            _ => ResourceAccess.Unknown,
        };

        return value.Trim().Equals("free", StringComparison.OrdinalIgnoreCase)
            || value.Trim().Equals("unknown", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Maps an extension to a normalized resource format.</summary>
    public static ResourceFormat FormatFromExtension(string? extension)
    {
        var ext = FileKindMap.NormalizeExtension(extension);
        return ext.Length > 0 && ExtensionFormats.TryGetValue(ext, out var format)
            ? format
            : ResourceFormat.Unknown;
    }

    /// <summary>Display label for a resource type.</summary>
    public static string TypeLabel(ResourceType type) => type switch
    {
        ResourceType.AssetPack => "Asset Pack",
        ResourceType.LocalFile => "Local File",
        _ => type.ToString(),
    };

    /// <summary>Display label for a resource format.</summary>
    public static string FormatLabel(ResourceFormat format) => format switch
    {
        ResourceFormat.SevenZip => "7Z",
        ResourceFormat.Unknown => "Unknown",
        _ => format.ToString().ToUpperInvariant(),
    };

    /// <summary>Display label for access.</summary>
    public static string AccessLabel(ResourceAccess access) => access.ToString();

    /// <summary>Known concrete extensions for a normalized format.</summary>
    public static IReadOnlyList<string> ExtensionsFor(ResourceFormat format) => format switch
    {
        ResourceFormat.Fbx => ["fbx"],
        ResourceFormat.Blend => ["blend", "blend1"],
        ResourceFormat.Bvh => ["bvh"],
        ResourceFormat.Gltf => ["gltf"],
        ResourceFormat.Glb => ["glb"],
        ResourceFormat.Obj => ["obj"],
        ResourceFormat.Stl => ["stl"],
        ResourceFormat.Zip => ["zip"],
        ResourceFormat.Rar => ["rar"],
        ResourceFormat.SevenZip => ["7z"],
        ResourceFormat.Pdf => ["pdf"],
        ResourceFormat.Docx => ["docx"],
        ResourceFormat.Video => ["mp4", "mkv", "mov", "webm", "avi"],
        ResourceFormat.Image => ["png", "jpg", "jpeg", "webp", "gif"],
        ResourceFormat.Code => ["cs", "cpp", "py", "js", "ts", "html", "css"],
        _ => [],
    };

    private static ResourceFormat FormatFromKind(ResultKind kind) => kind switch
    {
        ResultKind.Video => ResourceFormat.Video,
        ResultKind.Image => ResourceFormat.Image,
        ResultKind.Code or ResultKind.Repository or ResultKind.Project => ResourceFormat.Code,
        _ => ResourceFormat.Unknown,
    };

    private static string BestExtension(SearchResult result, string location)
    {
        if (result.Meta(ResultMetadataKeys.ArchiveMatch) is { Length: > 0 } archiveMatch)
        {
            var archiveExt = FileKindMap.NormalizeExtension(archiveMatch);
            if (archiveExt.Length > 0)
            {
                return archiveExt;
            }
        }

        if (result.Extension is { Length: > 0 } ext)
        {
            return ext;
        }

        if (Uri.TryCreate(location, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return FileKindMap.NormalizeExtension(uri.AbsolutePath);
        }

        return FileKindMap.NormalizeExtension(location);
    }

    private static ResourceType TypeFromSignals(
        SearchResult result, string host, string normalizedText, string extension, ResourceFormat format)
    {
        if (result.Kind is ResultKind.Project)
        {
            return ResourceType.Project;
        }

        if (result.Kind is ResultKind.Repository
            || result.SourceId.Equals("github", StringComparison.OrdinalIgnoreCase)
            || host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return format is ResourceFormat.Zip or ResourceFormat.Rar or ResourceFormat.SevenZip
                ? ResourceType.Download
                : ResourceType.Repository;
        }

        if (host.Contains("youtube.com", StringComparison.OrdinalIgnoreCase)
            || host.Contains("youtu.be", StringComparison.OrdinalIgnoreCase)
            || result.SourceId.Equals("youtube", StringComparison.OrdinalIgnoreCase))
        {
            return ContainsAny(normalizedText, TutorialSignals) ? ResourceType.Tutorial : ResourceType.Video;
        }

        if (IsDocumentation(host, result.Location, normalizedText))
        {
            return ResourceType.Documentation;
        }

        if (format is ResourceFormat.Fbx or ResourceFormat.Blend or ResourceFormat.Bvh
            or ResourceFormat.Gltf or ResourceFormat.Glb or ResourceFormat.Obj or ResourceFormat.Stl)
        {
            if (result.SourceId.Equals("local", StringComparison.OrdinalIgnoreCase))
            {
                return result.Kind is ResultKind.Archive ? ResourceType.AssetPack : ResourceType.Asset;
            }

            return ResourceType.Download;
        }

        if (format is ResourceFormat.Zip or ResourceFormat.Rar or ResourceFormat.SevenZip)
        {
            return result.SourceId.Equals("local", StringComparison.OrdinalIgnoreCase)
                ? ResourceType.AssetPack
                : ResourceType.Download;
        }

        if (ContainsAny(normalizedText, TutorialSignals))
        {
            return ResourceType.Tutorial;
        }

        return result.Kind switch
        {
            ResultKind.Video => ResourceType.Video,
            ResultKind.Document => ResourceType.Reference,
            ResultKind.Code => ResourceType.Reference,
            ResultKind.WebPage or ResultKind.BrowserHistory or ResultKind.BrowserBookmark => ResourceType.Website,
            ResultKind.BrowserDownload => ResourceType.Download,
            ResultKind.File or ResultKind.Folder or ResultKind.Model3D or ResultKind.Image or ResultKind.Audio => ResourceType.LocalFile,
            ResultKind.Resource => ResourceType.Website,
            _ => ResourceType.Unknown,
        };
    }

    private static bool IsDocumentation(string host, string? location, string normalizedText)
    {
        if (DocumentationHosts.Contains(host))
        {
            return true;
        }

        if (host.StartsWith("docs.", StringComparison.OrdinalIgnoreCase)
            || host.StartsWith("developer.", StringComparison.OrdinalIgnoreCase)
            || host.Contains(".docs.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (Uri.TryCreate(location, UriKind.Absolute, out var uri)
            && uri.AbsolutePath.Contains("/docs", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return normalizedText.Contains("documentation", StringComparison.Ordinal)
            || normalizedText.Contains(" docs ", StringComparison.Ordinal);
    }

    private static ResourceAccess AccessFromSignals(string normalizedText) =>
        normalizedText.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("free", StringComparer.Ordinal)
            ? ResourceAccess.Free
            : ResourceAccess.Unknown;

    private static bool ContainsAny(string text, IEnumerable<string> signals) =>
        signals.Any(signal => text.Contains(TextNormalizer.Normalize(signal), StringComparison.Ordinal));
}
