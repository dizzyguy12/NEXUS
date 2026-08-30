namespace Nexus.App.Services;

using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Input;
using Microsoft.Extensions.Logging;
using Nexus.Core.Indexing;

/// <summary>
/// Notification-area presence. Uses the Windows Forms notify icon, which is the supported
/// way to place an icon in the notification area from a WPF process.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly ILogger<TrayIconService> _logger;
    private readonly IIndexingService _indexing;
    private readonly Action _onOpen;
    private readonly Action _onQuickSearch;
    private readonly Action _onSettings;
    private readonly Action _onExit;
    private System.Windows.Forms.NotifyIcon? _icon;
    private System.Windows.Forms.ToolStripMenuItem? _pauseItem;
    private System.Windows.Forms.ToolStripMenuItem? _resumeItem;

    /// <summary>Creates the tray service.</summary>
    public TrayIconService(
        ILogger<TrayIconService> logger,
        IIndexingService indexing,
        Action onOpen,
        Action onQuickSearch,
        Action onSettings,
        Action onExit)
    {
        _logger = logger;
        _indexing = indexing;
        _onOpen = onOpen;
        _onQuickSearch = onQuickSearch;
        _onSettings = onSettings;
        _onExit = onExit;
    }

    /// <summary>Places the icon in the notification area.</summary>
    public void Show()
    {
        try
        {
            var menu = new System.Windows.Forms.ContextMenuStrip();

            var open = new System.Windows.Forms.ToolStripMenuItem("Open NEXUS");
            open.Click += (_, _) => _onOpen();
            open.Font = new System.Drawing.Font(open.Font, System.Drawing.FontStyle.Bold);

            var quickSearch = new System.Windows.Forms.ToolStripMenuItem("Quick Search");
            quickSearch.Click += (_, _) => _onQuickSearch();

            _pauseItem = new System.Windows.Forms.ToolStripMenuItem("Pause indexing");
            _pauseItem.Click += (_, _) =>
            {
                _indexing.Pause();
                UpdateIndexingMenu();
            };

            _resumeItem = new System.Windows.Forms.ToolStripMenuItem("Resume indexing");
            _resumeItem.Click += (_, _) =>
            {
                _indexing.Resume();
                UpdateIndexingMenu();
            };

            var settings = new System.Windows.Forms.ToolStripMenuItem("Settings");
            settings.Click += (_, _) => _onSettings();

            var exit = new System.Windows.Forms.ToolStripMenuItem("Exit");
            exit.Click += (_, _) => _onExit();

            menu.Items.Add(open);
            menu.Items.Add(quickSearch);
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add(_pauseItem);
            menu.Items.Add(_resumeItem);
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add(settings);
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add(exit);

            _icon = new System.Windows.Forms.NotifyIcon
            {
                Icon = LoadIcon(),
                Text = "NEXUS — Universal Search",
                Visible = true,
                ContextMenuStrip = menu,
            };

            _icon.DoubleClick += (_, _) => _onOpen();
            UpdateIndexingMenu();
        }
        catch (Exception ex)
        {
            // A missing notification area is not fatal; the window still works.
            _logger.LogWarning(ex, "The notification-area icon could not be created.");
        }
    }

    private void UpdateIndexingMenu()
    {
        if (_pauseItem is null || _resumeItem is null)
        {
            return;
        }

        // Only the applicable action is shown: a menu of disabled entries is noise.
        _pauseItem.Visible = !_indexing.IsPaused;
        _resumeItem.Visible = _indexing.IsPaused;
    }

    private static System.Drawing.Icon LoadIcon()
    {
        var uri = new Uri("pack://application:,,,/NEXUS;component/Assets/nexus.ico", UriKind.Absolute);
        var stream = Application.GetResourceStream(uri)?.Stream;
        return stream is not null
            ? new System.Drawing.Icon(stream)
            : System.Drawing.SystemIcons.Application;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_icon is null)
        {
            return;
        }

        _icon.Visible = false;
        _icon.Dispose();
        _icon = null;
    }
}

/// <summary>
/// Registers a system-wide hotkey.
///
/// The registration can legitimately fail because another application already owns the
/// combination. That is reported to the caller so the user can be told and offered a
/// different shortcut, rather than the feature silently doing nothing.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotKey = 0x0312;
    private const int HotkeyId = 0xBEEF;

    [Flags]
    private enum Modifiers : uint
    {
        None = 0,
        Alt = 0x0001,
        Control = 0x0002,
        Shift = 0x0004,
        Win = 0x0008,
        NoRepeat = 0x4000,
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly ILogger<GlobalHotkeyService> _logger;
    private HwndSource? _source;
    private Action? _callback;
    private bool _registered;

    /// <summary>Creates the service.</summary>
    public GlobalHotkeyService(ILogger<GlobalHotkeyService> logger) => _logger = logger;

    /// <summary>
    /// Registers a hotkey such as <c>Alt+Space</c>. Returns false when the combination is
    /// unavailable or could not be parsed.
    /// </summary>
    public bool Register(string gesture, Action callback)
    {
        Unregister();

        if (!TryParse(gesture, out var modifiers, out var key))
        {
            _logger.LogWarning("Global shortcut {Gesture} could not be interpreted.", gesture);
            return false;
        }

        _callback = callback;

        // A message-only window owns the registration so the hotkey keeps working while
        // the main window is hidden in the notification area.
        var parameters = new HwndSourceParameters("NEXUS.HotkeySink")
        {
            Width = 0,
            Height = 0,
            ParentWindow = new IntPtr(-3), // HWND_MESSAGE
        };

        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);

        var virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
        _registered = RegisterHotKey(_source.Handle, HotkeyId, (uint)(modifiers | Modifiers.NoRepeat), virtualKey);

        if (!_registered)
        {
            _logger.LogWarning("Global shortcut {Gesture} is already registered by another application.", gesture);
            _source.RemoveHook(WndProc);
            _source.Dispose();
            _source = null;
        }
        else
        {
            _logger.LogInformation("Global shortcut {Gesture} registered.", gesture);
        }

        return _registered;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            _callback?.Invoke();
        }

        return IntPtr.Zero;
    }

    /// <summary>Parses a gesture string of the form <c>Ctrl+Alt+Space</c>.</summary>
    private static bool TryParse(string gesture, out Modifiers modifiers, out Key key)
    {
        modifiers = Modifiers.None;
        key = Key.None;

        if (string.IsNullOrWhiteSpace(gesture))
        {
            return false;
        }

        foreach (var part in gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control":
                    modifiers |= Modifiers.Control;
                    break;
                case "alt":
                    modifiers |= Modifiers.Alt;
                    break;
                case "shift":
                    modifiers |= Modifiers.Shift;
                    break;
                case "win" or "windows" or "meta":
                    modifiers |= Modifiers.Win;
                    break;
                default:
                    if (!Enum.TryParse(part, ignoreCase: true, out key))
                    {
                        return false;
                    }

                    break;
            }
        }

        // A bare key with no modifier would swallow that key everywhere in Windows.
        return key != Key.None && modifiers != Modifiers.None;
    }

    private void Unregister()
    {
        if (_source is null)
        {
            return;
        }

        if (_registered)
        {
            UnregisterHotKey(_source.Handle, HotkeyId);
            _registered = false;
        }

        _source.RemoveHook(WndProc);
        _source.Dispose();
        _source = null;
    }

    /// <inheritdoc />
    public void Dispose() => Unregister();
}

/// <summary>
/// Lets a second launch hand control back to the running instance. A named pipe is used
/// rather than window messages so it works even while the main window is hidden.
/// </summary>
public static class SingleInstanceSignal
{
    private const string PipeName = "NEXUS.Activate.v1";

    /// <summary>Starts listening for activation requests from other launches.</summary>
    public static void Listen(Action<string[]> onActivate)
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync();
                    using var reader = new StreamReader(server);
                    var payload = await reader.ReadToEndAsync();
                    var args = string.IsNullOrWhiteSpace(payload)
                        ? []
                        : JsonSerializer.Deserialize<string[]>(payload) ?? [];
                    onActivate(args);
                }
                catch (Exception)
                {
                    // Activation is a convenience. If the pipe cannot be served, the second
                    // instance simply exits without raising the first one.
                    await Task.Delay(TimeSpan.FromSeconds(2));
                }
            }
        });
    }

    /// <summary>Asks the already-running instance to show itself.</summary>
    public static void SignalExistingInstance(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(1500);
            using var writer = new StreamWriter(client);
            writer.Write(JsonSerializer.Serialize(args ?? []));
        }
        catch (Exception)
        {
            // The other instance may be starting up or shutting down; nothing to do.
        }
    }
}
