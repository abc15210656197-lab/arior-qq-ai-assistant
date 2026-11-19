using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private void SidebarSearch_OnClick(object sender, RoutedEventArgs args)
    {
        SidebarSearchField.Visibility = Visibility.Visible;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!SidebarSearchField.IsVisible) return;
            SidebarSearchInput.Focus();
            SidebarSearchInput.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void SidebarSearchField_OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape) return;
        args.Handled = true;
        ClearAndCloseSidebarSearch();
    }

    private void SidebarSearchClear_OnClick(object sender, RoutedEventArgs args) => ClearAndCloseSidebarSearch();

    // Clears the filter, collapses the search field and returns focus to the magnifier button.
    private void ClearAndCloseSidebarSearch()
    {
        if (DataContext is MainWindowViewModel viewModel) viewModel.ConversationSearch = string.Empty;
        CloseSidebarSearch();
        SidebarSearchButton.Focus();
    }

    private void CloseSidebarSearch()
    {
        if (SidebarSearchField is null || SidebarSearchField.Visibility != Visibility.Visible) return;
        SidebarSearchField.Visibility = Visibility.Collapsed;
        if (DataContext is MainWindowViewModel viewModel && string.IsNullOrWhiteSpace(viewModel.ConversationSearch))
            viewModel.ConversationSearch = string.Empty;
    }

    private void SidebarSearchField_OnIsKeyboardFocusWithinChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        // Keep an active filter visible; only an empty field collapses when focus leaves.
        if (args.NewValue is not false) return;
        if (DataContext is MainWindowViewModel viewModel && !string.IsNullOrWhiteSpace(viewModel.ConversationSearch)) return;
        CloseSidebarSearch();
    }

    private void SidebarSearchRow_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is false) CloseSidebarSearch();
        // Coming back to the list with an active filter shows the field again, so the filter is never hidden.
        else if (DataContext is MainWindowViewModel viewModel && !string.IsNullOrWhiteSpace(viewModel.ConversationSearch))
            SidebarSearchField.Visibility = Visibility.Visible;
    }
}
