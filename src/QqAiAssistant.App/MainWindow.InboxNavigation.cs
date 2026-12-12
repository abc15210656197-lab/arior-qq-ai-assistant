using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private long _inboxNavigationVersion;
    private double _inboxPrependPreviousExtent;
    private double _inboxPrependPreviousOffset;
    private InboxMessageViewModel? _inboxPrependAnchorItem;
    private bool _inboxViewportMentionCheckPending;

    internal async Task NavigateToInboxMessageAsync(string? groupId, string messageId)
    {
        if (_closed || DataContext is not MainWindowViewModel viewModel) return;
        ClearMonitorReturnRoute();
        PrepareInboxNavigation(viewModel);
        await ScrollAfterInboxNavigationAsync(viewModel, viewModel.NavigateToInboxMessageAsync(groupId, messageId), groupId);
    }

    private void PrepareInboxNavigation(MainWindowViewModel viewModel)
    {
        CloseAcademicDrawer(animate: false, restoreFocus: false);
        if (viewModel.IsSettingsVisible) viewModel.IsSettingsVisible = false;
        if (viewModel.IsHistoryVisible) viewModel.IsHistoryVisible = false;
        if (viewModel.IsMemoryManagementVisible) viewModel.CloseMemoryManagementCommand.Execute(null);
    }

    private async Task ScrollAfterInboxNavigationAsync(MainWindowViewModel viewModel,
        Task<InboxMessageViewModel?> targetTask, string? fallbackGroupId = null)
    {
        var navigation = ++_inboxNavigationVersion;
        var target = await targetTask;
        if (_closed || navigation != _inboxNavigationVersion) return;
        var pageVersion = viewModel.InboxPageVersion;

        await Dispatcher.InvokeAsync(() =>
        {
            if (_closed || navigation != _inboxNavigationVersion || !ReferenceEquals(DataContext, viewModel) ||
                pageVersion != viewModel.InboxPageVersion || !InboxPanel.InboxMessagesList.IsVisible || IsModelMonitorOpen) return;
            if (target is not null && viewModel.InboxTimelineMessages.Contains(target))
            {
                InboxPanel.InboxMessagesList.ScrollIntoView(target);
                viewModel.ResolveVisibleInboxMentions([target]);
            }
            else if (target is null && fallbackGroupId is not null && viewModel.ActiveConversation?.GroupId == fallbackGroupId &&
                !viewModel.IsInboxMessageContext && viewModel.InboxTimelineMessages.LastOrDefault() is { } newest)
                ScrollInboxToBottom(newest);
        }, DispatcherPriority.Loaded);
    }

    private void MoveInboxBatchAnchor(int offset)
    {
        if (_closed || _chatViewModel is not { } viewModel) return;
        _ = ScrollAfterInboxNavigationAsync(viewModel, viewModel.MoveInboxBatchAnchorAsync(offset));
    }

    private void OnInboxTimelineWillPrepend()
    {
        _inboxPrependAnchorItem = _chatViewModel?.InboxTimelineMessages.FirstOrDefault();
        if (FindInboxScrollViewer() is { } scroll)
        {
            _inboxPrependPreviousExtent = scroll.ExtentHeight;
            _inboxPrependPreviousOffset = scroll.VerticalOffset;
        }
        else
        {
            _inboxPrependPreviousExtent = 0;
            _inboxPrependPreviousOffset = 0;
        }
    }

    private void OnInboxTimelineChanged(InboxTimelineChangeKind kind)
    {
        if (_closed || _chatViewModel is not { IsInboxMode: true } viewModel) return;
        if (kind == InboxTimelineChangeKind.ContextJump) return;

        var wasNearBottom = true;
        if (kind == InboxTimelineChangeKind.AppendNewer && FindInboxScrollViewer() is { } beforeScroll)
            wasNearBottom = beforeScroll.ScrollableHeight - beforeScroll.VerticalOffset <= 120;

        var pageVersion = viewModel.InboxPageVersion;
        var previousExtent = _inboxPrependPreviousExtent;
        var previousOffset = _inboxPrependPreviousOffset;
        var prependAnchor = _inboxPrependAnchorItem;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_closed || !ReferenceEquals(DataContext, viewModel) || !InboxPanel.InboxMessagesList.IsVisible ||
                pageVersion != viewModel.InboxPageVersion) return;
            QueueInboxViewportMentionCheck();
            if (kind == InboxTimelineChangeKind.PrependOlder)
            {
                InboxPanel.InboxMessagesList.UpdateLayout();
                if (FindInboxScrollViewer() is { } scroll && scroll.ExtentHeight > previousExtent + 1)
                {
                    var delta = scroll.ExtentHeight - previousExtent;
                    scroll.ScrollToVerticalOffset(previousOffset + delta);
                }
                else if (prependAnchor is { } anchor && viewModel.InboxTimelineMessages.Contains(anchor))
                {
                    InboxPanel.InboxMessagesList.ScrollIntoView(anchor);
                }
                return;
            }
            if (kind == InboxTimelineChangeKind.Reset || (kind == InboxTimelineChangeKind.AppendNewer && wasNearBottom))
            {
                if (viewModel.InboxTimelineMessages.LastOrDefault() is { } newest)
                    ScrollInboxToBottom(newest);
            }
        }, DispatcherPriority.Loaded);
    }

    private void ScrollInboxToBottom(InboxMessageViewModel newest)
    {
        InboxPanel.InboxMessagesList.ScrollIntoView(newest);
        if (FindInboxScrollViewer() is { } scroll)
        {
            scroll.ScrollToEnd();
            InboxPanel.UpdateInboxOlderBarVisibility(scroll);
        }
    }

    private void QueueInboxViewportMentionCheck()
    {
        if (_closed || _inboxViewportMentionCheckPending) return;
        _inboxViewportMentionCheckPending = true;
        _ = Dispatcher.InvokeAsync(() =>
        {
            _inboxViewportMentionCheckPending = false;
            if (_closed || IsModelMonitorOpen || !InboxPanel.InboxMessagesList.IsVisible ||
                _chatViewModel is not { IsInboxMode: true, IsInboxForeground: true } viewModel ||
                FindInboxScrollViewer() is not { } scroll ||
                scroll.Template?.FindName("PART_ScrollContentPresenter", scroll) is not ScrollContentPresenter viewport)
                return;

            var anchor = viewModel.IsInboxMessageContext ? viewModel.InboxContextMentionAnchor : null;
            if (viewModel.IsInboxMessageContext && anchor is null) return;
            var visible = GetInboxRowsInViewport(viewport, viewport, new Rect(viewport.RenderSize));
            viewModel.ResolveVisibleInboxMentions(visible.Where(row => anchor is null || ReferenceEquals(row, anchor)).ToArray());
        }, DispatcherPriority.Background);
    }

    private IEnumerable<InboxMessageViewModel> GetInboxRowsInViewport(DependencyObject parent,
        ScrollContentPresenter viewport, Rect viewportBounds)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is not ListBoxItem item)
            {
                foreach (var row in GetInboxRowsInViewport(child, viewport, viewportBounds)) yield return row;
                continue;
            }
            if (!item.IsVisible || item.DataContext is not InboxMessageViewModel message ||
                !ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(item), InboxPanel.InboxMessagesList)) continue;
            var intersection = Rect.Intersect(viewportBounds,
                item.TransformToAncestor(viewport).TransformBounds(new Rect(item.RenderSize)));
            if (!intersection.IsEmpty && intersection.Height > 0 && intersection.Width > 0) yield return message;
        }
    }

    private ScrollViewer? FindInboxScrollViewer()
    {
        return FindDescendantScrollViewer(InboxPanel.InboxMessagesList);

        static ScrollViewer? FindDescendantScrollViewer(DependencyObject root)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            {
                var child = VisualTreeHelper.GetChild(root, index);
                if (child is ScrollViewer viewer) return viewer;
                if (FindDescendantScrollViewer(child) is { } nested) return nested;
            }
            return null;
        }
    }
}
