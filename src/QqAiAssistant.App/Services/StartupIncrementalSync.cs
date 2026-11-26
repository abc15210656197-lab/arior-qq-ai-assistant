using QqAiAssistant.Contracts.Messages;
using System.IO;

namespace QqAiAssistant.App.Services;

public interface IStartupInboxPreparationSession
{
    Task<StartupReceptionReadiness> WaitForReceptionReadyAsync(CancellationToken cancellationToken = default);
    Task<StartupIncrementalSyncResult> SyncStartupIncrementAsync(
        IProgress<StartupIncrementalSyncProgress>? progress = null, CancellationToken cancellationToken = default);
    Task PauseStartupReceptionAsync(CancellationToken cancellationToken = default);
}

public sealed record StartupReceptionReadiness(bool IsReady, bool TimedOut = false,
    HistoryFailureCode FailureCode = HistoryFailureCode.None)
{
    public string DisplayText => IsReady ? "QQ 实时收件通道已连接" : TimedOut
        ? "QQ 收件准备超时；尚未确认实时通道就绪，可重试或按已有归档进入。"
        : "QQ 实时收件通道尚未就绪，可重试或按已有归档进入。";
}

public enum StartupIncrementalSyncPhase { WaitingReception, CheckingMessages, Completed, Failed, TimedOut }
public sealed record StartupIncrementalSyncProgress(StartupIncrementalSyncPhase Phase, int TotalConversations,
    int CompletedConversations = 0, long ProcessedMessages = 0, long Pages = 0)
{
    public int ActiveConversationOrdinal { get; init; }
    public string DisplayText => Phase switch
    {
        StartupIncrementalSyncPhase.WaitingReception => "正在等待 QQ 实时收件通道连接…",
        StartupIncrementalSyncPhase.CheckingMessages => $"启动消息核对 · 已完成 {CompletedConversations}/{TotalConversations} 个会话" +
            (ActiveConversationOrdinal > 0 ? $" · 正在核对第 {ActiveConversationOrdinal} 个" : "") +
            // Locating an old gap can read many pages before any falls in range;
            // the page count is the visible sign that the source is advancing.
            $" · 已翻 {Pages} 页 · 累计处理 {ProcessedMessages} 条（含重复）",
        StartupIncrementalSyncPhase.Completed => $"启动新消息核对请求结束 · {CompletedConversations}/{TotalConversations} 个会话（不代表 QQ 历史完整）",
        StartupIncrementalSyncPhase.TimedOut => "启动核对等待新进度超时；已保存页保留，可重试未完成区段。",
        _ => "启动新消息核对尚未完成；已有归档保留，可重试或离线进入。"
    };
}

public sealed record StartupIncrementalSyncResult(bool RequestsFinished, bool TimedOut, int TotalConversations,
    int CompletedConversations, long ProcessedMessages, long Pages, int LimitedNewConversations,
    IReadOnlyList<ArchiveSyncIssue> Issues, IReadOnlyList<ArchiveSyncIssue> Warnings)
{
    public DateTimeOffset? CapturedEndUtc { get; init; }
    public bool HasPotentialRealtimeGap { get; init; }
    /// <summary>Unchecked, still non-green windows that do not hold startup: see Result().</summary>
    public IReadOnlyList<ArchiveSyncIssue> RejectedEmptyConversations { get; init; } = [];
    /// <summary>The kernel has no paging anchor yet (SnowLuma): unchecked and non-green, not holding startup.</summary>
    public IReadOnlyList<ArchiveSyncIssue> AnchorUnavailableConversations { get; init; } = [];
    /// <summary>Deferred to keep QQ request volume low; resumes on a later run, not holding startup.</summary>
    public IReadOnlyList<ArchiveSyncIssue> DeferredConversations { get; init; } = [];
    /// <summary>Timed out even after one startup retry; skipped so startup can enter and surfaced in workspace.</summary>
    public IReadOnlyList<ArchiveSyncIssue> TimedOutConversations { get; init; } = [];
    public string DisplayText => new StartupIncrementalSyncProgress(RequestsFinished
        ? StartupIncrementalSyncPhase.Completed : TimedOut ? StartupIncrementalSyncPhase.TimedOut : StartupIncrementalSyncPhase.Failed,
        TotalConversations, CompletedConversations, ProcessedMessages, Pages).DisplayText +
        (LimitedNewConversations == 0 ? "" : $" {LimitedNewConversations} 个新会话仅核对最近 24 小时，更早历史未补查。") +
        (TimedOutConversations.Count == 0 ? "" :
            $" {TimedOutConversations.Count} 个会话重试一次后仍超时，已跳过以便先进入，可在工作台补查。") +
        (RejectedEmptyConversations.Count == 0 ? "" :
            $" {RejectedEmptyConversations.Count} 个本地尚无消息的会话被 QQ 拒绝读取最新记录，保持未核对，可在工作台重试。") +
        (AnchorUnavailableConversations.Count == 0 ? "" :
            $" {AnchorUnavailableConversations.Count} 个会话在当前内核尚无翻页起点（启动后还没收到这些会话的新消息），保持未核对；收到新消息后可在工作台补查。") +
        (DeferredConversations.Count == 0 ? "" :
            $" {DeferredConversations.Count} 个会话为减少对 QQ 的请求只核对了一部分或暂缓核对，已保存断点，之后的启动或工作台补查会续传。") +
        (Warnings.Count == 0 ? "" : " 部分来源存在内容冲突，已保留归档原文并标记不确定性。") +
        (HasPotentialRealtimeGap ? " 实时通道曾报告缺口，本次固定截止时刻之后仍可能需要补查。" : "");
}

internal sealed record StartupConversationBaseline(string ScopeKey, DateTimeOffset StartUtc, bool IsLimitedNewConversation);
internal sealed record StartupConversationWindow(string ScopeKey, DateTimeOffset StartUtc, DateTimeOffset EndUtc,
    bool IsLimitedNewConversation, bool Completed);

/// <summary>Connection-independent startup ledger. Retry preserves exact pending start/end checkpoint identities.</summary>
internal sealed class StartupIncrementalSyncLedger
{
    private readonly Lock _sync = new();
    private readonly Dictionary<string, StartupConversationBaseline> _baselines = new(StringComparer.Ordinal);
    private readonly HashSet<string> _completed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ArchiveSyncIssue> _warnings = new(StringComparer.Ordinal);
    private string[] _current = [];
    private DateTimeOffset? _end;
    internal StartupIncrementalSyncLedger(string accountId) => AccountId = accountId;
    internal string AccountId { get; }
    internal bool IsFinished { get { lock (_sync) return _end.HasValue && _current.All(_completed.Contains); } }

    internal static StartupIncrementalSyncLedger Capture(string accountId, IReadOnlyList<DesktopGroup> catalog,
        DateTimeOffset capturedUtc, StartupIncrementalSyncLedger? previous = null,
        IReadOnlyDictionary<string, DateTimeOffset>? earliestRequested = null, bool recentActivityKnown = true,
        bool emptyPrivateChatsNeverPage = false)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        var ledger = previous is not null && previous.AccountId == accountId && !previous.IsFinished
            ? previous : new StartupIncrementalSyncLedger(accountId);
        var current = catalog.Where(item => item.Conversation?.IsCurrent == true).ToArray();
        if (current.Length > ConversationLimits.MaximumSelected ||
            current.Any(item => item.Conversation!.Identity.AccountId != accountId) ||
            current.Select(item => item.GroupId).Distinct(StringComparer.Ordinal).Count() != current.Length)
            throw new InvalidDataException("Invalid startup conversation catalog.");
        // A private chat with no archived message and no QQ recent-contact activity
        // within the new-conversation window has nothing for startup to reconcile;
        // QQ refuses the newest page of such an empty chat. Realtime intake archives
        // a first message and includes it next time; workspace backfill can still
        // request it (user-approved 2026-10-25). When QQ's recent contacts could not
        // be read this connection, activity is unknown and nothing is skipped.
        if (recentActivityKnown)
            current = current.Where(item => !IsQuietEmptyPrivate(item, capturedUtc)).ToArray();
        // A kernel that never pages an empty private chat (SnowLuma: QQ refuses its newest page on every
        // startup) would only add QQ requests. Realtime intake still archives a first message and an
        // explicit backfill can still ask. Other kernels keep the rule above: unknown activity skips nothing.
        else if (emptyPrivateChatsNeverPage)
            current = current.Where(item => !(item.Conversation!.Identity.Kind == ConversationKind.Private && item.LastMessageUtc is null)).ToArray();
        lock (ledger._sync)
        {
            ledger._current = current.Select(item => item.GroupId).ToArray();
            foreach (var item in current)
            {
                var limited = item.LastMessageUtc is null;
                var start = item.LastMessageUtc is { } last
                    ? last > DateTimeOffset.MinValue.AddSeconds(1) ? last.AddSeconds(-1) : DateTimeOffset.MinValue
                    : capturedUtc.AddHours(-24);
                if (earliestRequested?.TryGetValue(item.GroupId, out var requested) == true && requested < start)
                { start = requested; limited = false; }
                if (ledger._baselines.TryGetValue(item.GroupId, out var earlier))
                {
                    start = start < earlier.StartUtc ? start : earlier.StartUtc;
                    if (start < earlier.StartUtc)
                    {
                        // A finished receipt only covers its old window, not newly discovered earlier gaps.
                        ledger._completed.Remove(item.GroupId);
                        ledger._warnings.Remove(item.GroupId);
                    }
                }
                ledger._baselines[item.GroupId] = new(item.GroupId, start,
                    limited || (earlier?.IsLimitedNewConversation ?? false));
            }
        }
        return ledger;
    }

    private static bool IsQuietEmptyPrivate(DesktopGroup item, DateTimeOffset capturedUtc) =>
        item.Conversation!.Identity.Kind == ConversationKind.Private && item.LastMessageUtc is null &&
        (item.Conversation.LastActivityUtc is not { } activity || activity < capturedUtc.AddHours(-24));

    internal void CaptureEnd(DateTimeOffset utc) { lock (_sync) _end ??= utc; }
    internal IReadOnlyList<StartupConversationWindow> Snapshot()
    {
        lock (_sync)
        {
            if (_end is not { } end) return [];
            return _current.Select(key =>
            {
                var item = _baselines[key];
                return new StartupConversationWindow(key, item.StartUtc < end ? item.StartUtc : end.AddSeconds(-1),
                    end, item.IsLimitedNewConversation, _completed.Contains(key));
            }).ToArray();
        }
    }
    internal int Count { get { lock (_sync) return _current.Length; } }
    internal IReadOnlyList<string> ScopeKeys { get { lock (_sync) return _current.ToArray(); } }
    // While a startup run is under way, windows it has not concluded yet (success or failure) are shown as loading.
    private readonly HashSet<string> _concluded = new(StringComparer.Ordinal);
    private bool _running;
    internal void BeginRun() { lock (_sync) { _running = true; _concluded.Clear(); } }
    internal void MarkConcluded(string key) { lock (_sync) _concluded.Add(key); }
    internal void EndRun() { lock (_sync) { _running = false; _concluded.Clear(); } }

    /// <summary>The windows the running startup check has yet to conclude; none outside a run.</summary>
    internal IReadOnlyList<(string ScopeKey, DateTimeOffset StartUtc, DateTimeOffset EndUtc)> PendingWindows(DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            if (!_running) return [];
            var end = _end ?? nowUtc;
            return _current.Where(key => !_completed.Contains(key) && !_concluded.Contains(key) && _baselines.ContainsKey(key))
                .Select(key => (key, _baselines[key].StartUtc < end ? _baselines[key].StartUtc : end.AddSeconds(-1), end)).ToArray();
        }
    }

    internal void MarkCompleted(string key, IReadOnlyList<ArchiveSyncIssue> warnings)
    {
        lock (_sync)
        {
            _completed.Add(key);
            foreach (var warning in warnings) if (warning.ScopeKey == key) _warnings[key] = warning;
        }
    }
    internal IReadOnlyList<ArchiveSyncIssue> Warnings { get { lock (_sync) return _warnings.Values.ToArray(); } }
}

/// <summary>Pure orchestration over closed health signals and an injected read-only history source.</summary>
internal sealed class StartupIncrementalSyncCoordinator
{
    internal static readonly TimeSpan MaximumSourceDuration = TimeSpan.FromMinutes(2);
    internal const int MaximumIncompleteForwardRetries = 4;
    private readonly StartupIncrementalSyncLedger _ledger;
    private readonly Func<bool> _isCurrent;
    private readonly Func<StartupConversationWindow, CancellationToken, Task<ArchiveRangeReadiness>> _refresh;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly CancellationTokenSource _budget = new();
    private readonly TimeSpan _inactivityDuration;
    private readonly CancellationTokenSource _superseded = new();
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    // Owned by the current SyncAsync under _syncGate; rebuilt for every attempt.
    private readonly HashSet<string> _emptyAfterRequest = new(StringComparer.Ordinal);
    private readonly Lock _state = new();
    private TaskCompletionSource _changed = NewSignal();
    private ReceptionHealthState _health = ReceptionHealthState.Starting;
    private CancellationTokenSource? _activeSync;
    private DesktopHistoryProgress? _history;
    private IProgress<StartupIncrementalSyncProgress>? _activeProgress;
    private long _processedBeforeCurrent;
    private long _pagesBeforeCurrent;
    // One window may run several gap requests; each restarts its own counts.
    private long _processedEarlierGaps;
    private long _pagesEarlierGaps;
    private int _activeConversationOrdinal;
    private bool _hasPotentialRealtimeGap;

    internal StartupIncrementalSyncCoordinator(StartupIncrementalSyncLedger ledger, Func<bool> isCurrent,
        Func<StartupConversationWindow, CancellationToken, Task<ArchiveRangeReadiness>> refresh,
        Func<DateTimeOffset>? utcNow = null, TimeSpan? sourceDuration = null)
    {
        _ledger = ledger; _isCurrent = isCurrent; _refresh = refresh; _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        var duration = sourceDuration ?? MaximumSourceDuration;
        if (duration <= TimeSpan.Zero || duration > MaximumSourceDuration) throw new ArgumentOutOfRangeException(nameof(sourceDuration));
        _inactivityDuration = duration;
        _budget.CancelAfter(duration);
    }
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal void ObserveStatus(DesktopSessionStatus status)
    {
        IProgress<StartupIncrementalSyncProgress>? reporter = null;
        StartupIncrementalSyncProgress? update = null;
        lock (_state)
        {
            if (_superseded.IsCancellationRequested) return;
            if (status.HistoryProgress is { } history && _activeSync is { IsCancellationRequested: false })
            {
                if (history.Phase == DesktopHistoryPhase.Starting && _history is { Phase: not DesktopHistoryPhase.Starting } finished)
                {
                    // A later gap of the same window started from zero; keep the earlier gap's totals.
                    _processedEarlierGaps += finished.Processed;
                    _pagesEarlierGaps += finished.Pages;
                    _history = null;
                    RenewProgressBudget();
                }
                if (history.Pages > (_history?.Pages ?? 0) || history.Processed > (_history?.Processed ?? 0))
                    RenewProgressBudget();
                _history = history;
                reporter = _activeProgress;
                update = Progress(StartupIncrementalSyncPhase.CheckingMessages,
                    _processedBeforeCurrent + _processedEarlierGaps + history.Processed,
                    _pagesBeforeCurrent + _pagesEarlierGaps + history.Pages);
            }
            if (status.ReceptionHealth is { } health)
            {
                _health = health.State;
                _hasPotentialRealtimeGap |= health.HasPotentialGap;
                if (_health == ReceptionHealthState.Receiving)
                { _ledger.CaptureEnd(_utcNow()); if (_activeSync is null) RenewProgressBudget(); }
                if (_health is ReceptionHealthState.Reconnecting or ReceptionHealthState.Failed or ReceptionHealthState.Paused)
                    _activeSync?.Cancel();
                _changed.TrySetResult(); _changed = NewSignal();
            }
        }
        // Never invoke an external progress callback while holding state locks.
        if (update is not null) reporter?.Report(update);
    }
    internal void Cancel() { _superseded.Cancel(); lock (_state) _activeSync?.Cancel(); }

    internal async Task<StartupReceptionReadiness> WaitForReceptionReadyAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _budget.Token, _superseded.Token);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                linked.Token.ThrowIfCancellationRequested();
                if (!_isCurrent() || _superseded.IsCancellationRequested) return new(false, FailureCode: HistoryFailureCode.StateInvalid);
                Task changed;
                lock (_state)
                {
                    if (_health == ReceptionHealthState.Receiving) return new(true);
                    if (_health is ReceptionHealthState.Failed or ReceptionHealthState.Paused)
                        return new(false, FailureCode: _health == ReceptionHealthState.Failed ? HistoryFailureCode.StorageIo : HistoryFailureCode.SourceUnavailable);
                    changed = _changed.Task;
                }
                await changed.WaitAsync(linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { return new(false, _budget.IsCancellationRequested, _budget.IsCancellationRequested ? HistoryFailureCode.SourceUnavailable : HistoryFailureCode.StateInvalid); }
    }

    internal async Task<StartupIncrementalSyncResult> SyncAsync(IProgress<StartupIncrementalSyncProgress>? progress,
        CancellationToken cancellationToken)
    {
        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _emptyAfterRequest.Clear();
            // From here until this method returns, windows not yet concluded this run are shown as loading.
            _ledger.BeginRun();
            progress?.Report(new(StartupIncrementalSyncPhase.WaitingReception, _ledger.Count));
            var ready = await WaitForReceptionReadyAsync(cancellationToken).ConfigureAwait(false);
            if (!ready.IsReady) return Result([], ready.TimedOut, ready.FailureCode);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _budget.Token, _superseded.Token);
            lock (_state) { _activeSync = linked; _history = null; _activeProgress = progress; }
            var issues = new List<ArchiveSyncIssue>();
            long processed = 0, pages = 0;
            try
            {
                var windows = _ledger.Snapshot();
                for (var windowIndex = 0; windowIndex < windows.Count; windowIndex++)
                {
                    var window = windows[windowIndex];
                    if (window.Completed) continue;
                    linked.Token.ThrowIfCancellationRequested();
                    if (!_isCurrent()) return Result(issues, false, HistoryFailureCode.StateInvalid, processed, pages);
                    lock (_state)
                    {
                        if (_health != ReceptionHealthState.Receiving) return Result(issues, false, HistoryFailureCode.SourceUnavailable, processed, pages);
                        _history = null;
                        _processedEarlierGaps = 0;
                        _pagesEarlierGaps = 0;
                        _activeConversationOrdinal = windowIndex + 1;
                        _processedBeforeCurrent = processed;
                        _pagesBeforeCurrent = pages;
                    }
                    progress?.Report(Progress(StartupIncrementalSyncPhase.CheckingMessages, processed, pages));
                    ArchiveRangeReadiness result;
                    try { result = await _refresh(window, linked.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception exception)
                    { result = new(false, [new(window.ScopeKey, HistoryFailureClassifier.Classify(exception))]); }
                    // A single transient QQ timeout retries once; if it still times out, startup skips it and notifies in workspace.
                    if (!result.RequestsFinished && result.Issues.Count > 0 &&
                        result.Issues.All(issue => issue.ErrorCode == HistoryFailureCode.SourceTimeout) &&
                        !linked.Token.IsCancellationRequested && _isCurrent())
                    {
                        bool canRetry;
                        lock (_state) canRetry = _health == ReceptionHealthState.Receiving;
                        if (canRetry)
                        {
                            RenewProgressBudget();
                            try { result = await _refresh(window, linked.Token).ConfigureAwait(false); }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception exception)
                            { result = new(false, [new(window.ScopeKey, HistoryFailureClassifier.Classify(exception))]); }
                        }
                    }
                    // Under SnowLuma, an active group with >=1 page of offline messages returns Incomplete after each
                    // forward recovery batch (persisting that batch and advancing the local anchor). Hop forward a few
                    // times automatically so startup finishes cleanly; if still incomplete, it defers with a resumable checkpoint.
                    var incompleteRetries = 0;
                    while (!result.RequestsFinished && result.Issues.Count > 0 &&
                           result.Issues.All(issue => issue.ErrorCode == HistoryFailureCode.Incomplete) &&
                           incompleteRetries < MaximumIncompleteForwardRetries &&
                           !linked.Token.IsCancellationRequested && _isCurrent())
                    {
                        bool canRetry;
                        lock (_state) canRetry = _health == ReceptionHealthState.Receiving;
                        if (!canRetry) break;
                        incompleteRetries++;
                        RenewProgressBudget();
                        try { result = await _refresh(window, linked.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception exception)
                        { result = new(false, [new(window.ScopeKey, HistoryFailureClassifier.Classify(exception))]); }
                    }
                    linked.Token.ThrowIfCancellationRequested();
                    RenewProgressBudget(); // Advancing through a typed conversation result is real orchestration progress.
                    if (!_isCurrent()) return Result(issues, false, HistoryFailureCode.StateInvalid, processed, pages);
                    lock (_state)
                    {
                        processed += _processedEarlierGaps + (_history?.Processed ?? 0);
                        pages += _pagesEarlierGaps + (_history?.Pages ?? 0);
                        _activeConversationOrdinal = 0;
                    }
                    _ledger.MarkConcluded(window.ScopeKey);
                    if (result.RequestsFinished) _ledger.MarkCompleted(window.ScopeKey, result.Warnings);
                    else
                    {
                        issues.AddRange(result.Issues.Count == 0 ? [new(window.ScopeKey, HistoryFailureCode.SourceUnavailable)] : result.Issues);
                        if (result.HasNoArchivedMessages) _emptyAfterRequest.Add(window.ScopeKey);
                    }
                    progress?.Report(Progress(StartupIncrementalSyncPhase.CheckingMessages, processed, pages));
                    if (issues.Any(item => item.ErrorCode is HistoryFailureCode.StorageWriteDenied or HistoryFailureCode.StorageIo or
                        HistoryFailureCode.AccessDenied or HistoryFailureCode.InvalidData))
                        return Result(issues, false, issues[^1].ErrorCode, processed, pages);
                }
                linked.Token.ThrowIfCancellationRequested();
                if (!_isCurrent()) return Result(issues, false, HistoryFailureCode.StateInvalid, processed, pages);
                lock (_state)
                    if (_health != ReceptionHealthState.Receiving)
                        return Result(issues, false, HistoryFailureCode.SourceUnavailable, processed, pages);
                var final = Result(issues, false, HistoryFailureCode.None, processed, pages);
                progress?.Report(Progress(final.RequestsFinished ? StartupIncrementalSyncPhase.Completed : StartupIncrementalSyncPhase.Failed, processed, pages));
                // Progress callbacks and dispatched transport events may cancel
                // this very last step. Never publish a stale success afterward.
                linked.Token.ThrowIfCancellationRequested();
                if (!_isCurrent()) return Result(issues, false, HistoryFailureCode.StateInvalid, processed, pages);
                lock (_state)
                    if (_health != ReceptionHealthState.Receiving)
                        return Result(issues, false, HistoryFailureCode.SourceUnavailable, processed, pages);
                return final;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            { return Result(issues, _budget.IsCancellationRequested, HistoryFailureCode.SourceUnavailable, processed, pages); }
            finally
            {
                lock (_state)
                {
                    if (ReferenceEquals(_activeSync, linked))
                    { _activeSync = null; _activeProgress = null; _activeConversationOrdinal = 0; }
                }
            }
        }
        finally { _ledger.EndRun(); _syncGate.Release(); }
    }

    private StartupIncrementalSyncProgress Progress(StartupIncrementalSyncPhase phase, long processed, long pages) =>
        new(phase, _ledger.Count, _ledger.Snapshot().Count(item => item.Completed), processed, pages)
        { ActiveConversationOrdinal = _activeConversationOrdinal };
    private void RenewProgressBudget()
    {
        if (!_budget.IsCancellationRequested && !_superseded.IsCancellationRequested)
            _budget.CancelAfter(_inactivityDuration);
    }
    private StartupIncrementalSyncResult Result(IReadOnlyList<ArchiveSyncIssue> issues, bool timedOut,
        HistoryFailureCode fallback, long processed = 0, long pages = 0)
    {
        var windows = _ledger.Snapshot();
        var completed = windows.Count(item => item.Completed);
        var pending = windows.Where(item => !item.Completed).Select(item => new ArchiveSyncIssue(item.ScopeKey,
            issues.FirstOrDefault(issue => issue.ScopeKey == item.ScopeKey)?.ErrorCode ??
            (fallback == HistoryFailureCode.None ? HistoryFailureCode.SourceUnavailable : fallback))).ToList();
        if (windows.Count == 0)
            pending.AddRange(_ledger.ScopeKeys.Select(key => new ArchiveSyncIssue(key, fallback)));
        // QQ refused this run's request and the conversation still had no archived
        // message when the request ended, so nothing was read or is local to
        // reconcile. It is never counted as completed and stays non-green, but one
        // deterministic refusal must not hold every startup. A page stored before
        // a later refusal, any other code or mixed codes still block.
        var rejectedEmpty = windows.Where(item => !item.Completed && _emptyAfterRequest.Contains(item.ScopeKey) &&
                issues.Any(issue => issue.ScopeKey == item.ScopeKey) &&
                issues.Where(issue => issue.ScopeKey == item.ScopeKey).All(issue => issue.ErrorCode == HistoryFailureCode.SourceApiRejected))
            .Select(item => item.ScopeKey).ToHashSet(StringComparer.Ordinal);
        var rejected = pending.Where(issue => rejectedEmpty.Contains(issue.ScopeKey)).ToArray();
        pending.RemoveAll(issue => rejectedEmpty.Contains(issue.ScopeKey));
        // SnowLuma pages only from a sequence it stored after a live message; until then every
        // startup would hit the same conversations. They stay unchecked and non-green.
        var anchorless = windows.Where(item => !item.Completed && !rejectedEmpty.Contains(item.ScopeKey) &&
                issues.Any(issue => issue.ScopeKey == item.ScopeKey) &&
                issues.Where(issue => issue.ScopeKey == item.ScopeKey).All(issue => issue.ErrorCode == HistoryFailureCode.SourceNoHistoryAnchor))
            .Select(item => item.ScopeKey).ToHashSet(StringComparer.Ordinal);
        var noAnchor = pending.Where(issue => anchorless.Contains(issue.ScopeKey)).ToArray();
        pending.RemoveAll(issue => anchorless.Contains(issue.ScopeKey));
        // Budgeted, backed-off, or multi-batch forward catch-up still remaining after startup's bounded hops:
        // resumable, never green, not holding startup. Mixing with a missing anchor (another by-design limit)
        // does not hold startup either.
        var deferredKeys = windows.Where(item => !item.Completed && !rejectedEmpty.Contains(item.ScopeKey) && !anchorless.Contains(item.ScopeKey) &&
                issues.Any(issue => issue.ScopeKey == item.ScopeKey &&
                    issue.ErrorCode is HistoryFailureCode.RateLimitDeferred or HistoryFailureCode.Incomplete) &&
                issues.Where(issue => issue.ScopeKey == item.ScopeKey).All(issue =>
                    issue.ErrorCode is HistoryFailureCode.RateLimitDeferred or HistoryFailureCode.Incomplete or HistoryFailureCode.SourceNoHistoryAnchor))
            .Select(item => item.ScopeKey).ToHashSet(StringComparer.Ordinal);
        var deferred = pending.Where(issue => deferredKeys.Contains(issue.ScopeKey)).ToArray();
        pending.RemoveAll(issue => deferredKeys.Contains(issue.ScopeKey));
        // A conversation that still only timed out after its one startup retry is skipped so startup can enter,
        // stays non-green, and is surfaced in the workspace for manual backfill.
        var timedOutKeys = windows.Where(item => !item.Completed && !rejectedEmpty.Contains(item.ScopeKey) &&
                !anchorless.Contains(item.ScopeKey) && !deferredKeys.Contains(item.ScopeKey) &&
                issues.Any(issue => issue.ScopeKey == item.ScopeKey) &&
                issues.Where(issue => issue.ScopeKey == item.ScopeKey).All(issue => issue.ErrorCode == HistoryFailureCode.SourceTimeout))
            .Select(item => item.ScopeKey).ToHashSet(StringComparer.Ordinal);
        var timedOutList = pending.Where(issue => timedOutKeys.Contains(issue.ScopeKey)).ToArray();
        pending.RemoveAll(issue => timedOutKeys.Contains(issue.ScopeKey));
        return new(windows.Count == _ledger.Count && completed + rejected.Length + noAnchor.Length + deferred.Length + timedOutList.Length == _ledger.Count && !timedOut && fallback == HistoryFailureCode.None,
            timedOut, _ledger.Count, completed, processed, pages, windows.Count(item => item.IsLimitedNewConversation),
            pending.AsReadOnly(), _ledger.Warnings)
        {
            CapturedEndUtc = windows.FirstOrDefault()?.EndUtc, HasPotentialRealtimeGap = _hasPotentialRealtimeGap,
            RejectedEmptyConversations = Array.AsReadOnly(rejected),
            AnchorUnavailableConversations = Array.AsReadOnly(noAnchor),
            DeferredConversations = Array.AsReadOnly(deferred),
            TimedOutConversations = Array.AsReadOnly(timedOutList)
        };
    }
}
