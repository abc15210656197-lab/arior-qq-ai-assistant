using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    internal sealed record ActivityThreadView(string Id, string Title, string AnchorItemId, string? AnchorVersionKey,
        IReadOnlyList<ActivityThreadCard> Cards, IReadOnlyList<ActivityThreadQuestion> Questions);

    internal sealed record ActivityThreadCard(AcademicDrawerRow Current, IReadOnlyList<RelatedMessage> AdditionalEvidence);

    internal sealed record ActivityThreadQuestion(AcademicClarificationQuestion Question, RelatedMessage Evidence);

    private sealed record ActivityThreadNavigation(DrawerPage Page, bool ShowWeek, bool ShowProcessedClarifications,
        string? ExpandedItemId, string ItemId, string? VersionKey, double? ScrollOffset, double? AnchorY, bool WasUpdateHistoryOpen);

    private ActivityThreadNavigation? _activityThreadNavigation;
    private AcademicDrawerSnapshot? _activityThreadSnapshot;
    private RelatedIndex? _activityThreadLinkIndex;

    internal sealed partial class AcademicDrawerRow
    {
        public bool OpensActivityThreadHistory { get; init; }
        public bool IsActivityThreadSnapshot { get; init; }

        internal IReadOnlyList<AcademicCardVersion> VisibleActivityThreadVersions
        {
            init
            {
                _cardVersions = value;
                _updateHistory = value.Where(version => version.IsSupplement)
                    .Select(version => new AcademicCardUpdate(version)).ToArray();
            }
        }
    }

    internal DataTemplate ActivityThreadCardTemplate => (DataTemplate)ItemList.Resources["ChecklistItemTemplate"];

    private void OpenActivityThread_OnClick(object sender, RoutedEventArgs args)
    {
        if (_detached || _page == DrawerPage.ActivityThread || sender is not FrameworkElement button ||
            ActivityAddress(button.DataContext) is not { } address) return;
        var item = _snapshot.Workflow?.Items.FirstOrDefault(item => item.Id == address.ItemId);
        if (item is null || !CanOpenActivityItem(item) ||
            AcademicCardUpdates.ForItem(item).Count == 0 &&
            _linkIndex?.Items.GetValueOrDefault(item.Id)?.RelatedCards.Any(link => link.IsExplicitRelation) != true) return;

        var scroll = ActivityListScroll();
        var container = ItemsControl.ContainerFromElement(ItemList, button) as FrameworkElement;
        double? anchorY = scroll is null || container is null ? null : button.TranslatePoint(new Point(), scroll).Y;
        var wasUpdateHistoryOpen = container is not null && button.DataContext is AcademicDrawerRow row &&
            FindActivityHistory(container, row)?.FindName("HistoryExpander") is Expander { IsExpanded: true };
        _activityThreadNavigation = new(_page, _showWeek, _showProcessedClarifications, _calendarItemToExpand,
            address.ItemId, address.VersionKey, scroll?.VerticalOffset, anchorY, wasUpdateHistoryOpen);
        args.Handled = true;
        SelectPage(DrawerPage.ActivityThread);
    }

    private void CloseActivityThread_OnClick(object sender, RoutedEventArgs args)
    {
        if (_page != DrawerPage.ActivityThread) return;
        args.Handled = true;
        CloseActivityThread();
    }

    private void CloseActivityThread()
    {
        if (_activityThreadNavigation is not { } destination) return;
        ClearActivityThread();
        var navigation = ++_navigationRevision;
        _page = destination.Page;
        _showWeek = destination.ShowWeek;
        _showProcessedClarifications = destination.ShowProcessedClarifications;
        _calendarItemToExpand = destination.ExpandedItemId;
        SetActionError(null);
        ApplySnapshot(_snapshot);
        RevealSelectedPage();
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!_detached && navigation == _navigationRevision) RestoreActivityListPosition(destination, navigation);
        }, DispatcherPriority.Background);
    }

    private void ClearActivityThread()
    {
        if (_activityThreadNavigation is null) return;
        _activityThreadNavigation = null;
        _activityThreadSnapshot = null;
        _activityThreadLinkIndex = null;
        ActivityThreadPage.Visibility = Visibility.Collapsed;
        ActivityThreadPage.Clear();
    }

    private void RestoreActivityListPosition(ActivityThreadNavigation destination, long navigation, bool recheck = true)
    {
        if (ItemList.Visibility != Visibility.Visible || ActivityListScroll() is not { } scroll) return;
        var address = (destination.ItemId, destination.VersionKey);
        var entry = _rows.FirstOrDefault(row => ActivityAddress(row) == address) ??
            _rows.OfType<AcademicDrawerRow>().FirstOrDefault(row => row.PersistedItemId == destination.ItemId);
        if (entry is null)
        {
            if (destination.ScrollOffset is { } savedOffset) scroll.ScrollToVerticalOffset(savedOffset);
            return;
        }
        if (ItemList.ItemContainerGenerator.ContainerFromItem(entry) is not FrameworkElement && destination.ScrollOffset is { } offset)
        {
            scroll.ScrollToVerticalOffset(offset);
            ItemList.UpdateLayout();
        }
        if (ItemList.ItemContainerGenerator.ContainerFromItem(entry) is not FrameworkElement)
        {
            ItemList.ScrollIntoView(entry);
            ItemList.UpdateLayout();
        }
        if (ItemList.ItemContainerGenerator.ContainerFromItem(entry) is not FrameworkElement container) return;
        if (destination.WasUpdateHistoryOpen && entry is AcademicDrawerRow row &&
            FindActivityHistory(container, row)?.FindName("HistoryExpander") is Expander history)
            history.IsExpanded = true;

        if (FindActivityButton(container) is not { } opener) return;
        var actualY = opener.TranslatePoint(new Point(), scroll).Y;
        if (destination.AnchorY is { } savedY && Math.Abs(actualY - savedY) > 0.5)
        {
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + actualY - savedY);
            // Pixel virtualization can refine preceding row heights after positioning the opener.
            if (recheck)
            {
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (!_detached && navigation == _navigationRevision)
                        RestoreActivityListPosition(destination, navigation, recheck: false);
                }, DispatcherPriority.ContextIdle);
                return;
            }
            ItemList.UpdateLayout();
            if (!ReferenceEquals(ItemList.ItemContainerGenerator.ContainerFromItem(entry), container)) return;
            actualY = opener.TranslatePoint(new Point(), scroll).Y;
        }

        if (actualY < 0 || actualY + opener.ActualHeight > scroll.ViewportHeight + 1) return;
        // Focus the original action without asking the virtualized list to show the entire card.
        RequestBringIntoViewEventHandler suppressScroll = (_, args) => args.Handled = true;
        container.RequestBringIntoView += suppressScroll;
        try { opener.Focus(); }
        finally { container.RequestBringIntoView -= suppressScroll; }
    }

    private ScrollViewer? ActivityListScroll()
    {
        ItemList.ApplyTemplate();
        return ItemList.Template.FindName("PART_ScrollViewer", ItemList) as ScrollViewer;
    }

    private static Button? FindActivityButton(DependencyObject root)
    {
        if (root is Button { Name: "OpenActivityThreadButton" } button) return button;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindActivityButton(VisualTreeHelper.GetChild(root, index)) is { } child) return child;
        return null;
    }

    internal static AcademicCardUpdateHistory? FindActivityHistory(DependencyObject element, AcademicDrawerRow row)
    {
        if (element is AcademicCardUpdateHistory history && ReferenceEquals(history.DataContext, row)) return history;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
            if (FindActivityHistory(VisualTreeHelper.GetChild(element, index), row) is { } match) return match;
        return null;
    }

    private static (string ItemId, string? VersionKey)? ActivityAddress(object? entry) => entry switch
    {
        AcademicDrawerRow { IsActivityThreadCard: false } item => (item.PersistedItemId, item.LatestVersion?.Key),
        AcademicCardVersionRow version => (version.PersistedItemId, version.Version.Key),
        _ => null
    };

    private bool CanOpenActivityItem(AcademicItem item) =>
        CanNavigateRelatedItem(_snapshot, item) && (item.Sources.Count == 0 || item.Sources.Any(CanReadRelatedSource));

    internal AcademicDrawerRow? FindActivityOwner(AcademicCardVersionRow version) =>
        _rows.OfType<AcademicDrawerRow>().FirstOrDefault(row =>
            row.PersistedItemId == version.PersistedItemId && CanOpenActivityItem(row.VersionOwner));

    private void RefreshActivityThread()
    {
        if (_detached || _page != DrawerPage.ActivityThread || _activityThreadNavigation is not { } navigation) return;
        if (ReferenceEquals(_activityThreadSnapshot, _snapshot) && ReferenceEquals(_activityThreadLinkIndex, _linkIndex))
        {
            ActivityThreadPage.RefreshProgress();
            return;
        }
        _activityThreadSnapshot = _snapshot;
        _activityThreadLinkIndex = _linkIndex;
        ActivityThreadPage.Visibility = Visibility.Visible;
        ActivityThreadPage.Show(this, BuildActivityThreadView(navigation.ItemId, navigation.VersionKey));
    }

    private ActivityThreadView BuildActivityThreadView(string itemId, string? versionKey)
    {
        var items = (_snapshot.Workflow?.Items ?? []).Where(CanOpenActivityItem)
            .ToDictionary(item => item.Id, StringComparer.Ordinal);
        if (!items.ContainsKey(itemId))
            return new(itemId, "这件事暂不可见", itemId, versionKey, [], []);

        var rootId = ActivityRootId(itemId, items);
        var memberIds = new HashSet<string>(StringComparer.Ordinal) { rootId };
        var questionIds = new HashSet<string>(StringComparer.Ordinal);
        var remaining = new Queue<string>();
        remaining.Enqueue(rootId);
        while (remaining.TryDequeue(out var id))
        {
            foreach (var link in _linkIndex?.Items.GetValueOrDefault(id)?.RelatedCards ?? [])
            {
                if (!link.IsExplicitRelation) continue;
                if (link.IsClarification) questionIds.Add(link.Id);
                else if (items.ContainsKey(link.Id) && memberIds.Add(link.Id)) remaining.Enqueue(link.Id);
            }
        }

        var sorted = memberIds.Select(id => items[id]).OrderBy(item => item.Id != rootId)
            .ThenByDescending(DisplaySentTime).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
        var versions = sorted.ToDictionary(item => item.Id,
            item => AcademicCardUpdates.VersionsFor(item).Where(version =>
                version.Source is not { } source || CanReadRelatedSource(source)).ToArray(), StringComparer.Ordinal);
        var questions = VisibleClarifications(_snapshot).Where(question =>
                questionIds.Contains(question.Id) && CanReadRelatedSource(question.Source))
            .OrderByDescending(question => question.Source.SentAtUtc)
            .ThenBy(question => question.Id, StringComparer.Ordinal)
            .Select(question => new ActivityThreadQuestion(question,
                new("澄清来源", question.Quote, new(question.Source, question.Quote)))).ToArray();
        var shownMessages = sorted.Select(item => item.Sources.FirstOrDefault())
            .Concat(versions.Values.SelectMany(entries => entries.Select(version => version.Source)))
            .Concat(questions.Select(question => question.Question.Source)).OfType<AcademicSource>()
            .Select(RelatedMessageKey).ToHashSet();
        var cards = sorted.Select(item => new ActivityThreadCard(
            new(item, null, openDetails: true, unrelatedReason: _snapshot.UnrelatedReason(item), folder: InboxFolder(_snapshot, item))
            {
                IsActivityThreadCard = true,
                VisibleActivityThreadVersions = versions[item.Id],
                OpensActivityThreadHistory = item.Id == rootId || item.Id == itemId && versionKey is not null &&
                    versions[item.Id].Any(version => version.Key == versionKey && !version.IsLatest)
            },
            (_linkIndex?.Items.GetValueOrDefault(item.Id)?.EvidenceMessages ?? []).Where(message =>
                CanReadRelatedSource(message.Original.Source) && shownMessages.Add(RelatedMessageKey(message.Original.Source)))
            .ToArray())).ToArray();
        return new(rootId, AcademicItemTitle.Display(items[rootId]), itemId, versionKey, cards, questions);
    }

    private string ActivityRootId(string itemId, IReadOnlyDictionary<string, AcademicItem> items)
    {
        var lineage = new List<string>();
        var id = itemId;
        while (_linkIndex?.ParentIds.GetValueOrDefault(id) is { } parent && items.ContainsKey(parent))
        {
            lineage.Add(id);
            var cycleStart = lineage.IndexOf(parent);
            if (cycleStart >= 0)
                return lineage.Skip(cycleStart).Min(StringComparer.Ordinal)!;
            id = parent;
        }
        return id;
    }

    internal static AcademicDrawerRow? CreateActivityThreadVersionRow(AcademicDrawerRow current, AcademicCardVersion version,
        bool openDetails = true)
    {
        if (version.Value is not { } value || current.VersionOwner.IsUpdateHistoryRestricted) return null;
        var original = new AcademicItem(current.PersistedItemId, value with { ScheduleProposals = null },
            value.NeedsReview ? AcademicItemStatus.Review : AcademicItemStatus.Active,
            version.Source is { } source ? [source] : [], IsManual: version.Source is null && current.Item.IsManual);
        return new(original, null, openDetails: openDetails, folder: current.Folder)
        {
            IsActivityThreadCard = true,
            IsActivityThreadSnapshot = true,
            IsHistoricalActivity = !version.IsLatest,
            EvidenceHistoryOwner = current.VersionOwner,
            EvidenceVersion = version
        };
    }
}
