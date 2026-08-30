namespace Nexus.Core.Settings;

/// <summary>Raised after settings are persisted, so live services can re-read their configuration.</summary>
/// <param name="Previous">The document as it was before the save.</param>
/// <param name="Current">The document as it is now.</param>
public sealed record SettingsChangedEventArgs(NexusSettings Previous, NexusSettings Current)
{
    /// <summary>True when the set of indexed locations or exclusions changed.</summary>
    public bool IndexScopeChanged =>
        !Previous.Index.Locations.SequenceEqual(Current.Index.Locations, StringComparer.OrdinalIgnoreCase)
        || !Previous.Index.PausedLocations.SequenceEqual(Current.Index.PausedLocations, StringComparer.OrdinalIgnoreCase)
        || !Previous.Index.Exclusions.SequenceEqual(Current.Index.Exclusions, StringComparer.OrdinalIgnoreCase)
        || Previous.Index.IndexFileContent != Current.Index.IndexFileContent
        || Previous.Index.IndexArchiveContents != Current.Index.IndexArchiveContents
        || Previous.Index.Ocr.Policy != Current.Index.Ocr.Policy
        || !Previous.Index.Ocr.SelectedFolders.SequenceEqual(Current.Index.Ocr.SelectedFolders, StringComparer.OrdinalIgnoreCase)
        || Previous.Index.Ocr.IncludeScannedPdfPages != Current.Index.Ocr.IncludeScannedPdfPages;

    /// <summary>True when provider enablement or backend selection changed.</summary>
    public bool ProvidersChanged =>
        Previous.Providers.GitHub.Enabled != Current.Providers.GitHub.Enabled
        || Previous.Providers.YouTube.Enabled != Current.Providers.YouTube.Enabled
        || Previous.Providers.Web.Enabled != Current.Providers.Web.Enabled
        || Previous.Providers.Browser.Enabled != Current.Providers.Browser.Enabled
        || Previous.Providers.WebBackend != Current.Providers.WebBackend;
}

/// <summary>Loads, validates and persists the settings document.</summary>
public interface ISettingsService
{
    /// <summary>The live settings. Always valid: the loader repairs rather than rejects.</summary>
    NexusSettings Current { get; }

    /// <summary>
    /// Corrections applied during the last load. Surfaced once at startup so the user
    /// learns that a value was repaired instead of silently changing behaviour.
    /// </summary>
    IReadOnlyList<SettingsIssue> LoadIssues { get; }

    /// <summary>Reads settings from disk, repairing or resetting on corruption.</summary>
    Task LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>Validates and writes a modified document, then raises <see cref="Changed"/>.</summary>
    Task SaveAsync(NexusSettings settings, CancellationToken cancellationToken = default);

    /// <summary>Applies an edit to the live document and persists it.</summary>
    Task UpdateAsync(Action<NexusSettings> edit, CancellationToken cancellationToken = default);

    /// <summary>Restores factory defaults, preserving nothing but the onboarding flag.</summary>
    Task ResetAsync(bool keepOnboarding = true, CancellationToken cancellationToken = default);

    /// <summary>Raised after a successful save.</summary>
    event EventHandler<SettingsChangedEventArgs>? Changed;
}
