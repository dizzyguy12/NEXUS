namespace Nexus.App.Services;

using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using Nexus.App.Infrastructure;

/// <summary>Severity of a transient in-app notification.</summary>
public enum ToastKind
{
    /// <summary>Neutral information.</summary>
    Info,

    /// <summary>Something succeeded and the confirmation matters.</summary>
    Success,

    /// <summary>Degraded but recoverable.</summary>
    Warning,

    /// <summary>A failure the user should notice.</summary>
    Error,
}

/// <summary>One transient notification.</summary>
public sealed class Toast : ObservableObject
{
    private bool _isClosing;

    /// <summary>Creates a toast.</summary>
    public Toast(ToastKind kind, string message, string? detail)
    {
        Kind = kind;
        Message = message;
        Detail = detail;
    }

    /// <summary>Severity.</summary>
    public ToastKind Kind { get; }

    /// <summary>Primary line.</summary>
    public string Message { get; }

    /// <summary>Optional secondary line, shown behind a "details" affordance.</summary>
    public string? Detail { get; }

    /// <summary>True while the dismiss animation runs.</summary>
    public bool IsClosing
    {
        get => _isClosing;
        set => SetProperty(ref _isClosing, value);
    }
}

/// <summary>Shows restrained transient notifications.</summary>
public interface IToastService
{
    /// <summary>The toasts currently on screen, newest last.</summary>
    ObservableCollection<Toast> Active { get; }

    /// <summary>Shows a notification. Safe to call from any thread.</summary>
    void Show(ToastKind kind, string message, string? detail = null);

    /// <summary>Dismisses a notification immediately.</summary>
    void Dismiss(Toast toast);
}

/// <summary>
/// Default toast host. Notifications are deliberately rare — provider state changes,
/// completed long operations and failures that need attention — and never fire for
/// ordinary interactions like opening a file.
/// </summary>
public sealed class ToastService : IToastService
{
    private const int MaxVisible = 4;
    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ErrorLifetime = TimeSpan.FromSeconds(9);

    private readonly Dispatcher _dispatcher;

    /// <summary>Creates the service bound to the UI dispatcher.</summary>
    public ToastService(Dispatcher dispatcher) => _dispatcher = dispatcher;

    /// <inheritdoc />
    public ObservableCollection<Toast> Active { get; } = [];

    /// <inheritdoc />
    public void Show(ToastKind kind, string message, string? detail = null)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(() => Show(kind, message, detail));
            return;
        }

        // Collapse an immediate repeat rather than stacking identical toasts.
        if (Active.Count > 0 && string.Equals(Active[^1].Message, message, StringComparison.Ordinal))
        {
            return;
        }

        var toast = new Toast(kind, message, detail);
        Active.Add(toast);

        while (Active.Count > MaxVisible)
        {
            Active.RemoveAt(0);
        }

        var lifetime = kind == ToastKind.Error ? ErrorLifetime : DefaultLifetime;
        var timer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher) { Interval = lifetime };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Dismiss(toast);
        };
        timer.Start();
    }

    /// <inheritdoc />
    public void Dismiss(Toast toast)
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(() => Dismiss(toast));
            return;
        }

        Active.Remove(toast);
    }
}

/// <summary>Modal interactions that need a window.</summary>
public interface IDialogService
{
    /// <summary>Asks a yes/no question. Returns true only on explicit confirmation.</summary>
    bool Confirm(string title, string message, string confirmLabel = "Continue", bool isDestructive = false);

    /// <summary>Shows a message with a single acknowledgement.</summary>
    void Inform(string title, string message);

    /// <summary>Prompts for a folder. Returns null when the user cancels.</summary>
    string? PickFolder(string title, string? initialPath = null);

    /// <summary>Prompts for a file to open. Returns null when the user cancels.</summary>
    string? PickOpenFile(string title, string filter);

    /// <summary>Prompts for a file to save. Returns null when the user cancels.</summary>
    string? PickSaveFile(string title, string filter, string defaultFileName);

    /// <summary>Prompts for a short text value. Returns null when the user cancels.</summary>
    string? PromptForText(string title, string prompt, string? initialValue = null);
}

/// <summary>Dialog implementation backed by the platform dialogs and NEXUS-styled windows.</summary>
public sealed class DialogService : IDialogService
{
    private readonly ILogger<DialogService> _logger;

    /// <summary>Creates the service.</summary>
    public DialogService(ILogger<DialogService> logger) => _logger = logger;

    /// <inheritdoc />
    public bool Confirm(string title, string message, string confirmLabel = "Continue", bool isDestructive = false)
    {
        var owner = ResolveOwner();
        var dialog = new Views.ConfirmDialog(title, message, confirmLabel, isDestructive);
        if (owner is not null && !ReferenceEquals(owner, dialog))
        {
            dialog.Owner = owner;
        }

        return dialog.ShowDialog() == true;
    }

    /// <inheritdoc />
    public void Inform(string title, string message)
    {
        var owner = ResolveOwner();
        var dialog = new Views.ConfirmDialog(title, message, "OK", isDestructive: false, showCancel: false);
        if (owner is not null && !ReferenceEquals(owner, dialog))
        {
            dialog.Owner = owner;
        }

        dialog.ShowDialog();
    }

    /// <inheritdoc />
    public string? PickFolder(string title, string? initialPath = null)
    {
        try
        {
            using var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = title,
                UseDescriptionForTitle = true,
                ShowNewFolderButton = false,
            };

            if (!string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath))
            {
                dialog.SelectedPath = initialPath;
            }

            return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK
                ? dialog.SelectedPath
                : null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The folder picker could not be shown.");
            return null;
        }
    }

    /// <inheritdoc />
    public string? PickOpenFile(string title, string filter)
    {
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = title,
                Filter = filter,
                CheckFileExists = true,
                Multiselect = false,
            };

            return dialog.ShowDialog(ResolveOwner()) == true ? dialog.FileName : null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The open-file picker could not be shown.");
            return null;
        }
    }

    /// <inheritdoc />
    public string? PickSaveFile(string title, string filter, string defaultFileName)
    {
        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = title,
                Filter = filter,
                FileName = defaultFileName,
                AddExtension = true,
                OverwritePrompt = true,
            };

            return dialog.ShowDialog(ResolveOwner()) == true ? dialog.FileName : null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The save-file picker could not be shown.");
            return null;
        }
    }

    /// <inheritdoc />
    public string? PromptForText(string title, string prompt, string? initialValue = null)
    {
        var owner = ResolveOwner();
        var dialog = new Views.TextPromptDialog(title, prompt, initialValue);
        if (owner is not null && !ReferenceEquals(owner, dialog))
        {
            dialog.Owner = owner;
        }

        return dialog.ShowDialog() == true ? dialog.Value : null;
    }

    private static Window? ResolveOwner() =>
        Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
        ?? Application.Current?.MainWindow;
}

/// <summary>Clipboard access that never throws at the caller.</summary>
public interface IClipboardService
{
    /// <summary>Copies text. Returns false when the clipboard was unavailable.</summary>
    bool CopyText(string? text);
}

/// <summary>
/// Clipboard wrapper. The Windows clipboard can be held open by another process, in which
/// case <see cref="Clipboard.SetText(string)"/> throws; a failed copy must be reported,
/// not crash the application.
/// </summary>
public sealed class ClipboardService : IClipboardService
{
    private readonly ILogger<ClipboardService> _logger;

    /// <summary>Creates the service.</summary>
    public ClipboardService(ILogger<ClipboardService> logger) => _logger = logger;

    /// <inheritdoc />
    public bool CopyText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(text, copy: true);
                return true;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                // Another process owns the clipboard. Briefly yield and retry.
                Thread.Sleep(40);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Clipboard copy failed.");
                return false;
            }
        }

        _logger.LogWarning("Clipboard was locked by another application.");
        return false;
    }
}
