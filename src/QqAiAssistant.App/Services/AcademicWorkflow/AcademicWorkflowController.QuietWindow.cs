namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    private static readonly AcademicOfficialQueue EmptyQuietQueue = new([], null, [], [], [], 0, null);
    private readonly Lock _quietReceiptGate = new();
    private readonly TimeProvider _clock;
    private readonly ITimer _quietTimer;
    private readonly List<DateTimeOffset> _manualQuietFlushes = [];
    private long _quietReceiptVersion;
    private AcademicOfficialQueue _quietQueue = EmptyQuietQueue;
    private IReadOnlyList<AcademicProcessingLiveMessage> _quietWaitingMessages = [];
    private AcademicSource[] _quietWaitingSources = [];

    // Callers hold _gate. This timer only advances the local queue, even while a model call is blocked.
    private void ScheduleQuietTimer(TimeSpan due)
    {
        if (!_disposed && _backgroundWorkersReady.Task.IsCompletedSuccessfully)
            _quietTimer.Change(due, Timeout.InfiniteTimeSpan);
    }

    private void WakeOfficialWorker()
    {
        if (!_disposed && _wake.CurrentCount == 0) _wake.Release();
    }

    private void ResetQuietWindow()
    {
        _quietQueue = EmptyQuietQueue;
        _quietWaitingMessages = [];
        _quietWaitingSources = [];
        _manualQuietFlushes.Clear();
        _quietWindowRevision++;
    }

    private void OnQuietTimer(object? state)
    {
        try
        {
            AcademicWorkflowStore store;
            string account;
            Dictionary<string, string> allowed;
            long revision;
            CancellationToken token;
            bool archiveRefreshPending;
            lock (_gate)
            {
                if (_disposed || _store is not { } currentStore || _account is not { } currentAccount) return;
                store = currentStore;
                account = currentAccount;
                allowed = _groups.Where(group => !_ignoredReadingGroups.Contains(group.Id) && store.IsEnabledFor(group.Id))
                    .ToDictionary(group => group.Id, group => group.Name, StringComparer.Ordinal);
                revision = _quietWindowRevision;
                token = _lifetime.Token;
                var version = store.Snapshot(includeTimetableItems: false).AuthorizationVersion;
                archiveRefreshPending = store.ReadArchiveRefresh(version, allowed.Keys.ToHashSet(StringComparer.Ordinal),
                    _ignoredReadingGroups) is not null && store.OfficialQueueCapacity(1) > 0;
            }
            var queue = UpdateQuietQueue(store, account, allowed, revision, token, archiveRefreshPending);
            if (queue is { DueJobs.Count: > 0 })
                lock (_gate) WakeOfficialWorker();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch
        {
            // Keep existing queue state if a local read or write failed, and retry the local work.
            lock (_gate) ScheduleQuietTimer(TimeSpan.FromSeconds(15));
        }
    }

    private AcademicOfficialQueue? UpdateQuietQueue(AcademicWorkflowStore store, string account,
        IReadOnlyDictionary<string, string> allowed, long revision, CancellationToken token,
        bool archiveRefreshPending = false)
    {
        AcademicOfficialQueue queue;
        AcademicJob[] previewJobs;
        AcademicSource[] waitingSources;
        bool newPreviews, changed;
        lock (_quietReceiptGate)
        {
            int capacity;
            long receiptVersion;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (!IsCurrentQuietContext(store, revision)) return EmptyQuietQueue;
                capacity = store.OfficialQueueCapacity(128);
                receiptVersion = Volatile.Read(ref _quietReceiptVersion);
            }
            // Read the durable local arrival times before evaluating deadlines. A late timer still
            // puts a message received before the deadline into the same quiet window.
            var receipts = capacity > 0 && allowed.Count > 0
                ? _session.ReadAcademicRealtimeReceiptArrivals(account, capacity, allowed.Keys.ToArray()) : [];
            string[] admittedIds = [];
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (!IsCurrentQuietContext(store, revision)) return EmptyQuietQueue;
                if (receipts.Count > 0)
                {
                    // The archive reconciliation page may have occupied some capacity since the read.
                    var room = store.OfficialQueueCapacity(receipts.Count);
                    var admitted = receipts.Take(room).ToArray();
                    if (admitted.Length > 0)
                    {
                        var receivedBy = _clock.GetUtcNow();
                        store.EnqueueRealtimeBatch(admitted.Select(receipt =>
                            (LiveDesktopSession.ToAcademicSource(receipt.Message, allowed[receipt.Message.GroupId]),
                                receipt.FirstObservedAtUtc ?? (DateTimeOffset?)receivedBy)));
                        admittedIds = admitted.Select(receipt => receipt.Message.MessageId).ToArray();
                    }
                }
            }
            // The queue commit above makes acknowledgement restart-safe. The archive checks this
            // captured account again in the delete transaction, without the shared workflow lock.
            if (admittedIds.Length > 0) _session.CompleteAcademicRealtimeReceipts(account, admittedIds);
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (!IsCurrentQuietContext(store, revision)) return EmptyQuietQueue;
                var moreReceipts = (receipts.Count == capacity && capacity > 0) ||
                    admittedIds.Length < receipts.Count || receiptVersion != Volatile.Read(ref _quietReceiptVersion);
                if (moreReceipts && store.OfficialQueueCapacity(1) > 0)
                {
                    // A full page can hide a late-listed receipt received before the deadline.
                    // Give the next page a chance to join, unless dispatch has to free queue space.
                    ScheduleQuietTimer(TimeSpan.Zero);
                    return null;
                }
                var now = _clock.GetUtcNow();
                queue = store.AdvanceOfficialQuietWindow(now, AcademicNoticeExtractor.MaximumBatchSize,
                    allowed.Keys.ToHashSet(StringComparer.Ordinal), _refreshRequested,
                    archiveRefreshPending, _manualQuietFlushes, _session.GetActiveStartupBackfillGroups(),
                    _session.IsStartupBackfillRunning);
                _manualQuietFlushes.Clear();

                var wake = new[] { queue.NextQuietWakeUtc, queue.NextRetryUtc, store.ReadAcademicServiceHoldUtc(now) }.Min();
                var due = wake is { } time
                    ? TimeSpan.FromTicks(Math.Max(0, (time - _clock.GetUtcNow()).Ticks)) : Timeout.InfiniteTimeSpan;
                ScheduleQuietTimer(due);

                previewJobs = queue.QuietJobs.Take(AcademicProcessingLedgerBuilder.MaximumLivePreviewMessages).ToArray();
                waitingSources = previewJobs.Select(job => job.Source).ToArray();
                newPreviews = !_quietWaitingSources.SequenceEqual(waitingSources);
                changed = admittedIds.Length > 0 || newPreviews ||
                    _quietQueue.OfficialBuffer != queue.OfficialBuffer ||
                    _quietQueue.OfficialSealed != queue.OfficialSealed ||
                    !_quietQueue.QuietGroups.SequenceEqual(queue.QuietGroups) ||
                    !_quietQueue.SealedGroups.SequenceEqual(queue.SealedGroups) ||
                    _quietQueue.RetryWaitingCount != queue.RetryWaitingCount || _quietQueue.NextRetryUtc != queue.NextRetryUtc;
                // Cache queue metadata only. A due job is rechecked by the worker before it is claimed.
                _quietQueue = queue with { DueJobs = [], QuietJobs = [] };
                if (newPreviews)
                {
                    _quietWaitingSources = waitingSources;
                    _quietWaitingMessages = [];
                }
            }
        }
        if (newPreviews && previewJobs.Length > 0)
        {
            var previews = BuildQuietWaitingMessages(account, previewJobs, token);
            lock (_gate)
            {
                if (ReferenceEquals(_quietWaitingSources, waitingSources)) _quietWaitingMessages = previews;
            }
        }
        if (changed) Changed?.Invoke();
        return queue;
    }

    private bool IsCurrentQuietContext(AcademicWorkflowStore store, long revision) =>
        !_disposed && revision == _quietWindowRevision && ReferenceEquals(store, _store);
}
