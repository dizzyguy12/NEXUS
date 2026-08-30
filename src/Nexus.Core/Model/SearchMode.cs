namespace Nexus.Core.Model;

/// <summary>
/// The first-class search modes. A mode is not a cosmetic tab: it restricts which
/// providers are consulted and re-weights the ranking model, so the same query can
/// produce a deliberately different ordering in each mode.
/// </summary>
public enum SearchMode
{
    /// <summary>Every enabled source.</summary>
    All = 0,

    /// <summary>Only the local index.</summary>
    Local,

    /// <summary>Only configured online providers.</summary>
    Web,

    /// <summary>Source code first.</summary>
    Code,

    /// <summary>Images, video, audio and 3D/animation assets first.</summary>
    Media,

    /// <summary>Text-bearing documents first.</summary>
    Documents,

    /// <summary>Detected development and creative projects.</summary>
    Projects,

    /// <summary>Assets, tutorials, repositories, documentation, archives and saved resources.</summary>
    Resources,
}

/// <summary>Helpers describing how each <see cref="SearchMode"/> behaves.</summary>
public static class SearchModes
{
    /// <summary>Display order used by the mode chips in the search workspace.</summary>
    public static readonly IReadOnlyList<SearchMode> DisplayOrder =
    [
        SearchMode.All,
        SearchMode.Local,
        SearchMode.Web,
        SearchMode.Code,
        SearchMode.Media,
        SearchMode.Documents,
        SearchMode.Projects,
        SearchMode.Resources,
    ];

    /// <summary>Short label shown on the mode chip.</summary>
    public static string Label(SearchMode mode) => mode switch
    {
        SearchMode.All => "All",
        SearchMode.Local => "Local",
        SearchMode.Web => "Web",
        SearchMode.Code => "Code",
        SearchMode.Media => "Media",
        SearchMode.Documents => "Documents",
        SearchMode.Projects => "Projects",
        SearchMode.Resources => "Resources",
        _ => mode.ToString(),
    };

    /// <summary>True when the mode may consult providers that require the network.</summary>
    public static bool AllowsRemote(SearchMode mode) =>
        mode is SearchMode.All or SearchMode.Web or SearchMode.Code or SearchMode.Media or SearchMode.Resources;

    /// <summary>True when the mode may consult the local index.</summary>
    public static bool AllowsLocal(SearchMode mode) => mode is not SearchMode.Web;

    /// <summary>
    /// The kinds a mode restricts results to, or <c>null</c> when the mode does not
    /// filter by kind and only influences ranking.
    /// </summary>
    public static IReadOnlySet<ResultKind>? RestrictedKinds(SearchMode mode) => mode switch
    {
        SearchMode.Code => ResultKinds.Code,
        SearchMode.Media => ResultKinds.Media,
        SearchMode.Documents => ResultKinds.Documents,
        SearchMode.Projects => ResultKinds.Projects,
        _ => null,
    };
}
