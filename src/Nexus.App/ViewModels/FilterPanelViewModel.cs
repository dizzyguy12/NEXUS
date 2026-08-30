namespace Nexus.App.ViewModels;

using System.Collections.ObjectModel;
using Nexus.App.Infrastructure;
using Nexus.Core.Model;
using Nexus.Core.Providers;
using Nexus.Core.Query;

/// <summary>A single toggleable filter option.</summary>
public sealed class FilterOption : ObservableObject
{
    private bool _isSelected;

    /// <summary>Creates an option.</summary>
    public FilterOption(string label, object value, Action changed)
    {
        Label = label;
        Value = value;
        Changed = changed;
    }

    /// <summary>Text shown on the checkbox.</summary>
    public string Label { get; }

    /// <summary>The value this option contributes when selected.</summary>
    public object Value { get; }

    private Action Changed { get; }

    /// <summary>Whether the option is active.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                Changed();
            }
        }
    }

    /// <summary>Clears the option without re-running the search.</summary>
    internal void ResetQuietly()
    {
        if (_isSelected)
        {
            _isSelected = false;
            OnPropertyChanged(nameof(IsSelected));
        }
    }
}

/// <summary>
/// The filter drawer.
///
/// Filters are folded into the parsed <see cref="SearchQuery"/> rather than applied to
/// results after the fact, so they narrow the database query itself and cost nothing
/// extra to evaluate.
/// </summary>
public sealed class FilterPanelViewModel : ObservableObject
{
    private readonly Action _onChanged;
    private DateRange? _dateRange;
    private string _dateLabel = "Any time";
    private SizeFilter? _sizeFilter;
    private string _sizeLabel = "Any size";
    private string _extensionText = string.Empty;
    private bool _suppress;

    /// <summary>Creates the panel.</summary>
    public FilterPanelViewModel(Action onChanged, IEnumerable<ISearchProvider>? providers = null)
    {
        _onChanged = onChanged;

        Sources = [];
        RefreshSources(providers ?? []);

        Kinds =
        [
            new FilterOption("Documents", ResultKind.Document, Changed),
            new FilterOption("Images", ResultKind.Image, Changed),
            new FilterOption("Video", ResultKind.Video, Changed),
            new FilterOption("Audio", ResultKind.Audio, Changed),
            new FilterOption("Code", ResultKind.Code, Changed),
            new FilterOption("3D & animation", ResultKind.Model3D, Changed),
            new FilterOption("Archives", ResultKind.Archive, Changed),
            new FilterOption("Folders", ResultKind.Folder, Changed),
            new FilterOption("Projects", ResultKind.Project, Changed),
            new FilterOption("Web pages", ResultKind.WebPage, Changed),
            new FilterOption("Resources", ResultKind.Resource, Changed),
        ];

        ResourceFormats =
        [
            new FilterOption("FBX", ResourceFormat.Fbx, Changed),
            new FilterOption("BLEND", ResourceFormat.Blend, Changed),
            new FilterOption("BVH", ResourceFormat.Bvh, Changed),
            new FilterOption("GLTF", ResourceFormat.Gltf, Changed),
            new FilterOption("GLB", ResourceFormat.Glb, Changed),
            new FilterOption("OBJ", ResourceFormat.Obj, Changed),
            new FilterOption("ZIP", ResourceFormat.Zip, Changed),
            new FilterOption("RAR", ResourceFormat.Rar, Changed),
            new FilterOption("7Z", ResourceFormat.SevenZip, Changed),
        ];

        ResourceTypes =
        [
            new FilterOption("Download", ResourceType.Download, Changed),
            new FilterOption("Asset", ResourceType.Asset, Changed),
            new FilterOption("Asset Pack", ResourceType.AssetPack, Changed),
            new FilterOption("Repository", ResourceType.Repository, Changed),
            new FilterOption("Tutorial", ResourceType.Tutorial, Changed),
            new FilterOption("Documentation", ResourceType.Documentation, Changed),
            new FilterOption("Reference", ResourceType.Reference, Changed),
            new FilterOption("Tool", ResourceType.Tool, Changed),
            new FilterOption("Website", ResourceType.Website, Changed),
        ];

        ResourceAccesses =
        [
            new FilterOption("Free", ResourceAccess.Free, Changed),
            new FilterOption("Unknown", ResourceAccess.Unknown, Changed),
        ];

        DateOptions =
        [
            new DateChoice("Any time", null),
            new DateChoice("Today", "today"),
            new DateChoice("This week", "this-week"),
            new DateChoice("This month", "this-month"),
            new DateChoice("This year", "this-year"),
        ];

        SizeOptions =
        [
            new SizeChoice("Any size", null),
            new SizeChoice("Under 1 MB", "<1mb"),
            new SizeChoice("1 MB – 100 MB", ">1mb"),
            new SizeChoice("Over 100 MB", ">100mb"),
            new SizeChoice("Over 1 GB", ">1gb"),
        ];
    }

    /// <summary>Rebuilds source filters from providers that are useful in normal search.</summary>
    public void RefreshSources(IEnumerable<ISearchProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);

        var selected = Sources
            .Where(source => source.IsSelected)
            .Select(source => (string)source.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _suppress = true;
        try
        {
            Sources.Clear();
            foreach (var provider in providers
                         .Where(ShouldShowSource)
                         .OrderBy(provider => SourceOrder(provider.Descriptor.Id))
                         .ThenBy(provider => provider.Descriptor.DisplayName, StringComparer.OrdinalIgnoreCase))
            {
                var option = new FilterOption(SourceLabel(provider), provider.Descriptor.Id, Changed)
                {
                    IsSelected = selected.Contains(provider.Descriptor.Id),
                };
                Sources.Add(option);
            }
        }
        finally
        {
            _suppress = false;
        }

        OnPropertyChanged(nameof(HasAny));
        OnPropertyChanged(nameof(ActiveCount));
    }

    private static bool ShouldShowSource(ISearchProvider provider) =>
        provider.Status.Health is not ProviderHealth.Disabled and not ProviderHealth.NotConfigured;

    private static int SourceOrder(string id) => id.ToLowerInvariant() switch
    {
        "local" => 0,
        "browser" => 1,
        "saved" => 2,
        "projects" => 3,
        "github" => 4,
        "web" => 5,
        "youtube" => 6,
        "semantic" => 7,
        "visual" => 8,
        "transcript" => 9,
        _ => 100,
    };

    private static string SourceLabel(ISearchProvider provider) => provider.Descriptor.Id.ToLowerInvariant() switch
    {
        "local" => "Local index",
        "saved" => "Saved resources",
        "github" => "GitHub",
        "youtube" => "YouTube",
        "web" => "Web",
        _ => provider.Descriptor.DisplayName,
    };

    private void Changed()
    {
        if (_suppress)
        {
            return;
        }

        OnPropertyChanged(nameof(HasAny));
        OnPropertyChanged(nameof(ActiveCount));
        _onChanged();
    }

    /// <summary>Source filters.</summary>
    public ObservableCollection<FilterOption> Sources { get; }

    /// <summary>Result-kind filters.</summary>
    public ObservableCollection<FilterOption> Kinds { get; }

    /// <summary>Resource format filters.</summary>
    public ObservableCollection<FilterOption> ResourceFormats { get; }

    /// <summary>Resource type filters.</summary>
    public ObservableCollection<FilterOption> ResourceTypes { get; }

    /// <summary>Resource access filters.</summary>
    public ObservableCollection<FilterOption> ResourceAccesses { get; }

    /// <summary>Available date presets.</summary>
    public IReadOnlyList<DateChoice> DateOptions { get; }

    /// <summary>Available size presets.</summary>
    public IReadOnlyList<SizeChoice> SizeOptions { get; }

    /// <summary>Label of the selected date preset.</summary>
    public string DateLabel
    {
        get => _dateLabel;
        private set => SetProperty(ref _dateLabel, value);
    }

    /// <summary>Label of the selected size preset.</summary>
    public string SizeLabel
    {
        get => _sizeLabel;
        private set => SetProperty(ref _sizeLabel, value);
    }

    /// <summary>Comma or space separated extensions typed by the user.</summary>
    public string ExtensionText
    {
        get => _extensionText;
        set
        {
            if (SetProperty(ref _extensionText, value) && !_suppress)
            {
                OnPropertyChanged(nameof(HasAny));
                OnPropertyChanged(nameof(ActiveCount));
                _onChanged();
            }
        }
    }

    /// <summary>True when any filter is active.</summary>
    public bool HasAny => ActiveCount > 0;

    /// <summary>Number of active filters, shown on the filter button badge.</summary>
    public int ActiveCount =>
        Sources.Count(s => s.IsSelected)
        + Kinds.Count(k => k.IsSelected)
        + ResourceFormats.Count(f => f.IsSelected)
        + ResourceTypes.Count(t => t.IsSelected)
        + ResourceAccesses.Count(a => a.IsSelected)
        + (_dateRange is null ? 0 : 1)
        + (_sizeFilter is null ? 0 : 1)
        + (string.IsNullOrWhiteSpace(ExtensionText) ? 0 : 1);

    /// <summary>Providers to exclude, derived from the source filters.</summary>
    public IReadOnlySet<string> ExcludedSources
    {
        get
        {
            var selected = Sources.Where(s => s.IsSelected).Select(s => (string)s.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Selecting nothing means "no restriction", which is the least surprising
            // reading of an untouched filter panel.
            if (selected.Count == 0)
            {
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            return Sources
                .Where(s => !s.IsSelected)
                .Select(s => (string)s.Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Selects a date preset.</summary>
    public void SelectDate(DateChoice choice)
    {
        ArgumentNullException.ThrowIfNull(choice);

        _dateRange = choice.Token is null ? null : Nexus.Search.QueryParser.ParseDateRange(choice.Token);
        DateLabel = choice.Label;
        OnPropertyChanged(nameof(HasAny));
        OnPropertyChanged(nameof(ActiveCount));

        if (!_suppress)
        {
            _onChanged();
        }
    }

    /// <summary>Selects a size preset.</summary>
    public void SelectSize(SizeChoice choice)
    {
        ArgumentNullException.ThrowIfNull(choice);

        _sizeFilter = choice.Token is null ? null : Nexus.Search.QueryParser.ParseSize(choice.Token);
        SizeLabel = choice.Label;
        OnPropertyChanged(nameof(HasAny));
        OnPropertyChanged(nameof(ActiveCount));

        if (!_suppress)
        {
            _onChanged();
        }
    }

    /// <summary>Clears every filter without re-running the search.</summary>
    public void Reset()
    {
        _suppress = true;
        try
        {
            foreach (var option in Sources.Concat(Kinds).Concat(ResourceFormats).Concat(ResourceTypes).Concat(ResourceAccesses))
            {
                option.ResetQuietly();
            }

            _dateRange = null;
            _sizeFilter = null;
            DateLabel = "Any time";
            SizeLabel = "Any size";
            ExtensionText = string.Empty;
        }
        finally
        {
            _suppress = false;
        }

        OnPropertyChanged(nameof(HasAny));
        OnPropertyChanged(nameof(ActiveCount));
    }

    /// <summary>
    /// Merges the panel's state into a parsed query. Operators the user typed win: an
    /// explicit <c>type:video</c> is not widened by an unchecked box.
    /// </summary>
    public SearchQuery Apply(SearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        var kinds = new HashSet<ResultKind>(query.Kinds);
        foreach (var option in Kinds.Where(k => k.IsSelected))
        {
            kinds.Add((ResultKind)option.Value);
        }

        var extensions = new HashSet<string>(query.Extensions, StringComparer.OrdinalIgnoreCase);
        foreach (var raw in ExtensionText.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var normalized = FileKindMap.NormalizeExtension(raw);
            if (normalized.Length > 0)
            {
                extensions.Add(normalized);
            }
        }

        var sizes = query.Sizes.ToList();
        if (_sizeFilter is not null)
        {
            sizes.Add(_sizeFilter);
        }

        var resourceFormats = new HashSet<ResourceFormat>(query.ResourceFormats);
        foreach (var option in ResourceFormats.Where(f => f.IsSelected))
        {
            var format = (ResourceFormat)option.Value;
            resourceFormats.Add(format);
            foreach (var ext in ResourceClassifier.ExtensionsFor(format))
            {
                extensions.Add(ext);
            }
        }

        var resourceTypes = new HashSet<ResourceType>(query.ResourceTypes);
        foreach (var option in ResourceTypes.Where(t => t.IsSelected))
        {
            resourceTypes.Add((ResourceType)option.Value);
        }

        var resourceAccesses = new HashSet<ResourceAccess>(query.ResourceAccesses);
        foreach (var option in ResourceAccesses.Where(a => a.IsSelected))
        {
            resourceAccesses.Add((ResourceAccess)option.Value);
        }

        return query with
        {
            Kinds = kinds,
            Extensions = extensions,
            Sizes = sizes,
            Modified = query.Modified ?? _dateRange,
            ResourceFormats = resourceFormats,
            ResourceTypes = resourceTypes,
            ResourceAccesses = resourceAccesses,
        };
    }

    /// <summary>A date preset shown in the filter drawer.</summary>
    /// <param name="Label">Text shown to the user.</param>
    /// <param name="Token">The operand the query parser understands, or null for "any".</param>
    public sealed record DateChoice(string Label, string? Token);

    /// <summary>A size preset shown in the filter drawer.</summary>
    /// <param name="Label">Text shown to the user.</param>
    /// <param name="Token">The operand the query parser understands, or null for "any".</param>
    public sealed record SizeChoice(string Label, string? Token);
}
