namespace Nexus.App.Views;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

/// <summary>Small NEXUS-styled confirmation dialog.</summary>
public sealed class ConfirmDialog : Window
{
    /// <summary>Creates the dialog.</summary>
    public ConfirmDialog(
        string title,
        string message,
        string confirmLabel,
        bool isDestructive,
        bool showCancel = true)
    {
        Title = title;
        Width = 420;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = (System.Windows.Media.Brush?)Application.Current.TryFindResource("Nexus.Surface.Background");

        var root = new Grid { Margin = new Thickness(22) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var heading = Text(title, "Nexus.Text.TitleStyle");
        root.Children.Add(heading);

        var body = Text(message, "Nexus.Text.SecondaryStyle");
        body.TextWrapping = TextWrapping.Wrap;
        body.Margin = new Thickness(0, 12, 0, 20);
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        if (showCancel)
        {
            var cancel = Button("Cancel", "Nexus.Button");
            cancel.Margin = new Thickness(0, 0, 8, 0);
            cancel.Click += (_, _) => DialogResult = false;
            actions.Children.Add(cancel);
        }

        var confirm = Button(confirmLabel, isDestructive ? "Nexus.Button.Danger" : "Nexus.Button.Primary");
        confirm.Click += (_, _) => DialogResult = true;
        actions.Children.Add(confirm);

        Grid.SetRow(actions, 2);
        root.Children.Add(actions);

        Content = root;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
            }
        };
    }

    private static TextBlock Text(string value, string styleKey) => new()
    {
        Text = value,
        Style = Application.Current.TryFindResource(styleKey) as Style,
    };

    private static Button Button(string value, string styleKey) => new()
    {
        Content = value,
        MinWidth = 86,
        Height = 34,
        Style = Application.Current.TryFindResource(styleKey) as Style,
    };
}

/// <summary>Short text-entry dialog used for credentials and saved values.</summary>
public sealed class TextPromptDialog : Window
{
    private readonly TextBox _input;

    /// <summary>Creates the dialog.</summary>
    public TextPromptDialog(string title, string prompt, string? initialValue)
    {
        Title = title;
        Width = 480;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = (System.Windows.Media.Brush?)Application.Current.TryFindResource("Nexus.Surface.Background");

        var root = new Grid { Margin = new Thickness(22) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        root.Children.Add(new TextBlock
        {
            Text = title,
            Style = Application.Current.TryFindResource("Nexus.Text.TitleStyle") as Style,
        });

        var body = new TextBlock
        {
            Text = prompt,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 12, 0, 12),
            Style = Application.Current.TryFindResource("Nexus.Text.SecondaryStyle") as Style,
        };
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        _input = new TextBox
        {
            Text = initialValue ?? string.Empty,
            MinWidth = 360,
            Style = Application.Current.TryFindResource("Nexus.TextBox") as Style,
        };
        Grid.SetRow(_input, 2);
        root.Children.Add(_input);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0),
        };

        var cancel = new Button
        {
            Content = "Cancel",
            MinWidth = 86,
            Height = 34,
            Margin = new Thickness(0, 0, 8, 0),
            Style = Application.Current.TryFindResource("Nexus.Button") as Style,
        };
        cancel.Click += (_, _) => DialogResult = false;
        actions.Children.Add(cancel);

        var save = new Button
        {
            Content = "Save",
            MinWidth = 86,
            Height = 34,
            Style = Application.Current.TryFindResource("Nexus.Button.Primary") as Style,
        };
        save.Click += (_, _) =>
        {
            Value = _input.Text;
            DialogResult = true;
        };
        actions.Children.Add(save);

        Grid.SetRow(actions, 3);
        root.Children.Add(actions);
        Content = root;

        Loaded += (_, _) =>
        {
            _input.Focus();
            _input.SelectAll();
        };
    }

    /// <summary>The text entered by the user.</summary>
    public string? Value { get; private set; }
}
