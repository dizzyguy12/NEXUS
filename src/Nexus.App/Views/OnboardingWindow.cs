namespace Nexus.App.Views;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Nexus.App.ViewModels;

/// <summary>First-run setup window.</summary>
public sealed class OnboardingWindow : Window
{
    /// <summary>Creates the onboarding flow.</summary>
    public OnboardingWindow(OnboardingViewModel viewModel)
    {
        Title = "NEXUS setup";
        Width = 760;
        Height = 560;
        MinWidth = 680;
        MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = (System.Windows.Media.Brush?)Application.Current.TryFindResource("Nexus.Surface.Background");
        DataContext = viewModel;

        viewModel.Finished += () =>
        {
            DialogResult = true;
            Close();
        };

        var root = new DockPanel { Margin = new Thickness(28) };

        var footer = new Grid { Margin = new Thickness(0, 18, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        DockPanel.SetDock(footer, Dock.Bottom);

        var back = UiButton("Back", "Nexus.Button");
        back.SetBinding(Button.CommandProperty, new Binding("BackCommand"));
        footer.Children.Add(back);

        // Skip and the primary action share the right-hand side. They live in one stack so
        // the layout follows their real widths; a fixed offset put the primary button on top
        // of the skip label as soon as the wording changed.
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        Grid.SetColumn(actions, 2);

        var skip = UiButton("Skip to app", "Nexus.Button.Ghost");
        skip.Margin = new Thickness(0, 0, 8, 0);
        skip.SetBinding(Button.CommandProperty, new Binding("SkipToAppCommand"));
        actions.Children.Add(skip);

        var next = UiButton(string.Empty, "Nexus.Button.Primary");
        next.SetBinding(ContentControl.ContentProperty, new Binding("NextLabel"));
        next.SetBinding(Button.CommandProperty, new Binding("NextCommand"));
        actions.Children.Add(next);

        footer.Children.Add(actions);

        root.Children.Add(footer);

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 20) };
        DockPanel.SetDock(header, Dock.Top);
        var step = Text(string.Empty, "Nexus.Text.LabelStyle");
        step.SetBinding(TextBlock.TextProperty, new Binding("StepLabel"));
        header.Children.Add(step);
        header.Children.Add(Text("NEXUS", "Nexus.Text.HeadlineStyle"));
        header.Children.Add(Text("Choose what NEXUS can index. Optional online sources stay off until you configure them.", "Nexus.Text.SecondaryStyle"));
        root.Children.Add(header);

        var pages = new Grid();
        pages.Children.Add(Page("IsWelcomePage", WelcomePage()));
        pages.Children.Add(Page("IsLocationsPage", LocationsPage()));
        pages.Children.Add(Page("IsSourcesPage", SourcesPage()));
        pages.Children.Add(Page("IsIndexPage", IndexPage()));
        root.Children.Add(pages);

        Content = root;
    }

    private static FrameworkElement Page(string visibilityPath, UIElement child)
    {
        var border = new Border();
        border.SetBinding(VisibilityProperty, new Binding(visibilityPath)
        {
            Converter = Application.Current.TryFindResource("BoolToVisibility") as IValueConverter,
        });
        border.Child = child;
        return border;
    }

    private static UIElement WelcomePage()
    {
        var panel = new StackPanel();
        panel.Children.Add(Text("Search this PC in one place.", "Nexus.Text.TitleStyle"));
        panel.Children.Add(Paragraph("NEXUS keeps your local index on this PC. Online sources only run when you enable and configure them."));
        panel.Children.Add(Paragraph("Start with a few useful folders. You can add drives, project folders, exclusions and credentials later from Settings."));
        return panel;
    }

    private static UIElement LocationsPage()
    {
        var panel = new DockPanel();
        panel.Children.Add(Text("Index locations", "Nexus.Text.TitleStyle"));

        var list = new ListBox
        {
            Margin = new Thickness(0, 16, 0, 12),
            Style = Application.Current.TryFindResource("Nexus.ListBox") as Style,
        };
        list.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("Candidates"));
        list.ItemTemplate = CandidateTemplate();
        DockPanel.SetDock(list, Dock.Top);
        panel.Children.Add(list);

        var add = UiButton("Add folder", "Nexus.Button");
        add.HorizontalAlignment = HorizontalAlignment.Left;
        add.SetBinding(Button.CommandProperty, new Binding("AddFolderCommand"));
        panel.Children.Add(add);
        return panel;
    }

    private static UIElement SourcesPage()
    {
        var panel = new StackPanel();
        panel.Children.Add(Text("Online sources", "Nexus.Text.TitleStyle"));
        panel.Children.Add(Paragraph("GitHub public repository search works without a token. Adding a token enables code search and higher rate limits. YouTube requires your own API key."));

        var github = UiButton("Connect GitHub", "Nexus.Button");
        github.Margin = new Thickness(0, 16, 0, 8);
        github.HorizontalAlignment = HorizontalAlignment.Left;
        github.SetBinding(Button.CommandProperty, new Binding("ConnectGitHubCommand"));
        panel.Children.Add(github);

        var youtube = UiButton("Add YouTube API key", "Nexus.Button");
        youtube.HorizontalAlignment = HorizontalAlignment.Left;
        youtube.SetBinding(Button.CommandProperty, new Binding("ConnectYouTubeCommand"));
        panel.Children.Add(youtube);
        return panel;
    }

    private static UIElement IndexPage()
    {
        var panel = new StackPanel();
        panel.Children.Add(Text("Building the first index", "Nexus.Text.TitleStyle"));

        var progress = new ProgressBar
        {
            Height = 6,
            IsIndeterminate = true,
            Margin = new Thickness(0, 18, 0, 14),
            Style = Application.Current.TryFindResource("Nexus.ProgressBar") as Style,
        };
        progress.SetBinding(VisibilityProperty, new Binding("IsIndexing")
        {
            Converter = Application.Current.TryFindResource("BoolToVisibility") as IValueConverter,
        });
        panel.Children.Add(progress);

        var line = Text(string.Empty, "Nexus.Text.SecondaryStyle");
        line.SetBinding(TextBlock.TextProperty, new Binding("ProgressText"));
        panel.Children.Add(line);

        var count = Text(string.Empty, "Nexus.Text.MetricStyle");
        count.Margin = new Thickness(0, 20, 0, 0);
        count.SetBinding(TextBlock.TextProperty, new Binding("IndexedCountText"));
        panel.Children.Add(count);
        return panel;
    }

    private static DataTemplate CandidateTemplate()
    {
        var root = new FrameworkElementFactory(typeof(StackPanel));
        root.SetValue(StackPanel.MarginProperty, new Thickness(0, 0, 0, 10));

        var check = new FrameworkElementFactory(typeof(CheckBox));
        check.SetBinding(ContentControl.ContentProperty, new Binding("Label"));
        check.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
            new Binding("IsSelected") { Mode = BindingMode.TwoWay });
        check.SetValue(Control.StyleProperty, Application.Current.TryFindResource("Nexus.CheckBox") as Style);
        root.AppendChild(check);

        var path = new FrameworkElementFactory(typeof(TextBlock));
        path.SetBinding(TextBlock.TextProperty, new Binding("Path"));
        path.SetValue(FrameworkElement.MarginProperty, new Thickness(24, 2, 0, 0));
        path.SetValue(TextBlock.StyleProperty, Application.Current.TryFindResource("Nexus.Text.MonoStyle") as Style);
        root.AppendChild(path);

        var description = new FrameworkElementFactory(typeof(TextBlock));
        description.SetBinding(TextBlock.TextProperty, new Binding("Description"));
        description.SetValue(FrameworkElement.MarginProperty, new Thickness(24, 2, 0, 0));
        description.SetValue(TextBlock.StyleProperty, Application.Current.TryFindResource("Nexus.Text.MutedStyle") as Style);
        root.AppendChild(description);

        return new DataTemplate { VisualTree = root };
    }

    private static TextBlock Text(string value, string styleKey) => new()
    {
        Text = value,
        Style = Application.Current.TryFindResource(styleKey) as Style,
        TextWrapping = TextWrapping.Wrap,
    };

    private static TextBlock Paragraph(string value) => new()
    {
        Text = value,
        Margin = new Thickness(0, 12, 0, 0),
        TextWrapping = TextWrapping.Wrap,
        Style = Application.Current.TryFindResource("Nexus.Text.SecondaryStyle") as Style,
    };

    private static Button UiButton(string value, string styleKey) => new()
    {
        Content = value,
        MinWidth = 104,
        Height = 36,
        Style = Application.Current.TryFindResource(styleKey) as Style,
    };
}
