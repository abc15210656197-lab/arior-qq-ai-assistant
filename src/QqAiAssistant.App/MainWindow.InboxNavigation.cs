using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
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
                pageVersion != viewModel.InboxPageVersion || !InboxMessagesList.IsVisible || IsModelMonitorOpen) return;
            if (target is not null && viewModel.InboxTimelineMessages.Contains(target))
            {
                InboxMessagesList.ScrollIntoView(target);
                viewModel.ResolveVisibleInboxMentions([target]);
            }
            else if (target is null && fallbackGroupId is not null && viewModel.ActiveConversation?.GroupId == fallbackGroupId &&
                !viewModel.IsInboxMessageContext && viewModel.InboxTimelineMessages.LastOrDefault() is { } newest)
                ScrollInboxToBottom(newest);
        }, DispatcherPriority.Loaded);
    }

    private void InboxPreviousBatchMessage_OnClick(object sender, RoutedEventArgs args) => MoveInboxBatchAnchor(-1);
    private void InboxNextBatchMessage_OnClick(object sender, RoutedEventArgs args) => MoveInboxBatchAnchor(1);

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
            if (_closed || !ReferenceEquals(DataContext, viewModel) || !InboxMessagesList.IsVisible ||
                pageVersion != viewModel.InboxPageVersion) return;
            QueueInboxViewportMentionCheck();
            if (kind == InboxTimelineChangeKind.PrependOlder)
            {
                InboxMessagesList.UpdateLayout();
                if (FindInboxScrollViewer() is { } scroll && scroll.ExtentHeight > previousExtent + 1)
                {
                    var delta = scroll.ExtentHeight - previousExtent;
                    scroll.ScrollToVerticalOffset(previousOffset + delta);
                }
                else if (prependAnchor is { } anchor && viewModel.InboxTimelineMessages.Contains(anchor))
                {
                    InboxMessagesList.ScrollIntoView(anchor);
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
        InboxMessagesList.ScrollIntoView(newest);
        if (FindInboxScrollViewer() is { } scroll)
        {
            scroll.ScrollToEnd();
            UpdateInboxOlderBarVisibility(scroll);
        }
    }

    private void InboxMessagesList_OnScrollChanged(object sender, ScrollChangedEventArgs args)
    {
        if (args.OriginalSource is ScrollViewer viewer)
        {
            UpdateInboxOlderBarVisibility(viewer);
            QueueInboxViewportMentionCheck();
        }
    }

    private void QueueInboxViewportMentionCheck()
    {
        if (_closed || _inboxViewportMentionCheckPending) return;
        _inboxViewportMentionCheckPending = true;
        _ = Dispatcher.InvokeAsync(() =>
        {
            _inboxViewportMentionCheckPending = false;
            if (_closed || IsModelMonitorOpen || !InboxMessagesList.IsVisible ||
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
                !ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(item), InboxMessagesList)) continue;
            var intersection = Rect.Intersect(viewportBounds,
                item.TransformToAncestor(viewport).TransformBounds(new Rect(item.RenderSize)));
            if (!intersection.IsEmpty && intersection.Height > 0 && intersection.Width > 0) yield return message;
        }
    }

    private void UpdateInboxOlderBarVisibility(ScrollViewer scroll)
    {
        // Only show the floating "查看更早消息" pill when scrolled to the very top so it never blocks message reading
        // and the ScrollEdgeFade hugs the header border directly.
        var atTop = scroll.VerticalOffset <= 24;
        InboxOlderBar.Visibility = atTop ? Visibility.Visible : Visibility.Collapsed;
    }

    private ScrollViewer? FindInboxScrollViewer()
    {
        return FindDescendantScrollViewer(InboxMessagesList);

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

    private void InboxReplyQuote_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: InboxMessageViewModel { ReplyQuote.ReferencedMessageId: { } targetId } } ||
            _chatViewModel is not { } viewModel) return;
        var quoted = viewModel.InboxTimelineMessages.FirstOrDefault(item => item.MessageId == targetId);
        if (quoted is null) return;
        InboxMessagesList.ScrollIntoView(quoted);
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!_closed && InboxMessagesList.ItemContainerGenerator.ContainerFromItem(quoted) is FrameworkElement container)
                MotionReveal.Play(container, offsetY: 0, offsetX: 0, durationMs: 240);
        }, DispatcherPriority.Loaded);
    }

    private void InboxLinkCard_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: InboxLinkCardViewModel card })
            LinkDisplayFormatter.OpenSafeWebUri(card.Uri);
    }

    private void InboxFileUseForAi_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: InboxFileCardViewModel file } ||
            DataContext is not MainWindowViewModel viewModel) return;
        _ = PrepareInboxAttachmentAsync(viewModel, file.Option);
    }

    private async Task PrepareInboxAttachmentAsync(MainWindowViewModel viewModel, InboxAttachmentOption option)
    {
        try
        {
            var before = viewModel.AttachedDocuments.Count;
            await viewModel.PrepareQqAttachmentAsync(option);
            if (viewModel.AttachedDocuments.Count > before) viewModel.ShowAiCommand.Execute(null);
        }
        catch { /* AttachmentStatus surfaces errors inline without crashing WPF. */ }
    }

    private void InboxCopyMessage_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: InboxMessageViewModel row } ||
            string.IsNullOrEmpty(row.CopyableText)) return;
        try { Clipboard.SetText(row.CopyableText); }
        catch (ExternalException) { }
    }
}
