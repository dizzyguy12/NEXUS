namespace Nexus.App.Views;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Controls.Primitives;
using Nexus.App.ViewModels;
using Nexus.Core.Security;
using static Nexus.App.Views.WorkspaceViewFactory;

/// <summary>Preview panel for the selected search result.</summary>
public sealed class ResultPreview : UserControl
{
    /// <summary>Creates the preview panel.</summary>
    public ResultPreview()
    {
        var root = new DockPanel { Margin = new Thickness(18) };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 16),
        };
        DockPanel.SetDock(actions, Dock.Top);
        actions.Children.Add(CommandButton("Open", "OpenCommand"));
        actions.Children.Add(CommandButton("Reveal", "RevealCommand"));
        actions.Children.Add(CommandButton("Copy", "CopyPathCommand"));
        actions.Children.Add(CommandButton("Save to Collection", "SaveToCollectionCommand"));
        actions.Children.Add(CommandButton("Find Similar", "FindSimilarImagesCommand"));
        root.Children.Add(actions);

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        DockPanel.SetDock(header, Dock.Top);
        header.Children.Add(BoundText("Selected.Title", "Nexus.Text.TitleStyle"));
        header.Children.Add(BoundText("Selected.Subtitle", "Nexus.Text.MonoStyle"));
        header.Children.Add(BoundText("Selected.Snippet", "Nexus.Text.SecondaryStyle"));
        header.Children.Add(BoundText("PreviewKindText", "Nexus.Text.LabelStyle"));
        header.Children.Add(BoundText("PreviewSummary", "Nexus.Text.MutedStyle"));
        root.Children.Add(header);

        var image = new Image
        {
            MaxHeight = 250,
            Stretch = System.Windows.Media.Stretch.Uniform,
            Margin = new Thickness(0, 0, 0, 14),
        };
        image.SetBinding(Image.SourceProperty, new Binding("PreviewImage"));
        image.SetBinding(UIElement.VisibilityProperty, new Binding("PreviewImage")
        {
            Converter = Application.Current.TryFindResource("ObjectToVisibility") as IValueConverter,
        });
        DockPanel.SetDock(image, Dock.Top);
        root.Children.Add(image);

        var related = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        related.SetBinding(UIElement.VisibilityProperty, new Binding("RelatedItems.Count")
        {
            Converter = Application.Current.TryFindResource("CountToVisibility") as IValueConverter,
        });
        related.Children.Add(new TextBlock
        {
            Text = "RELATED",
            Margin = new Thickness(0, 0, 0, 8),
            Style = Application.Current.TryFindResource("Nexus.SectionLabel") as Style,
        });
        var relatedList = new ListBox
        {
            MaxHeight = 130,
            DisplayMemberPath = "Title",
            Style = Application.Current.TryFindResource("Nexus.ListBox") as Style,
        };
        relatedList.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("RelatedItems"));
        related.Children.Add(relatedList);
        DockPanel.SetDock(related, Dock.Top);
        root.Children.Add(related);

        var preview = new TextBox
        {
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Style = Application.Current.TryFindResource("Nexus.TextBox") as Style,
        };
        preview.SetBinding(TextBox.TextProperty, new Binding("PreviewText")
        {
            Mode = BindingMode.OneWay,
            TargetNullValue = "No text preview available.",
        });
        root.Children.Add(preview);

        Content = root;
    }

    private static Button CommandButton(string label, string commandPath)
    {
        var button = new Button
        {
            Content = label,
            Margin = new Thickness(0, 0, 8, 0),
            Style = Application.Current.TryFindResource("Nexus.Button") as Style,
        };
        button.SetBinding(Button.CommandProperty, new Binding(commandPath));
        return button;
    }

    private static TextBlock BoundText(string path, string styleKey)
    {
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6),
            Style = Application.Current.TryFindResource(styleKey) as Style,
        };
        text.SetBinding(TextBlock.TextProperty, new Binding(path));
        return text;
    }
}

/// <summary>Discover workspace.</summary>
public sealed class DiscoverView : UserControl
{
    /// <summary>Creates the workspace.</summary>
    public DiscoverView()
    {
        Content = TwoByTwo(
            Section("RECENTLY INDEXED", List("RecentlyIndexed", "Title")),
            Section("FREQUENTLY OPENED", List("FrequentlyOpened", "Title")),
            Section("PROJECTS", List("RecentProjects", "Name")),
            Section("RECENT SEARCHES", List("RecentSearches", "QueryText")));
    }
}

/// <summary>Detected projects workspace.</summary>
public sealed class ProjectsView : UserControl
{
    private readonly ListBox _projects;

    /// <summary>Creates the workspace.</summary>
    public ProjectsView()
    {
        var root = WorkspaceRoot();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var filter = new TextBox
        {
            Margin = new Thickness(0, 0, 0, 12),
            Style = Application.Current.TryFindResource("Nexus.TextBox") as Style,
        };
        filter.SetBinding(TextBox.TextProperty, new Binding("FilterText")
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        });
        root.Children.Add(filter);

        _projects = List("Projects", "Name");
        _projects.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedItemProperty,
            new Binding("Selected") { Mode = BindingMode.TwoWay });
        Grid.SetRow(_projects, 1);
        root.Children.Add(_projects);

        var actions = Actions(("Open", "OpenCommand"), ("Reveal", "RevealCommand"), ("Editor", "OpenInEditorCommand"), ("Favorite", "ToggleFavoriteCommand"));
        Grid.SetRow(actions, 2);
        root.Children.Add(actions);

        Content = root;
    }
}

/// <summary>Sources workspace.</summary>
public sealed class SourcesView : UserControl
{
    private readonly ListBox _sources;

    /// <summary>Creates the workspace.</summary>
    public SourcesView()
    {
        var root = WorkspaceRoot();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        root.Children.Add(Heading("Sources"));

        _sources = List("Sources", "Name");
        Grid.SetRow(_sources, 1);
        root.Children.Add(_sources);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        actions.Children.Add(CommandButton("Refresh", "RefreshCommand"));
        var toggle = PlainButton("Turn on or off");
        toggle.Click += (_, _) =>
        {
            if (DataContext is SourcesViewModel vm && _sources.SelectedItem is SourceRowViewModel row
                && vm.ToggleCommand.CanExecute(row))
            {
                vm.ToggleCommand.Execute(row);
            }
        };
        actions.Children.Add(toggle);
        Grid.SetRow(actions, 2);
        root.Children.Add(actions);

        Content = root;
    }
}

/// <summary>Diagnostics workspace.</summary>
public sealed class DiagnosticsView : UserControl
{
    /// <summary>Creates the workspace.</summary>
    public DiagnosticsView()
    {
        var root = WorkspaceRoot();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        root.Children.Add(Heading("Diagnostics"));

        var showsIntelligence = Nexus.App.ViewModels.DiagnosticsViewModel.ShowsIntelligence;
        var summaries = new UniformGrid { Columns = showsIntelligence ? 4 : 3, Margin = new Thickness(0, 14, 0, 16) };
        summaries.Children.Add(Metric("Index", "IndexSummary"));
        summaries.Children.Add(Metric("Providers", "ProviderSummary"));
        summaries.Children.Add(Metric("Tracking", "ChangeTrackingSummary"));
        summaries.Children.Add(Metric("OCR", "OcrSummary"));
        summaries.Children.Add(Metric("Tools", "ComponentSummary"));
        summaries.Children.Add(Metric("Web search", "WebSummary"));
        if (showsIntelligence)
        {
            summaries.Children.Add(Metric("Intelligence", "IntelligenceSummary"));
        }

        Grid.SetRow(summaries, 1);
        root.Children.Add(summaries);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var providers = new DataGrid
        {
            IsReadOnly = true,
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            Style = Application.Current.TryFindResource("Nexus.DataGrid") as Style,
        };
        providers.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Provider", Binding = new Binding("Name"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        providers.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Status", Binding = new Binding("Status"), Width = new DataGridLength(100) });
        providers.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Reason", Binding = new Binding("Reason"), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
        providers.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Last", Binding = new Binding("LastAttempt"), Width = new DataGridLength(90) });
        providers.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("Providers"));

        var backends = new DataGrid
        {
            IsReadOnly = true,
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            Style = Application.Current.TryFindResource("Nexus.DataGrid") as Style,
            Margin = new Thickness(0, 12, 0, 0),
        };
        backends.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Location", Binding = new Binding("Name"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        backends.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Backend", Binding = new Binding("Status"), Width = new DataGridLength(140) });
        backends.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Filesystem", Binding = new Binding("Configuration"), Width = new DataGridLength(90) });
        backends.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Journal", Binding = new Binding("Reason"), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
        backends.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("IndexingBackends"));

        var systemComponents = new DataGrid
        {
            IsReadOnly = true,
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            Style = Application.Current.TryFindResource("Nexus.DataGrid") as Style,
            Margin = new Thickness(0, 12, 0, 0),
        };
        systemComponents.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Component", Binding = new Binding("Name"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        systemComponents.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Status", Binding = new Binding("Status"), Width = new DataGridLength(110) });
        systemComponents.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Detail", Binding = new Binding("Reason"), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
        systemComponents.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Checked", Binding = new Binding("LastAttempt"), Width = new DataGridLength(90) });
        systemComponents.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("SystemComponents"));

        var repairs = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 10, 0, 0),
        };
        var installFfmpeg = new Button
        {
            Content = "Install FFmpeg",
            Style = Application.Current.TryFindResource("Nexus.Button") as Style,
            CommandParameter = "ffmpeg",
            ToolTip = "Downloads the official FFmpeg build and verifies it before installing.",
        };
        installFfmpeg.SetBinding(ButtonBase.CommandProperty, new Binding("InstallComponentCommand"));
        repairs.Children.Add(installFfmpeg);

        var repairWeb = new Button
        {
            Content = "Repair web search",
            Margin = new Thickness(10, 0, 0, 0),
            Style = Application.Current.TryFindResource("Nexus.Button") as Style,
            ToolTip = "Recreates the local web search service and waits for it to answer.",
        };
        repairWeb.SetBinding(ButtonBase.CommandProperty, new Binding("RepairWebSearchCommand"));
        repairs.Children.Add(repairWeb);

        var componentPanel = new StackPanel();
        componentPanel.Children.Add(systemComponents);
        componentPanel.Children.Add(repairs);

        var leftPanel = new StackPanel();
        leftPanel.Children.Add(Section("PROVIDERS", providers));
        leftPanel.Children.Add(Section("INDEXING BACKENDS", backends));
        leftPanel.Children.Add(Section("SYSTEM COMPONENTS", componentPanel));
        body.Children.Add(leftPanel);

        var logPanel = new Grid();
        logPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        logPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var logFilters = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        logFilters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        logFilters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var severity = new ComboBox
        {
            Style = Application.Current.TryFindResource("Nexus.ComboBox") as Style,
        };
        severity.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("SeverityOptions"));
        severity.SetBinding(Selector.SelectedItemProperty, new Binding("SeverityFilter")
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        });
        logFilters.Children.Add(severity);
        var search = new TextBox
        {
            Margin = new Thickness(10, 0, 0, 0),
            Style = Application.Current.TryFindResource("Nexus.TextBox") as Style,
            ToolTip = "Search logs",
        };
        search.SetBinding(TextBox.TextProperty, new Binding("LogSearch")
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        });
        Grid.SetColumn(search, 1);
        logFilters.Children.Add(search);
        logPanel.Children.Add(logFilters);

        var logs = new DataGrid
        {
            IsReadOnly = true,
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            Style = Application.Current.TryFindResource("Nexus.DataGrid") as Style,
        };
        logs.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Level", Binding = new Binding("Severity"), Width = new DataGridLength(80) });
        logs.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Component", Binding = new Binding("Component"), Width = new DataGridLength(130) });
        logs.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Message", Binding = new Binding("Message"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        logs.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("Logs"));
        Grid.SetRow(logs, 1);
        logPanel.Children.Add(logs);

        var logSection = Section("LOGS", logPanel);
        Grid.SetColumn(logSection, 1);
        body.Children.Add(logSection);

        Grid.SetRow(body, 2);
        root.Children.Add(body);

        var actions = Actions(("Refresh", "RefreshCommand"), ("Copy Diagnostic Report", "CopyReportCommand"),
            ("Open Logs", "OpenLogsCommand"), ("Clear Cache", "ClearCacheCommand"));
        Grid.SetRow(actions, 3);
        root.Children.Add(actions);

        Content = root;
    }
}

/// <summary>Optional local intelligence model manager workspace.</summary>
public sealed class IntelligenceView : UserControl
{
    /// <summary>Creates the workspace.</summary>
    public IntelligenceView()
    {
        var root = WorkspaceRoot();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        root.Children.Add(Heading("Intelligence"));

        var summaries = new UniformGrid { Columns = 3, Margin = new Thickness(0, 14, 0, 16) };
        summaries.Children.Add(Metric("Storage", "StorageSummary"));
        summaries.Children.Add(Metric("Runtime", "RuntimeSummary"));
        summaries.Children.Add(Metric("Privacy", "PrivacySummary"));
        Grid.SetRow(summaries, 1);
        root.Children.Add(summaries);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star) });

        var moduleGrid = new DataGrid
        {
            IsReadOnly = true,
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            Height = 180,
            Style = Application.Current.TryFindResource("Nexus.DataGrid") as Style,
        };
        moduleGrid.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Module", Binding = new Binding("Module"), Width = new DataGridLength(1.1, DataGridLengthUnitType.Star) });
        moduleGrid.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Status", Binding = new Binding("Status"), Width = new DataGridLength(105) });
        moduleGrid.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Runtime", Binding = new Binding("Runtime"), Width = new DataGridLength(110) });
        moduleGrid.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Storage", Binding = new Binding("Storage"), Width = new DataGridLength(135) });
        moduleGrid.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("Modules"));

        var models = new DataGrid
        {
            IsReadOnly = true,
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            Style = Application.Current.TryFindResource("Nexus.DataGrid") as Style,
        };
        models.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Model", Binding = new Binding("Name"), Width = new DataGridLength(1.6, DataGridLengthUnitType.Star) });
        models.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Module", Binding = new Binding("Module"), Width = new DataGridLength(90) });
        models.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Status", Binding = new Binding("Status"), Width = new DataGridLength(100) });
        models.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Last checked", Binding = new Binding("LastChecked"), Width = new DataGridLength(100) });
        models.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Size", Binding = new Binding("CatalogSize"), Width = new DataGridLength(95) });
        models.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("Models"));
        models.SetBinding(Selector.SelectedItemProperty, new Binding("SelectedModel")
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        });

        var leftStack = new Grid();
        leftStack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        leftStack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
        leftStack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        leftStack.Children.Add(Section("MODULES", moduleGrid));
        var modelSection = Section("MODELS", models);
        Grid.SetRow(modelSection, 2);
        leftStack.Children.Add(modelSection);
        body.Children.Add(leftStack);

        var details = new Grid();
        details.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        details.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        details.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var selectedDetails = BoundText("SelectedDetails", "Nexus.Text.SecondaryStyle");
        details.Children.Add(selectedDetails);

        var source = BoundText("SelectedSource", "Nexus.Text.MonoStyle");
        Grid.SetRow(source, 1);
        details.Children.Add(source);

        var operation = BoundText("OperationSummary", "Nexus.Text.LabelStyle");
        Grid.SetRow(operation, 2);
        details.Children.Add(operation);

        var detailSection = Section("DETAILS", details);
        Grid.SetColumn(detailSection, 1);
        body.Children.Add(detailSection);

        Grid.SetRow(body, 2);
        root.Children.Add(body);

        var actions = Actions(("Refresh", "RefreshCommand"), ("Install", "InstallCommand"),
            ("Verify", "VerifyCommand"), ("Enable", "EnableCommand"), ("Disable", "DisableCommand"),
            ("Uninstall", "UninstallCommand"), ("Open Folder", "OpenModelFolderCommand"),
            ("Index Semantic Batch", "IndexSemanticBatchCommand"), ("Index Visual Images", "IndexVisualImagesCommand"),
            ("Index Video Frames", "IndexVideoFramesCommand"), ("Index Speech Batch", "IndexSpeechBatchCommand"),
            ("Clear Derived Data", "ClearDerivedDataCommand"));
        Grid.SetRow(actions, 3);
        root.Children.Add(actions);

        Content = root;
    }
}

/// <summary>Exact duplicate-file finder workspace.</summary>
public sealed class DuplicatesView : UserControl
{
    /// <summary>Creates the workspace.</summary>
    public DuplicatesView()
    {
        var root = WorkspaceRoot();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        root.Children.Add(Heading("Duplicates"));

        var controls = new Grid { Margin = new Thickness(0, 14, 0, 16) };
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        controls.Children.Add(NumberField("Min MB", "MinSizeMb"));
        var max = NumberField("Candidates", "MaxCandidates");
        Grid.SetColumn(max, 1);
        controls.Children.Add(max);
        var scan = CommandButton("Scan", "ScanCommand");
        Grid.SetColumn(scan, 2);
        controls.Children.Add(scan);
        var summary = BoundText("SummaryText", "Nexus.Text.SecondaryStyle");
        summary.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(summary, 3);
        controls.Children.Add(summary);
        Grid.SetRow(controls, 1);
        root.Children.Add(controls);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });

        var groups = new DataGrid
        {
            IsReadOnly = true,
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            Style = Application.Current.TryFindResource("Nexus.DataGrid") as Style,
        };
        groups.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Group", Binding = new Binding("Title"), Width = new DataGridLength(150) });
        groups.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Summary", Binding = new Binding("Summary"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        groups.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("Groups"));
        groups.SetBinding(Selector.SelectedItemProperty, new Binding("SelectedGroup")
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        });
        body.Children.Add(Section("GROUPS", groups));

        var files = new DataGrid
        {
            IsReadOnly = true,
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            Style = Application.Current.TryFindResource("Nexus.DataGrid") as Style,
        };
        files.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Name", Binding = new Binding("Name"), Width = new DataGridLength(170) });
        files.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Path", Binding = new Binding("Path"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        files.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Size", Binding = new Binding("Size"), Width = new DataGridLength(90) });
        files.Columns.Add(new DataGridTextColumn { ElementStyle = WrappedCellText, Header = "Modified", Binding = new Binding("Modified"), Width = new DataGridLength(90) });
        files.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("SelectedGroup.Files"));
        files.SetBinding(Selector.SelectedItemProperty, new Binding("SelectedFile")
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        });
        var fileSection = Section("FILES", files);
        Grid.SetColumn(fileSection, 1);
        body.Children.Add(fileSection);

        Grid.SetRow(body, 2);
        root.Children.Add(body);

        var actions = Actions(("Open", "OpenCommand"), ("Reveal", "RevealCommand"), ("Copy Path", "CopyPathCommand"));
        Grid.SetRow(actions, 3);
        root.Children.Add(actions);

        Content = root;
    }

    private static Grid NumberField(string label, string path)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 10, 0) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.Children.Add(new TextBlock
        {
            Text = label,
            Style = Application.Current.TryFindResource("Nexus.Text.LabelStyle") as Style,
        });
        var input = new TextBox
        {
            Margin = new Thickness(0, 5, 0, 0),
            Style = Application.Current.TryFindResource("Nexus.TextBox") as Style,
        };
        input.SetBinding(TextBox.TextProperty, new Binding(path)
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.LostFocus,
        });
        Grid.SetRow(input, 1);
        grid.Children.Add(input);
        return grid;
    }
}

/// <summary>Index management workspace.</summary>
public sealed class IndexView : UserControl
{
    private readonly ListBox _locations;

    /// <summary>Creates the workspace.</summary>
    public IndexView()
    {
        var root = WorkspaceRoot();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        root.Children.Add(Heading("Index"));

        var stats = new UniformGrid { Columns = 4, Margin = new Thickness(0, 14, 0, 16) };
        stats.Children.Add(Metric("Items", "TotalText"));
        stats.Children.Add(Metric("Files", "FilesText"));
        stats.Children.Add(Metric("Content", "ContentText"));
        stats.Children.Add(Metric("Database", "DatabaseSizeText"));
        Grid.SetRow(stats, 1);
        root.Children.Add(stats);

        _locations = List("Locations", "DisplayName");
        Grid.SetRow(_locations, 2);
        root.Children.Add(_locations);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        actions.Children.Add(CommandButton("Add", "AddLocationCommand"));
        actions.Children.Add(CommandButton("Scan all", "RescanAllCommand"));
        actions.Children.Add(CommandButton("Pause", "PauseCommand"));
        actions.Children.Add(CommandButton("Resume", "ResumeCommand"));
        actions.Children.Add(CommandButton("Optimize", "OptimizeCommand"));
        actions.Children.Add(CommandButton("Rebuild", "RebuildCommand"));
        actions.Children.Add(SelectedButton("Remove", vm => vm.RemoveLocationCommand.Execute(_locations.SelectedItem)));
        actions.Children.Add(SelectedButton("Toggle", vm => vm.ToggleLocationCommand.Execute(_locations.SelectedItem)));
        actions.Children.Add(SelectedButton("Scan", vm => vm.RescanLocationCommand.Execute(_locations.SelectedItem)));
        Grid.SetRow(actions, 3);
        root.Children.Add(actions);

        Content = root;
    }

    private Button SelectedButton(string label, Action<IndexViewModel> action)
    {
        var button = PlainButton(label);
        button.Click += (_, _) =>
        {
            if (DataContext is IndexViewModel vm)
            {
                action(vm);
            }
        };
        return button;
    }
}

/// <summary>Activity workspace.</summary>
public sealed class ActivityView : UserControl
{
    /// <summary>Creates the workspace.</summary>
    public ActivityView()
    {
        var root = WorkspaceRoot();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(Heading("Activity"));

        var events = List("Events", "Message");
        Grid.SetRow(events, 1);
        root.Children.Add(events);

        var actions = Actions(("Refresh", "RefreshCommand"), ("Clear", "ClearCommand"));
        Grid.SetRow(actions, 2);
        root.Children.Add(actions);
        Content = root;
    }
}

/// <summary>Saved workspace.</summary>
public sealed class ResourcesView : UserControl
{
    private readonly ListBox _collections;
    private readonly ListBox _resources;

    /// <summary>Creates the workspace.</summary>
    public ResourcesView()
    {
        var root = WorkspaceRoot();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(280) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var heading = Heading("Resources");
        Grid.SetColumnSpan(heading, 2);
        root.Children.Add(heading);

        _collections = List("Collections", "Name");
        _collections.SetBinding(Selector.SelectedItemProperty, new Binding("SelectedCollection")
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        });

        var collectionPanel = new DockPanel();
        DockPanel.SetDock(_collections, Dock.Top);
        collectionPanel.Children.Add(_collections);
        collectionPanel.Children.Add(CollectionActions());
        var collectionSection = Section("COLLECTIONS", collectionPanel);
        Grid.SetRow(collectionSection, 1);
        root.Children.Add(collectionSection);

        var right = new Grid();
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var toolbar = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
        var filter = new TextBox
        {
            Style = Application.Current.TryFindResource("Nexus.TextBox") as Style,
            ToolTip = "Search inside collection",
        };
        filter.SetBinding(TextBox.TextProperty, new Binding("FilterText")
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        });
        toolbar.Children.Add(filter);

        var sort = new ComboBox
        {
            Margin = new Thickness(10, 0, 0, 0),
            Style = Application.Current.TryFindResource("Nexus.ComboBox") as Style,
        };
        sort.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("SortOptions"));
        sort.SetBinding(Selector.SelectedItemProperty, new Binding("Sort")
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        });
        Grid.SetColumn(sort, 1);
        toolbar.Children.Add(sort);
        right.Children.Add(toolbar);

        _resources = List("Resources", "Title");
        _resources.SetBinding(Selector.SelectedItemProperty, new Binding("SelectedResource")
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        });
        Grid.SetRow(_resources, 1);
        right.Children.Add(_resources);

        var details = BoundText("SelectedDetails", "Nexus.Text.SecondaryStyle");
        details.Margin = new Thickness(0, 12, 0, 0);
        Grid.SetRow(details, 2);
        right.Children.Add(details);

        var resourcesSection = Section("RESOURCES", right);
        Grid.SetColumn(resourcesSection, 1);
        Grid.SetRow(resourcesSection, 1);
        root.Children.Add(resourcesSection);

        var actions = ResourceActions();
        Grid.SetRow(actions, 2);
        Grid.SetColumnSpan(actions, 2);
        root.Children.Add(actions);

        Content = root;
    }

    private UIElement CollectionActions()
    {
        var panel = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        panel.Children.Add(CommandButton("New", "CreateCollectionCommand"));
        panel.Children.Add(CommandButton("Rename", "RenameCollectionCommand"));
        panel.Children.Add(CommandButton("Pin", "PinCollectionCommand"));
        panel.Children.Add(CommandButton("Up", "MoveCollectionUpCommand"));
        panel.Children.Add(CommandButton("Down", "MoveCollectionDownCommand"));
        panel.Children.Add(CommandButton("Delete", "DeleteCollectionCommand"));
        panel.Children.Add(CommandButton("Export", "ExportCollectionCommand"));
        return panel;
    }

    private UIElement ResourceActions()
    {
        var panel = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        panel.Children.Add(CommandButton("Add Resource", "AddResourceCommand"));
        panel.Children.Add(CommandButton("Open", "OpenResourceCommand"));
        panel.Children.Add(CommandButton("Copy URL", "CopyUrlCommand"));
        panel.Children.Add(CommandButton("Copy To", "CopyResourceCommand"));
        panel.Children.Add(CommandButton("Move", "MoveResourceCommand"));
        panel.Children.Add(CommandButton("Edit", "EditResourceCommand"));
        panel.Children.Add(CommandButton("Delete", "DeleteResourceCommand"));
        panel.Children.Add(CommandButton("Refresh", "RefreshCommand"));
        return panel;
    }
}

/// <summary>Saved workspace.</summary>
public sealed class SavedView : UserControl
{
    private readonly ListBox _results;
    private readonly ListBox _searches;

    /// <summary>Creates the workspace.</summary>
    public SavedView()
    {
        var root = TwoByTwo(
            Section("PINNED RESULTS", _results = List("Results", "Title")),
            Section("SAVED SEARCHES", _searches = List("Searches", "Name")),
            Section("ACTIONS", SavedActions()),
            Section("STATE", BoundText("IsEmpty", "Nexus.Text.SecondaryStyle")));
        Content = root;
    }

    private UIElement SavedActions()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(ButtonFor("Open", vm => vm.OpenCommand.Execute(_results.SelectedItem)));
        panel.Children.Add(ButtonFor("Reveal", vm => vm.RevealCommand.Execute(_results.SelectedItem)));
        panel.Children.Add(ButtonFor("Unpin", vm => vm.RemoveCommand.Execute(_results.SelectedItem)));
        panel.Children.Add(ButtonFor("Run search", vm => vm.RunSearchCommand.Execute(_searches.SelectedItem)));
        panel.Children.Add(ButtonFor("Delete search", vm => vm.RemoveSearchCommand.Execute(_searches.SelectedItem)));
        return panel;
    }

    private Button ButtonFor(string label, Action<SavedViewModel> action)
    {
        var button = PlainButton(label);
        button.Click += (_, _) =>
        {
            if (DataContext is SavedViewModel vm)
            {
                action(vm);
            }
        };
        return button;
    }
}

/// <summary>Settings workspace.</summary>
public sealed class SettingsView : UserControl
{
    /// <summary>Creates the workspace.</summary>
    public SettingsView()
    {
        var panel = new StackPanel { Margin = new Thickness(28) };
        panel.Children.Add(Heading("Settings"));

        panel.Children.Add(Section("General",
            Checks(("Launch at startup", "LaunchAtStartup"), ("Start minimized", "StartMinimized"),
                ("Tray icon", "ShowTrayIcon"), ("Minimize to tray", "MinimizeToTrayOnClose"),
                ("Global hotkey", "EnableGlobalHotkey"))));

        panel.Children.Add(Field("Hotkey", "GlobalHotkey"));
        panel.Children.Add(Field("Max results", "MaxResults"));
        panel.Children.Add(Field("Debounce ms", "DebounceMilliseconds"));
        panel.Children.Add(Field("Provider timeout", "ProviderTimeoutSeconds"));

        panel.Children.Add(Section("Index",
            Checks(("Index file content", "IndexFileContent"), ("Index archives", "IndexArchiveContents"),
                ("Include hidden files", "IncludeHiddenFiles"))));
        panel.Children.Add(Field("Max content file MB", "MaxContentFileSizeMb"));
        panel.Children.Add(Section("Text In Images",
            Checks(("Scanned PDF pages", "OcrIncludeScannedPdfPages"))));
        panel.Children.Add(ComboField("OCR policy", "OcrPolicyOptions", "OcrPolicy"));
        panel.Children.Add(Field("OCR image MB", "OcrMaxImageFileSizeMb"));
        panel.Children.Add(MultilineField("OCR folders", "OcrSelectedFoldersText"));
        panel.Children.Add(MultilineField("Exclusions", "ExclusionText"));

        panel.Children.Add(Section("Sources",
            Checks(("GitHub", "GitHubEnabled"), ("YouTube", "YouTubeEnabled"), ("Web", "WebEnabled"),
                ("Browser", "BrowserEnabled"), ("Remote cache", "StoreProviderCache"))));

        panel.Children.Add(Section("Browser",
            Checks(("Chrome", "BrowserChromeEnabled"), ("Edge", "BrowserEdgeEnabled"), ("Firefox", "BrowserFirefoxEnabled"),
                ("History", "BrowserHistoryEnabled"), ("Bookmarks", "BrowserBookmarksEnabled"), ("Downloads", "BrowserDownloadsEnabled"))));
        panel.Children.Add(ComboField("Web backend", "WebBackendOptions", "WebBackend"));
        panel.Children.Add(Field("Web search address", "SearXngEndpoint"));
        panel.Children.Add(ReadOnlyRow("Status", "WebSearchStatus"));
        panel.Children.Add(ReadOnlyRow("Details", "WebSearchDetail"));
        panel.Children.Add(Actions(("Set up private web search", "SetUpWebSearchCommand"),
            ("Test connection", "TestWebSearchCommand"),
            ("Repair web search", "RepairWebSearchCommand"),
            ("Stop web search", "StopWebSearchCommand")));

        var credentials = new WrapPanel { Margin = new Thickness(0, 8, 0, 18) };
        credentials.Children.Add(CredentialButton("Connect GitHub", SecretKeys.GitHubToken));
        credentials.Children.Add(CredentialButton("Add YouTube API key", SecretKeys.YouTubeApiKey));
        credentials.Children.Add(CredentialButton("Add Brave API key", SecretKeys.BraveApiKey));
        credentials.Children.Add(CredentialButton("Add Google API key", SecretKeys.GoogleApiKey));
        credentials.Children.Add(CommandButton("Remove saved keys", "ClearAllCredentialsCommand"));
        panel.Children.Add(credentials);

        panel.Children.Add(Section("Backup",
            Actions(("Export Backup", "ExportBackupCommand"), ("Restore Backup", "RestoreBackupCommand"))));

        panel.Children.Add(Section("Updates",
            Checks(("Check automatically", "CheckUpdatesAutomatically"))));
        panel.Children.Add(Field("Manifest URL", "UpdateManifestUrl"));
        panel.Children.Add(ComboField("Release channel", "UpdateChannelOptions", "UpdateChannel"));
        panel.Children.Add(Actions(("Check Now", "CheckForUpdatesCommand")));

        panel.Children.Add(Section("Privacy",
            Checks(("Store search history", "StoreSearchHistory"), ("Keep history", "KeepHistory"),
                ("Search remote while typing", "SearchRemoteWhileTyping"), ("Collapse duplicates", "CollapseDuplicates"))));

        var actions = Actions(("Logs", "OpenLogsCommand"), ("Data folder", "OpenDataFolderCommand"),
            ("Clear cache", "ClearCacheCommand"), ("Clear history", "ClearHistoryCommand"),
            ("Reset settings", "ResetSettingsCommand"));
        panel.Children.Add(actions);

        panel.Children.Add(Section("About", BoundText("Version", "Nexus.Text.SecondaryStyle")));

        Content = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = panel,
        };
    }

    private static Button CredentialButton(string label, string key)
    {
        var button = CommandButton(label, "SaveCredentialCommand");
        button.CommandParameter = key;
        return button;
    }
}

internal static class WorkspaceViewFactory
{
    public static Grid WorkspaceRoot() => new()
    {
        Margin = new Thickness(28),
    };

    public static TextBlock Heading(string text) => new()
    {
        Text = text,
        Style = Application.Current.TryFindResource("Nexus.Text.TitleStyle") as Style,
    };

    public static TextBlock BoundText(string path, string styleKey)
    {
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
            Style = Application.Current.TryFindResource(styleKey) as Style,
        };
        text.SetBinding(TextBlock.TextProperty, new Binding(path));
        return text;
    }

    /// <summary>
    /// Wrapping style for table cell text, so a long value is never cut off mid-word.
    /// </summary>
    internal static Style? WrappedCellText =>
        Application.Current.TryFindResource("Nexus.DataGrid.CellText") as Style;

    public static Border Section(string title, UIElement content)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = title,
            Margin = new Thickness(0, 0, 0, 10),
            Style = Application.Current.TryFindResource("Nexus.SectionLabel") as Style,
        });
        panel.Children.Add(content);

        return new Border
        {
            Padding = new Thickness(16),
            Margin = new Thickness(0, 0, 14, 14),
            BorderThickness = new Thickness(1),
            BorderBrush = (System.Windows.Media.Brush?)Application.Current.TryFindResource("Nexus.Border.Subtle"),
            Background = (System.Windows.Media.Brush?)Application.Current.TryFindResource("Nexus.Surface.Panel"),
            Child = panel,
        };
    }

    public static ListBox List(string itemsPath, string displayPath)
    {
        var list = new ListBox
        {
            DisplayMemberPath = displayPath,
            Style = Application.Current.TryFindResource("Nexus.ListBox") as Style,
        };
        list.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(itemsPath));
        return list;
    }

    public static Grid TwoByTwo(params UIElement[] children)
    {
        var root = WorkspaceRoot();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (var i = 0; i < children.Length; i++)
        {
            Grid.SetRow(children[i], i / 2);
            Grid.SetColumn(children[i], i % 2);
            root.Children.Add(children[i]);
        }

        return root;
    }

    public static WrapPanel Actions(params (string Label, string CommandPath)[] commands)
    {
        var panel = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        foreach (var (label, commandPath) in commands)
        {
            panel.Children.Add(CommandButton(label, commandPath));
        }

        return panel;
    }

    public static Button CommandButton(string label, string commandPath)
    {
        var button = PlainButton(label);
        button.SetBinding(Button.CommandProperty, new Binding(commandPath));
        return button;
    }

    public static Button PlainButton(string label) => new()
    {
        Content = label,
        MinWidth = 86,
        Height = 34,
        Margin = new Thickness(0, 0, 8, 0),
        Style = Application.Current.TryFindResource("Nexus.Button") as Style,
    };

    public static Border Metric(string label, string valuePath)
    {
        // Section already draws the card heading. Adding an upper-cased copy here printed
        // the label twice, on top of the value.
        var panel = new StackPanel();
        panel.Children.Add(BoundText(valuePath, "Nexus.Text.BodyStyle"));
        return Section(label, panel);
    }

    public static StackPanel Checks(params (string Label, string Path)[] checks)
    {
        var panel = new StackPanel();
        foreach (var (label, path) in checks)
        {
            var check = new CheckBox
            {
                Content = label,
                Margin = new Thickness(0, 0, 0, 8),
                Style = Application.Current.TryFindResource("Nexus.CheckBox") as Style,
            };
            check.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
                new Binding(path) { Mode = BindingMode.TwoWay });
            panel.Children.Add(check);
        }

        return panel;
    }

    public static Grid Field(string label, string path)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            Style = Application.Current.TryFindResource("Nexus.Text.SecondaryStyle") as Style,
        });

        var input = new TextBox { Style = Application.Current.TryFindResource("Nexus.TextBox") as Style };
        input.SetBinding(TextBox.TextProperty, new Binding(path)
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.LostFocus,
        });
        Grid.SetColumn(input, 1);
        grid.Children.Add(input);
        return grid;
    }

    /// <summary>A labelled read-only status line, used where a value is measured, not typed.</summary>
    public static Grid ReadOnlyRow(string label, string path)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            Style = Application.Current.TryFindResource("Nexus.Text.SecondaryStyle") as Style,
        });

        var value = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Style = Application.Current.TryFindResource("Nexus.Text.BodyStyle") as Style,
        };
        value.SetBinding(TextBlock.TextProperty, new Binding(path));
        Grid.SetColumn(value, 1);
        grid.Children.Add(value);
        return grid;
    }

    public static Grid MultilineField(string label, string path)
    {
        var field = Field(label, path);
        if (field.Children.OfType<TextBox>().FirstOrDefault() is { } input)
        {
            input.AcceptsReturn = true;
            input.Height = 140;
            input.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }

        return field;
    }

    public static Grid ComboField(string label, string itemsPath, string selectedPath)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            Style = Application.Current.TryFindResource("Nexus.Text.SecondaryStyle") as Style,
        });

        var input = new ComboBox { Style = Application.Current.TryFindResource("Nexus.ComboBox") as Style };
        input.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(itemsPath));
        input.SetBinding(Selector.SelectedItemProperty, new Binding(selectedPath)
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        });
        Grid.SetColumn(input, 1);
        grid.Children.Add(input);
        return grid;
    }
}
