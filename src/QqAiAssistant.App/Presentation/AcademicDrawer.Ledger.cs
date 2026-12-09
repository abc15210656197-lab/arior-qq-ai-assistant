using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    private enum LedgerFilter { All, ChatSummary, GroupMemory, Failed, Extracted, Skipped }
    internal enum LedgerLiveRunState { None, Queued, Processing }

    private static readonly SolidColorBrush LedgerHeroProcessingBrush = CreateFrozenBrush(0x25, 0x63, 0xEB);
    private static readonly SolidColorBrush LedgerHeroIdleBrush = CreateFrozenBrush(0x9E, 0x9E, 0x9E);
    private static readonly SolidColorBrush LedgerHeroErrorDotBrush = CreateFrozenBrush(0xB7, 0x1C, 0x1C);
    private static readonly SolidColorBrush LedgerHeroSuccessBrush = CreateFrozenBrush(0x2E, 0x7D, 0x32);

    private LedgerFilter _ledgerFilter = LedgerFilter.All;
    private readonly ObservableCollection<LedgerRunViewModel> _ledgerRuns = [];
    private readonly ObservableCollection<LedgerFragmentViewModel> _ledgerFragments = [];
    private readonly ObservableCollection<LedgerLiveMessageViewModel> _ledgerHeroMessages = [];
    private DispatcherTimer? _ledgerTick;
    private string? _heroRetryRunId;
    private bool _heroDotBreathing;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    internal void OpenProcessingLedger() => SelectPage(DrawerPage.Ledger);

    private void LedgerTab_OnClick(object sender, RoutedEventArgs args) => OpenProcessingLedger();

    private void LedgerFilterAll_OnClick(object sender, RoutedEventArgs args) => SetLedgerFilter(LedgerFilter.All);
    private void LedgerFilterChatSummary_OnClick(object sender, RoutedEventArgs args) => SetLedgerFilter(LedgerFilter.ChatSummary);
    private void LedgerFilterGroupMemory_OnClick(object sender, RoutedEventArgs args) => SetLedgerFilter(LedgerFilter.GroupMemory);
    private void LedgerFilterFailed_OnClick(object sender, RoutedEventArgs args) => SetLedgerFilter(LedgerFilter.Failed);
    private void LedgerFilterExtracted_OnClick(object sender, RoutedEventArgs args) => SetLedgerFilter(LedgerFilter.Extracted);
    private void LedgerFilterSkipped_OnClick(object sender, RoutedEventArgs args) => SetLedgerFilter(LedgerFilter.Skipped);

    private void SetLedgerFilter(LedgerFilter filter)
    {
        if (_ledgerFilter == filter) return;
        _ledgerFilter = filter;
        RefreshLedgerView();
    }

    private void StopLedgerTick()
    {
        _ledgerTick?.Stop();
        SetHeroDotBreathing(false);
    }

    private void SetHeroDotBreathing(bool active)
    {
        if (LedgerHeroDot is null) return;
        var shouldBreathe = active && IsVisible && SystemParameters.ClientAreaAnimation;
        if (_heroDotBreathing == shouldBreathe) return;
        _heroDotBreathing = shouldBreathe;
        if (shouldBreathe)
        {
            var animation = new DoubleAnimation(1.0, 0.35, new Duration(TimeSpan.FromMilliseconds(1800)))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            LedgerHeroDot.BeginAnimation(OpacityProperty, animation);
        }
        else
        {
            LedgerHeroDot.BeginAnimation(OpacityProperty, null);
            LedgerHeroDot.Opacity = 1.0;
        }
    }

    private void UpdateLedgerTick(bool active)
    {
        if (_detached || !IsVisible || _page != DrawerPage.Ledger || !active)
        {
            _ledgerTick?.Stop();
            return;
        }
        if (_ledgerTick is null)
        {
            _ledgerTick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            _ledgerTick.Tick += (_, _) =>
            {
                if (_detached || !IsVisible || _page != DrawerPage.Ledger)
                {
                    _ledgerTick?.Stop();
                    return;
                }
                RefreshLedgerHeroCard();
            };
        }
        if (!_ledgerTick.IsEnabled) _ledgerTick.Start();
    }

    private void RefreshLedgerHeroCard()
    {
        if (LedgerHeroCard is null) return;
        var now = DateTimeOffset.UtcNow;
        var live = _snapshot.ProcessingLiveState;
        var runs = _snapshot.ProcessingLedger ?? [];
        var latest = runs.Count > 0 ? runs[0] : null;
        _heroRetryRunId = null;
        LedgerHeroRetryFailedButton.Visibility = Visibility.Collapsed;

        var pendingCount = Math.Max(live?.PendingCount ?? 0, _snapshot.Workflow?.Pending ?? 0);

        if (live is { IsActive: true })
        {
            var elapsed = live.ActiveStartedAtUtc is { } started
                ? Math.Max(0, (int)Math.Floor((now - started).TotalSeconds))
                : 0;
            LedgerHeroDot.Fill = LedgerHeroProcessingBrush;
            if (LedgerHeroHalo is not null) LedgerHeroHalo.Tone = AcademicCardTone.LedgerProcessing;
            SetHeroDotBreathing(true);
            LedgerHeroTitle.Text = "整理中";
            LedgerHeroMeta.Text = string.Join(" · ", new[]
            {
                live.ActiveGroupName,
                live.ActiveStartedAtUtc is not null ? $"已跑 {elapsed}s" : null,
                pendingCount > 0 ? $"待处理 {pendingCount} 条" : null
            }.Where(part => !string.IsNullOrWhiteSpace(part)));
            LedgerHeroSubtitle.Text = JoinLedgerStatus(live.ActiveStage, live.ArchiveStatus);
            LedgerHeroSubtitle.Foreground = (Brush)FindResource("InkBrush");
            LedgerHeroFlushButton.Visibility = Visibility.Collapsed;
            LedgerHeroRefreshButton.Visibility = Visibility.Collapsed;
            LedgerHeroRetryButton.Visibility = Visibility.Collapsed;
            LedgerHeroClearPendingButton.Visibility = Visibility.Visible;
            LedgerHeroClearPendingButton.IsEnabled = !_busy;
            var activeTotal = Math.Max(live.ActiveMessageTotalCount, live.ActiveMessages.Count);
            var activeHeader = live.ActiveMessages.Count == 0
                ? null
                : activeTotal > live.ActiveMessages.Count
                    ? $"正在总结本批消息（展示前 {live.ActiveMessages.Count} 条，共 {activeTotal:N0} 条）"
                    : $"正在总结本批 {activeTotal:N0} 条消息";
            SetLedgerHeroMessages(activeHeader, live.ActiveMessages, showGroupName: false);
            UpdateLedgerTick(active: true);
            return;
        }

        if (_snapshot.IsPaused)
        {
            UpdateLedgerTick(active: false);
            SetLedgerHeroMessages(null, null, showGroupName: false);
            LedgerHeroDot.Fill = LedgerHeroIdleBrush;
            if (LedgerHeroHalo is not null) LedgerHeroHalo.Tone = AcademicCardTone.Neutral;
            SetHeroDotBreathing(false);
            LedgerHeroTitle.Text = "后台整理已暂停";
            LedgerHeroMeta.Text = pendingCount > 0 ? $"队列待处理 {pendingCount:N0} 条" : "";
            LedgerHeroSubtitle.Text = "已暂停自动整理，新消息仍保留在本地队列中。";
            LedgerHeroSubtitle.Foreground = (Brush)FindResource("MutedInkBrush");
            LedgerHeroFlushButton.Visibility = Visibility.Collapsed;
            LedgerHeroRefreshButton.Visibility = Visibility.Collapsed;
            LedgerHeroRetryButton.Visibility = Visibility.Collapsed;
            LedgerHeroClearPendingButton.Visibility = Visible(pendingCount > 0);
            LedgerHeroClearPendingButton.IsEnabled = !_busy;
            return;
        }

        if (_snapshot.Workflow?.ServiceRetryAtUtc is { } holdUntil && holdUntil > now)
        {
            UpdateLedgerTick(active: false);
            SetLedgerHeroMessages(null, null, showGroupName: false);
            var holdBeijing = holdUntil.ToOffset(TimeSpan.FromHours(8));
            var nowBeijing = now.ToOffset(TimeSpan.FromHours(8));
            var holdStamp = holdBeijing.Year != nowBeijing.Year
                ? holdBeijing.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                : holdBeijing.ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            LedgerHeroDot.Fill = LedgerHeroErrorDotBrush;
            if (LedgerHeroHalo is not null) LedgerHeroHalo.Tone = AcademicCardTone.LedgerFailed;
            SetHeroDotBreathing(false);
            LedgerHeroTitle.Text = "供应商限流退避中";
            LedgerHeroMeta.Text = pendingCount > 0 ? $"排队 {pendingCount:N0} 条" : "";
            LedgerHeroSubtitle.Text = $"供应商回报额度或频次受限，后台整理暂停至 {holdStamp} 后再试（以上游提示为准）。新消息继续收取。";
            LedgerHeroSubtitle.Foreground = (Brush)FindResource("InkBrush");
            LedgerHeroFlushButton.Visibility = Visibility.Collapsed;
            LedgerHeroRefreshButton.Visibility = Visibility.Collapsed;
            LedgerHeroRetryButton.Visibility = Visibility.Collapsed;
            LedgerHeroClearPendingButton.Visibility = Visible(pendingCount > 0);
            LedgerHeroClearPendingButton.IsEnabled = !_busy;
            return;
        }

        if (live is { QuietWaitingGroups.Count: > 0 })
        {
            var totalWaiting = live.QuietWaitingGroups.Sum(group => group.MessageCount);
            var sealedCount = live.SealedWaitingGroups.Sum(group => group.MessageCount);
            LedgerHeroDot.Fill = LedgerHeroProcessingBrush;
            if (LedgerHeroHalo is not null) LedgerHeroHalo.Tone = AcademicCardTone.LedgerProcessing;
            SetHeroDotBreathing(true);
            if (live.OfficialBuffer is { MessageCount: > 0 } buffer)
            {
                var (_, bufferStatus, _) = ModelMonitorView.FormatOfficialBufferDisplay(buffer, now);
                var groupSummary = string.Join("、", live.QuietWaitingGroups.Take(4)
                    .Select(group => $"{group.GroupName} {group.MessageCount} 条")) +
                    (live.QuietWaitingGroups.Count > 4 ? $" 等 {live.QuietWaitingGroups.Count} 个群" : "");
                var timeSummary =
                    $"第一条 {ModelMonitorView.FormatBeijingStamp(buffer.FirstMessageAtUtc, now)} · " +
                    $"最早打包 {ModelMonitorView.FormatBeijingStamp(buffer.EarliestPackAtUtc, now)} · " +
                    $"最晚打包 {ModelMonitorView.FormatBeijingStamp(buffer.LatestPackAtUtc, now)}";
                LedgerHeroTitle.Text = "官方群缓冲区等待中";
                LedgerHeroMeta.Text = JoinLedgerStatus(
                    $"共 {buffer.MessageCount:N0} 条（{buffer.GroupCount:N0} 个群）· {bufferStatus}",
                    sealedCount > 0 ? $"已封批 {sealedCount} 条等待整理" : null);
                LedgerHeroSubtitle.Text = JoinLedgerStatus(timeSummary, JoinLedgerStatus(groupSummary, live.ArchiveStatus));
            }
            else
            {
                var groupSummary = string.Join("、", live.QuietWaitingGroups.Take(4)
                    .Select(group => $"{group.GroupName} {group.MessageCount} 条")) +
                    (live.QuietWaitingGroups.Count > 4 ? $" 等 {live.QuietWaitingGroups.Count} 个群" : "");
                LedgerHeroTitle.Text = "官方群缓冲区等待中";
                LedgerHeroMeta.Text = JoinLedgerStatus($"共 {totalWaiting:N0} 条（{live.QuietWaitingGroups.Count:N0} 个群）",
                    sealedCount > 0 ? $"已封批 {sealedCount} 条等待整理" : null);
                LedgerHeroSubtitle.Text = JoinLedgerStatus(groupSummary, live.ArchiveStatus);
            }
            LedgerHeroSubtitle.Foreground = (Brush)FindResource("InkBrush");
            LedgerHeroFlushButton.Visibility = Visibility.Visible;
            LedgerHeroFlushButton.IsEnabled = !_busy;
            LedgerHeroRefreshButton.Visibility = Visibility.Visible;
            LedgerHeroRefreshButton.IsEnabled = !_busy;
            LedgerHeroRetryButton.Visibility = Visibility.Collapsed;
            LedgerHeroClearPendingButton.Visibility = Visibility.Visible;
            LedgerHeroClearPendingButton.IsEnabled = !_busy;
            var waitingHeader = live.QuietWaitingMessages.Count == 0
                ? null
                : totalWaiting > live.QuietWaitingMessages.Count
                    ? $"静默缓冲中的消息（展示前 {live.QuietWaitingMessages.Count} 条，共 {totalWaiting:N0} 条）"
                    : $"静默缓冲中的 {totalWaiting:N0} 条消息";
            SetLedgerHeroMessages(waitingHeader, live.QuietWaitingMessages, showGroupName: live.QuietWaitingGroups.Count > 1);
            UpdateLedgerTick(active: true);
            return;
        }

        UpdateLedgerTick(active: false);
        SetLedgerHeroMessages(null, null, showGroupName: false);

        if (live is { ArchiveStatus: not null } || pendingCount > 0)
        {
            var latestNoticeRun = runs.FirstOrDefault(run =>
                run.Mode is AcademicProcessingRunMode.Official or AcademicProcessingRunMode.Community);
            var retryCount = _snapshot.Workflow?.Failed ?? 0;
            var queued = Math.Max(0, pendingCount - retryCount);
            var stalledOnFailure = (retryCount > 0 && queued == 0 && live?.ArchiveStatus is null) ||
                (latestNoticeRun is { Status: not AcademicProcessingRunStatus.Succeeded } && live?.ArchiveStatus is null);
            if (stalledOnFailure)
            {
                LedgerHeroDot.Fill = LedgerHeroErrorDotBrush;
                if (LedgerHeroHalo is not null) LedgerHeroHalo.Tone = AcademicCardTone.LedgerFailed;
                SetHeroDotBreathing(false);
            }
            else
            {
                LedgerHeroDot.Fill = LedgerHeroProcessingBrush;
                if (LedgerHeroHalo is not null) LedgerHeroHalo.Tone = AcademicCardTone.LedgerProcessing;
                SetHeroDotBreathing(true);
            }
            var sealedCount = live?.SealedWaitingGroups.Sum(group => group.MessageCount) ?? 0;
            LedgerHeroTitle.Text = retryCount > 0 && queued == 0 ? "队列中有失败通知待手动重试"
                : sealedCount > 0 ? "学业通知已封批，等待整理" : "学业通知待处理";
            LedgerHeroMeta.Text = JoinLedgerStatus(queued > 0 ? $"排队 {queued:N0} 条" : null,
                retryCount > 0 ? $"失败待手动重试 {retryCount:N0} 条" : null);
            LedgerHeroSubtitle.Text = JoinLedgerStatus(live?.ArchiveStatus,
                latestNoticeRun is { Status: AcademicProcessingRunStatus.Succeeded }
                    ? $"最近已完成整理 · {latestNoticeRun.GroupName} · {BuildRunSummary(latestNoticeRun)}"
                    : latestNoticeRun?.ErrorSummary);
            LedgerHeroSubtitle.Foreground = (Brush)FindResource("InkBrush");
            LedgerHeroFlushButton.Visibility = Visibility.Collapsed;
            LedgerHeroRefreshButton.Visibility = Visible(_snapshot.Workflow?.Enabled == true);
            LedgerHeroRefreshButton.IsEnabled = !_busy;
            LedgerHeroRetryFailedButton.Visibility = Visible(retryCount > 0);
            LedgerHeroRetryFailedButton.IsEnabled = !_busy && _snapshot.Workflow is { Enabled: true, RequiresProviderAuthorization: false };
            var canRetry = retryCount == 0 && latestNoticeRun is { Status: not AcademicProcessingRunStatus.Succeeded, Entries.Length: > 0 };
            _heroRetryRunId = canRetry ? latestNoticeRun!.Id : null;
            LedgerHeroRetryButton.Visibility = Visible(canRetry);
            LedgerHeroRetryButton.IsEnabled = !_busy && canRetry;
            LedgerHeroClearPendingButton.Visibility = Visibility.Visible;
            LedgerHeroClearPendingButton.IsEnabled = !_busy;
            return;
        }

        var lastSucceeded = latest?.Status == AcademicProcessingRunStatus.Succeeded;
        LedgerHeroDot.Fill = lastSucceeded ? LedgerHeroSuccessBrush : LedgerHeroIdleBrush;
        if (LedgerHeroHalo is not null)
            LedgerHeroHalo.Tone = lastSucceeded ? AcademicCardTone.LedgerSuccess : AcademicCardTone.Neutral;
        SetHeroDotBreathing(false);
        LedgerHeroTitle.Text = "空闲";
        LedgerHeroMeta.Text = "";
        LedgerHeroSubtitle.Text = "";
        LedgerHeroFlushButton.Visibility = Visibility.Collapsed;
        LedgerHeroRefreshButton.Visibility = Visibility.Collapsed;
        LedgerHeroRetryButton.Visibility = Visibility.Collapsed;
        LedgerHeroClearPendingButton.Visibility = Visibility.Collapsed;
    }

    private void SetLedgerHeroMessages(string? headerText, IReadOnlyList<AcademicProcessingLiveMessage>? messages, bool showGroupName)
    {
        if (LedgerHeroMessagesPanel is null) return;
        if (messages is null || messages.Count == 0)
        {
            LedgerHeroMessagesPanel.Visibility = Visibility.Collapsed;
            if (LedgerHeroMessagesExpander is not null) LedgerHeroMessagesExpander.IsExpanded = false;
            if (_ledgerHeroMessages.Count > 0) _ledgerHeroMessages.Clear();
            return;
        }
        LedgerHeroMessagesHeader.Text = headerText ?? "";
        LedgerHeroMessagesPanel.Visibility = Visibility.Visible;
        var next = messages.Select(message => new LedgerLiveMessageViewModel(message, showGroupName)).ToArray();
        ReconcileUniqueRows(_ledgerHeroMessages, next, item => item.Key, (left, right) => left.SameContent(right));
    }

    private static string JoinLedgerStatus(string? first, string? second) =>
        string.Join(" · ", new[] { first, second }.Where(part => !string.IsNullOrWhiteSpace(part)));

    private void RefreshLedgerView()
    {
        if (LedgerList is null) return;
        if (_page != DrawerPage.Ledger)
        {
            StopLedgerTick();
            return;
        }
        LedgerFilterAllButton.IsChecked = _ledgerFilter == LedgerFilter.All;
        if (LedgerFilterChatSummaryButton is not null) LedgerFilterChatSummaryButton.IsChecked = _ledgerFilter == LedgerFilter.ChatSummary;
        if (LedgerFilterGroupMemoryButton is not null) LedgerFilterGroupMemoryButton.IsChecked = _ledgerFilter == LedgerFilter.GroupMemory;
        LedgerFilterFailedButton.IsChecked = _ledgerFilter == LedgerFilter.Failed;
        LedgerFilterExtractedButton.IsChecked = _ledgerFilter == LedgerFilter.Extracted;
        LedgerFilterSkippedButton.IsChecked = _ledgerFilter == LedgerFilter.Skipped;

        RefreshLedgerHeroCard();

        var all = _snapshot.ProcessingLedger ?? [];
        var liveStates = ComputeRunLiveStates(all, _snapshot.ProcessingLiveState);
        var matchedRuns = all.Where(run => _ledgerFilter switch
        {
            LedgerFilter.ChatSummary => run.Mode == AcademicProcessingRunMode.ChatSummary,
            LedgerFilter.GroupMemory => run.Mode == AcademicProcessingRunMode.GroupMemory,
            LedgerFilter.Failed => run.Status != AcademicProcessingRunStatus.Succeeded ||
                run.Entries.Any(entry => entry.Outcome == AcademicProcessingEntryOutcome.Failed),
            LedgerFilter.Extracted => run.CreatedCount + run.UpdatedCount + run.NoticeCount > 0,
            LedgerFilter.Skipped => run.SkippedCount > 0,
            _ => true
        }).ToArray();
        var filtered = matchedRuns.Select(run => new LedgerRunViewModel(run, liveStates.GetValueOrDefault(run.Id))).ToArray();

        ReconcileUniqueRows(_ledgerRuns, filtered, row => row.Id, (left, right) => left.SameContent(right));
        LedgerList.Visibility = Visible(filtered.Length > 0);

        var fragments = (_snapshot.OpenFragments ?? []).Select(fragment => new LedgerFragmentViewModel(fragment)).ToArray();
        LedgerFragmentsCard.Visibility = Visible(fragments.Length > 0);
        LedgerFragmentsHeader.Text = $"存疑碎片（{fragments.Length}）";
        ReconcileUniqueRows(_ledgerFragments, fragments, fragment => fragment.Id, (left, right) => left.SameContent(right));

        var usageRuns = _ledgerFilter == LedgerFilter.All ? _snapshot.RecordedProcessingLedger :
            matchedRuns.SelectMany(run => run.PreviousFailedAttempts.Prepend(run)).DistinctBy(run => run.Id).ToArray();
        var totalDuration = TimeSpan.FromTicks(usageRuns.Sum(run => Math.Max(0, (run.FinishedAtUtc - run.StartedAtUtc).Ticks)));
        var reported = usageRuns.Where(run => run.TokenUsage is not null).ToArray();
        var total = reported.Aggregate((AcademicRunTokenUsage?)null, (sum, run) => AcademicRunTokenUsage.Sum(sum, run.TokenUsage));
        LedgerUsageTotalText.Visibility = Visible(matchedRuns.Length > 0 && (total is not null || totalDuration.TotalSeconds >= 0.2));
        var durationNote = totalDuration.TotalSeconds >= 0.2 ? $"累计耗时 {FormatDuration(totalDuration)}" : null;
        var usageNote = total is null ? null : $"{total.Describe()}（合计 {total.InputTokens + total.OutputTokens:N0} token）";
        var composition = usageRuns.Aggregate((AcademicRequestComposition?)null, (sum, run) => AcademicRequestComposition.Sum(sum, run.InputComposition));
        var compositionNote = composition is { TotalCharacters: > 0 } ? composition.DescribeShares() : null;
        var scopeLabel = _ledgerFilter == LedgerFilter.All ? $"已保存的 {usageRuns.Count} 批记录" : $"当前筛选 {usageRuns.Count} 批记录";
        if (usageRuns.Count > matchedRuns.Length) scopeLabel += $"，显示 {matchedRuns.Length} 张卡";
        LedgerUsageTotalText.Text = matchedRuns.Length == 0 ? "" :
            $"{scopeLabel}（{reported.Length} 批有用量记录）：" +
            string.Join(" · ", new[] { durationNote, usageNote }.Where(part => !string.IsNullOrWhiteSpace(part))) +
            (compositionNote is null ? "" : "\n" + compositionNote);

        LedgerEmptyText.Visibility = Visible(filtered.Length == 0);
        LedgerEmptyText.Text = all.Count == 0
            ? "还没有整理流水记录。开启自动整理或手动整理后，每次批次都会在这里完整留痕。"
            : "当前筛选条件下没有对应的整理批次。";
        ClearLedgerButton.IsEnabled = !_busy && all.Count > 0;
    }

    private static void ReconcileUniqueRows<T>(ObservableCollection<T> current, IReadOnlyList<T> next,
        Func<T, string> key, Func<T, T, bool> sameContent)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = true;
        foreach (var item in next)
            if (!seen.Add(key(item))) { unique = false; break; }
        if (unique)
        {
            ReconcileRows(current, next, key, sameContent);
            return;
        }
        current.Clear();
        foreach (var item in next) current.Add(item);
    }

    private async void LedgerHeroFlush_OnClick(object sender, RoutedEventArgs args)
    {
        await RunAsync(_source.FlushQuietWindowAsync, "未能立即封批整理，请重试。");
    }

    private async void LedgerHeroRefresh_OnClick(object sender, RoutedEventArgs args)
    {
        const string title = "确认开始全面刷新";
        const string message = "「全面刷新」会补扫近 7 天已授权群消息、重排队近 3 天未建项消息，并重新核对近期已保存事项，会消耗较多模型额度。\n\n确定要开始全面刷新吗？";
        var owner = Window.GetWindow(this);
        var answer = owner is not null
            ? MessageBox.Show(owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        await RunAsync(_source.RefreshAsync, "未能开始全面刷新，请重试。");
    }

    private async void LedgerHeroClearPending_OnClick(object sender, RoutedEventArgs args)
    {
        const string title = "清空待处理队列";
        const string message = "确定清空当前待处理队列并取消未完成的全面刷新吗？\n\n清空后这些排队消息将跳过本次自动整理，之后恢复自动整理时只会处理新收到的消息；已保存的事项、日程和整理流水记录不受影响。";
        var owner = Window.GetWindow(this);
        var answer = owner is not null
            ? MessageBox.Show(owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            : MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;
        await RunAsync(_source.ClearPendingQueueAsync, "未能清空待处理队列，请重试。");
    }

    private async void LedgerHeroRetryFailed_OnClick(object sender, RoutedEventArgs args) =>
        await RunAsync(_source.RetryFailedNotificationsAsync, "未能将失败通知重新排队，请重试。");

    private async void LedgerHeroRetry_OnClick(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(_heroRetryRunId)) return;
        await RerunLedgerBatchAsync(_heroRetryRunId);
    }

    private async void RetryLedgerRun_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: LedgerRunViewModel { CanRetry: true } run }) return;
        await RerunLedgerBatchAsync(run.Id);
    }

    private bool _choosingBatchRerun;

    /// <summary>
    /// Re-runs a batch as the advanced option says: replace what the earlier reading produced and the user has not
    /// touched, add only, or ask each time. The option is read fresh; it can change while the drawer is open.
    /// </summary>
    private async Task RerunLedgerBatchAsync(string runId)
    {
        if (_busy || _detached || _choosingBatchRerun) return;
        _choosingBatchRerun = true;
        bool? replace;
        try
        {
            // The options sit behind the workflow lock that background readers hold for seconds; read them off the UI thread.
            var rerun = (await Task.Run(() => _source.AdvancedOptions)).BatchRerun;
            if (_detached) return;
            replace = rerun switch
            {
                AcademicBatchRerun.AddOnly => false,
                AcademicBatchRerun.AskEachTime => AskBatchRerun(),
                _ => true
            };
        }
        catch (Exception)
        {
            if (!_detached) SetActionError("未能安排重新整理这一批，请重试。");
            return;
        }
        finally { _choosingBatchRerun = false; }
        if (replace is not { } replaceEarlierResults) return;
        await RunAsync(() => _source.RetryLedgerRunAsync(runId, replaceEarlierResults), "未能安排重新整理这一批，请重试。");
    }

    /// <summary>True replaces the untouched earlier results, false adds only, null cancels.</summary>
    private bool? AskBatchRerun()
    {
        const string title = "重新整理这一批";
        const string message = "上一次整理出、你还没处理过的事项，要换成这次的新结果吗？你处理过的事项都会保留。\n\n" +
            "是：替换没动过的结果\n否：只新增\n取消：不重新整理";
        var owner = Window.GetWindow(this);
        var answer = owner is not null
            ? MessageBox.Show(owner, message, title, MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel)
            : MessageBox.Show(message, title, MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        return answer switch
        {
            MessageBoxResult.Yes => true,
            MessageBoxResult.No => false,
            _ => null
        };
    }

    private async void CloseFragment_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: LedgerFragmentViewModel fragment }) return;
        await RunAsync(() => _source.CloseFragmentAsync(fragment.Id), "未能清掉这条存疑碎片，请重试。");
    }

    internal sealed class LedgerFragmentViewModel(AcademicOpenFragment fragment)
    {
        public string Id { get; } = fragment.Id;
        public string MetaLabel { get; } =
            $"{fragment.Source.GroupName} · {fragment.Source.SentAtUtc.ToOffset(TimeSpan.FromHours(8)):MM-dd HH:mm}";
        public string Quote { get; } = fragment.Quote;
        public string Missing { get; } = fragment.Missing;

        internal bool SameContent(LedgerFragmentViewModel other) =>
            string.Equals(Id, other.Id, StringComparison.Ordinal) &&
            string.Equals(MetaLabel, other.MetaLabel, StringComparison.Ordinal) &&
            string.Equals(Quote, other.Quote, StringComparison.Ordinal) &&
            string.Equals(Missing, other.Missing, StringComparison.Ordinal);
    }

    private async void ClearLedger_OnClick(object sender, RoutedEventArgs args)
    {
        await RunAsync(() => _source.ClearProcessingLedgerAsync(), "未能清空整理流水，请重试。");
    }

    private async void OpenLedgerEntryEvidence_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: LedgerEntryViewModel { CanOpenSource: true } entry }) return;
        var source = new AcademicSource(entry.MessageId, entry.GroupId, entry.GroupName, entry.SentAtUtc,
            IsCommunity: entry.IsCommunity);
        await RunAsync(() => _source.OpenEvidenceAsync(source), "暂时无法打开这条 QQ 原消息。");
    }

    private async void OpenLedgerHeroMessageEvidence_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: LedgerLiveMessageViewModel { CanOpenSource: true } message }) return;
        var source = new AcademicSource(message.MessageId, message.GroupId, message.GroupName, message.SentAtUtc,
            IsCommunity: message.IsCommunity);
        await RunAsync(() => _source.OpenEvidenceAsync(source), "暂时无法打开这条 QQ 原消息。");
    }

    internal sealed class LedgerLiveMessageViewModel
    {
        private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);

        internal LedgerLiveMessageViewModel(AcademicProcessingLiveMessage message, bool showGroupName)
        {
            MessageId = message.MessageId;
            GroupId = message.GroupId;
            GroupName = message.GroupName;
            SentAtUtc = message.SentAtUtc;
            IsCommunity = message.IsCommunity;
            Key = $"{message.GroupId}:{message.MessageId}";
            CanOpenSource = !string.IsNullOrWhiteSpace(message.MessageId) &&
                !string.IsNullOrWhiteSpace(message.GroupId) &&
                message.SentAtUtc != default;
            var sentLabel = message.SentAtUtc == default ? "" : message.SentAtUtc.ToOffset(Beijing).ToString("MM-dd HH:mm");
            HeaderLabel = string.Join(" · ", new[]
            {
                showGroupName ? message.GroupName : null,
                string.IsNullOrWhiteSpace(message.SenderName) ? null : message.SenderName,
                sentLabel
            }.Where(part => !string.IsNullOrWhiteSpace(part)));
            MetaLabel = message.MediaCount > 0 ? $"含 {message.MediaCount} 份图/文" : "";
            HasMeta = MetaLabel.Length > 0;
            TextPreview = string.IsNullOrWhiteSpace(message.TextPreview) ? "（无正文，含图片或附件）" : message.TextPreview;
        }

        public string Key { get; }
        public string MessageId { get; }
        public string GroupId { get; }
        public string GroupName { get; }
        public DateTimeOffset SentAtUtc { get; }
        public bool IsCommunity { get; }
        public bool CanOpenSource { get; }
        public string HeaderLabel { get; }
        public string MetaLabel { get; }
        public bool HasMeta { get; }
        public string TextPreview { get; }

        internal bool SameContent(LedgerLiveMessageViewModel other) =>
            string.Equals(Key, other.Key, StringComparison.Ordinal) &&
            SentAtUtc == other.SentAtUtc &&
            IsCommunity == other.IsCommunity &&
            CanOpenSource == other.CanOpenSource &&
            string.Equals(HeaderLabel, other.HeaderLabel, StringComparison.Ordinal) &&
            string.Equals(MetaLabel, other.MetaLabel, StringComparison.Ordinal) &&
            string.Equals(TextPreview, other.TextPreview, StringComparison.Ordinal);
    }

    internal static string FormatDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return "0s";
        if (duration.TotalSeconds < 60) return $"{duration.TotalSeconds:F1}s";
        var totalSeconds = (int)Math.Round(duration.TotalSeconds);
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;
        return hours > 0 ? $"{hours}小时{minutes:D2}分{seconds:D2}秒" : $"{minutes}分{seconds:D2}秒";
    }

    internal static string FormatTimeRange(DateTimeOffset startedAtUtc, DateTimeOffset finishedAtUtc)
    {
        var beijing = TimeSpan.FromHours(8);
        var start = startedAtUtc.ToOffset(beijing);
        var finish = finishedAtUtc.ToOffset(beijing);
        var duration = finishedAtUtc - startedAtUtc;
        if (duration < TimeSpan.FromMilliseconds(200))
            return $"触发 {start:MM-dd HH:mm:ss}";
        var endText = start.Date == finish.Date ? finish.ToString("HH:mm:ss") : finish.ToString("MM-dd HH:mm:ss");
        return $"触发 {start:MM-dd HH:mm:ss} → 完成 {endText} · 耗时 {FormatDuration(duration)}";
    }

    private static string FormatEffort(string? effort) => effort switch
    {
        "none" => "关闭思考",
        "low" => "低",
        "medium" => "中",
        "high" => "高",
        "xhigh" => "超高",
        "max" => "最高",
        _ => ""
    };

    private static string BuildRunSummary(AcademicProcessingRunRecord run)
    {
        if (run.Mode == AcademicProcessingRunMode.ChatSummary)
        {
            var chatParts = new List<string> { $"读 {run.MessageCount:N0} 条" };
            if (run.PlannedBatchCount > 0 && run.BatchCount > run.PlannedBatchCount)
                chatParts.Add($"规划 {run.PlannedBatchCount} 段 → 实际拆为 {run.BatchCount} 段");
            else if (run.BatchCount > 0)
                chatParts.Add($"分 {run.BatchCount} 段");
            if (run.Status == AcademicProcessingRunStatus.Succeeded) chatParts.Add($"提取 {run.CreatedCount} 项");
            if (run.ReviewRequestCount > 0) chatParts.Add($"文字复核 {run.ReviewRequestCount} 次");
            return string.Join(" · ", chatParts);
        }
        if (run.Mode == AcademicProcessingRunMode.GroupMemory)
        {
            var memParts = new List<string>();
            if (run.BatchCount > 0) memParts.Add($"范围 {run.BatchCount} 个群");
            if (run.CreatedCount > 0) memParts.Add($"更新 {run.CreatedCount} 个");
            if (run.SkippedCount > 0) memParts.Add($"无新增 {run.SkippedCount} 个");
            if (run.MessageCount > 0) memParts.Add($"读 {run.MessageCount:N0} 条");
            return memParts.Count == 0 ? "群聊记忆检查" : string.Join(" · ", memParts);
        }
        var parts = new List<string> { $"读 {run.MessageCount:N0} 条" };
        if (run.CreatedCount > 0) parts.Add($"建 {run.CreatedCount} 项");
        if (run.UpdatedCount > 0) parts.Add($"更新 {run.UpdatedCount} 项");
        if (run.NoticeCount > 0) parts.Add($"通知 {run.NoticeCount} 条");
        var repeated = run.Entries.Count(entry => entry.Outcome == AcademicProcessingEntryOutcome.Duplicate);
        if (repeated > 0) parts.Add($"重复通知 {repeated} 条");
        if (run.SkippedCount > 0) parts.Add($"跳过 {run.SkippedCount} 条");
        if (run.LookupRounds > 0) parts.Add($"补查 {run.LookupRounds} 轮");
        if (run.RepairRequested > 0) parts.Add($"修复轮修正 {run.RepairFixed}/{run.RepairRequested} 条");
        if (run.ReviewRequestCount > 0) parts.Add($"AI复核 {run.ReviewRequestCount} 次");
        var heldBack = run.Status == AcademicProcessingRunStatus.Succeeded
            ? run.Entries.Count(entry => entry.Outcome == AcademicProcessingEntryOutcome.Failed) : 0;
        if (heldBack > 0) parts.Add($"退回重试 {heldBack} 条");
        return string.Join(" · ", parts);
    }

    internal static Dictionary<string, LedgerLiveRunState> ComputeRunLiveStates(
        IReadOnlyList<AcademicProcessingRunRecord> allRuns,
        AcademicProcessingLiveState? live)
    {
        var result = new Dictionary<string, LedgerLiveRunState>(StringComparer.Ordinal);
        if (allRuns.Count == 0 || live is not { IsActive: true }) return result;

        var activeSources = live.ActiveMessages.Select(message =>
            (message.IsCommunity ? AcademicProcessingRunMode.Community : AcademicProcessingRunMode.Official,
                message.GroupId, message.MessageId, message.SentAtUtc)).ToHashSet();

        if (activeSources.Count == 0) return result;

        foreach (var run in allRuns)
        {
            foreach (var entry in run.Entries)
            {
                if (activeSources.Remove((run.Mode, run.GroupId, entry.MessageId, entry.SentAtUtc)) &&
                    (run.Status != AcademicProcessingRunStatus.Succeeded || entry.Outcome == AcademicProcessingEntryOutcome.Failed))
                    result[run.Id] = LedgerLiveRunState.Processing;
            }
            if (activeSources.Count == 0) break;
        }
        return result;
    }

    internal sealed class LedgerRunViewModel
    {
        internal LedgerRunViewModel(AcademicProcessingRunRecord run, LedgerLiveRunState liveState = LedgerLiveRunState.None)
        {
            Id = run.Id;
            GroupName = run.GroupName;
            TimeLabel = FormatTimeRange(run.StartedAtUtc, run.FinishedAtUtc);
            ModeLabel = run.Mode switch
            {
                AcademicProcessingRunMode.Official => "立即读取",
                AcademicProcessingRunMode.Community => "定时整理",
                AcademicProcessingRunMode.Recheck => "单条重核",
                AcademicProcessingRunMode.ChatImport => "对话录入",
                AcademicProcessingRunMode.ChatSummary => "对话总结",
                AcademicProcessingRunMode.GroupMemory => "群聊记忆",
                _ => "整理"
            };
            TriggerLabel = string.IsNullOrWhiteSpace(run.TriggerReason) ||
                string.Equals(run.TriggerReason, ModeLabel, StringComparison.Ordinal) ? "" : run.TriggerReason;
            HasTrigger = TriggerLabel.Length > 0;
            var heldBack = run.Status == AcademicProcessingRunStatus.Succeeded
                ? run.Entries.Count(entry => entry.Outcome == AcademicProcessingEntryOutcome.Failed)
                : 0;
            var allHeldBack = run.Status == AcademicProcessingRunStatus.Succeeded &&
                run.Entries.Length > 0 && heldBack == run.Entries.Length;
            IsFailed = run.Status != AcademicProcessingRunStatus.Succeeded || allHeldBack;
            var historicalMultiCallReview = run.Mode is AcademicProcessingRunMode.Official or AcademicProcessingRunMode.Community &&
                run.TokenUsage is { Requests: > 1 } &&
                run.Entries.All(entry => entry.MediaCount == 0);
            IsAssisted = !IsFailed && (heldBack > 0 || run.RepairRequested > 0 || run.ReviewRequestCount > 0 ||
                run.LookupRounds > 0 || historicalMultiCallReview);
            IsProcessing = liveState != LedgerLiveRunState.None;
            CardTone = IsProcessing ? AcademicCardTone.LedgerProcessing
                : IsFailed ? AcademicCardTone.LedgerFailed
                : IsAssisted ? AcademicCardTone.LedgerAssisted
                : AcademicCardTone.LedgerSuccess;
            StatusLabel = liveState switch
            {
                LedgerLiveRunState.Processing => "重新整理中",
                LedgerLiveRunState.Queued => "排队等待中",
                _ => run.Status switch
                {
                    AcademicProcessingRunStatus.Rejected => "未通过核验",
                    AcademicProcessingRunStatus.Failed => "未处理",
                    _ when allHeldBack => "全部退回重试",
                    _ when heldBack > 0 => "部分退回重试",
                    _ when run.RepairRequested > 0 => "修复后已消化",
                    _ when run.ReviewRequestCount > 0 => run.Mode == AcademicProcessingRunMode.ChatSummary ? "复核后已完成" : "复核后已消化",
                    _ when run.LookupRounds > 0 => "补查后已消化",
                    _ when IsAssisted => "复核后已消化",
                    _ => run.Mode is AcademicProcessingRunMode.ChatSummary or AcademicProcessingRunMode.GroupMemory
                        ? "已完成" : "已消化"
                }
            };
            IsExpanded = false;
            var effortLabel = FormatEffort(run.ReasoningEffort);
            ModelLabel = string.IsNullOrWhiteSpace(run.ModelId)
                ? ""
                : string.IsNullOrEmpty(effortLabel) ? run.ModelId : $"{run.ModelId}（{effortLabel}）";
            HasModel = ModelLabel.Length > 0;
            ErrorSummary = run.ErrorSummary ?? "";
            CanRetry = run.Mode is AcademicProcessingRunMode.Official or AcademicProcessingRunMode.Community && run.Entries.Length > 0;
            SummaryLabel = BuildRunSummary(run);
            var localDuplicateOnly = run.ModelId is null && run.Entries.Length > 0 &&
                run.Entries.All(entry => entry.Outcome == AcademicProcessingEntryOutcome.Duplicate);
            UsageLabel = run.TokenUsage is { } usage
                ? $"用量：{usage.Describe()}（合计 {usage.InputTokens + usage.OutputTokens:N0} token）"
                : localDuplicateOnly ? "程序比对 · 0 token" : "用量：无记录（服务商未提供，或为早于用量记录的批次）";
            if (run.PreviousFailedAttempts.Count > 0)
            {
                var attempts = run.PreviousFailedAttempts.Prepend(run);
                SummaryLabel += $" · 失败 {run.PreviousFailedAttempts.Count + 1} 次 · 最近原因：{FailureReason(run)}";
                ErrorSummary = string.Join(Environment.NewLine, attempts.Select(attempt =>
                    $"{FormatTimeRange(attempt.StartedAtUtc, attempt.FinishedAtUtc)} · {FailureReason(attempt)}"));
                UsageLabel = "最近一次" + UsageLabel;
            }
            HasError = ErrorSummary.Length > 0;
            CompositionLabel = run.InputComposition is { TotalCharacters: > 0 } sent ? sent.Describe() : "";
            HasComposition = CompositionLabel.Length > 0;
            StageTimingLabel = string.IsNullOrWhiteSpace(run.StageTimingSummary)
                ? ""
                : $"耗时拆解：{run.StageTimingSummary}";
            HasStageTiming = StageTimingLabel.Length > 0;

            RawModelOutput = run.RawModelOutput ?? "";
            HasRawModelOutput = RawModelOutput.Length > 0;
            RawModelOutputHeader = HasRawModelOutput
                ? $"查看模型提交的原始输出（{RawModelOutput.Split('\n').Length} 行）"
                : "";

            ContextSummary = run.ContextSummary ?? "";
            HasContextSummary = ContextSummary.Length > 0;

            var isCommunity = run.Mode == AcademicProcessingRunMode.Community;
            var canOpenSource = run.Mode is AcademicProcessingRunMode.Official or AcademicProcessingRunMode.Community or AcademicProcessingRunMode.Recheck;
            Entries = run.Entries.Select(entry => new LedgerEntryViewModel(entry, run.GroupId, run.GroupName, isCommunity, canOpenSource, run.Mode)).ToArray();
        }

        private static string FailureReason(AcademicProcessingRunRecord run)
        {
            if (!string.IsNullOrWhiteSpace(run.ErrorSummary)) return run.ErrorSummary;
            var reasons = run.Entries.Where(entry => entry.Outcome == AcademicProcessingEntryOutcome.Failed)
                .Select(entry => entry.DecisionReason).Where(reason => !string.IsNullOrWhiteSpace(reason)).Distinct();
            var description = string.Join("；", reasons);
            return description.Length > 0 ? description : "未记录具体原因";
        }

        public string Id { get; }
        public string GroupName { get; }
        public string TimeLabel { get; }
        public string ModeLabel { get; }
        public string TriggerLabel { get; }
        public bool HasTrigger { get; }
        public string StatusLabel { get; }
        public bool IsFailed { get; }
        public bool IsAssisted { get; }
        public bool IsProcessing { get; }
        public AcademicCardTone CardTone { get; }
        public bool IsExpanded { get; set; }
        public string ModelLabel { get; }
        public bool HasModel { get; }
        public string SummaryLabel { get; }
        public string UsageLabel { get; }
        public string CompositionLabel { get; }
        public bool HasComposition { get; }
        public string StageTimingLabel { get; }
        public bool HasStageTiming { get; }
        public string ErrorSummary { get; }
        public bool HasError { get; }
        public bool CanRetry { get; }
        public string RawModelOutput { get; }
        public bool HasRawModelOutput { get; }
        public string RawModelOutputHeader { get; }
        public string ContextSummary { get; }
        public bool HasContextSummary { get; }
        public LedgerEntryViewModel[] Entries { get; }

        internal bool SameContent(LedgerRunViewModel other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (!string.Equals(Id, other.Id, StringComparison.Ordinal) ||
                !string.Equals(GroupName, other.GroupName, StringComparison.Ordinal) ||
                !string.Equals(TimeLabel, other.TimeLabel, StringComparison.Ordinal) ||
                !string.Equals(ModeLabel, other.ModeLabel, StringComparison.Ordinal) ||
                !string.Equals(TriggerLabel, other.TriggerLabel, StringComparison.Ordinal) ||
                !string.Equals(StatusLabel, other.StatusLabel, StringComparison.Ordinal) ||
                IsFailed != other.IsFailed ||
                IsAssisted != other.IsAssisted ||
                IsProcessing != other.IsProcessing ||
                CardTone != other.CardTone ||
                !string.Equals(ModelLabel, other.ModelLabel, StringComparison.Ordinal) ||
                !string.Equals(SummaryLabel, other.SummaryLabel, StringComparison.Ordinal) ||
                !string.Equals(UsageLabel, other.UsageLabel, StringComparison.Ordinal) ||
                !string.Equals(CompositionLabel, other.CompositionLabel, StringComparison.Ordinal) ||
                !string.Equals(StageTimingLabel, other.StageTimingLabel, StringComparison.Ordinal) ||
                !string.Equals(ErrorSummary, other.ErrorSummary, StringComparison.Ordinal) ||
                CanRetry != other.CanRetry ||
                !string.Equals(RawModelOutput, other.RawModelOutput, StringComparison.Ordinal) ||
                !string.Equals(ContextSummary, other.ContextSummary, StringComparison.Ordinal) ||
                Entries.Length != other.Entries.Length)
                return false;
            for (var index = 0; index < Entries.Length; index++)
                if (!Entries[index].SameContent(other.Entries[index])) return false;
            return true;
        }
    }

    internal sealed class LedgerEntryViewModel
    {
        private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);

        internal LedgerEntryViewModel(AcademicProcessingRunEntry entry, string groupId, string groupName,
            bool isCommunity, bool canOpenSource, AcademicProcessingRunMode mode = AcademicProcessingRunMode.Official)
        {
            MessageId = entry.MessageId;
            GroupId = groupId;
            GroupName = groupName;
            SentAtUtc = entry.SentAtUtc;
            IsCommunity = isCommunity;
            CanOpenSource = canOpenSource && entry.SentAtUtc != default;
            SentLabel = entry.SentAtUtc == default ? "" : entry.SentAtUtc.ToOffset(Beijing).ToString("MM-dd HH:mm");
            SenderLabel = string.IsNullOrWhiteSpace(entry.SenderName) ? SentLabel : $"{entry.SenderName} · {SentLabel}";
            TextPreview = string.IsNullOrWhiteSpace(entry.TextPreview) ? "（无正文，含图片或附件）" : entry.TextPreview;
            OutcomeLabel = mode switch
            {
                AcademicProcessingRunMode.ChatSummary => entry.Outcome == AcademicProcessingEntryOutcome.Failed ? "未完成" : "全量总结",
                AcademicProcessingRunMode.GroupMemory => entry.Outcome switch
                {
                    AcademicProcessingEntryOutcome.Failed => "未完成",
                    AcademicProcessingEntryOutcome.Background => "无新增",
                    _ => "已更新"
                },
                _ => entry.Outcome switch
                {
                    AcademicProcessingEntryOutcome.Created => "新建事项",
                    AcademicProcessingEntryOutcome.Updated => "更新事项",
                    AcademicProcessingEntryOutcome.Cancelled => "取消事项",
                    AcademicProcessingEntryOutcome.Notice => "纯知晓通知",
                    AcademicProcessingEntryOutcome.Duplicate => "重复通知",
                    AcademicProcessingEntryOutcome.Unrelated => "归入无关",
                    AcademicProcessingEntryOutcome.RejectedByRule => "手动拒收",
                    AcademicProcessingEntryOutcome.Failed => "未处理",
                    _ => "背景跳过"
                }
            };
            IsFailed = entry.Outcome == AcademicProcessingEntryOutcome.Failed;
            IsRejectedByRule = entry.Outcome == AcademicProcessingEntryOutcome.RejectedByRule;
            DecisionReason = entry.DecisionReason ?? "";
            HasDecisionReason = DecisionReason.Length > 0;
            ItemsLabel = entry.ItemTitles.Length == 0 ? "" : "产出：" + string.Join("、", entry.ItemTitles);
            HasItems = ItemsLabel.Length > 0;
            var meta = new List<string>();
            if (entry.ContextCount > 0) meta.Add($"上下文 {entry.ContextCount} 条");
            if (entry.MediaCount > 0) meta.Add($"图/文材料 {entry.MediaCount} 份");
            MetaLabel = string.Join(" · ", meta);
            HasMeta = MetaLabel.Length > 0;
        }

        public string MessageId { get; }
        public string GroupId { get; }
        public string GroupName { get; }
        public DateTimeOffset SentAtUtc { get; }
        public bool IsCommunity { get; }
        public bool CanOpenSource { get; }
        public string SentLabel { get; }
        public string SenderLabel { get; }
        public string TextPreview { get; }
        public string OutcomeLabel { get; }
        public bool IsFailed { get; }
        public bool IsRejectedByRule { get; }
        public string DecisionReason { get; }
        public bool HasDecisionReason { get; }
        public string ItemsLabel { get; }
        public bool HasItems { get; }
        public string MetaLabel { get; }
        public bool HasMeta { get; }

        internal bool SameContent(LedgerEntryViewModel other) =>
            string.Equals(MessageId, other.MessageId, StringComparison.Ordinal) &&
            string.Equals(GroupId, other.GroupId, StringComparison.Ordinal) &&
            string.Equals(GroupName, other.GroupName, StringComparison.Ordinal) &&
            SentAtUtc == other.SentAtUtc &&
            IsCommunity == other.IsCommunity &&
            CanOpenSource == other.CanOpenSource &&
            string.Equals(SenderLabel, other.SenderLabel, StringComparison.Ordinal) &&
            string.Equals(TextPreview, other.TextPreview, StringComparison.Ordinal) &&
            string.Equals(OutcomeLabel, other.OutcomeLabel, StringComparison.Ordinal) &&
            IsFailed == other.IsFailed &&
            IsRejectedByRule == other.IsRejectedByRule &&
            string.Equals(DecisionReason, other.DecisionReason, StringComparison.Ordinal) &&
            string.Equals(ItemsLabel, other.ItemsLabel, StringComparison.Ordinal) &&
            string.Equals(MetaLabel, other.MetaLabel, StringComparison.Ordinal);
    }
}
