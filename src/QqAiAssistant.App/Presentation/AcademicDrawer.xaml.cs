using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer : UserControl
{
    private static readonly AcademicDrawerSnapshot LoadingSnapshot = new(null, [], "正在读取学业事项…", false);
    private readonly IAcademicDrawerSource _source;
    private readonly ClientPreferences? _preferences;
    private bool _showTimetable;
    private bool _savingTimetableVisibility;
    private readonly DispatcherTimer _clock;
    private AcademicDrawerSnapshot _snapshot;
    private AcademicItem? _editingItem;
    private readonly ObservableCollection<object> _rows = [];
    private readonly ObservableCollection<AcademicDrawerRow> _heldWeekRows = [];
    private readonly ObservableCollection<AcademicDrawerDay> _weekDays = [];
    private AcademicDrawerWeek? _weekLayout;
    private WeakReference<Control>? _weekDetailsAnchor;
    private DrawerPage _page;
    private long _navigationRevision;
    private bool _showWeek;
    private DateOnly? _weekStart;
    private string? _calendarItemToExpand;
    private bool _viewInitialized;
    private bool _busy;
    private bool _detached;
    private int _refreshQueued;
    private int _sourceChangeGeneration;
    private int _observedChangeGeneration;
    private int _snapshotRevision;
    private int _requiredSnapshotRevision;
    private TaskCompletionSource<bool>? _folderSaveSnapshot;
    private bool _snapshotReadPending;
    private bool _lastSnapshotReadFailed;
    private Task _snapshotRefreshTask = Task.CompletedTask;
    private static readonly Regex RoutineClassTitle = new(
        @"^(?:按课表(?:正常)?上课|照常上课|正常上课|常规上课|上课|日常授课|常规课|(?:[^，。；、：\r\n]{1,24})?(?:照常|正常|常规)上课)[。！! ]*$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex SpecialClassNotice = new(
        "调课|停课|取消|补课|改期|更改|改到|改在|改为|换教室|变更|调整|顺延|提前|线上|腾讯会议|考试|测验|考核|截止|交作业|提交|答疑|辅导|讲座|额外|加课|临时|彩排|必须|必带",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal AcademicDrawer(IAcademicDrawerSource source, ClientPreferences? preferences = null, bool chatWindowOnly = false,
        bool readInitialSnapshotInBackground = false)
    {
        _source = source;
        _preferences = chatWindowOnly ? null : preferences;
        _showTimetable = preferences?.ShowTimetable ?? true;
        _snapshot = readInitialSnapshotInBackground ? LoadingSnapshot : source.GetScheduleSnapshot();
        InitializeComponent();
        if (chatWindowOnly) AcademicSettingsButton.Visibility = Visibility.Collapsed;
        WeekCalendar.SizeChanged += WeekCalendar_OnSizeChanged;
        AcademicSidebarStage.SizeChanged += AcademicSidebarStage_OnSizeChanged;
        ItemList.ItemsSource = _rows;
        ItemList.ItemTemplateSelector = new ConfirmationTemplateSelector(
            (DataTemplate)ItemList.Resources["ChecklistItemTemplate"],
            (DataTemplate)ItemList.Resources["ChecklistClarificationTemplate"],
            (DataTemplate)ItemList.Resources["ChecklistProposalTemplate"],
            (DataTemplate)ItemList.Resources["ChecklistProposalGroupTemplate"],
            (DataTemplate)ItemList.Resources["ScheduleNoticeTemplate"],
            (DataTemplate)ItemList.Resources["ChecklistHistoricalActivityTemplate"]);
        HeldWeekTray.ItemsSource = _heldWeekRows;
        LedgerList.ItemsSource = _ledgerRuns;
        LedgerFragmentsList.ItemsSource = _ledgerFragments;
        LedgerHeroMessageList.ItemsSource = _ledgerHeroMessages;
        DrawerRoot.Children.Clear();
        Content = RightChecklistSurface;
        _clock = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(1) };
        _clock.Tick += (_, _) =>
        {
            _clock.Stop();
            if (!_dialogMoving) ApplySnapshot(_snapshot);
            if (_lastSnapshotReadFailed || Volatile.Read(ref _sourceChangeGeneration) != _observedChangeGeneration)
                QueueSnapshotRefresh(backgroundUpdate: true);
            RestartClock();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                ApplySnapshot(_snapshot);
                RestartClock();
                QueueSnapshotRefresh();
            }
            else
            {
                _navigationRevision++;
                _clock.Stop();
                StopLedgerTick();
                HideDialog();
                ResetWeekSidebarSweep();
            }
        };
        _source.Changed += OnSourceChanged;
        ApplySnapshot(_snapshot);
        if (readInitialSnapshotInBackground) QueueSnapshotRefresh();
    }

    internal event Action? CloseRequested;
    internal event Action? AcademicSettingsRequested;
    internal event Action? TimetableVisibilityChanged;
    internal bool ShowTimetable => _showTimetable;

    internal FrameworkElement SidebarContent => AcademicSidebarVisual;

    internal void FocusCloseButton() => CloseDrawerButton.Focus();

    private void RestartClock()
    {
        if (_detached || !IsVisible) return;
        _clock.Interval = AcademicScheduleClock.UntilNextMinute(DateTimeOffset.UtcNow);
        _clock.Start();
    }

    private string? _pendingFocusItemId;

    internal void FocusItem(string itemId)
    {
        if (_detached || string.IsNullOrWhiteSpace(itemId)) return;
        var item = _snapshot.Workflow?.Items.FirstOrDefault(candidate => candidate.Id == itemId);
        if (item is null)
        {
            _pendingFocusItemId = itemId;
            QueueSnapshotRefresh();
            return;
        }
        _pendingFocusItemId = null;
        var page = InboxFolder(_snapshot, item) switch
        {
            AcademicItemDisposition.Held => DrawerPage.Held,
            AcademicItemDisposition.Read => DrawerPage.Read,
            AcademicItemDisposition.Unrelated => DrawerPage.Unrelated,
            _ => DrawerPage.Agenda
        };
        if (IsDrawerDialogOpen) HideDialog();
        _showWeek = false;
        SelectPage(page, expandItemId: item.Id);
        if (_rows.OfType<AcademicDrawerRow>().FirstOrDefault(candidate => candidate.PersistedItemId == item.Id) is { } row)
            ItemList.ScrollIntoView(row);
    }

    internal void Detach()
    {
        _detached = true;
        CloseCardPopup();
        ClearActivityThread();
        _pendingFocusItemId = null;
        _folderSaveSnapshot?.TrySetResult(false);
        _folderSaveSnapshot = null;
        HideDialog();
        ResetWeekSidebarSweep();
        _clock.Stop();
        StopLedgerTick();
        _source.Changed -= OnSourceChanged;
    }

    private void OnSourceChanged()
    {
        Interlocked.Increment(ref _sourceChangeGeneration);
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            if (!_detached && IsVisible && Volatile.Read(ref _sourceChangeGeneration) != _observedChangeGeneration)
                QueueSnapshotRefresh(backgroundUpdate: true);
        }, DispatcherPriority.Background);
    }

    internal void ShowPreparedSnapshot()
    {
        // A prepared drawer may have been hidden across an item's end time or midnight.
        // Reapply the clock filter before showing it, then fetch the latest source state.
        ApplySnapshot(_snapshot);
        QueueSnapshotRefresh();
    }

    /// <summary>The latest off-thread snapshot read; completes once it was applied, deferred or dropped.</summary>
    internal Task SnapshotRefreshTask => _snapshotRefreshTask;

    private Task<bool> ReadAfterFolderSaveAsync()
    {
        var completion = _folderSaveSnapshot ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        QueueSnapshotRefresh();
        return completion.Task;
    }

    private void QueueSnapshotRefresh(bool backgroundUpdate = false)
    {
        if (_detached) return;
        _snapshotRevision++;
        // A completed write requires a read started after the commit. Routine progress
        // notifications request a follow-up, but must not starve the current result.
        if (!backgroundUpdate) Volatile.Write(ref _requiredSnapshotRevision, _snapshotRevision);
        if (_snapshotReadPending) return;
        _snapshotRefreshTask = ReadSnapshotAsync();
    }

    private async Task ReadSnapshotAsync()
    {
        _snapshotReadPending = true;
        try
        {
            int revision;
            do
            {
                revision = _snapshotRevision;
                _observedChangeGeneration = Volatile.Read(ref _sourceChangeGeneration);
                Func<AcademicDrawerSnapshot> read = _page == DrawerPage.GroupBackgrounds
                    ? _source.GetSnapshot : _source.GetScheduleSnapshot;
                var currentRevision = revision;
                var snapshot = await new OffDispatcherRead<AcademicDrawerSnapshot>(read, Dispatcher,
                    () => Volatile.Read(ref _requiredSnapshotRevision) >= currentRevision
                        ? DispatcherPriority.Normal : DispatcherPriority.Background);
                if (_detached) return;
                if (revision < Volatile.Read(ref _requiredSnapshotRevision)) continue;
                // A failed read keeps the last usable snapshot. The next change or clock tick retries.
                if (snapshot is null)
                {
                    _lastSnapshotReadFailed = true;
                    return;
                }
                _lastSnapshotReadFailed = false;
                if (_dialogMoving)
                {
                    // Applied after the dialog motion settles; rebuilding the page now would cost frames.
                    _snapshotDeferred = true;
                    return;
                }
                _committedFolderDepartures.Clear();
                _committedProposalResolutions.Clear();
                ApplySnapshot(snapshot);
                _folderSaveSnapshot?.TrySetResult(true);
                _folderSaveSnapshot = null;
            }
            while (revision != _snapshotRevision);
        }
        catch (Exception)
        {
            _lastSnapshotReadFailed = true;
            /* Keep the last usable snapshot. The next change or clock tick retries. */
        }
        finally
        {
            _snapshotReadPending = false;
            if (!_snapshotDeferred)
            {
                _folderSaveSnapshot?.TrySetResult(false);
                _folderSaveSnapshot = null;
            }
        }
    }

    // GetSnapshot waits on the workflow lock that background readers hold for seconds. On the UI thread that wait
    // froze the whole window, so a refresh shows the held snapshot at once and reads the fresh one off the thread.
    // The revision bump inside QueueSnapshotRefresh discards any read that started before this request.
    private void Refresh()
    {
        if (_detached) return;
        ApplySnapshot(_snapshot);
        QueueSnapshotRefresh();
    }

    // Callers read _snapshot right after an action (profile form, restored item, placed week), so wait for the fresh one.
    private Task RefreshAndWaitAsync()
    {
        Refresh();
        return _snapshotRefreshTask;
    }

    private void ApplySnapshot(AcademicDrawerSnapshot snapshot)
    {
        _snapshot = snapshot;
        ApplyCardMigrationProgress(snapshot);
        var workflow = _snapshot.Workflow;
        var previewVisible = workflow is { EnabledAtUtc: not null, PreviewConfirmed: false } &&
            _snapshot.EligibleGroups.Any(group => workflow.GroupIds.Contains(group.Id, StringComparer.Ordinal));
        if (!_viewInitialized && IsVisible && !ReferenceEquals(snapshot, LoadingSnapshot))
        {
            _viewInitialized = true;
            _page = previewVisible ? DrawerPage.Preview : DrawerPage.Agenda;
        }
        if (!previewVisible && _page == DrawerPage.Preview) _page = DrawerPage.Agenda;
        var items = workflow?.Items ?? [];
        var (today, time) = AcademicScheduleClock.BeijingNow(DateTimeOffset.UtcNow);
        var counts = items.ToLookup(item => InboxFolder(snapshot, item));
        var proposals = PendingProposalRows(items);
        var scheduleNotices = PendingScheduleNotices(items).ToArray();
        var pendingRows = counts[AcademicItemDisposition.Pending]
            .Select(item => new AcademicDrawerRow(item, null))
            .ToArray();
        var review = MergePendingTimelineRows(pendingRows, proposals).Count() + scheduleNotices.Length +
            VisibleClarifications(snapshot).Count(question => question.Status == AcademicClarificationStatus.Pending);
        var unrelated = counts[AcademicItemDisposition.Unrelated].Count();
        var held = counts[AcademicItemDisposition.Held].Count(IsHeldFolderItem);
        var read = counts[AcademicItemDisposition.Read].Count();
        var failed = _snapshot.PreviewFailures;
        WorkflowStatus.Text = _snapshot.StatusText +
            (failed > 0 ? $" · {failed} 条预览消息待重试" : "");

        AddItemButton.IsEnabled = !_busy && workflow is not null;
        ItemList.IsEnabled = !_busy;
        WeekCalendar.IsEnabled = !_busy;
        RefreshTimetableVisibilityButton();

        var agenda = _page == DrawerPage.Agenda;
        var calendar = agenda && _showWeek;
        SetFolderTab(AllAgendaTab, ReviewBadge, ReviewCount, "待确认", review, agenda && !calendar);
        PreviewTab.IsChecked = _page == DrawerPage.Preview;
        PreviewTab.Visibility = Visible(previewVisible);
        SetFolderTab(UnrelatedTab, UnrelatedBadge, UnrelatedCount, "与我无关", unrelated, _page == DrawerPage.Unrelated);
        SetFolderTab(HeldTab, HeldBadge, HeldCount, "挂起", held, _page == DrawerPage.Held);
        SetFolderTab(ReadTab, ReadBadge, ReadCount, "已读", read, _page == DrawerPage.Read);
        var ledgerTotal = _snapshot.ProcessingLedger?.Count ?? 0;
        var ledgerSummarizing = Math.Max(
            _snapshot.ProcessingLiveState?.PendingCount ?? workflow?.Pending ?? 0,
            _snapshot.ProcessingLiveState?.QuietWaitingGroups?.Sum(group => group.MessageCount) ?? 0);
        SetFolderTab(LedgerTab, LedgerBadge, LedgerCount, "整理流水", ledgerSummarizing, _page == DrawerPage.Ledger, unit: "条");
        AgendaViewSwitch.Visibility = Visible(agenda || _page is DrawerPage.Held or DrawerPage.Unrelated or DrawerPage.Read);
        TimelineViewButton.IsChecked = agenda && !calendar;
        WeeklyViewButton.IsChecked = calendar;
        ConfirmationFilters.Visibility = Visible(agenda && !calendar);
        PendingConfirmationsButton.IsChecked = !_showProcessedClarifications;
        ClarificationHistoryButton.IsChecked = _showProcessedClarifications;
        var profile = _page == DrawerPage.Profile;
        var groupBackgrounds = _page == DrawerPage.GroupBackgrounds;
        var ledger = _page == DrawerPage.Ledger;
        var activity = _page == DrawerPage.ActivityThread;
        TimelineDateHeading.Visibility = Visible(!calendar && !profile && !groupBackgrounds && !ledger && !activity);
        ChecklistHeading.Text = _page switch
        {
            DrawerPage.ActivityThread => "整件事",
            DrawerPage.Profile => "学业档案",
            DrawerPage.GroupBackgrounds => "群聊背景",
            DrawerPage.Ledger => $"整理流水 · {ledgerTotal} 批",
            DrawerPage.Unrelated => $"与我无关 · {unrelated} 项",
            DrawerPage.Held => $"挂起 · {held} 项",
            DrawerPage.Read => $"已读 · {read} 项",
            DrawerPage.Preview => "首次导入预览",
            _ => calendar ? "学业周历" : $"待确认 · {review} 项"
        };
        WeekNavigation.Visibility = WeekCalendar.Visibility = Visible(calendar);
        ProfilePage.Visibility = Visible(profile);
        GroupBackgroundPage.Visibility = Visible(groupBackgrounds);
        LedgerPage.Visibility = Visible(ledger);
        RefreshProfileAvailability();
        RefreshGroupBackgroundAvailability();
        if (ledger) RefreshLedgerView();
        else StopLedgerTick();
        SynchronizeClarificationRows(_clarificationRows, _clarificationEditors, _snapshot, _showProcessedClarifications);
        RefreshPreview(workflow, failed, today, time);
        RefreshRows(items, today, time, proposals, scheduleNotices);
        if (activity)
        {
            RefreshLinkedCards(snapshot);
            RefreshActivityThread();
        }
        SetWeekSidebarOpen(calendar, animate: _viewInitialized && IsVisible);
        QueueDialogBackdropRefresh();
        if (_pendingFocusItemId is { } pendingFocusId &&
            items.Any(candidate => candidate.Id == pendingFocusId))
        {
            _pendingFocusItemId = null;
            FocusItem(pendingFocusId);
        }
    }

    private void RefreshPreview(AcademicWorkflowSnapshot? workflow, int failed, DateOnly today, TimeOnly time)
    {
        PreviewBanner.Visibility = Visible(_page == DrawerPage.Preview);
        if (_page != DrawerPage.Preview || workflow is null) return;
        var count = workflow.Items.Count(item => IsCurrentPreviewItem(item, today, time));
        var separated = workflow.Items.Count(item => IsCurrentPreviewItem(item, today, time) && _snapshot.UnrelatedReason(item) is not null);
        var ready = workflow.PreviewSeeded && workflow.PreviewPending == 0 && failed == 0;
        PreviewDescription.Text = ready
            ? $"近 7 天预览 · {count} 项。导入后会进入「待确认」或「与我无关」。"
            : $"正在整理近 7 天 · 已提取 {count} 项，{workflow.PreviewPending} 条待处理。";
        if (separated > 0) PreviewDescription.Text += $" 其中 {separated} 项可在「与我无关」查看。";
        ImportButton.Content = count > 0 ? "确认导入" : "完成首次整理";
        ImportButton.IsEnabled = !_busy && ready;
    }

    private void RefreshRows(IReadOnlyList<AcademicItem> items, DateOnly today, TimeOnly time,
        ProposalRow[]? proposals = null, ScheduleNoticeRow[]? scheduleNotices = null)
    {
        if (_page == DrawerPage.ActivityThread)
        {
            ItemList.Visibility = Visibility.Hidden;
            EmptyItems.Visibility = Visibility.Collapsed;
            return;
        }
        if (_page is DrawerPage.Profile or DrawerPage.GroupBackgrounds or DrawerPage.Ledger)
        {
            ItemList.Visibility = EmptyItems.Visibility = Visibility.Collapsed;
            return;
        }
        if (_page == DrawerPage.Agenda && _showWeek)
        {
            ItemList.Visibility = EmptyItems.Visibility = Visibility.Collapsed;
            RefreshWeek(PlacedCalendarItems(_snapshot).ToArray(), today, time, HeldWeekRows(items));
            return;
        }
        proposals ??= PendingProposalRows(items);
        var rows = _page == DrawerPage.Agenda && _showProcessedClarifications
            ? _clarificationRows.Cast<object>().ToArray()
            : _page == DrawerPage.Agenda
                ? MergePendingTimelineRows(BuildFolderRows(items, today, time), proposals, _clarificationRows,
                    scheduleNotices ?? PendingScheduleNotices(items)).ToArray()
                : BuildFolderRows(items, today, time);
        if (_page != DrawerPage.Preview) rows = OrderByLatestUpdate(rows);
        ReconcileRows(_rows, rows,
            row => row switch
            {
                AcademicDrawerRow item => item.Item.Id,
                AcademicCardVersionRow version => version.Key,
                ProposalRow proposal => proposal.Key,
                ProposalGroupRow group => group.Key,
                ScheduleNoticeRow notice => (notice.ItemId, notice.Key, notice.IsCancellation, notice.IsUserSchedule),
                _ => row
            },
            (left, right) => (left, right) switch
            {
                (ProposalRow p, ProposalRow q) => p.SameContent(q),
                (ProposalGroupRow p, ProposalGroupRow q) => p.SameContent(q),
                (AcademicDrawerRow a, AcademicDrawerRow b) => a.SameContent(b),
                (AcademicCardVersionRow a, AcademicCardVersionRow b) => a.SameContent(b),
                (ScheduleNoticeRow a, ScheduleNoticeRow b) => a == b,
                _ => ReferenceEquals(left, right)
            });
        RefreshLinkedCards(_snapshot);
        ItemList.Visibility = Visible(rows.Length > 0);
        EmptyItems.Visibility = Visible(rows.Length == 0);
        EmptyItems.Text = _page switch
        {
            DrawerPage.Preview => "当前没有仍需处理的预览事项。",
            DrawerPage.Unrelated => "目前没有移到这里的通知。",
            DrawerPage.Held => "暂无挂起事项。",
            DrawerPage.Read => "暂无已读事项。",
            _ => _showProcessedClarifications ? "暂无补充记录。" : "暂无待确认事项。"
        };
    }

    internal static void ReconcileRows<T, TKey>(ObservableCollection<T> current, IReadOnlyList<T> next,
        Func<T, TKey> key, Func<T, T, bool> sameContent) where TKey : notnull
    {
        // Row keys are unique within each view. After removing obsolete rows, an ordinary
        // review action leaves the survivors in place and needs only a single forward pass.
        var newKeys = next.Select(key).ToHashSet();
        for (var index = current.Count - 1; index >= 0; index--)
            if (!newKeys.Remove(key(current[index]))) current.RemoveAt(index);
        for (var index = 0; index < next.Count; index++)
        {
            var id = key(next[index]);
            if (newKeys.Contains(id)) current.Insert(index, next[index]);
            else
            {
                var existing = index;
                while (!EqualityComparer<TKey>.Default.Equals(key(current[existing]), id)) existing++;
                if (existing != index) current.Move(existing, index);
                if (!sameContent(current[index], next[index])) current[index] = next[index];
            }
        }
    }

    private void RefreshWeek(IReadOnlyList<AcademicItem> agenda, DateOnly today, TimeOnly now, AcademicDrawerRow[] tray)
    {
        var start = _weekStart ?? StartOfWeek(today);
        var end = DateOnly.FromDayNumber(Math.Min(start.DayNumber + 6, DateOnly.MaxValue.DayNumber));
        _weekLaneLimit = WeekLaneLimit(WeekCalendar.ActualWidth);
        var week = BuildWeekLayout(start, today, now, agenda, _showTimetable, _weekLaneLimit) with { HasDropCandidates = tray.Length > 0 };
        HeldWeekTrayCount.Text = $"{tray.Length} 项";
        HeldWeekTrayCountBadge.Visibility = Visible(tray.Length > 0);
        HeldWeekEmptyHint.Visibility = Visible(tray.Length == 0);
        ReconcileRows(_heldWeekRows, tray, row => row.Item.Id,
            (left, right) => left.SameContent(right));
        ReconcileRows(_weekDays, week.Days, day => day.Date,
            (left, right) => left.SameContent(right));
        if (_weekLayout is null || !_weekLayout.HasSameFrame(week))
        {
            _weekLayout = week with { Days = _weekDays };
            WeekCalendar.DataContext = _weekLayout;
        }
        if (_weekDetailsOpen && WeekDetailsForm.DataContext is AcademicDrawerRow shown)
        {
            var current = _weekDays.SelectMany(day => day.Items).Concat(_heldWeekRows)
                .FirstOrDefault(row => row.Item.Id == shown.Item.Id);
            if (current is null && !_busy) CloseWeekDetails();
            else if (current is not null && !shown.SameContent(current)) WeekDetailsForm.DataContext = current;
        }
        WeekLabel.Text = start.ToString("yyyy.MM.dd", CultureInfo.InvariantCulture) + " – " +
            end.ToString(start.Year == end.Year ? "MM.dd" : "yyyy.MM.dd", CultureInfo.InvariantCulture);
        var timelineOnly = agenda.Where(item => IsCurrentAgendaItem(item, today, now) && !CanProjectInCalendar(item)).ToArray();
        var pendingChanges = timelineOnly.Count(IsPendingScheduleChange);
        var timingOnly = timelineOnly.Where(item => !IsPendingScheduleChange(item)).ToArray();
        var undated = timingOnly.Count(item => item.Value.Date is null && item.Value.DateOptions is null);
        var multiDate = timingOnly.Count(item => item.Value.DateOptions is not null);
        var untimed = timingOnly.Length - undated - multiDate;
        UndatedHint.Text = string.Join(" · ", new[] { undated > 0 ? $"{undated} 项日期待定" : null,
            multiDate > 0 ? $"{multiDate} 项有多个日期" : null,
            untimed > 0 ? $"{untimed} 项时间待定" : null,
            pendingChanges > 0 ? $"{pendingChanges} 项变更待确认" : null,
            timelineOnly.Length > 0 ? "在时间线查看" : null }.OfType<string>());
    }

    private void SelectPage(DrawerPage page, bool showWeek = false, string? expandItemId = null)
    {
        // External navigation can select a page before the drawer first becomes visible.
        // Preserve that explicit destination instead of applying the default agenda on show.
        _navigationRevision++;
        if (page != DrawerPage.ActivityThread) ClearActivityThread();
        _viewInitialized = true;
        _page = page;
        _showWeek = showWeek;
        _showProcessedClarifications = false;
        _calendarItemToExpand = expandItemId;
        SetActionError(null);
        ApplySnapshot(_snapshot);
        if (page == DrawerPage.GroupBackgrounds) QueueSnapshotRefresh();
        RevealSelectedPage();
    }

    private void AllAgendaTab_OnClick(object sender, RoutedEventArgs args) => SelectPage(DrawerPage.Agenda);
    private void PreviewTab_OnClick(object sender, RoutedEventArgs args) => SelectPage(DrawerPage.Preview);
    private void UnrelatedTab_OnClick(object sender, RoutedEventArgs args) => SelectPage(DrawerPage.Unrelated);
    private void TimelineView_OnClick(object sender, RoutedEventArgs args) => SelectPage(DrawerPage.Agenda);
    private void WeeklyView_OnClick(object sender, RoutedEventArgs args) => SelectPage(DrawerPage.Agenda, showWeek: true);
    private void AcademicSettings_OnClick(object sender, RoutedEventArgs args) => AcademicSettingsRequested?.Invoke();

    internal void SelectPendingImportPreview() => _ = SelectPendingImportPreviewAsync();

    private async Task SelectPendingImportPreviewAsync()
    {
        try
        {
            // The newly authorized groups are only in the fresh snapshot.
            await RefreshAndWaitAsync();
            if (_detached) return;
            if (_snapshot.Workflow is { PreviewConfirmed: false } workflow &&
                _snapshot.EligibleGroups.Any(group => workflow.GroupIds.Contains(group.Id, StringComparer.Ordinal)))
                SelectPage(DrawerPage.Preview);
        }
        catch (Exception) { /* The drawer keeps its current page; the preview tab still offers the import. */ }
    }

    private async void TimetableVisibility_OnClick(object sender, RoutedEventArgs args)
    {
        if (_busy || _savingTimetableVisibility || _detached) return;
        var show = !_showTimetable;
        _savingTimetableVisibility = true;
        RefreshTimetableVisibilityButton();
        SetActionError(null);
        try
        {
            if (_preferences is { } preferences) await Task.Run(() => preferences.SaveShowTimetable(show));
            _showTimetable = show;
            if (_detached) return;
            // This local display preference does not change the workflow. The general RunAsync
            // path disables every sidebar action and visibly dims its gold text while saving.
            var (today, time) = AcademicScheduleClock.BeijingNow(DateTimeOffset.UtcNow);
            var items = _snapshot.Workflow?.Items ?? [];
            if (_page == DrawerPage.Agenda && _showWeek)
                RefreshWeek(PlacedCalendarItems(_snapshot).ToArray(), today, time, HeldWeekRows(items));
            TimetableVisibilityChanged?.Invoke();
        }
        catch (Exception) { if (!_detached) SetActionError("课表显示设置未能保存，请重试。"); }
        finally
        {
            _savingTimetableVisibility = false;
            if (!_detached) RefreshTimetableVisibilityButton();
        }
    }

    private void RefreshTimetableVisibilityButton()
    {
        TimetableVisibilityButton.IsEnabled = !_busy && !_savingTimetableVisibility;
        TimetableVisibilityButton.Content = _showTimetable ? "隐藏课表" : "显示课表";
        TimetableVisibilityButton.ToolTip = _showTimetable ? "隐藏课表，保留已导入的课程" : "显示已导入的长期课表";
    }

    private void PreviousWeek_OnClick(object sender, RoutedEventArgs args) => MoveWeek(-7);
    private void NextWeek_OnClick(object sender, RoutedEventArgs args) => MoveWeek(7);
    private void CurrentWeek_OnClick(object sender, RoutedEventArgs args)
    {
        _weekStart = null;
        ApplySnapshot(_snapshot);
    }

    private void MoveWeek(int days)
    {
        var start = _weekStart ?? StartOfWeek(AcademicScheduleClock.BeijingNow(DateTimeOffset.UtcNow).Today);
        var nextDayNumber = start.DayNumber + days;
        if (nextDayNumber < DateOnly.MinValue.DayNumber || nextDayNumber > DateOnly.MaxValue.DayNumber) return;
        _weekStart = DateOnly.FromDayNumber(nextDayNumber);
        ApplySnapshot(_snapshot);
    }

    private void CalendarItem_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: AcademicDrawerRow { OpensInTimeline: true } row }) return;
        if (IsDrawerDialogOpen) HideDialog();
        SelectPage(DrawerPage.Held, expandItemId: row.PersistedItemId);
        if (_rows.OfType<AcademicDrawerRow>().FirstOrDefault(candidate => candidate.Item.Id == row.PersistedItemId) is { } timelineRow)
            ItemList.ScrollIntoView(timelineRow);
    }

    private void WeekItemDetails_OnClick(object sender, RoutedEventArgs args)
    {
        _weekCardDragStart = null;
        if (_activeWeekDrag is not null) return;
        if (sender is Control { DataContext: AcademicDrawerRow row } control)
            OpenWeekDetails(row, control);
    }

    private void OpenWeekDetails(AcademicDrawerRow row, Control control)
    {
        if (_busy || IsDrawerDialogOpen) return;
        _weekDetailsAnchor = new(control);
        WeekDetailsForm.DataContext = row;
        ShowDialog(WeekDetailsForm, WeekDetailsCloseButton);
        _ = LoadWeekDetailPicturesAsync(row);
    }

    private void CloseWeekDetails_OnClick(object sender, RoutedEventArgs args)
    {
        if (!_busy) CloseWeekDetails();
    }

    private async void Import_OnClick(object sender, RoutedEventArgs args)
    {
        if (await RunAsync(_source.ImportPreviewAsync, "预览尚未导入，请稍后重试。"))
            SelectPage(DrawerPage.Agenda);
    }

    private void AddItem_OnClick(object sender, RoutedEventArgs args) => ShowEditor(null, AddItemButton);

    private void EditItem_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is Control { DataContext: AcademicDrawerRow { CanEdit: true } row } control)
        {
            var anchor = control is MenuItem menuItem &&
                         ItemsControl.ItemsControlFromItemContainer(menuItem) is ContextMenu { PlacementTarget: Control opener }
                ? opener : control;
            ShowEditor(row.Item, anchor);
        }
    }

    private void OpenCardActions_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: AcademicDrawerRow { HasCardMenuActions: true }, ContextMenu: { } menu } opener)
            return;
        menu.PlacementTarget = opener;
        menu.IsOpen = true;
        args.Handled = true;
    }

    private void OpenCardPopup_OnClick(object sender, RoutedEventArgs args)
    {
        if (_detached || sender is not Button { Tag: DataTemplate template, DataContext: { } content } opener)
            return;
        args.Handled = true;
        CloseCardPopup();
        CardInfoPopupContent.ContentTemplate = template;
        CardInfoPopupContent.Content = content;
        CardInfoPopupSurface.Width = Math.Min(430, Math.Max(240, ActualWidth - 24));
        CardInfoPopup.PlacementTarget = opener;
        opener.Unloaded += CardPopupOwner_OnUnloaded;
        opener.DataContextChanged += CardPopupOwner_OnDataContextChanged;
        CardInfoPopup.IsOpen = true;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (CardInfoPopup.IsOpen && ReferenceEquals(CardInfoPopup.PlacementTarget, opener))
                CardInfoPopupSurface.Focus();
        }, DispatcherPriority.Input);
    }

    private void CardPopupOwner_OnUnloaded(object sender, RoutedEventArgs args) => CloseCardPopup();
    private void CardPopupOwner_OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs args) => CloseCardPopup();

    private void CardInfoPopup_OnClosed(object? sender, EventArgs args)
    {
        if (!CardInfoPopup.IsOpen) ReleaseCardPopupOwner();
    }

    private void ReleaseCardPopupOwner()
    {
        if (CardInfoPopup.PlacementTarget is FrameworkElement opener)
        {
            opener.Unloaded -= CardPopupOwner_OnUnloaded;
            opener.DataContextChanged -= CardPopupOwner_OnDataContextChanged;
        }
        CardInfoPopup.PlacementTarget = null;
        CardInfoPopupContent.Content = null;
        CardInfoPopupContent.ContentTemplate = null;
    }

    private void CardInfoPopup_OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape) return;
        args.Handled = true;
        var opener = CardInfoPopup.PlacementTarget as Control;
        CloseCardPopup();
        opener?.Focus();
    }

    private void CloseCardPopup()
    {
        CardInfoPopup.IsOpen = false;
        ReleaseCardPopupOwner();
    }

    private void OpenCardPopupRelatedItem_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: RelatedCard card }) return;
        CloseCardPopup();
        OpenRelatedCard(card);
    }

    private void OpenClarificationPopupEvidence_OnClick(object sender, RoutedEventArgs args)
    {
        OpenClarificationEvidence_OnClick(sender, args);
        CloseCardPopup();
    }

    private void ShowEditor(AcademicItem? item, Control anchor, ProposalRow? proposal = null)
    {
        if (_busy || _weekDetailsClosing || DrawerDialog.Visibility == Visibility.Visible) return;
        _editorAnchor = _weekDetailsOpen ? _weekDetailsAnchor : new(anchor);
        _editingItem = item;
        _editingProposal = proposal;
        var value = proposal is null ? item?.Value : new AcademicCandidate(proposal.Title, proposal.Kind, proposal.EvidenceText,
            Date: proposal.Proposal.Date, Time: proposal.Proposal.Time, EndTime: proposal.Proposal.EndTime, Location: proposal.Proposal.Location);
        EditHeading.Text = proposal is not null ? "修改后采用" : item is null ? "新增学业事项" : "编辑学业事项";
        KindInput.SelectedIndex = (value?.Kind ?? (_showWeek ? AcademicItemKind.Event : AcademicItemKind.Task)) switch
        {
            AcademicItemKind.Event => 1,
            AcademicItemKind.Notice => 2,
            _ => 0
        };
        KindInput.IsEnabled = proposal is null && value?.Registration is null;
        CourseInput.IsEnabled = DetailsInput.IsEnabled = proposal is null;
        TitleInput.Text = proposal?.Title ?? (item is null ? "" : AcademicItemTitle.Display(item));
        var derivedCutoff = value?.DateRole == AcademicDateRole.ExamStartCutoff;
        DateInput.SelectedDate = derivedCutoff ? null : value?.Date;
        EditDateOptions.Text = value?.DateOptions is { } options ? $"原文日期 {FormatDateOptions(options)}。可填写已选日期。" : "";
        EditDateOptions.Visibility = Visible(EditDateOptions.Text.Length > 0);
        TimeInput.SelectedTime = derivedCutoff ? null : value?.Time;
        EndTimeInput.SelectedTime = value?.EndTime;
        CourseInput.Text = value?.Course ?? "";
        LocationInput.Text = value?.Location ?? "";
        DetailsInput.Text = value?.Details ?? "";
        EditError.Text = "";
        ShowDialog(EditForm, TitleInput);
    }

    private void KindInput_OnSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (TimeInput is not null) TimeInput.AllowEndOfDay = KindInput.SelectedIndex == 0;
    }

    private async void SaveItem_OnClick(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        var title = TitleInput.Text.Trim();
        if (title.Length == 0) { EditError.Text = "请输入事项标题。"; return; }
        var date = DateInput.SelectedDate;
        var kind = KindInput.SelectedIndex switch
        {
            1 => AcademicItemKind.Event,
            2 => AcademicItemKind.Notice,
            _ => AcademicItemKind.Task
        };
        var time = TimeInput.SelectedTime;
        var endTime = EndTimeInput.SelectedTime;
        if (time == AcademicClockTime.EndOfDay && kind != AcademicItemKind.Task)
        {
            EditError.Text = "日程或通知的时间不能是 24:00，请选择实际时刻。";
            return;
        }
        if (date is null && (time is not null || endTime is not null) ||
            endTime is not null && (time is null || endTime <= time))
        {
            EditError.Text = "填写时间时也需填写日期。结束时间应晚于开始时间。";
            return;
        }
        var draft = new AcademicDrawerDraft(_editingProposal?.ItemId ?? _editingItem?.Id, title, kind, NullIfBlank(CourseInput.Text), date, time,
            NullIfBlank(LocationInput.Text), NullIfBlank(DetailsInput.Text), endTime);
        SaveItemButton.IsEnabled = false;
        if (_editingProposal is { } proposal)
        {
            if (await ResolveProposalAsync(proposal, true, draft)) CloseEditorDialog();
            else EditError.Text = ActionError.Text;
            SaveItemButton.IsEnabled = true;
            return;
        }
        if (await RunAsync(() => _source.SaveAsync(draft), "事项未能保存，请重试。"))
        {
            CloseEditorDialog(() =>
            {
                if (_showWeek && date is { } weekDate)
                {
                    _weekStart = StartOfWeek(weekDate);
                    SelectPage(DrawerPage.Agenda, showWeek: true);
                }
                else SelectPage(DrawerPage.Held);
            });
        }
        else EditError.Text = ActionError.Text;
        SaveItemButton.IsEnabled = true;
    }

    internal async Task SyncAfterExternalUndoRedoAsync()
    {
        if (_detached) return;
        await RefreshAndWaitAsync();
        if (_detached) return;
        RefreshOpenWeekDetailsAfterUndoRedo();
    }

    private void RefreshOpenWeekDetailsAfterUndoRedo()
    {
        if (!_weekDetailsOpen || WeekDetailsForm.DataContext is not AcademicDrawerRow openRow) return;
        var updated = _snapshot.Workflow?.Items.FirstOrDefault(item => item.Id == openRow.Item.Id);
        if (updated is null)
        {
            HideDialog();
            return;
        }
        var (today, time) = AcademicScheduleClock.BeijingNow(DateTimeOffset.UtcNow);
        WeekDetailsForm.DataContext = new AcademicDrawerRow(updated, null, openDetails: true,
            unrelatedReason: _snapshot.UnrelatedReason(updated), isPast: IsPastWeekItem(updated, today, time),
            folder: InboxFolder(_snapshot, updated));
    }

    private async void CompleteItem_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: AcademicDrawerRow { CanComplete: true } row })
            await RunAsync(() => _source.SetCompletedAsync(row.Item.Id, !row.Item.IsCompleted), "待办状态未能保存，请重试。");
    }

    private async void RecheckItem_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: AcademicDrawerRow { CanRecheck: true } row })
            await RunAsync(() => _source.RecheckItemAsync(row.Item.Id), "这条通知未能重新核对，请稍后重试。");
    }

    private async void OpenEvidence_OnClick(object sender, RoutedEventArgs args)
    {
        var source = (sender as FrameworkElement)?.DataContext switch
        {
            AcademicDrawerEvidence evidence => evidence.Source,
            AcademicDrawerHistory history => history.Revision.Source,
            ProfileSuggestionRow suggestion => suggestion.Suggestion.Message,
            GroupBackgroundCitationRow citation => citation.Source,
            _ => null
        };
        CloseCardPopup();
        if (source is not null)
            await RunAsync(() => _source.OpenEvidenceAsync(source), "暂时无法打开收件会话，请重试。");
    }

    private void OpenScheduleMaterial_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: LinkedScheduleRow { Uri: { } uri } }) return;
        SetActionError(null);
        try { _ = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Win32Exception) { SetActionError("无法打开默认浏览器，请查看 QQ 原通知。"); }
        catch (InvalidOperationException) { SetActionError("暂时无法打开活动时间依据。"); }
    }

    private async Task<bool> RunAsync(Func<Task> action, string onError)
    {
        if (_busy) return false;
        _busy = true;
        SetActionError(null);
        // The busy state needs no fresh read: the read after the action replaces it.
        ApplySnapshot(_snapshot);
        bool succeeded;
        try { await action(); succeeded = true; }
        catch (Exception) { SetActionError(onError); succeeded = false; }
        _busy = false;
        // Controls come back at once with the held snapshot; the caller resumes after the fresh one is applied.
        await RefreshAndWaitAsync();
        return succeeded;
    }

    private void SetActionError(string? text)
    {
        ActionError.Text = text ?? "";
        ActionError.Visibility = Visible(text is not null);
    }

    private void ShowDialog(FrameworkElement form, Control focus)
    {
        SetBehindDialog(DrawerContent, true);
        SetBehindDialog(AcademicSidebarVisual, true);
        var weekDetails = ReferenceEquals(form, WeekDetailsForm);
        SetWeekDetailsOpen(weekDetails);
        if (!weekDetails) OpenEditorDialog();
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (form.IsVisible) focus.Focus();
        }, DispatcherPriority.Input);
    }

    private void HideDialog()
    {
        SetWeekDetailsOpen(false);
        ResetEditorDialog();
        SetBehindDialog(DrawerContent, false);
        SetBehindDialog(AcademicSidebarVisual, false);
        _editingItem = null;
        _editingProposal = null;
        _editorAnchor = null;
        _weekDetailsAnchor = null;
        EndDialogMotion();
    }

    private void CancelDialog_OnClick(object sender, RoutedEventArgs args)
    {
        if (!_busy) CloseEditorDialog();
    }

    private void CloseDrawer_OnClick(object sender, RoutedEventArgs args) => CloseRequested?.Invoke();

    protected override void OnPreviewKeyDown(KeyEventArgs args)
    {
        base.OnPreviewKeyDown(args);
        HandleEscape(args);
    }

    private void AcademicSidebarVisual_OnPreviewKeyDown(object sender, KeyEventArgs args) => HandleEscape(args);

    private void HandleEscape(KeyEventArgs args)
    {
        if (args.Key != Key.Escape) return;
        args.Handled = true;
        if (!IsDrawerDialogOpen)
        {
            if (_page == DrawerPage.ActivityThread) CloseActivityThread();
            else CloseRequested?.Invoke();
        }
        else if (!_busy)
        {
            if (_weekDetailsOpen) CloseWeekDetails();
            else CloseEditorDialog();
        }
    }

    private static bool InNextSevenDays(DateOnly? date, DateOnly today) =>
        date is { } value && value >= today && value.DayNumber - today.DayNumber < 7;

    internal static DateOnly StartOfWeek(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    internal static IEnumerable<AcademicItem> WeekCalendarItems(IEnumerable<AcademicItem> items, DateOnly start, DateOnly end,
        DateOnly? today = null, TimeOnly? now = null, bool showTimetable = true, bool includePastTimetable = true,
        bool includePast = false)
    {
        var localNow = AcademicScheduleClock.BeijingNow(DateTimeOffset.UtcNow);
        var currentDate = today ?? localNow.Today;
        var currentTime = now ?? localNow.Time;
        // The imported timetable is a lasting weekly reference, including classes already attended.
        // The home preview still asks for remaining appointments. The drawer's week view (includePast)
        // also keeps this week's past and completed items, shown dimmed, so a week stays readable as a week.
        return items.Where(item => item.Value.Date is { } date && date >= start && date <= end)
            .Select(ReadStoredWeekWording)
            .Where(item => (item.Timetable is not null
                ? showTimetable && (includePastTimetable ? IsAgendaItem(item) : IsCurrentAgendaItem(item, currentDate, currentTime))
                : includePast ? IsAgendaItem(item) : IsCurrentAgendaItem(item, currentDate, currentTime)) && CanProjectInCalendar(item));
    }

    /// <summary>A week item that is already over or done; dimmed in the week view and not opened in the timeline.</summary>
    internal static bool IsPastWeekItem(AcademicItem item, DateOnly today, TimeOnly now) => item.Timetable is null &&
        (item.IsCompleted || IsPastSchedule(item.Value, today, now));

    private static bool IsPendingScheduleChange(AcademicItem item) => item.Status == AcademicItemStatus.Review &&
        item.Value.Change is AcademicChange.Update or AcademicChange.Cancel;

    // A grounded time can be displayed with its review label, but a change proposal
    // must not become a second live appointment before it is accepted.
    private static bool CanProjectInCalendar(AcademicItem item) => item.CalendarPlacement is { PreserveSourceTiming: false } ||
        item.Value.HasSingleDayCalendarSchedule && item.Value.Change != AcademicChange.Cancel &&
        (item.Disposition == AcademicItemDisposition.Held || !IsPendingScheduleChange(item));

    private static bool IsAgendaItem(AcademicItem item) => item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review;

    internal static bool IsRoutineClass(AcademicItem item)
    {
        if (item.Timetable is not null) return true;
        var value = item.Value;
        return item.Status == AcademicItemStatus.Active && !item.IsManual && item.Sources.Count > 0 &&
            value.Kind == AcademicItemKind.Event && value.Change == AcademicChange.Create && value.Date is not null &&
            RoutineClassTitle.IsMatch(value.Title.Trim()) &&
            !SpecialClassNotice.IsMatch(string.Join("\n", value.Title, value.Evidence, value.Details,
                value.ScheduleEvidence?.Quote));
    }

    private static bool IsCurrentAgendaItem(AcademicItem item, DateOnly today, TimeOnly now) =>
        (item.Status == AcademicItemStatus.Review || item.Status == AcademicItemStatus.Active && !item.IsCompleted) &&
        !IsPastSchedule(item.Value, today, now);

    internal static bool IsCurrentPreviewItem(AcademicItem item, DateOnly today, TimeOnly now) =>
        item.Status == AcademicItemStatus.Preview && !IsPastSchedule(item.Value, today, now);

    private static IOrderedEnumerable<AcademicItem> InAgendaOrder(IEnumerable<AcademicItem> items) =>
        items.OrderBy(item => item.Value.Date)
            .ThenBy(item => item.Value.Time ?? TimeOnly.MaxValue)
            .ThenBy(item => item.IsCompleted)
            .ThenByDescending(LatestSourceTime)
            .ThenBy(AcademicItemTitle.Display, StringComparer.CurrentCulture);

    internal static IOrderedEnumerable<AcademicItem> InLatestSentOrder(IEnumerable<AcademicItem> items) =>
        items.OrderByDescending(DisplaySentTime)
            .ThenByDescending(LatestSourceTime)
            .ThenBy(item => item.IsCompleted)
            .ThenBy(item => item.Value.Date ?? DateOnly.MaxValue)
            .ThenBy(item => item.Value.Time ?? TimeOnly.MaxValue)
            .ThenBy(AcademicItemTitle.Display, StringComparer.CurrentCulture);

    internal static IEnumerable<(AcademicItem Item, string? Heading)> InConfirmationOrder(
        IEnumerable<AcademicItem> items, DateOnly today, TimeOnly now, string? calendarItemToExpand = null) => items
        // Opening a row does not keep it visible after its schedule expires.
        .Where(item => IsAgendaItem(item) && !IsPastSchedule(item.Value, today, now))
        .GroupBy(item => item.Status == AcademicItemStatus.Review)
        .OrderByDescending(group => group.Key)
        .SelectMany(group => group.GroupBy(item => GetSection(item, today, now)).OrderBy(section => section.Key)
            .SelectMany(InAgendaOrder).Select((item, index) =>
                (item, index == 0 ? group.Key ? "待确认" : "已确定" : null)));

    private static ChecklistSection GetSection(AcademicItem item, DateOnly today, TimeOnly now)
    {
        if (item.Status == AcademicItemStatus.Review) return ChecklistSection.Review;
        if (item.Value.Date is null) return ChecklistSection.Unscheduled;
        if (IsPastSchedule(item.Value, today, now)) return ChecklistSection.Past;
        return InNextSevenDays(item.Value.Date, today) ? ChecklistSection.Upcoming : ChecklistSection.Later;
    }

    internal static bool IsPastSchedule(AcademicCandidate candidate, DateOnly today, TimeOnly now)
    {
        if (candidate.UnrepresentableRange is { } range)
            return range.EndsAtUtc is { } end && BeijingTime.Of(end).DateTime <= today.ToDateTime(now);
        if (candidate.DateOptions is { IsDefaultOrEmpty: false } options)
            return options.Where(date => date != default).DefaultIfEmpty(today).Max() < today;
        if (candidate.Date is not { } date) return false;
        // Keep a known running interval through its end; do not invent a duration for a start-only notice.
        var lastTime = candidate.EndTime ?? candidate.Time;
        return date < today || date == today && (lastTime is { } time ? time != AcademicClockTime.EndOfDay && time <= now :
            candidate.DateRole == AcademicDateRole.Deadline && candidate.ScheduleWording is { } wording &&
            AcademicNoticeExtractor.IsBeforeDateBoundary(wording));
    }

    internal static string ScheduleTimeLabel(AcademicCandidate candidate)
    {
        if (candidate.UnrepresentableRange is not null) return "时段待核对";
        var role = candidate.DateRole ?? (candidate.Kind == AcademicItemKind.Task ? AcademicDateRole.Deadline : AcademicDateRole.Start);
        if (role == AcademicDateRole.PublishedDeadlinePending) return "原通知截止时间待核对";
        if (role == AcademicDateRole.ExamStartCutoff)
            return candidate.Date is null ? "考试前 · 对应考试待确认" : candidate.Time is { } examStart
                ? "考试开始前 · " + FormatInputTime(examStart) : "考试前 · 开考时刻待定";
        if (candidate.DateOptions is not null)
            return role == AcademicDateRole.Deadline ? "截止日期待核对" : "具体时段待确认";
        if (!string.IsNullOrWhiteSpace(candidate.ScheduleWording)) return candidate.ScheduleWording;
        if (role == AcademicDateRole.Start && candidate is { Date: { } date, Time: null, ScheduleEvidence: { } evidence } &&
            AcademicNoticeExtractor.ReadCitedDayPeriod(date, evidence) is { } period) return period;
        if (candidate.Date is null)
        {
            if (candidate.UndatedTime is { } undated) return FormatInputTime(undated);
            return candidate.Kind == AcademicItemKind.Notice ? "知晓通知" : role == AcademicDateRole.Deadline ? "未设截止" : "时间待定";
        }
        if (candidate.Time is not { } time)
            return candidate.DateRole == AcademicDateRole.Deadline ? "当日截止" :
                role == AcademicDateRole.Deadline ? "截止时刻未注明" : "当天几点未注明";
        var start = FormatInputTime(time);
        if (candidate.EndTime is { } end)
        {
            var range = start + "–" + FormatInputTime(end);
            return candidate.Kind == AcademicItemKind.Task ? "办理时段 " + range : range;
        }
        return role == AcademicDateRole.Deadline ? "截止 " + start : role == AcademicDateRole.Start ? "开始 " + start : start;
    }

    private static string SectionHeading(ChecklistSection section) => section switch
    {
        ChecklistSection.Upcoming => "近期安排",
        ChecklistSection.Review => "待确认",
        ChecklistSection.Later => "后续安排",
        ChecklistSection.Past => "已过日期或时间",
        _ => "日期待定"
    };

    private static DateTimeOffset LatestSourceTime(AcademicItem item) =>
        AcademicCardUpdates.ContentSources(item).Select(source => source.SentAtUtc).DefaultIfEmpty(DateTimeOffset.MinValue).Max();

    internal static DateTimeOffset DisplaySentTime(AcademicItem item) =>
        PublicationSource(item)?.SentAtUtc is { } published && published != default
            ? published
            : LatestSourceTime(item);

    internal static string ScheduleDateLabel(AcademicItem item)
    {
        if (item.Value.DateOptions is { IsDefaultOrEmpty: false } options) return FormatDateOptions(options);
        if (item.Value.Date is { } date) return FormatDay(date);
        return PublicationSource(item) is { } source
            ? "消息发布于 " + BeijingTime.Of(source.SentAtUtc).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
            : "未定日期";
    }

    // Sources keep the latest primary notice first. Prefer that official notice to a later
    // community corroboration, without mistaking its publication time for the item's schedule.
    internal static AcademicSource? PublicationSource(AcademicItem item) => AcademicCardUpdates.ContentSources(item)
        .Where(source => source.SentAtUtc != default)
        .OrderBy(source => source.IsCommunity)
        .ThenByDescending(source => source.SentAtUtc)
        .FirstOrDefault();

    private static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private static string FormatDay(DateOnly? date) => date is { } value
        ? value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " " + BeijingTime.Weekday(value.DayOfWeek)
        : "未定日期";

    private static string FormatDateOptions(IReadOnlyList<DateOnly> dates)
    {
        var format = dates.Count > 0 && dates[0].Year != dates[^1].Year ? "yyyy-M-d" : "M月d日";
        return string.Join("、", dates.Select(date => date.ToString(format, CultureInfo.InvariantCulture)));
    }

    private static string FormatInputTime(TimeOnly? time) => AcademicClockTime.Format(time) ?? "";

    private static string? NullIfBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal static string? ReviewReasonText(AcademicItem item)
    {
        if (item.Status != AcademicItemStatus.Review &&
            (item.Status != AcademicItemStatus.Preview || !item.Value.NeedsReview)) return null;
        if (item.Value.ModelReason is { } modelReason)
            return modelReason.StartsWith(AcademicNoticeExtractor.ScheduleReviewDisagreementPrefix, StringComparison.Ordinal)
                ? "模型复核 · " + modelReason[AcademicNoticeExtractor.ScheduleReviewDisagreementPrefix.Length..]
                : "模型判断 · " + modelReason;
        if (string.IsNullOrWhiteSpace(item.Value.ReviewReason)) return "待确认原因 · 这条记录未保存具体原因。";
        var label = item.Value.ReviewReasonOrigin == AcademicReviewReasonOrigin.Rule ? "系统核对" : "待确认原因";
        return label + " · " + item.Value.ReviewReason;
    }

    private enum DrawerPage { Agenda, Preview, Profile, Unrelated, Held, Read, GroupBackgrounds, Ledger, ActivityThread }
    private enum ChecklistSection { Upcoming, Review, Later, Unscheduled, Past }

    private sealed class ConfirmationTemplateSelector(DataTemplate item, DataTemplate clarification, DataTemplate proposal,
        DataTemplate proposalGroup, DataTemplate scheduleNotice, DataTemplate historicalActivity) : DataTemplateSelector
    {
        public override DataTemplate SelectTemplate(object entry, DependencyObject container) =>
            entry switch { ProposalRow => proposal, ProposalGroupRow => proposalGroup, ClarificationRow => clarification,
                ScheduleNoticeRow => scheduleNotice, AcademicCardVersionRow => historicalActivity, _ => item };
    }

    internal sealed partial class AcademicDrawerRow(AcademicItem item, string? sectionHeading, bool openDetails = false,
        string? unrelatedReason = null, bool isPast = false, AcademicItemDisposition? folder = null)
    {
        private readonly WeekCardColors _weekColors = GetWeekCardColors(item);

        public AcademicItem Item { get; } = item;
        public string PersistedItemId => Item.RegistrationItemId ?? Item.Id;
        /// <summary>Over or done; the timeline no longer lists it, so its details open in place.</summary>
        public bool IsPast { get; } = isPast;
        public bool IsTask => Item.Value.Kind == AcademicItemKind.Task;
        public string? SectionHeading { get; } = sectionHeading;
        public bool HasSectionHeading => SectionHeading is not null;
        public bool OpenDetails { get; } = openDetails;
        public string? UnrelatedReason { get; } = unrelatedReason;
        public bool IsUnrelated => UnrelatedReason is not null;
        public AcademicItemDisposition Folder { get; } = folder ?? item.GetDisposition(unrelatedReason is not null);
        private bool CanMove => CanChangeActivity && Item.Timetable is null && Item.RegistrationItemId is null &&
            Item.Status is not (AcademicItemStatus.Preview or AcademicItemStatus.Cancelled);
        public bool CanMarkRead => CanMove && Folder != AcademicItemDisposition.Read;
        public bool CanHold => CanMove && !HasRegistration && Folder is AcademicItemDisposition.Pending or AcademicItemDisposition.Unrelated;
        public bool CanIgnore => CanMove && Folder == AcademicItemDisposition.Pending;
        public bool CanReturnPending => CanMove && !Item.IsManual && Folder is AcademicItemDisposition.Unrelated or AcademicItemDisposition.Held;
        public bool CanRestoreRead => CanMove && Folder == AcademicItemDisposition.Read;
        public bool HasCardMenuActions => CanEdit || CanRecheck || CanDeleteUnrelated;
        public bool CanDeleteUnrelated => CanChangeActivity && Folder == AcademicItemDisposition.Unrelated && !Item.IsManual && !Item.IsCompleted &&
            Item.Sources.Count > 0 && Item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review;
        public bool CanPlaceInWeek => CanChangeActivity && Folder == AcademicItemDisposition.Held && !ShowsRegistrationChoices && Item.GetCalendarItem() is null;
        public bool CanDragInWeek => Item.Timetable is null && Item.RegistrationItemId is null &&
            Item.Status is not (AcademicItemStatus.Preview or AcademicItemStatus.Cancelled);
        public string HeldTraySubtitle
        {
            get
            {
                var kind = ShowsRegistrationChoices ? "可选场次" : Item.Value.Kind switch
                {
                    AcademicItemKind.Task => "待办",
                    AcademicItemKind.Notice => "通知",
                    _ => "日程"
                };
                var timing = Item.Value.Date is { } date
                    ? date.ToString("M月d日", CultureInfo.InvariantCulture)
                    : PublicationSource(Item) is { } source
                        ? BeijingTime.Of(source.SentAtUtc).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
                        : TimeLabel;
                return string.IsNullOrWhiteSpace(timing) ? kind : $"{kind} · {timing}";
            }
        }
        public string HeldTrayToolTip => ShowsRegistrationChoices
            ? "点击查看详情并选择活动场次"
            : "向右拖入周历选择日期和时间，点击查看详情";
        public string? ReviewReason => Folder == AcademicItemDisposition.Pending ? ReviewReasonText(Item) : null;
        public bool HasReviewReason => ReviewReason is not null;
        public string Title => AcademicItemSynopsis.Display(Item);
        public string WeekDetailsTitle => AcademicItemTitle.Display(Item);
        public string? WeekLocation => Item.Value.Location ?? Item.Timetable?.Occurrence.Location;
        public bool HasWeekTimeWording => !AcademicWeekLayout.IsAllDay(Item.Value);
        public string? WeekDetailsBody => AcademicItemSynopsis.WeekDetails(Item, Details);
        public bool HasDistinctWeekDetails => !string.IsNullOrWhiteSpace(WeekDetailsBody);
        public SolidColorBrush WeekBackground => _weekColors.Background;
        public SolidColorBrush WeekAccent => _weekColors.Accent;
        public string DateLabel => ScheduleDateLabel(Item);
        public string? PublicationSourceLabel => Item.Value.Date is null && Item.Value.DateOptions is not { IsDefaultOrEmpty: false } &&
            PublicationSource(Item) is { } source
                ? source.GroupName + " · " + BeijingTime.DateTimeWithWeekday(source.SentAtUtc) : null;
        public string TimeLabel => Item.IsChatImported && Item.Value is { Date: null, UndatedTime: null } value &&
            AcademicNoticeExtractor.ReadSingleQuotedClock(value.Evidence, value.Kind == AcademicItemKind.Task) is { } clock
                ? FormatInputTime(clock) : ScheduleTimeLabel(Item.Value);
        public string EvidenceHeading => Item.IsChatImported ? "导入原文" : "QQ 原文";
        public string? Details => Item.Timetable is { } origin ? TimetableDetails(origin) : Item.Value.Details;
        public bool HasDetails => Item.Timetable is not null && !string.IsNullOrWhiteSpace(Details);
        public string Evidence
        {
            get
            {
                var original = Item.Value.Evidence;
                if (Item.Value.SubjectEvidence is not { } subject ||
                    Item.Sources.Any(source => SameMessage(source, subject.Source)) &&
                    original.Contains(subject.Quote, StringComparison.Ordinal) ||
                    Item.Value.ScheduleEvidence is { } schedule && SameMessage(schedule.Source, subject.Source) &&
                    schedule.Quote.Contains(subject.Quote, StringComparison.Ordinal))
                    return original;
                return original + "\n\n活动名称依据\n" + subject.Quote;
            }
        }
        public string EvidenceDisplay => LinkDisplayFormatter.ReplaceRawUrlsWithCompactLabels(Evidence);
        public bool HasEvidence => Item.Sources.Count > 0 || !string.IsNullOrWhiteSpace(Evidence);
        /// <summary>The quote is the model's and was not found verbatim in the message; the group's rule turned the program check off.</summary>
        public bool EvidenceUnverified => Item.Value.EvidenceUnverified;
        public IReadOnlyList<AcademicDrawerEvidence> Sources
        {
            get
            {
                // These sources already have an original-message button beside the cited update.
                var citedUpdates = (Item.PreviousValues ?? []).Select(revision => revision.FollowUp)
                    .OfType<AcademicSourceFollowUp>().SelectMany(update => new[] { update.Previous, update.Current })
                    .OfType<AcademicScheduleEvidence>().Where(evidence => evidence.LinkedMaterial is null)
                    .Select(evidence => (evidence.Source.GroupId, evidence.Source.MessageId)).ToHashSet();
                var sources = Item.Sources.Where(source => !citedUpdates.Contains((source.GroupId, source.MessageId)))
                    .OrderBy(source => source.IsCommunity).Select(source => new AcademicDrawerEvidence(source));
                if (Item.Value.SubjectEvidence is { } subject && !Item.Sources.Any(source => SameMessage(source, subject.Source)) &&
                    !(HasScheduleEvidence && Item.Value.ScheduleEvidence is { } schedule && SameMessage(schedule.Source, subject.Source)))
                    sources = sources.Append(new(subject.Source, subject.Quote) { IsSubjectEvidence = true });
                return sources.ToArray();
            }
        }
        private static bool SameMessage(AcademicSource left, AcademicSource right) =>
            left.GroupId == right.GroupId && left.MessageId == right.MessageId;
        public string ScheduleEvidenceHeading => Item.Value.ScheduleEvidence?.IsUserCorrected == true ? "用户核定 · 原始来源" : "时间依据";
        public bool HasScheduleEvidence => ScheduleEvidence is not null;
        public AcademicDrawerEvidence? ScheduleEvidence
        {
            get
            {
                var value = Item.Value;
                // Without separate schedule evidence the time comes from the item's own evidence, which the
                // evidence section already shows; repeating it as 时间依据 would print the same quote twice.
                return value.ScheduleEvidence is { LinkedMaterial: null } schedule ? new(schedule.Source, schedule.Quote) : null;
            }
        }
        public bool HasHistory => Item.PreviousValues?.Any(revision => revision.FollowUp is null) == true;
        public IReadOnlyList<AcademicDrawerHistory> History => Item.PreviousValues?.Reverse().Where(revision => revision.FollowUp is null)
            .Select(revision => new AcademicDrawerHistory(revision)).ToArray() ?? [];
        public bool HasRegistration => Item.Value.Registration is not null;
        public bool AsksParticipation => CanChangeActivity && HasRegistration && !Item.IsCompleted && Item.Participation is null &&
            Folder is AcademicItemDisposition.Pending or AcademicItemDisposition.Held && !Status.ActivityOver;
        // After the deadline the question is whether the user did sign up; the answers keep the same meaning.
        public string ParticipationQuestion => Status.RegistrationClosed ? "报名已截止，你报上了吗？" : IsTask ? "你要报名参加吗？" : "你要参加吗？";
        public string ParticipationAction => Status.RegistrationClosed ? "报上了" : IsTask ? "我要报名" : "我要参加";
        public string DeclineAction => Status.RegistrationClosed ? "没报" : "不参加";
        public string ParticipationHint => Status.RegistrationClosed
            ? "报名已截止。选“报上了”会保留活动场次，可逐场加入周历。"
            : IsTask
            ? "已核实的报名截止会加入周历。活动场次可逐场选择，报名表请通过原通知提交。"
            : "确认参加后，可逐场选择加入周历。";
        public string RegistrationSessionLabel
        {
            get
            {
                var value = Item.Value;
                if (value.Registration is { } registration && registration.GetSessions() is { Count: > 0 } sessions)
                    return string.Join("\n", sessions.OrderBy(session => session.Date).ThenBy(session => session.Time).Select(session =>
                    {
                        var timing = new AcademicCandidate("", AcademicItemKind.Event, session.Evidence.Quote,
                            Date: session.Date, Time: session.Time, EndTime: session.EndTime, Location: session.Location,
                            ScheduleEvidence: session.Evidence, DateRole: AcademicDateRole.Start)
                            { ScheduleWording = session.ScheduleWording };
                        return ActivityTimeLabel(sessions.Count == 1 ? "活动时间" : session.Title ?? registration.ActivityTitle, timing);
                    }));
                if (value.Kind != AcademicItemKind.Event || !value.HasSingleDayCalendarSchedule) return "活动时间待核对";
                return ActivityTimeLabel("活动时间", value);
            }
        }
        private static string ActivityTimeLabel(string label, AcademicCandidate value) =>
            string.Join(" · ", new[] { label, FormatDay(value.Date), ScheduleTimeLabel(value), value.Location }
                .Where(part => !string.IsNullOrWhiteSpace(part)));

        public IReadOnlyList<LinkedScheduleRow> LinkedScheduleEvidence { get; } = BuildLinkedScheduleEvidence(item).ToArray();
        public bool HasLinkedScheduleEvidence => LinkedScheduleEvidence.Count != 0;
        private static IEnumerable<LinkedScheduleRow> BuildLinkedScheduleEvidence(AcademicItem item)
        {
            foreach (var revision in item.PreviousValues ?? [])
            {
                if (revision.FollowUp is not { } update) continue;
                var comparison = item.ReadScheduleUpdate;
                var inComparison = comparison is not null && SameMessage(comparison.CurrentEvidence.Source, update.Current.Source);
                if (update.Previous is { } prior && (!inComparison || comparison!.PreviousEvidence != prior))
                    yield return new("此前通知", prior.Quote, prior.LinkedMaterial, prior.Source);
                var annotation = string.Join("\n", new[] { update.Summary, update.ReviewReason }
                    .Where(part => !string.IsNullOrWhiteSpace(part)).Distinct(StringComparer.Ordinal));
                if (inComparison && comparison!.CurrentEvidence == update.Current && annotation.Length == 0) continue;
                yield return new(inComparison ? "更新说明" : "本次更新", update.Current.Quote, update.Current.LinkedMaterial, update.Current.Source)
                    { Annotation = annotation, EvidenceAnnotation = update.ReviewReason };
            }
            var value = item.Value;
            if (value.ScheduleEvidence is { LinkedMaterial: { } linked } schedule)
                yield return new(schedule.IsUserCorrected ? "用户核定 · 原始来源" : value.Kind == AcademicItemKind.Event ? "活动时间依据" :
                    value.Registration is not null ? "报名截止依据" : "时间依据", schedule.Quote, linked, schedule.Source);
            if (value.LocationEvidence is { } location)
                yield return new("地点依据", location.Quote, location.LinkedMaterial, location.Source);
            if (value.Registration is not { } registration) yield break;
            var sessions = registration.GetSessions().OrderBy(session => session.Date).ThenBy(session => session.Time).ToArray();
            foreach (var group in sessions.GroupBy(session => session.Evidence))
            {
                var names = string.Join("、", group.Select(session => session.Title ?? registration.ActivityTitle)
                    .Distinct(StringComparer.Ordinal));
                var timing = group.Key;
                var heading = timing.IsUserCorrected ? names + " · 用户核定 · 原始来源" :
                    sessions.Length == 1 ? "活动时间依据" : names + " · 时间依据";
                yield return new(heading, timing.Quote, timing.LinkedMaterial, timing.Source);
            }
            foreach (var group in sessions.Where(session => session.LocationEvidence is not null)
                         .GroupBy(session => session.LocationEvidence!))
            {
                var names = string.Join("、", group.Select(session => session.Title ?? registration.ActivityTitle)
                    .Distinct(StringComparer.Ordinal));
                var locationEvidence = group.Key;
                yield return new(sessions.Length == 1 ? "活动地点依据" : names + " · 地点依据",
                    locationEvidence.Quote, locationEvidence.LinkedMaterial, locationEvidence.Source);
            }
        }
        public bool HasMore => HasDetails || HasEvidence || HasScheduleEvidence || HasLinkedScheduleEvidence || HasHistory ||
            HasScheduleNotices || CanDeleteUnrelated;
        public bool CanEdit => CanChangeActivity && Folder == AcademicItemDisposition.Held && Item.Status == AcademicItemStatus.Active &&
            Item.Timetable is null && Item.RegistrationItemId is null;
        public bool CanComplete => CanEdit && Item.Value.Kind == AcademicItemKind.Task;
        public bool CanRecheck => Folder is (AcademicItemDisposition.Pending or AcademicItemDisposition.Held) &&
            CanMove && !Item.IsManual && !Item.IsCompleted &&
            Item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review &&
            Item.Value.Change == AcademicChange.Create && Item.Sources.Count > 0;
        public bool OpensInTimeline => !IsPast && !IsRoutineClass(Item);
        public bool ShowsClassDetailsInWeek => !OpensInTimeline;
        public bool IsCompleted => Item.IsCompleted;
        public string CompletionMark => IsCompleted ? "✓" : "";
        public string CompletionAction => IsCompleted ? "标为未完成" : "标为已完成";
        public string CompletionAutomationName => CompletionAction + " " + Title;
        public string? SubjectLabel => AcademicItemTitle.Subject(Item) is { } subject
            ? (AcademicItemTitle.IsPlatformSubject(subject) ? "平台 · " : "科目 · ") + subject :
            Item.Sources.Count > 0 && Item.Value.Title.Trim().TrimEnd('。', '！', '!') is
                "提交作业" or "提交所有作业" or "完成作业" or "作业" or "考试" or "报名" or "提交材料" or "讲座"
                ? "主题未注明" : null;
        public bool HasSubjectLabel => SubjectLabel is not null;
        public bool HasOfficialSource => Item.Sources.Any(source => !source.IsCommunity);
        public bool HasOfficialOrManualSource => HasOfficialSource || Item.IsManual;
        private bool HasCommunitySource => Item.Sources.Any(source => source.IsCommunity);
        public string? SourceLabel => Item.Timetable is not null ? "来源 · 南大教务课表" :
            GroupSourceLabel(community: false) ?? (Item.IsManual ? "来源 · 手动添加" : null);
        public bool HasSourceLabel => SourceLabel is not null;
        public string? CommunitySourceLabel => GroupSourceLabel(community: true);
        public bool HasCommunitySourceLabel => CommunitySourceLabel is not null;

        private string? GroupSourceLabel(bool community)
        {
            IEnumerable<AcademicSource> sources = Item.Sources;
            if (Item.Value.ScheduleEvidence is { Source: var scheduleSource }) sources = sources.Append(scheduleSource);
            var names = sources.Where(source => source.IsCommunity == community).Select(source => source.GroupName.Trim())
                .Where(name => name.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            return names.Length > 0 ? (community ? "其他群聊 · " : "官方通知 · ") + string.Join("、", names) : null;
        }
        public string Summary
        {
            get
            {
                var candidate = Item.Value;
                var type = Item.Timetable is not null ? "课程" : candidate.Kind switch
                {
                    AcademicItemKind.Task => "待办",
                    AcademicItemKind.Notice => "通知",
                    _ => "日程"
                };
                var action = candidate.Change switch { AcademicChange.Update => "改期或修改", AcademicChange.Cancel => "取消安排", _ => "" };
                var state = Item.Status == AcademicItemStatus.Cancelled ? "已取消" : Item.IsCompleted ? "已完成" :
                    Item.Participation == AcademicParticipationDecision.Participating ? (IsTask ? "已选择报名" : "已选择参加") :
                    Item.Participation == AcademicParticipationDecision.Declined ? "已选择不参加" :
                    Item.CalendarPlacement is not null ? "手动排入周历" : "";
                var confidence = HasCommunitySource ? (HasOfficialSource ? "有官方通知印证" : "未获官方确认") : null;
                return string.Join(" · ", new[] { type, state, confidence, action, candidate.Location, candidate.Audience }
                    .Where(part => !string.IsNullOrWhiteSpace(part)));
            }
        }

        public bool SameContent(AcademicDrawerRow other) => SectionHeading == other.SectionHeading && OpenDetails == other.OpenDetails &&
            UnrelatedReason == other.UnrelatedReason && IsPast == other.IsPast && Folder == other.Folder &&
            Item.Id == other.Item.Id && Item.Value == other.Item.Value &&
            StoredUpdateCard.Value == other.StoredUpdateCard.Value && Item.Status == other.Item.Status &&
            Item.ReadScheduleUpdate == other.Item.ReadScheduleUpdate &&
            (Item.CalendarCancellations ?? []).SequenceEqual(other.Item.CalendarCancellations ?? []) &&
            (Item.UserScheduleUpdates ?? []).SequenceEqual(other.Item.UserScheduleUpdates ?? []) &&
            Item.IsCompleted == other.Item.IsCompleted && Item.IsManual == other.Item.IsManual && Item.Timetable == other.Item.Timetable &&
            Item.Participation == other.Item.Participation && SameSessionSelections(other) && Item.RegistrationItemId == other.Item.RegistrationItemId &&
            AttachedProposals.Count == other.AttachedProposals.Count &&
            AttachedProposals.Zip(other.AttachedProposals, (left, right) => left.SameContent(right)).All(same => same) &&
            Item.Sources.SequenceEqual(other.Item.Sources) &&
            (Item.PreviousValues ?? []).SequenceEqual(other.Item.PreviousValues ?? []) &&
            StoredUpdateCard.UpdatesSeenAtUtc == other.StoredUpdateCard.UpdatesSeenAtUtc &&
            Status.Chips.SequenceEqual(other.Status.Chips);

        private static string TimetableDetails(AcademicCourseOrigin origin)
        {
            var occurrence = origin.Occurrence;
            var periods = occurrence.StartPeriod is { } start && occurrence.EndPeriod is { } end
                ? start == end ? $"第 {start} 节" : $"第 {start}–{end} 节" : null;
            return string.Join(" · ", new[] { "南大教务课表", origin.TermName, occurrence.Teacher,
                occurrence.TeachingWeek is { } week ? $"第 {week} 周" : null, periods }
                .Where(part => !string.IsNullOrWhiteSpace(part)));
        }
    }

    internal sealed record LinkedScheduleRow(string Heading, string Quote, AcademicLinkedScheduleMaterial? Material, AcademicSource Source)
    {
        public string? Annotation { get; init; }
        public bool HasAnnotation => !string.IsNullOrEmpty(Annotation);
        public string? EvidenceAnnotation { get; init; }
        public bool HasEvidenceAnnotation => !string.IsNullOrWhiteSpace(EvidenceAnnotation);
        public Uri? Uri => Material is { } material && AnswerLinkPolicy.TryGetWebUri(material.Url, out var uri) ? uri : null;
        public string? ShortTitle => Material is { } material ? LinkDisplayFormatter.FormatCardTitle(material.Title, Uri, maxLength: 24) : null;
        public string? HostLabel => Uri is not null ? LinkDisplayFormatter.ShortHost(Uri) : null;
        public string? LinkSubtitle => Material is not { } material ? null
            : (material.IsImage ? "活动海报" : "网页") + (HostLabel is { Length: > 0 } h ? " · " + h : "");
        public string? LinkToolTip => Uri is not null && ShortTitle is not null ? $"{ShortTitle}\n{Uri.AbsoluteUri}" : null;
        public string? LinkLabel => Material is { } material ? (material.IsImage ? "查看海报" : "查看网页") + " · " + ShortTitle : null;
        public bool IsImageMaterial => Material?.IsImage == true;
        public bool HasLink => Uri is not null;
        public bool HasOriginal => !HasLink;
        public AcademicDrawerEvidence Original => new(Source, Quote);
    }

    internal sealed record AcademicDrawerEvidence(AcademicSource Source, string? RawQuote = null)
    {
        public bool IsCommunity => Source.IsCommunity;
        public bool IsSubjectEvidence { get; init; }
        public string? Quote => RawQuote is null ? null : LinkDisplayFormatter.ReplaceRawUrlsWithCompactLabels(RawQuote);
        public string Label => (IsSubjectEvidence ? "活动名称依据 · " : "") + (IsCommunity ? "其他群聊" : "官方通知") + " · " + Source.GroupName + " · " +
            BeijingTime.DateTimeWithWeekday(Source.SentAtUtc);
    }

    internal sealed record AcademicDrawerHistory(AcademicRevision Revision)
    {
        public bool HasSource => Revision.Source is not null;
        public string Label => "原安排 · " + BeijingTime.DateTimeWithWeekday(Revision.ChangedAtUtc) + " 更新";
        public string PreviousEvidence => Revision.Value.Evidence;
        public string PreviousArrangement => string.Join(" · ", new[] { Revision.Value.Title, FormatDay(Revision.Value.Date),
            FormatInputTime(Revision.Value.Time), Revision.Value.Location }.Where(part => !string.IsNullOrWhiteSpace(part)));
    }
}

/// <summary>
/// Runs a read on the thread pool and resumes the awaiting method on the given dispatcher, whatever the
/// caller's synchronization context. IAcademicDrawerSource.GetSnapshot waits on the workflow lock that background
/// readers hold for seconds; on the STA thread that wait pumps only sent messages, so the window stops painting.
/// </summary>
internal sealed class OffDispatcherRead<T> : INotifyCompletion where T : class
{
    private readonly Task<T> _read;
    private readonly Dispatcher _dispatcher;
    private readonly Func<DispatcherPriority> _priority;

    internal OffDispatcherRead(Func<T> read, Dispatcher dispatcher, DispatcherPriority priority = DispatcherPriority.Background)
        : this(read, dispatcher, () => priority)
    {
    }

    internal OffDispatcherRead(Func<T> read, Dispatcher dispatcher, Func<DispatcherPriority> priority)
    {
        _dispatcher = dispatcher;
        _priority = priority;
        _read = Task.Run(read);
    }

    public OffDispatcherRead<T> GetAwaiter() => this;

    // Always continue through the dispatcher queue, even when the read finished at once.
    public bool IsCompleted => false;

    public void OnCompleted(Action continuation) =>
        _ = _read.ContinueWith(read => Resume(continuation), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    /// <summary>The value read, or null after a failed read; callers keep what they last applied.</summary>
    public T? GetResult()
    {
        if (_read.IsCompletedSuccessfully) return _read.Result;
        _ = _read.Exception; // Observed here, so a failed read never surfaces as an unobserved task exception.
        return null;
    }

    private void Resume(Action continuation) => _ = _dispatcher.InvokeAsync(continuation, _priority());
}
