using System.Collections.ObjectModel;
using System.ComponentModel;
using QqAiAssistant.App.Services;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private ICoverageTimelineSource? _coverageSource;
    private bool _coverageDirty;
    private bool _coverageReading;
    private long _coverageVersion;
    private CancellationTokenSource? _coverageReadCancellation;
    private CancellationTokenSource? _coverageDebounceCancellation;
    private QueryScope? _questionCoverageCheck;
    private CoverageTimelineSegment? _coverageSelection;
    private string _coverageSummary = "选择会话，查看这段时间的收录状态";
    private string _coverageDetails = string.Empty;
    public ObservableCollection<CoverageTimelineSegment> CoverageTimelineSegments { get; } = [];
    public string CoverageTimelineSummary { get => _coverageSummary; private set => SetProperty(ref _coverageSummary, value); }
    public string CoverageTimelineDetails { get => _coverageDetails; private set => SetProperty(ref _coverageDetails, value); }
    public bool HasCoverageTimelineDetails => CoverageTimelineDetails.Length > 0;
    public AsyncRelayCommand RetryCoverageSegmentCommand { get; private set; } = null!;
    public RelayCommand CloseCoverageDetailsCommand { get; private set; } = null!;
    public Task CoverageTimelineRefreshTask { get; private set; } = Task.CompletedTask;

    public void ConfigureCoverageTimeline(ICoverageTimelineSource source)
    {
        if (_coverageSource is not null) throw new InvalidOperationException("Timeline is already configured.");
        _coverageSource = source ?? throw new ArgumentNullException(nameof(source));
        RetryCoverageSegmentCommand = new AsyncRelayCommand(RetryCoverageSegmentAsync,
            () => !_disposed && !_aiBusy && _coverageSelection is not null && _liveSession is IArchiveRefreshSession);
        CloseCoverageDetailsCommand = new RelayCommand(() =>
        { _coverageSelection = null; CoverageTimelineDetails = string.Empty; OnPropertyChanged(nameof(HasCoverageTimelineDetails)); });
        source.CoverageTimelineChanged += CoverageSourceChanged;
        PropertyChanged += CoverageViewModelChanged;
        TimeRange.RangeChanged += CoverageRangeChanged;
        TimeRange.PropertyChanged += CoverageTimeRangeChanged;
        _lifetime.Token.Register(() =>
        {
            source.CoverageTimelineChanged -= CoverageSourceChanged;
            PropertyChanged -= CoverageViewModelChanged;
            TimeRange.RangeChanged -= CoverageRangeChanged;
            TimeRange.PropertyChanged -= CoverageTimeRangeChanged;
            _coverageReadCancellation?.Cancel();
            _coverageDebounceCancellation?.Cancel();
            _coverageBoardReadCancellation?.Cancel();
            _coverageBoardDebounce?.Cancel();
        });
        QueueCoverageRefresh(scopeChanged: true);
        QueueCoverageBoardRefresh(scopeChanged: true);
    }

    private void CoverageSourceChanged() { QueueCoverageRefresh(false); QueueCoverageBoardRefresh(false); }
    private void CoverageRangeChanged(object? sender, EventArgs args) { QueueCoverageRefresh(true); QueueCoverageBoardRefresh(true); }
    private void CoverageTimeRangeChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(TimeRangeViewModel.IsTimelineInteracting)) return;
        // Invalidate an outstanding snapshot before the first handle movement.
        // Ending the interaction schedules one trailing read for its final scope.
        QueueCoverageRefresh(scopeChanged: TimeRange.IsTimelineInteracting, restartDebounce: true);
        QueueCoverageBoardRefresh(scopeChanged: TimeRange.IsTimelineInteracting);
    }
    private void CoverageViewModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SelectedCount)) QueueCoverageRefresh(true);
        if (args.PropertyName != nameof(IsAiBusy)) return;
        RetryCoverageSegmentCommand?.NotifyCanExecuteChanged();
        _retryCoverageBoardSegmentCommand?.NotifyCanExecuteChanged();
    }
    private void QueueCoverageRefresh(bool scopeChanged, bool restartDebounce = false)
    {
        if (_disposed || _coverageSource is null) return;
        _coverageDirty = true;
        if (scopeChanged || restartDebounce) _coverageDebounceCancellation?.Cancel();
        if (scopeChanged)
        {
            _coverageVersion++;
            _coverageReadCancellation?.Cancel();
            SelectCoverageSegment(null);
            PublishCoveragePlaceholder("正在读取这段时间的状态；读完前显示为加载中。", CoverageTimelineState.Loading);
        }
        if (TimeRange.IsTimelineInteracting) return;
        if (!_coverageReading) CoverageTimelineRefreshTask = RefreshCoverageLoopAsync();
    }

    private QueryScope? BeginQuestionCoverageCheck(IArchiveReadinessSession readiness, QueryScope scope)
    {
        if (_coverageSource is null || readiness is not IQuestionArchiveReadinessSession) return null;
        var now = TimeRange.CaptureUtcNow();
        var end = scope.EndUtcExclusive > now ? now : scope.EndUtcExclusive;
        if (end <= scope.StartUtcInclusive) return null;
        var start = ArchiveRangeReadinessPlanner.QuestionFreshStart(scope.StartUtcInclusive, end);
        var check = new QueryScope(scope.GroupIds, start, end);
        _questionCoverageCheck = check;
        PublishCoverageSegments(CoverageTimelineSegments.ToArray());
        return check;
    }

    private void EndQuestionCoverageCheck(QueryScope? check)
    {
        if (check is null || !ReferenceEquals(_questionCoverageCheck, check)) return;
        _questionCoverageCheck = null;
        // Leave the current color visible while awaiting fresh receipts. A read that
        // began before the check ended could contain old receipts and no live activity.
        _coverageReadCancellation?.Cancel();
        QueueCoverageRefresh(false);
    }

    private void PublishCoverageSegments(IReadOnlyList<CoverageTimelineSegment> segments)
    {
        if (_questionCoverageCheck is { } check)
        {
            segments = segments.Select(segment =>
            {
                if (segment.EndUtc <= check.StartUtcInclusive || segment.StartUtc >= check.EndUtcExclusive)
                    return segment;
                var states = segment.Conversations.Select(item =>
                    check.GroupIds.Contains(item.ScopeKey) &&
                    item.State is not (CoverageTimelineState.RequestFinished or CoverageTimelineState.Failed)
                        ? item with { State = CoverageTimelineState.Synchronizing, Reason = "本次提问正在核对这段来源记录。" }
                        : item).ToArray();
                return segment with { State = CoverageTimelinePlanner.Aggregate(states), Conversations = states };
            }).ToArray();
        }
        ReplaceCoverageSegments(segments);
        if (_coverageSelection is { } selected)
            SelectCoverageSegment(segments.FirstOrDefault(item => item.StartUtc == selected.StartUtc && item.EndUtc == selected.EndUtc));
    }

    private async Task RefreshCoverageLoopAsync()
    {
        _coverageReading = true;
        try
        {
            while (_coverageDirty && !_disposed)
            {
                if (TimeRange.IsTimelineInteracting) break;
                _coverageDirty = false;
                // Range edits restart the trailing wait. Source-only bursts are
                // coalesced without starving status reads during a long backfill.
                using (var debounce = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
                {
                    _coverageDebounceCancellation = debounce;
                    try { await Task.Delay(700, debounce.Token); }
                    catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested) { continue; }
                    finally
                    {
                        if (ReferenceEquals(_coverageDebounceCancellation, debounce)) _coverageDebounceCancellation = null;
                    }
                }
                if (_disposed || TimeRange.IsTimelineInteracting) continue;
                _coverageDirty = false;
                var version = _coverageVersion;
                var scope = CaptureSelectedLocalScope();
                if (scope is null)
                { PublishCoveragePlaceholder(string.Empty, CoverageTimelineState.Unknown); continue; }
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                _coverageReadCancellation = cancellation;
                try
                {
                    var snapshot = await _coverageSource!.ReadCoverageTimelineAsync(scope, CoverageTimelinePlanner.DisplayBucketCount, cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (_disposed || version != _coverageVersion || TimeRange.IsTimelineInteracting) continue;
                    // Dense metadata aggregation can be expensive across many conversations.
                    // Keep it off the UI thread, then revalidate the range before publishing.
                    var segments = await Task.Run(() => CoverageTimelinePlanner.Build(snapshot), cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (_disposed || version != _coverageVersion || TimeRange.IsTimelineInteracting) continue;
                    PublishCoverageSegments(segments);
                    CoverageTimelineSummary = CoverageScopeLabel(scope) + " · 点色条查看详情";
                }
                catch (OperationCanceledException) { }
                catch (Exception)
                {
                    if (!_disposed && version == _coverageVersion)
                        PublishCoveragePlaceholder("时间状态暂未读取成功；灰色表示尚未核对，可稍后重试。", CoverageTimelineState.Unknown);
                }
                finally { if (ReferenceEquals(_coverageReadCancellation, cancellation)) _coverageReadCancellation = null; }
            }
        }
        catch (OperationCanceledException) { }
        finally { _coverageReading = false; }
    }
    private void PublishCoveragePlaceholder(string reason, CoverageTimelineState state)
    {
        var scope = CaptureSelectedLocalScope();
        if (scope is null)
        {
            CoverageTimelineSegments.Clear();
            CoverageTimelineSummary = TimeRange.IsValid
                ? "选择会话，查看这段时间的收录状态" : "请选择有效时间范围，查看收录状态";
            return;
        }
        var conversations = scope.GroupIds.Select(key => new CoverageTimelineConversationStatus(key,
            Groups.FirstOrDefault(group => group.GroupId == key)?.DisplayName ?? "所选会话",
            state, 0, 0, reason)).ToArray();
        const int buckets = CoverageTimelinePlanner.DisplayBucketCount;
        var step = Math.Max(1, (scope.EndUtcExclusive.UtcTicks - scope.StartUtcInclusive.UtcTicks + buckets - 1) / buckets);
        var segments = new List<CoverageTimelineSegment>(buckets);
        for (var index = 0; index < buckets; index++)
        {
            var start = scope.StartUtcInclusive.UtcTicks + index * step;
            if (start >= scope.EndUtcExclusive.UtcTicks) break;
            segments.Add(new(new DateTimeOffset(start, TimeSpan.Zero),
                new DateTimeOffset(Math.Min(scope.EndUtcExclusive.UtcTicks, start + step), TimeSpan.Zero),
                state, conversations));
        }
        PublishCoverageSegments(segments);
        CoverageTimelineSummary = CoverageScopeLabel(scope) + " · " + reason;
    }
    private string CoverageScopeLabel(QueryScope scope)
    {
        var left = TimeZoneInfo.ConvertTime(scope.StartUtcInclusive, TimeRange.DisplayTimeZone);
        var right = TimeZoneInfo.ConvertTime(scope.EndUtcExclusive, TimeRange.DisplayTimeZone);
        return $"{left:MM-dd HH:mm} → {right:MM-dd HH:mm} · {scope.GroupIds.Count} 个会话";
    }
    private void ReplaceCoverageSegments(IReadOnlyList<CoverageTimelineSegment> segments)
    {
        // Keep a populated track mounted while changing its scope or metadata.
        // All replacements occur synchronously on the view-model's UI context.
        for (var index = 0; index < Math.Min(CoverageTimelineSegments.Count, segments.Count); index++)
            CoverageTimelineSegments[index] = segments[index];
        while (CoverageTimelineSegments.Count > segments.Count) CoverageTimelineSegments.RemoveAt(CoverageTimelineSegments.Count - 1);
        for (var index = CoverageTimelineSegments.Count; index < segments.Count; index++) CoverageTimelineSegments.Add(segments[index]);
    }
    public void SelectCoverageSegment(CoverageTimelineSegment? segment)
    {
        _coverageSelection = segment;
        if (segment is null) CoverageTimelineDetails = string.Empty;
        else
        {
            var start = TimeZoneInfo.ConvertTime(segment.StartUtc, TimeRange.DisplayTimeZone);
            var end = TimeZoneInfo.ConvertTime(segment.EndUtc, TimeRange.DisplayTimeZone);
            CoverageTimelineDetails = $"{start:MM-dd HH:mm} — {end:MM-dd HH:mm}\n{segment.Summary}\n" +
                string.Join("\n", segment.Conversations.Select(item => $"{item.DisplayName}：{CoverageTimelinePlanner.Label(item.State)} · {item.ArchivedMessages} 条归档；{item.Reason}"));
        }
        OnPropertyChanged(nameof(HasCoverageTimelineDetails));
        RetryCoverageSegmentCommand?.NotifyCanExecuteChanged();
    }
    private Task RetryCoverageSegmentAsync()
    {
        if (_coverageSelection is not { } selected || CaptureSelectedLocalScope() is not { } scope) return Task.CompletedTask;
        var version = _coverageVersion;
        return RetryCoverageRangeAsync(new QueryScope(scope.GroupIds, selected.StartUtc, selected.EndUtc), () => version == _coverageVersion);
    }

    // Backfills exactly one period for the given chats; the caller says whether its view still shows that period.
    private async Task RetryCoverageRangeAsync(QueryScope exact, Func<bool> stillCurrent)
    {
        if (_liveSession is not IArchiveRefreshSession refresh) return;
        _automaticArchiveSync?.Cancel();
        _manualArchiveSync?.Cancel();
        _manualArchiveSync?.Dispose();
        _manualArchiveSync = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var cancellation = _manualArchiveSync;
        _manualArchiveSyncRunning = true;
        var noticeBeforeRetry = WorkspaceNoticeMessage;
        try
        {
            var result = await SynchronizeCapturedRangeAsync(refresh, exact, cancellation.Token, forcedRefresh: refresh);
            if (!_disposed && stillCurrent())
            {
                if (result.NothingRequested)
                    AddApplicationNotice("这段时间尚未到来，没有可核对的来源记录；未发出请求，现有提示保留。");
                else if (result.RequestsFinished && result.Warnings.Count == 0)
                {
                    if (WorkspaceNoticeMessage == noticeBeforeRetry &&
                        (noticeBeforeRetry.Contains("来源", StringComparison.Ordinal) ||
                         noticeBeforeRetry.Contains("补查", StringComparison.Ordinal) ||
                         noticeBeforeRetry.Contains("同步", StringComparison.Ordinal)))
                        SetWorkspaceNotice(string.Empty, isError: false);
                    AddApplicationNotice("这段来源核对请求已结束；不保证 QQ 历史完整。");
                }
                else if (result.RequestsFinished)
                    SetWorkspaceNotice("这段来源翻页已结束；有内容冲突，已有原文保留。\n" + DescribeWarnings(result), isError: false);
                else
                {
                    var partial = result.Issues.Count > 0 && result.Issues.All(issue => issue.ErrorCode == HistoryFailureCode.Incomplete);
                    var unfinished = DescribeUnfinished(result);
                    var note = partial ? " 已有本地记录仍保留，可以继续补查。" : " 已有归档保留。";
                    var warnings = DescribeWarnings(result);
                    SetWorkspaceNotice(string.Join("\n", new[] { unfinished + note, AutoSyncIssueDetails, warnings }
                        .Where(text => text.Length > 0)), isError: !partial);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        { if (!_disposed) SetWorkspaceNotice("这段补查未完成：" + FailureReason(HistoryFailureClassifier.Classify(exception))); }
        finally
        {
            if (ReferenceEquals(_manualArchiveSync, cancellation)) _manualArchiveSyncRunning = false;
            QueueCoverageRefresh(false);
            QueueCoverageBoardRefresh(false);
        }
    }
}
