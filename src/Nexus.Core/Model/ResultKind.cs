namespace Nexus.Core.Model;

/// <summary>
/// The normalized category of a search result. Every provider maps its own native
/// types onto this enum so that ranking, filtering and the UI never need to know
/// whether a result came from the filesystem, GitHub or a web index.
/// </summary>
public enum ResultKind
{
    /// <summary>Category could not be determined.</summary>
    Unknown = 0,

    /// <summary>A directory on a local or mapped volume.</summary>
    Folder,

    /// <summary>Text-bearing document: pdf, docx, md, txt, odt…</summary>
    Document,

    /// <summary>Raster or vector image.</summary>
    Image,

    /// <summary>Video file or streamed video.</summary>
    Video,

    /// <summary>Audio file.</summary>
    Audio,

    /// <summary>Source code or markup a developer edits.</summary>
    Code,

    /// <summary>Compressed container: zip, rar, 7z…</summary>
    Archive,

    /// <summary>3D scene, mesh, animation or DCC project asset.</summary>
    Model3D,

    /// <summary>Structured data: csv, json, sqlite, parquet…</summary>
    Data,

    /// <summary>Executable, installer or library.</summary>
    Executable,

    /// <summary>Font file.</summary>
    Font,

    /// <summary>A detected project root (Unreal, Unity, Visual Studio, Node…).</summary>
    Project,

    /// <summary>A source-control repository, local or remote.</summary>
    Repository,

    /// <summary>A web page.</summary>
    WebPage,

    /// <summary>A browser history visit captured from a local browser profile.</summary>
    BrowserHistory,

    /// <summary>A browser bookmark captured from a local browser profile.</summary>
    BrowserBookmark,

    /// <summary>A browser download captured from a local browser profile.</summary>
    BrowserDownload,

    /// <summary>Any file that does not fit a more specific category.</summary>
    File,

    /// <summary>A user-curated saved resource in a NEXUS collection.</summary>
    Resource,
}

/// <summary>Groups of <see cref="ResultKind"/> used by search modes and filters.</summary>
public static class ResultKinds
{
    /// <summary>Kinds treated as media by the Media search mode.</summary>
    public static readonly IReadOnlySet<ResultKind> Media =
        new HashSet<ResultKind> { ResultKind.Image, ResultKind.Video, ResultKind.Audio, ResultKind.Model3D };

    /// <summary>Kinds treated as documents by the Documents search mode.</summary>
    public static readonly IReadOnlySet<ResultKind> Documents =
        new HashSet<ResultKind> { ResultKind.Document, ResultKind.Data };

    /// <summary>Kinds treated as code by the Code search mode.</summary>
    public static readonly IReadOnlySet<ResultKind> Code =
        new HashSet<ResultKind> { ResultKind.Code };

    /// <summary>Kinds treated as projects by the Projects search mode.</summary>
    public static readonly IReadOnlySet<ResultKind> Projects =
        new HashSet<ResultKind> { ResultKind.Project, ResultKind.Repository };

    /// <summary>True when the kind identifies something that lives on the local filesystem.</summary>
    public static bool IsLocalFileSystem(ResultKind kind) =>
        kind is not (ResultKind.WebPage or ResultKind.BrowserHistory
            or ResultKind.BrowserBookmark or ResultKind.BrowserDownload
            or ResultKind.Resource or ResultKind.Unknown);
}
