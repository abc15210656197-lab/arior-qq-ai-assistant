using System.Windows.Threading;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private long _inboxNavigationVersion;

    internal async Task NavigateToInboxMessageAsync(string? groupId, string messageId)
    {
        if (_closed || DataContext is not MainWindowViewModel viewModel) return;
        var navigation = ++_inboxNavigationVersion;
        CloseAcademicDrawer(animate: false, restoreFocus: false);
        if (viewModel.IsSettingsVisible) viewModel.IsSettingsVisible = false;
        if (viewModel.IsHistoryVisible) viewModel.IsHistoryVisible = false;
        if (viewModel.IsMemoryManagementVisible) viewModel.CloseMemoryManagementCommand.Execute(null);
        var target = await viewModel.NavigateToInboxMessageAsync(groupId, messageId);
        if (_closed || navigation != _inboxNavigationVersion) return;

        await Dispatcher.InvokeAsync(() =>
        {
            if (_closed || navigation != _inboxNavigationVersion || !ReferenceEquals(DataContext, viewModel) ||
                !InboxMessagesList.IsVisible) return;
            if (target is not null && viewModel.InboxMessages.Contains(target))
                InboxMessagesList.ScrollIntoView(target);
            else if (target is null && groupId is not null && viewModel.ActiveConversation?.GroupId == groupId &&
                !viewModel.IsInboxMessageContext && viewModel.InboxMessages.FirstOrDefault() is { } newest)
                InboxMessagesList.ScrollIntoView(newest);
        }, DispatcherPriority.Loaded);
    }
}
