namespace Nexus.App.Services;

using Microsoft.Extensions.Logging;
using Nexus.Core.Model;
using Nexus.Platform.Windows;
using Nexus.Storage;

/// <summary>
/// Executes the actions offered on a result. Centralized so the keyboard shortcut, the
/// toolbar button and the context menu all run identical code, and so every launch passes
/// through the same safety checks.
/// </summary>
public sealed class ResultActionService
{
    private readonly IShellService _shell;
    private readonly IClipboardService _clipboard;
    private readonly IToastService _toasts;
    private readonly ILibraryStore _library;
    private readonly IIndexStore _index;
    private readonly IResourceStore _resources;
    private readonly ILogger<ResultActionService> _logger;

    /// <summary>Creates the service.</summary>
    public ResultActionService(
        IShellService shell,
        IClipboardService clipboard,
        IToastService toasts,
        ILibraryStore library,
        IIndexStore index,
        IResourceStore resources,
        ILogger<ResultActionService> logger)
    {
        _shell = shell;
        _clipboard = clipboard;
        _toasts = toasts;
        _library = library;
        _index = index;
        _resources = resources;
        _logger = logger;
    }

    /// <summary>The editor results will open in, or null when none was detected.</summary>
    public string? EditorName => _shell.DetectedEditorName;

    /// <summary>Opens a result with the appropriate handler for its kind.</summary>
    public async Task OpenAsync(SearchResult? result)
    {
        if (result?.Location is not { Length: > 0 } location)
        {
            return;
        }

        var isWeb = IsUrl(result, location);

        var opened = isWeb ? _shell.OpenUrl(location) : _shell.OpenPath(location);

        if (!opened)
        {
            ReportUnavailable(result);
            return;
        }

        // Recording opens is what makes the Discover workspace reflect real usage rather
        // than invented analytics.
        if (result.SourceId.Equals("saved", StringComparison.OrdinalIgnoreCase) && TryReadSavedResourceId(result, out var resourceId))
        {
            try
            {
                await _resources.RecordOpenAsync(resourceId);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not record the saved resource open for {Location}.", location);
            }
        }
        else if (!isWeb)
        {
            try
            {
                await _index.RecordOpenAsync(location);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not record the open for {Location}.", location);
            }
        }
    }

    /// <summary>Reveals a result in Explorer, or opens the page for a remote result.</summary>
    public void Reveal(SearchResult? result)
    {
        if (result?.Location is not { Length: > 0 } location)
        {
            return;
        }

        if (IsUrl(result, location))
        {
            _shell.OpenUrl(location);
            return;
        }

        if (!_shell.RevealInExplorer(location))
        {
            ReportUnavailable(result);
        }
    }

    /// <summary>Opens the folder containing a result.</summary>
    public void OpenContainingFolder(SearchResult? result)
    {
        if (result?.Location is { Length: > 0 } location && !_shell.OpenContainingFolder(location))
        {
            ReportUnavailable(result);
        }
    }

    /// <summary>Opens a result in the detected code editor.</summary>
    public void OpenInEditor(SearchResult? result)
    {
        if (result?.Location is { Length: > 0 } location && !_shell.OpenInEditor(location))
        {
            ReportUnavailable(result);
        }
    }

    /// <summary>Shows the Windows "Open with" dialog.</summary>
    public void OpenWith(SearchResult? result)
    {
        if (result?.Location is { Length: > 0 } location && !_shell.OpenWith(location))
        {
            ReportUnavailable(result);
        }
    }

    /// <summary>Copies a result's path or URL.</summary>
    public void CopyLocation(SearchResult? result)
    {
        if (result?.Location is not { Length: > 0 } location)
        {
            return;
        }

        var isUrl = IsUrl(result, location);
        if (_clipboard.CopyText(location))
        {
            _toasts.Show(ToastKind.Success, isUrl ? "URL copied" : "Path copied", Infrastructure.Format.ShortenPath(location));
        }
        else
        {
            _toasts.Show(ToastKind.Warning, "Could not copy", "The clipboard is in use by another application.");
        }
    }

    /// <summary>Copies just the file name.</summary>
    public void CopyName(SearchResult? result)
    {
        if (result is null)
        {
            return;
        }

        if (_clipboard.CopyText(result.Title))
        {
            _toasts.Show(ToastKind.Success, "Name copied", result.Title);
        }
    }

    /// <summary>Pins or unpins a result, returning the new pinned state.</summary>
    public async Task<bool> TogglePinAsync(SearchResult? result)
    {
        if (result?.Location is not { Length: > 0 } location)
        {
            return false;
        }

        var pinned = await _library.GetPinnedLocationsAsync();

        if (pinned.Contains(location))
        {
            await _library.RemoveSavedResultAsync(location);
            _toasts.Show(ToastKind.Info, "Removed from Saved", result.Title);
            return false;
        }

        await _library.SaveResultAsync(new SavedResult
        {
            SourceId = result.SourceId,
            Location = location,
            Title = result.Title,
            Subtitle = result.Subtitle,
            Kind = result.Kind,
            SavedUtc = DateTimeOffset.UtcNow,
        });

        _toasts.Show(ToastKind.Success, "Saved", result.Title);
        return true;
    }

    /// <summary>
    /// Explains why an action did nothing. The message distinguishes a missing file from a
    /// disconnected drive, because the two need completely different responses.
    /// </summary>
    private void ReportUnavailable(SearchResult result)
    {
        var message = result.Availability switch
        {
            ResultAvailability.VolumeOffline =>
                "That drive is not connected right now.",
            ResultAvailability.Missing =>
                "That item no longer exists. The index will catch up shortly.",
            _ =>
                "That item could not be opened.",
        };

        _toasts.Show(ToastKind.Warning, result.Title, message);
    }

    private static bool IsUrl(SearchResult result, string location) =>
        location.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || location.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || result.Kind is ResultKind.WebPage or ResultKind.BrowserHistory or ResultKind.BrowserBookmark;

    private static bool TryReadSavedResourceId(SearchResult result, out long id)
    {
        id = 0;
        const string prefix = "saved:";
        return result.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && long.TryParse(result.Id[prefix.Length..], out id);
    }
}
