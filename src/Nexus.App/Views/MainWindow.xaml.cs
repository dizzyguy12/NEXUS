namespace Nexus.App.Views;

using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Nexus.App.Services;
using Nexus.App.ViewModels;
using Nexus.Core.Settings;

/// <summary>
/// The application shell window. It owns custom chrome, global keyboard routing and the
/// close-behaviour contract; everything else lives in view models.
/// </summary>
public partial class MainWindow : Window
{
    private readonly ShellViewModel _shell;
    private readonly ISettingsService _settings;
    private bool _reallyClosing;

    /// <summary>Creates the window.</summary>
    public MainWindow(ShellViewModel shell, ISettingsService settings, SavedViewModel saved)
    {
        _shell = shell;
        _settings = settings;

        InitializeComponent();
        DataContext = shell;

        // The saved workspace asks the shell to re-run a query; wiring it here keeps the
        // two view models independent of each other.
        saved.RunSearchRequested += search =>
        {
            shell.Navigate(Workspace.Search);
            _ = shell.Search.RunQueryAsync(search.QueryText, search.Mode);
        };

        Loaded += OnLoaded;
        StateChanged += OnStateChanged;
        Closing += OnClosing;
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyInterfaceScale();
        _shell.AttachSearchFocus(FocusSearchField);
        FocusSearchField();
    }

    /// <summary>
    /// Applies the user's interface scale. WPF is resolution-independent, so scaling the
    /// root layout transform is both correct and cheap.
    /// </summary>
    private void ApplyInterfaceScale()
    {
        var scale = _settings.Current.Appearance.InterfaceScale;
        if (Math.Abs(scale - 1.0) < 0.001)
        {
            return;
        }

        if (Content is FrameworkElement root)
        {
            root.LayoutTransform = new ScaleTransform(scale, scale);
        }
    }

    /// <summary>Moves keyboard focus to the search field, switching workspace if needed.</summary>
    public void FocusSearchField()
    {
        var view = FindVisualChild<SearchView>(this);
        view?.FocusQueryField();
    }

    /// <summary>Restores the window from the tray or a minimized state and focuses it.</summary>
    public void RestoreAndFocus()
    {
        Show();

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Topmost = true;
        Topmost = false;
        FocusSearchField();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Escape backs out contextually: it closes the filter drawer first, then clears
        // the query, and only then does nothing.
        if (e.Key != Key.Escape)
        {
            return;
        }

        var search = _shell.Search;

        if (_shell.Current == Workspace.Search)
        {
            if (search.IsFilterPanelOpen)
            {
                search.IsFilterPanelOpen = false;
                e.Handled = true;
                return;
            }

            if (search.HasQuery)
            {
                search.Clear();
                FocusSearchField();
                e.Handled = true;
            }
        }
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        // Swap the maximize glyph so the button always shows what it will do next.
        if (FindName("MaximizeGlyph") is System.Windows.Shapes.Path glyph)
        {
            glyph.Data = Geometry.Parse(WindowState == WindowState.Maximized
                ? "M7,4 L16,4 L16,13 M4,7 L13,7 L13,16 L4,16 Z"
                : "M5,5 L15,5 L15,15 L5,15 Z");
        }

        if (FindName("MaximizeButton") is FrameworkElement button)
        {
            button.SetValue(ToolTipProperty, WindowState == WindowState.Maximized ? "Restore" : "Maximize");
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_reallyClosing)
        {
            return;
        }

        // Closing means what the user configured it to mean. Hiding to the tray without
        // a tray icon would make the application unreachable, so that combination falls
        // back to a real exit.
        var behavior = _settings.Current.General.CloseBehavior;
        if (behavior == CloseBehavior.MinimizeToTray && _settings.Current.General.ShowTrayIcon)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        if (Application.Current is not App app)
        {
            _reallyClosing = true;
            return;
        }

        e.Cancel = true;
        _reallyClosing = true;
        Hide();
        _ = app.ExitApplicationAsync();
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                return match;
            }

            if (FindVisualChild<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }
}
