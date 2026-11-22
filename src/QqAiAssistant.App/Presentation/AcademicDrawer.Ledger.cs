using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    private enum LedgerFilter { All, Failed, Extracted, Skipped }

    private LedgerFilter _ledgerFilter = LedgerFilter.All;
    private readonly ObservableCollection<LedgerRunViewModel> _ledgerRuns = [];
    private DispatcherTimer? _ledgerTick;
    private string? _heroRetryRunId;

    private void LedgerTab_OnClick(object sender, RoutedEventArgs args) => SelectPage(DrawerPage.Ledger);

    private void LedgerFilterAll_OnClick(object sender, RoutedEventArgs args) => SetLedgerFilter(LedgerFilter.All);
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

        if (live is { IsActive: true })
        {
            var elapsed = live.ActiveStartedAtUtc is { } started
                ? Math.Max(0, (int)Math.Floor((now - started).TotalSeconds))
                : 0;
            LedgerHeroDot.Fill = new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06));
            LedgerHeroTitle.Text = "整理中";
            LedgerHeroMeta.Text = string.Join(" · ", new[]
            {
                live.ActiveGroupName,
                live.ActiveStartedAtUtc is not null ? $"已跑 {elapsed}s" : null,
                live.PendingCount > 0 ? $"待处理 {live.PendingCount} 条" : null
            }.Where(part => !string.IsNullOrWhiteSpace(part)));
            LedgerHeroSubtitle.Text = live.ActiveStage ?? "正在交给模型分析并核对原文…";
            LedgerHeroSubtitle.Foreground = (Brush)FindResource("InkBrush");
            LedgerHeroFlushButton.Visibility = Visibility.Collapsed;
            LedgerHeroRefreshButton.Visibility = Visibility.Collapsed;
            LedgerHeroRetryButton.Visibility = Visibility.Collapsed;
            UpdateLedgerTick(active: true);
            return;
        }

        if (live is { QuietWaitingGroups.Count: > 0 })
        {
            var totalWaiting = live.QuietWaitingGroups.Sum(group => group.MessageCount);
            var parts = live.QuietWaitingGroups.Take(3).Select(group =>
            {
                var remaining = group.ReadyAtUtc - now;
                var countdown = remaining <= TimeSpan.Zero
                    ? "即将打包"
                    : remaining.TotalMinutes >= 1
                        ? $"约 {(int)remaining.TotalMinutes} 分 {remaining.Seconds:D2} 秒后打包"
                        : $"约 {Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds))} 秒后打包";
                return $"{group.GroupName} {group.MessageCount} 条（{countdown}）";
            }).ToArray();
            var more = live.QuietWaitingGroups.Count > 3 ? $" 等 {live.QuietWaitingGroups.Count} 个群" : "";
            LedgerHeroDot.Fill = new SolidColorBrush(Color.FromRgb(0x6B, 0x4E, 0x71));
            LedgerHeroTitle.Text = "静默打包等待中";
            LedgerHeroMeta.Text = $"缓冲 {totalWaiting} 条新消息";
            LedgerHeroSubtitle.Text = string.Join("；", parts) + more;
            LedgerHeroSubtitle.Foreground = (Brush)FindResource("InkBrush");
            LedgerHeroFlushButton.Visibility = Visibility.Visible;
            LedgerHeroFlushButton.IsEnabled = !_busy;
            LedgerHeroRefreshButton.Visibility = Visibility.Visible;
            LedgerHeroRefreshButton.IsEnabled = !_busy;
            LedgerHeroRetryButton.Visibility = Visibility.Collapsed;
            UpdateLedgerTick(active: true);
            return;
        }

        UpdateLedgerTick(active: false);

        if (latest is null)
        {
            LedgerHeroDot.Fill = new SolidColorBrush(Color.FromRgb(0x9E, 0x9E, 0x9E));
            LedgerHeroTitle.Text = "空闲";
            LedgerHeroMeta.Text = "";
            LedgerHeroSubtitle.Text = "等待第一批学业消息（开启自动整理，或在对话框点「整理为事项」后即可留痕）。";
            LedgerHeroSubtitle.Foreground = (Brush)FindResource("MutedInkBrush");
            LedgerHeroFlushButton.Visibility = Visibility.Collapsed;
            LedgerHeroRefreshButton.Visibility = Visibility.Collapsed;
            LedgerHeroRetryButton.Visibility = Visibility.Collapsed;
            return;
        }

        var latestTime = latest.FinishedAtUtc.ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm");
        if (latest.Status != AcademicProcessingRunStatus.Succeeded)
        {
            LedgerHeroDot.Fill = new SolidColorBrush(Color.FromRgb(0xB7, 0x1C, 0x1C));
            LedgerHeroTitle.Text = "空闲 · 最近一批未处理";
            LedgerHeroMeta.Text = $"{latest.GroupName} · {latestTime}";
            LedgerHeroSubtitle.Text = string.IsNullOrWhiteSpace(latest.ErrorSummary)
                ? "最近一批处理失败，原文已保留，可点右侧重新整理。"
                : latest.ErrorSummary;
            LedgerHeroSubtitle.Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x1B, 0x1B));
            LedgerHeroFlushButton.Visibility = Visibility.Collapsed;
            LedgerHeroRefreshButton.Visibility = Visibility.Collapsed;
            var canRetry = latest.Mode is AcademicProcessingRunMode.Official or AcademicProcessingRunMode.Community && latest.Entries.Length > 0;
            _heroRetryRunId = canRetry ? latest.Id : null;
            LedgerHeroRetryButton.Visibility = Visible(canRetry);
            LedgerHeroRetryButton.IsEnabled = !_busy && canRetry;
            return;
        }

        LedgerHeroDot.Fill = new SolidColorBrush(Color.FromRgb(0x2E, 0x7D, 0x32));
        LedgerHeroTitle.Text = "空闲";
        LedgerHeroMeta.Text = $"{latest.GroupName} · {latestTime}";
        LedgerHeroSubtitle.Text = $"最近一批已消化 · {BuildRunSummary(latest)}";
        LedgerHeroSubtitle.Foreground = (Brush)FindResource("MutedInkBrush");
        LedgerHeroFlushButton.Visibility = Visibility.Collapsed;
        LedgerHeroRefreshButton.Visibility = Visibility.Collapsed;
        LedgerHeroRetryButton.Visibility = Visibility.Collapsed;
    }

    private void RefreshLedgerView()
    {
        if (LedgerList is null) return;
        LedgerFilterAllButton.IsChecked = _ledgerFilter == LedgerFilter.All;
        LedgerFilterFailedButton.IsChecked = _ledgerFilter == LedgerFilter.Failed;
        LedgerFilterExtractedButton.IsChecked = _ledgerFilter == LedgerFilter.Extracted;
        LedgerFilterSkippedButton.IsChecked = _ledgerFilter == LedgerFilter.Skipped;

        RefreshLedgerHeroCard();

        var all = _snapshot.ProcessingLedger ?? [];
        var filtered = all.Where(run => _ledgerFilter switch
        {
            LedgerFilter.Failed => run.Status != AcademicProcessingRunStatus.Succeeded ||
                run.Entries.Any(entry => entry.Outcome == AcademicProcessingEntryOutcome.Failed),
            LedgerFilter.Extracted => run.CreatedCount + run.UpdatedCount + run.NoticeCount > 0,
            LedgerFilter.Skipped => run.SkippedCount > 0,
            _ => true
        }).Select(run => new LedgerRunViewModel(run)).ToArray();

        _ledgerRuns.Clear();
        foreach (var row in filtered) _ledgerRuns.Add(row);

        var fragments = (_snapshot.OpenFragments ?? []).Select(fragment => new LedgerFragmentViewModel(fragment)).ToArray();
        LedgerFragmentsCard.Visibility = Visible(fragments.Length > 0);
        LedgerFragmentsHeader.Text = $"存疑碎片（{fragments.Length}）";
        LedgerFragmentsList.ItemsSource = fragments;

        var reported = all.Where(run => run.TokenUsage is not null).ToArray();
        var total = reported.Aggregate((AcademicRunTokenUsage?)null, (sum, run) => AcademicRunTokenUsage.Sum(sum, run.TokenUsage));
        LedgerUsageTotalText.Visibility = Visible(total is not null);
        LedgerUsageTotalText.Text = total is null ? "" :
            $"已保存的 {all.Count} 批合计（{reported.Length} 批有用量记录）：{total.Describe()}";

        LedgerEmptyText.Visibility = Visible(filtered.Length == 0);
        LedgerEmptyText.Text = all.Count == 0
            ? "还没有整理流水记录。开启自动整理或手动整理后，每次批次都会在这里完整留痕。"
            : "当前筛选条件下没有对应的整理批次。";
        ClearLedgerButton.IsEnabled = !_busy && all.Count > 0;
    }

    private async void LedgerHeroFlush_OnClick(object sender, RoutedEventArgs args)
    {
        await RunAsync(_source.FlushQuietWindowAsync, "未能立即封批整理，请重试。");
    }

    private async void LedgerHeroRefresh_OnClick(object sender, RoutedEventArgs args)
    {
        await RunAsync(_source.RefreshAsync, "未能开始全面刷新，请重试。");
    }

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

    private static string BuildRunSummary(AcademicProcessingRunRecord run)
    {
        var parts = new List<string> { $"读 {run.MessageCount} 条" };
        if (run.CreatedCount > 0) parts.Add($"建 {run.CreatedCount} 项");
        if (run.UpdatedCount > 0) parts.Add($"更新 {run.UpdatedCount} 项");
        if (run.NoticeCount > 0) parts.Add($"通知 {run.NoticeCount} 条");
        if (run.SkippedCount > 0) parts.Add($"跳过 {run.SkippedCount} 条");
        var duration = run.FinishedAtUtc - run.StartedAtUtc;
        if (duration.TotalSeconds >= 0.2) parts.Add($"耗时 {duration.TotalSeconds:F1}s");
        if (run.LookupRounds > 0) parts.Add($"补查 {run.LookupRounds} 轮");
        if (run.RepairRequested > 0) parts.Add($"修复轮修正 {run.RepairFixed}/{run.RepairRequested} 条");
        var heldBack = run.Status == AcademicProcessingRunStatus.Succeeded
            ? run.Entries.Count(entry => entry.Outcome == AcademicProcessingEntryOutcome.Failed) : 0;
        if (heldBack > 0) parts.Add($"退回重试 {heldBack} 条");
        return string.Join(" · ", parts);
    }

    internal sealed class LedgerRunViewModel
    {
        private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);

        internal LedgerRunViewModel(AcademicProcessingRunRecord run)
        {
            Id = run.Id;
            GroupName = run.GroupName;
            TimeLabel = run.FinishedAtUtc.ToOffset(Beijing).ToString("MM-dd HH:mm");
            ModeLabel = run.Mode switch
            {
                AcademicProcessingRunMode.Official => "立即读取",
                AcademicProcessingRunMode.Community => "定时整理",
                AcademicProcessingRunMode.Recheck => "单条重核",
                AcademicProcessingRunMode.ChatImport => "对话录入",
                _ => "整理"
            };
            StatusLabel = run.Status switch
            {
                AcademicProcessingRunStatus.Succeeded => "已消化",
                AcademicProcessingRunStatus.Rejected => "未通过核验",
                _ => "未处理"
            };
            IsFailed = run.Status != AcademicProcessingRunStatus.Succeeded;
            ModelLabel = string.IsNullOrWhiteSpace(run.ModelId) ? "" : run.ModelId;
            HasModel = ModelLabel.Length > 0;
            ErrorSummary = run.ErrorSummary ?? "";
            HasError = ErrorSummary.Length > 0;
            CanRetry = run.Mode is AcademicProcessingRunMode.Official or AcademicProcessingRunMode.Community && run.Entries.Length > 0;
            SummaryLabel = BuildRunSummary(run);
            UsageLabel = run.TokenUsage is { } usage ? "用量：" + usage.Describe() : "用量：无记录（服务商未提供，或为早于用量记录的批次）";

            RawModelOutput = run.RawModelOutput ?? "";
            HasRawModelOutput = RawModelOutput.Length > 0;
            RawModelOutputHeader = HasRawModelOutput
                ? $"查看模型提交的原始输出（{RawModelOutput.Split('\n').Length} 行）"
                : "";

            ContextSummary = run.ContextSummary ?? "";
            HasContextSummary = ContextSummary.Length > 0;

            var isCommunity = run.Mode == AcademicProcessingRunMode.Community;
            var canOpenSource = run.Mode is AcademicProcessingRunMode.Official or AcademicProcessingRunMode.Community or AcademicProcessingRunMode.Recheck;
            Entries = run.Entries.Select(entry => new LedgerEntryViewModel(entry, run.GroupId, run.GroupName, isCommunity, canOpenSource)).ToArray();
        }

        public string Id { get; }
        public string GroupName { get; }
        public string TimeLabel { get; }
        public string ModeLabel { get; }
        public string StatusLabel { get; }
        public bool IsFailed { get; }
        public string ModelLabel { get; }
        public bool HasModel { get; }
        public string SummaryLabel { get; }
        public string UsageLabel { get; }
        public string ErrorSummary { get; }
        public bool HasError { get; }
        public bool CanRetry { get; }
        public string RawModelOutput { get; }
        public bool HasRawModelOutput { get; }
        public string RawModelOutputHeader { get; }
        public string ContextSummary { get; }
        public bool HasContextSummary { get; }
        public LedgerEntryViewModel[] Entries { get; }
    }

    internal sealed class LedgerEntryViewModel
    {
        private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);

        internal LedgerEntryViewModel(AcademicProcessingRunEntry entry, string groupId, string groupName, bool isCommunity, bool canOpenSource)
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
            OutcomeLabel = entry.Outcome switch
            {
                AcademicProcessingEntryOutcome.Created => "新建事项",
                AcademicProcessingEntryOutcome.Updated => "更新事项",
                AcademicProcessingEntryOutcome.Cancelled => "取消事项",
                AcademicProcessingEntryOutcome.Notice => "纯知晓通知",
                AcademicProcessingEntryOutcome.Unrelated => "归入无关",
                AcademicProcessingEntryOutcome.RejectedByRule => "手动拒收",
                AcademicProcessingEntryOutcome.Failed => "未处理",
                _ => "背景跳过"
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
    }
}
