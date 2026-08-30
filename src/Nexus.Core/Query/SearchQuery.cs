namespace Nexus.Core.Query;

using Nexus.Core.Model;

/// <summary>How a single term must be matched.</summary>
public enum TokenMatch
{
    /// <summary>Ordinary term; prefix and fuzzy matching are allowed.</summary>
    Term = 0,

    /// <summary>Quoted phrase; the words must appear adjacent and in order.</summary>
    Phrase,

    /// <summary>Wildcard pattern such as <c>*.blend</c> matched against the file name.</summary>
    Wildcard,
}

/// <summary>A single unit of the free-text portion of a query.</summary>
/// <param name="Text">Original text as the user typed it.</param>
/// <param name="Normalized">Lower-cased, accent-folded form used for matching.</param>
/// <param name="Match">How the term must be matched.</param>
/// <param name="IsNegated">True when the term was prefixed with <c>-</c> and must not appear.</param>
public sealed record SearchToken(string Text, string Normalized, TokenMatch Match, bool IsNegated)
{
    /// <inheritdoc />
    public override string ToString() => (IsNegated ? "-" : string.Empty) +
        (Match == TokenMatch.Phrase ? $"\"{Text}\"" : Text);
}

/// <summary>Comparison used by numeric and date filters.</summary>
public enum FilterComparison
{
    /// <summary>Equal to the operand.</summary>
    Equal = 0,

    /// <summary>Strictly greater than the operand.</summary>
    GreaterThan,

    /// <summary>Strictly less than the operand.</summary>
    LessThan,

    /// <summary>Greater than or equal to the operand.</summary>
    GreaterOrEqual,

    /// <summary>Less than or equal to the operand.</summary>
    LessOrEqual,
}

/// <summary>An inclusive range of instants, used by the date filter.</summary>
/// <param name="FromUtc">Lower bound, inclusive. Null means unbounded.</param>
/// <param name="ToUtc">Upper bound, exclusive. Null means unbounded.</param>
/// <param name="Label">Human label such as <c>today</c>, retained for UI display.</param>
public sealed record DateRange(DateTimeOffset? FromUtc, DateTimeOffset? ToUtc, string? Label = null)
{
    /// <summary>True when the range constrains nothing.</summary>
    public bool IsUnbounded => FromUtc is null && ToUtc is null;

    /// <summary>True when <paramref name="value"/> falls inside the range.</summary>
    public bool Contains(DateTimeOffset value) =>
        (FromUtc is null || value >= FromUtc.Value) && (ToUtc is null || value < ToUtc.Value);
}

/// <summary>A size constraint expressed in bytes.</summary>
/// <param name="Comparison">How to compare.</param>
/// <param name="Bytes">Operand in bytes.</param>
public sealed record SizeFilter(FilterComparison Comparison, long Bytes)
{
    /// <summary>True when <paramref name="value"/> satisfies the constraint.</summary>
    public bool Matches(long value) => Comparison switch
    {
        FilterComparison.GreaterThan => value > Bytes,
        FilterComparison.LessThan => value < Bytes,
        FilterComparison.GreaterOrEqual => value >= Bytes,
        FilterComparison.LessOrEqual => value <= Bytes,
        _ => value == Bytes,
    };
}

/// <summary>A numeric metadata constraint such as <c>duration:&gt;10m</c> or <c>fps:60</c>.</summary>
/// <param name="Comparison">How to compare.</param>
/// <param name="Value">Operand in the unit used by the metadata key.</param>
public sealed record NumericFilter(FilterComparison Comparison, double Value)
{
    /// <summary>True when <paramref name="value"/> satisfies the constraint.</summary>
    public bool Matches(double value) => Comparison switch
    {
        FilterComparison.GreaterThan => value > Value,
        FilterComparison.LessThan => value < Value,
        FilterComparison.GreaterOrEqual => value >= Value,
        FilterComparison.LessOrEqual => value <= Value,
        _ => Math.Abs(value - Value) < 0.000_001,
    };
}

/// <summary>How results should be ordered.</summary>
public enum SearchSort
{
    /// <summary>Ranked by the NEXUS scoring model.</summary>
    Relevance = 0,

    /// <summary>Most recently modified first.</summary>
    DateDescending,

    /// <summary>Oldest modification first.</summary>
    DateAscending,

    /// <summary>Largest first.</summary>
    SizeDescending,

    /// <summary>Smallest first.</summary>
    SizeAscending,

    /// <summary>Alphabetical by title.</summary>
    NameAscending,
}

/// <summary>How results should be visually grouped.</summary>
public enum ResultGrouping
{
    /// <summary>One flat list ordered by score.</summary>
    Relevance = 0,

    /// <summary>Grouped by originating provider.</summary>
    Source,

    /// <summary>Grouped by normalized result kind.</summary>
    Type,
}

/// <summary>
/// The fully parsed representation of what the user typed. Everything downstream —
/// the local SQL builder, remote providers, the ranker and the filter UI — reads this
/// object; no component re-parses the raw string.
/// </summary>
public sealed record SearchQuery
{
    /// <summary>Exactly what the user typed, preserved for history and re-runs.</summary>
    public string RawText { get; init; } = string.Empty;

    /// <summary>The free-text terms after operators were removed.</summary>
    public IReadOnlyList<SearchToken> Tokens { get; init; } = [];

    /// <summary>Provider ids named by <c>source:</c>. Empty means "every enabled source".</summary>
    public IReadOnlySet<string> Sources { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Kinds named by <c>type:</c>. Empty means "any kind".</summary>
    public IReadOnlySet<ResultKind> Kinds { get; init; } = new HashSet<ResultKind>();

    /// <summary>Extensions named by <c>ext:</c> or by a <c>*.ext</c> wildcard.</summary>
    public IReadOnlySet<string> Extensions { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Path fragments named by <c>path:</c>; a result must contain all of them.</summary>
    public IReadOnlyList<string> PathFragments { get; init; } = [];

    /// <summary>Project type or name named by <c>project:</c>.</summary>
    public string? Project { get; init; }

    /// <summary>Modification-date constraint from <c>modified:</c>.</summary>
    public DateRange? Modified { get; init; }

    /// <summary>Creation-date constraint from <c>created:</c>.</summary>
    public DateRange? Created { get; init; }

    /// <summary>Size constraints from <c>size:</c>. All must be satisfied.</summary>
    public IReadOnlyList<SizeFilter> Sizes { get; init; } = [];

    /// <summary>Programming or markup languages named by <c>lang:</c>.</summary>
    public IReadOnlySet<string> Languages { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Duration constraints from <c>duration:</c>, in seconds.</summary>
    public IReadOnlyList<NumericFilter> Durations { get; init; } = [];

    /// <summary>Frame-rate constraints from <c>fps:</c>.</summary>
    public IReadOnlyList<NumericFilter> FrameRates { get; init; } = [];

    /// <summary>Codec names from <c>codec:</c>.</summary>
    public IReadOnlySet<string> Codecs { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Artist or author text filters from <c>artist:</c>.</summary>
    public IReadOnlyList<string> Artists { get; init; } = [];

    /// <summary>Search mode override from <c>mode:</c>, when supplied by the query text.</summary>
    public SearchMode? ModeOverride { get; init; }

    /// <summary>Resource formats named by <c>format:</c>.</summary>
    public IReadOnlySet<ResourceFormat> ResourceFormats { get; init; } = new HashSet<ResourceFormat>();

    /// <summary>Resource types named by <c>resource:</c>.</summary>
    public IReadOnlySet<ResourceType> ResourceTypes { get; init; } = new HashSet<ResourceType>();

    /// <summary>Resource access states named by <c>access:</c>.</summary>
    public IReadOnlySet<ResourceAccess> ResourceAccesses { get; init; } = new HashSet<ResourceAccess>();

    /// <summary>Requested ordering.</summary>
    public SearchSort Sort { get; init; } = SearchSort.Relevance;

    /// <summary>True when any resource-specific filter is active.</summary>
    public bool HasResourceFilters =>
        ResourceFormats.Count > 0 || ResourceTypes.Count > 0 || ResourceAccesses.Count > 0;

    /// <summary>True when the user typed nothing that could match anything.</summary>
    public bool IsEmpty => Tokens.Count == 0
        && Sources.Count == 0
        && Kinds.Count == 0
        && Extensions.Count == 0
        && PathFragments.Count == 0
        && Project is null
        && Modified is null
        && Created is null
        && Sizes.Count == 0
        && Languages.Count == 0
        && Durations.Count == 0
        && FrameRates.Count == 0
        && Codecs.Count == 0
        && Artists.Count == 0
        && ResourceFormats.Count == 0
        && ResourceTypes.Count == 0
        && ResourceAccesses.Count == 0;

    /// <summary>
    /// True when the query has filters but no free text — for example <c>*.blend</c> or
    /// <c>modified:today</c>. Such queries are legal and are answered from the index by
    /// enumerating matches in sort order rather than by text relevance.
    /// </summary>
    public bool IsFilterOnly => Tokens.Count == 0 && !IsEmpty;

    /// <summary>Positive (non-negated) terms.</summary>
    public IReadOnlyList<SearchToken> PositiveTokens =>
        Tokens.Where(t => !t.IsNegated).ToList();

    /// <summary>Negated terms that must not appear.</summary>
    public IReadOnlyList<SearchToken> NegatedTokens =>
        Tokens.Where(t => t.IsNegated).ToList();

    /// <summary>The positive free text joined back together, for remote provider APIs.</summary>
    public string PositiveText =>
        string.Join(' ', PositiveTokens.Select(t => t.Match == TokenMatch.Phrase ? $"\"{t.Text}\"" : t.Text));

    /// <summary>An empty query.</summary>
    public static SearchQuery Empty { get; } = new();
}
