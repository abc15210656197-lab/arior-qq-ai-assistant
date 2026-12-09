using System.Collections.Concurrent;
using QqAiAssistant.App.Models;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession : IStartupInboxPreparationSession
{
    private static readonly IReadOnlySet<string> EmptyStartupBackfillGroups = new HashSet<string>(StringComparer.Ordinal);
    private StartupIncrementalSyncLedger? _startupLedger;
    private StartupIncrementalSyncCoordinator? _startupPreparation;
    private HistoryPageBudget? _startupPageBudget;
    private ConcurrentDictionary<string, int>? _activeStartupBackfillGroups;
    private int _activeStartupBackfillRuns;
    private bool _startupStatusSubscribed;

    internal bool IsStartupBackfillRunning => Volatile.Read(ref _activeStartupBackfillRuns) > 0;

    internal void BeginStartupBackfillRun()
    {
        if (Interlocked.Increment(ref _activeStartupBackfillRuns) == 1)
            AcademicMessageArchived?.Invoke();
    }

    internal void EndStartupBackfillRun()
    {
        while (true)
        {
            var current = Volatile.Read(ref _activeStartupBackfillRuns);
            if (current <= 0) return;
            if (Interlocked.CompareExchange(ref _activeStartupBackfillRuns, current - 1, current) == current) break;
        }
        AcademicMessageArchived?.Invoke();
    }

    internal void BeginStartupBackfillGroup(string groupId)
    {
        var active = _activeStartupBackfillGroups ?? Interlocked.CompareExchange(
            ref _activeStartupBackfillGroups, new(StringComparer.Ordinal), null) ?? _activeStartupBackfillGroups!;
        active.AddOrUpdate(groupId, 1, static (_, count) => count + 1);
    }

    internal void EndStartupBackfillGroup(string groupId)
    {
        var active = Volatile.Read(ref _activeStartupBackfillGroups);
        if (active is null) return;
        while (active.TryGetValue(groupId, out var count))
        {
            if (count <= 1)
            {
                if (active.TryRemove(new KeyValuePair<string, int>(groupId, count))) break;
            }
            else if (active.TryUpdate(groupId, count - 1, count))
                break;
        }
        AcademicMessageArchived?.Invoke();
    }

    internal IReadOnlySet<string> GetActiveStartupBackfillGroups()
    {
        var active = Volatile.Read(ref _activeStartupBackfillGroups);
        if (active is null || active.IsEmpty) return EmptyStartupBackfillGroups;
        var snapshot = active.Where(pair => pair.Value > 0).Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        return snapshot.Count == 0 ? EmptyStartupBackfillGroups : snapshot;
    }

    // Called under _operation after verified account/catalog binding and before
    // any new receiver starts. Realtime intake must never advance this baseline.
    private void CaptureStartupBaseline(string accountId, bool recentActivityKnown, IReadOnlyList<DesktopGroup> snapshot)
    {
        var captured = DateTimeOffset.UtcNow;
        var coverage = _archive.GetCoverage().Where(receipt =>
            receipt.Kind is ArchiveRangeReadinessPlanner.FinishedRequestKind or "napcat-conversation-backfill" or "coverage-timeline-outcome-v1")
            .ToLookup(receipt => receipt.GroupId, StringComparer.Ordinal);
        var firstMessages = _archive.ReadEarliestMessageTimes();
        var earliest = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var item in snapshot.Where(item => item.Conversation?.IsCurrent == true))
        {
            var previousAttempt = coverage[item.GroupId]
                .Select(receipt => (DateTimeOffset?)receipt.StartUtc).Min();
            var start = firstMessages.TryGetValue(item.GroupId, out var stored) ? stored : captured.AddHours(-24);
            if (previousAttempt is { } attempted && attempted < start) start = attempted;
            earliest[item.GroupId] = start;
        }
        _startupLedger = StartupIncrementalSyncLedger.Capture(accountId, snapshot, captured, _startupLedger, earliest,
            recentActivityKnown, emptyPrivateChatsNeverPage: _kernel == QqKernel.SnowLuma);
        // One bounded request budget per startup reconciliation (scaled by QQ request intensity); the rest resumes later.
        _startupPageBudget = CurrentQqRequestIntensity.CreateStartupPageBudget();
        _startupPreparation?.Cancel();
        StartupIncrementalSyncCoordinator? next = null;
        next = new(_startupLedger, () => !_disposed && _client is not null &&
            ReferenceEquals(_startupPreparation, next), RefreshStartupWindowAsync);
        _startupPreparation = next;
        if (!_startupStatusSubscribed)
        {
            StatusChanged += ObserveStartupPreparationStatus;
            _startupStatusSubscribed = true;
        }
    }

    private async Task<ArchiveRangeReadiness> RefreshStartupWindowAsync(StartupConversationWindow window,
        CancellationToken cancellationToken)
    {
        var trackGroup = CanTrackAcademicHistoryMessage?.Invoke(
            _boundAccountId ?? _archive.BoundAccountId ?? string.Empty,
            window.ScopeKey,
            window.EndUtc.AddTicks(-1)) ?? true;
        if (trackGroup) BeginStartupBackfillGroup(window.ScopeKey);
        try
        {
            // A user's local cleanup is a durable exclusion, not a green coverage receipt.
            // Never pull the removed prefix back during the next startup.
            var clearedBefore = _archive.GetManuallyClearedBefore(window.ScopeKey);
            if (clearedBefore >= window.EndUtc)
                return new ArchiveRangeReadiness(true, []) { NothingRequested = true };
            if (clearedBefore > window.StartUtc)
                window = window with { StartUtc = clearedBefore.Value };
            var scope = new QueryScope([window.ScopeKey], window.StartUtc, window.EndUtc);
            var metadata = await Task.Run(() => _archive.ReadCoverageTimeline(scope, 1, cancellationToken,
                includeMessageCounts: false), cancellationToken).ConfigureAwait(false);
            var checkpoints = await Task.Run(() => _archive.GetResumableHistoryWindows(window.ScopeKey,
                window.StartUtc, window.EndUtc, cancellationToken), cancellationToken).ConfigureAwait(false);
            var gaps = StartupHistoryReusePolicy.PlanStartup(scope, metadata, checkpoints);
            // A source page can also contain newly available messages in an older,
            // already-receipted part of this authorized startup window. Retain them
            // without changing the gap's paging boundary or its checkpoint identity.
            var readOptions = new HistoryBackfillReadOptions(window.StartUtc, window.EndUtc) { IsStartupBackfill = true };
            var issues = new List<ArchiveSyncIssue>();
            var warnings = new List<ArchiveSyncIssue>();
            foreach (var gap in gaps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var part = await HistoryBackgroundWork.RunAsync(() => RefreshArchiveRangeCoreAsync(
                    [new(window.ScopeKey, "启动增量会话", GroupCollectionMode.BackfillOnOpen)],
                    gap.StartUtc, gap.EndUtc, cancellationToken, budget: _startupPageBudget,
                    readOptions: readOptions), cancellationToken).ConfigureAwait(false);
                issues.AddRange(part.Issues); warnings.AddRange(part.Warnings);
                if (!part.RequestsFinished && part.Issues.Count == 0) issues.Add(new(window.ScopeKey, HistoryFailureCode.Incomplete));
                if (issues.Any(issue => issue.ErrorCode is HistoryFailureCode.StorageWriteDenied or HistoryFailureCode.StorageIo or
                    HistoryFailureCode.AccessDenied or HistoryFailureCode.InvalidData)) break;
            }
            // Read after every gap: a page stored before a later refusal is not "nothing to reconcile".
            var empty = issues.Count != 0 && await Task.Run(() =>
                _archive.GetSelectedGroupRangeSummary([window.ScopeKey]).FirstMessageUtc is null, cancellationToken).ConfigureAwait(false);
            var result = new ArchiveRangeReadiness(issues.Count == 0, issues.Distinct().ToArray())
                { Warnings = warnings.Distinct().ToArray(), HasNoArchivedMessages = empty };
            // Preserve the existing dispatched StatusChanged contract. All page
            // count signals queued by the source must arrive before this window ends.
            var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _dispatch(() => dispatched.TrySetResult());
            await dispatched.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally
        {
            if (trackGroup) EndStartupBackfillGroup(window.ScopeKey);
        }
    }

    private void ObserveStartupPreparationStatus(DesktopSessionStatus status)
    {
        var preparation = _startupPreparation;
        if (preparation is null || _disposed) return;
        if (status.ReceptionHealth is not null)
        {
            lock (_inboxIntent)
            {
                // Already-queued signals from superseded receivers cannot mark
                // a new connection as ready. Health records are immutable run snapshots.
                if (_receptionRun is null || !ReferenceEquals(_receptionRun.Health, status.ReceptionHealth)) return;
            }
        }
        preparation.ObserveStatus(status);
    }

    public Task<StartupReceptionReadiness> WaitForReceptionReadyAsync(CancellationToken cancellationToken = default) =>
        _startupPreparation?.WaitForReceptionReadyAsync(cancellationToken) ??
        Task.FromResult(new StartupReceptionReadiness(false, FailureCode: HistoryFailureCode.StateInvalid));

    public Task<StartupIncrementalSyncResult> SyncStartupIncrementAsync(
        IProgress<StartupIncrementalSyncProgress>? progress = null, CancellationToken cancellationToken = default) =>
        _startupPreparation is { } preparation ? SyncStartupWithTimelineAsync(preparation, progress, cancellationToken) :
        Task.FromResult(new StartupIncrementalSyncResult(
            false, false, 0, 0, 0, 0, 0, [new("startup", HistoryFailureCode.StateInvalid)], []));

    // The timeline shows the run's unconcluded windows as loading, so its start, each conclusion and its end repaint it.
    // Page reports and window conclusions are spaced: each repaint re-reads the archive while the
    // run writes to it, and a click on a conversation waits for the same archive lock.
    private async Task<StartupIncrementalSyncResult> SyncStartupWithTimelineAsync(StartupIncrementalSyncCoordinator preparation,
        IProgress<StartupIncrementalSyncProgress>? progress, CancellationToken cancellationToken)
    {
        var relay = new Progress<StartupIncrementalSyncProgress>(update =>
        { progress?.Report(update); NotifyTimelineChanged(progress: IsStartupTimelineProgress(update)); });
        NotifyTimelineChanged();
        BeginStartupBackfillRun();
        try { return await preparation.SyncAsync(relay, cancellationToken).ConfigureAwait(false); }
        finally
        {
            EndStartupBackfillRun();
            NotifyTimelineChanged();
        }
    }

    /// <summary>Only the run's start and end repaint at once; per-window and per-page reports are spaced.</summary>
    internal static bool IsStartupTimelineProgress(StartupIncrementalSyncProgress update) =>
        update.Phase == StartupIncrementalSyncPhase.CheckingMessages;

    public async Task PauseStartupReceptionAsync(CancellationToken cancellationToken = default)
    {
        _startupPreparation?.Cancel();
        StopAutomaticReception();
        await DrainRealtimeAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
