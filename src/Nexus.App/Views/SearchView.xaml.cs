namespace Nexus.App.Views;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Nexus.App.ViewModels;
using Nexus.Core.Model;
using Nexus.Core.Settings;

/// <summary>Interaction glue for the search workspace.</summary>
public partial class SearchView : UserControl
{
    /// <summary>Creates the view.</summary>
    public SearchView()
    {
        InitializeComponent();
        Loaded += (_, _) => FocusQueryField();
    }

    /// <summary>Moves keyboard focus to the universal search field.</summary>
    public void FocusQueryField()
    {
        QueryField.Focus();
        QueryField.Select(QueryField.Text.Length, 0);
    }

    private SearchViewModel? ViewModel => DataContext as SearchViewModel;

    private void OnQueryKeyDown(object sender, KeyEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Enter:
                if (vm.SearchCommand.CanExecute(null))
                {
                    vm.SearchCommand.Execute(null);
                }

                e.Handled = true;
                break;

            case Key.Down:
                vm.MoveSelection(1);
                ResultList.Focus();
                e.Handled = true;
                break;

            case Key.Up:
                vm.MoveSelection(-1);
                ResultList.Focus();
                e.Handled = true;
                break;
        }
    }

    private void OnResultDoubleClick(object sender, MouseButtonEventArgs e) => Execute(ViewModel?.OpenCommand);

    private void OnResultKeyDown(object sender, KeyEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            Execute(vm.RevealCommand);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            Execute(vm.OpenCommand);
            e.Handled = true;
        }
        else if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            Execute(vm.CopyPathCommand);
            e.Handled = true;
        }
        else if (e.Key == Key.D && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            Execute(vm.TogglePinCommand);
            e.Handled = true;
        }
    }

    private void OnModeChipClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SearchMode mode } && ViewModel is { } vm)
        {
            vm.Mode = mode;
        }
    }

    private void OnDateFilterChecked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FilterPanelViewModel.DateChoice choice } && ViewModel is { } vm)
        {
            vm.Filters.SelectDate(choice);
        }
    }

    private void OnSizeFilterChecked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FilterPanelViewModel.SizeChoice choice } && ViewModel is { } vm)
        {
            vm.Filters.SelectSize(choice);
        }
    }

    private void OnExampleClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string query } && ViewModel is { } vm)
        {
            _ = vm.RunQueryAsync(query, vm.Mode);
        }
    }

    private void OnHistoryClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SearchHistoryEntry entry } && ViewModel is { } vm)
        {
            _ = vm.RunQueryAsync(entry.QueryText, entry.Mode);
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
