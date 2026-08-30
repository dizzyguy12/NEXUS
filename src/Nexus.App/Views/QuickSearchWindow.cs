namespace Nexus.App.Views;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Nexus.App.ViewModels;

/// <summary>System-wide quick search overlay.</summary>
public sealed class QuickSearchWindow : Window
{
    private readonly TextBox _query;
    private readonly ListBox _results;

    /// <summary>Creates the quick search overlay.</summary>
    public QuickSearchWindow(SearchViewModel viewModel)
    {
        Title = "NEXUS Quick Search";
        Width = 760;
        Height = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = false;
        Topmost = true;
        DataContext = viewModel;
        Background = (System.Windows.Media.Brush?)Application.Current.TryFindResource("Nexus.Surface.Background");

        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _query = new TextBox
        {
            Height = 44,
            Style = Application.Current.TryFindResource("Nexus.TextBox") as Style,
        };
        _query.SetBinding(TextBox.TextProperty, new Binding("QueryText")
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        });
        _query.KeyDown += OnKeyDown;
        root.Children.Add(_query);

        _results = new ListBox
        {
            Margin = new Thickness(0, 14, 0, 0),
            DisplayMemberPath = "Title",
            Style = Application.Current.TryFindResource("Nexus.ListBox") as Style,
        };
        _results.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("Results"));
        _results.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedItemProperty,
            new Binding("Selected") { Mode = BindingMode.TwoWay });
        _results.MouseDoubleClick += (_, _) => Execute(viewModel.OpenCommand);
        _results.KeyDown += OnKeyDown;
        Grid.SetRow(_results, 1);
        root.Children.Add(_results);

        Content = root;
        Deactivated += (_, _) => Hide();
    }

    /// <summary>Shows the overlay when hidden, hides it when already visible.</summary>
    public void Toggle()
    {
        if (IsVisible)
        {
            Hide();
            return;
        }

        Show();
        Activate();
        _query.Focus();
        _query.SelectAll();
    }

    /// <summary>
    /// True once the query box holds keyboard focus, so a keystroke would reach it.
    ///
    /// A visible window is not the same as a usable one. The release benchmark measures how
    /// long focus actually takes to land rather than assuming it is instant.
    /// </summary>
    public bool IsQueryInputFocused => _query.IsKeyboardFocusWithin || _query.IsFocused;

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not SearchViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            Execute(vm.RevealCommand);
            Hide();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && sender == _query)
        {
            Execute(vm.SearchCommand);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            Execute(vm.OpenCommand);
            Hide();
            e.Handled = true;
        }
        else if (e.Key == Key.Down && sender == _query)
        {
            vm.MoveSelection(1);
            _results.Focus();
            e.Handled = true;
        }
    }

    private static void Execute(ICommand? command)
    {
        if (command?.CanExecute(null) == true)
        {
            command.Execute(null);
        }
    }
}
