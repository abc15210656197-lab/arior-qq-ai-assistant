using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession : ICoverageTimelineSource
{
    private readonly Lock _timelineState = new();
    private readonly List<CoverageTimelineActivity> _timelineClosed = [];
    private CoverageTimelineOperation? _timelineOperation;
    private bool _timelineSubscribed;
    private readonly Lock _timelineChangesLock = new();
    private TimelineChangeThrottle? _timelineChanges;
    public event Action? CoverageTimelineChanged;

    public Task<CoverageTimelineSnapshot> ReadCoverageTimelineAsync(QueryScope scope, int buckets, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureTimelineNotifications();
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var archive = _archive.ReadCoverageTimeline(scope, buckets, token);
            CoverageTimelineActivity[] activities;
            lock (_timelineState)
                activities = _timelineClosed.Concat(_timelineOperation?.Activities ?? []).Where(item => scope.GroupIds.Contains(item.ScopeKey)).ToArray();
            // Windows the running startup check has not concluded: loading, not an earlier result it may overturn.
            var pending = (_startupLedger?.PendingWindows(DateTimeOffset.UtcNow) ?? [])
                .Where(item => scope.GroupIds.Contains(item.ScopeKey) && item.EndUtc > item.StartUtc)
                .Select(item => new CoverageTimelineActivity(item.ScopeKey, item.StartUtc, item.EndUtc, IsActive: false, IsPending: true));
            activities = [.. activities, .. pending];
            token.ThrowIfCancellationRequested();
            return new CoverageTimelineSnapshot(archive, activities);
        }, token);
    }

    private void EnsureTimelineNotifications()
    {
        lock (_timelineState)
        {
            if (_timelineSubscribed) return;
            _timelineSubscribed = true;
            StatusChanged += OnTimelineStatus;
            CatalogChanged += OnTimelineCatalog;
        }
    }
    // Page statuses and catalog counts arrive several times per QQ page during a backfill;
    // each hint makes listeners re-read the archive under its lock, so they are spaced.
    private void OnTimelineStatus(DesktopSessionStatus status)
    {
        if (status.HistoryProgress is not null) NotifyTimelineChanged(progress: true);
    }
    private void OnTimelineCatalog(IReadOnlyList<DesktopGroup> groups) => NotifyTimelineChanged(progress: true);

    /// <summary>
    /// Asks listeners to re-read the timeline. Progress hints are spaced by
    /// <see cref="TimelineChangeThrottle.DefaultProgressInterval"/>; others by a short interval.
    /// Every hint is still followed by one raise.
    /// </summary>
    private void NotifyTimelineChanged(bool progress = false)
    {
        if (_disposed) return;
        TimelineChangeThrottle throttle;
        try
        {
            lock (_timelineChangesLock)
                throttle = _timelineChanges ??= new(_dispatch, RaiseCoverageTimelineChanged, _lifetime.Token);
        }
        catch (ObjectDisposedException) { return; }
        throttle.Request(urgent: !progress);
    }

    private void RaiseCoverageTimelineChanged()
    {
        if (_disposed) return;
        try { CoverageTimelineChanged?.Invoke(); }
        catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException) { }
    }

    private CoverageTimelineOperation BeginCoverageTimelineOperation(IReadOnlyList<ConversationDescriptor> selected,
        DateTimeOffset start, DateTimeOffset end)
    {
        EnsureTimelineNotifications();
        var operation = new CoverageTimelineOperation(this, selected.Select(item => item.Identity.ScopeKey).ToArray(), start, end);
        lock (_timelineState) _timelineOperation = operation;
        NotifyTimelineChanged();
        return operation;
    }

    private void CloseTimelineOperation(CoverageTimelineOperation operation, IReadOnlyList<CoverageTimelineActivity> outcomes)
    {
        lock (_timelineState)
        {
            if (!ReferenceEquals(_timelineOperation, operation)) return;
            _timelineOperation = null;
            AddTimelineOutcomes(outcomes);
        }
        SaveTimelineOutcomes(outcomes);
        NotifyTimelineChanged();
    }

    private void RecordUnreportedQuestionCoverageIssues(IReadOnlyList<ArchiveSyncIssue> issues,
        DateTimeOffset start, DateTimeOffset end, DateTimeOffset checkStartedUtc)
    {
        if (issues.Count == 0) return;
        CoverageTimelineActivity[] missing;
        lock (_timelineState)
        {
            // A disconnected or cooling source can return before entering the normal backfill observer.
            missing = issues.DistinctBy(issue => issue.ScopeKey).Where(issue => !_timelineClosed.Any(outcome =>
                    outcome.ScopeKey == issue.ScopeKey && outcome.StartUtc == start && outcome.EndUtc == end &&
                    outcome.ObservedUtc >= checkStartedUtc))
                .Select(issue => BuildTimelineIssue(issue, start, end)).ToArray();
            AddTimelineOutcomes(missing);
        }
        if (missing.Length == 0) return;
        SaveTimelineOutcomes(missing);
        NotifyTimelineChanged();
    }

    private void AddTimelineOutcomes(IReadOnlyList<CoverageTimelineActivity> outcomes)
    {
        _timelineClosed.AddRange(outcomes);
        if (_timelineClosed.Count > 1000) _timelineClosed.RemoveRange(0, _timelineClosed.Count - 1000);
    }

    private void SaveTimelineOutcomes(IReadOnlyList<CoverageTimelineActivity> outcomes)
    {
        foreach (var outcome in outcomes)
        {
            try { _archive.RecordCoverageTimelineOutcome(outcome.ScopeKey, outcome.StartUtc, outcome.EndUtc, outcome.Outcome!.Value, outcome.Reason); }
            catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException)
            { /* Optional status metadata cannot mask a source or storage failure. The closed in-memory result remains visible. */ }
        }
    }

    private static CoverageTimelineActivity BuildTimelineIssue(ArchiveSyncIssue issue, DateTimeOffset start, DateTimeOffset end,
        bool emptyConversation = false) => emptyConversation
        // QQ will not page a conversation the archive has no message of: a source limit, not a failed request.
        ? new(issue.ScopeKey, start, end, false, ArchiveTimelineReceiptState.Paused, ArchiveTimelineReason.SourceEmptyConversation, DateTimeOffset.UtcNow)
        : new(issue.ScopeKey, start, end, false,
            issue.ErrorCode is HistoryFailureCode.CursorMissing or HistoryFailureCode.CursorRepeated or HistoryFailureCode.Incomplete or
                HistoryFailureCode.RateLimitDeferred or HistoryFailureCode.SourceNoHistoryAnchor
                ? ArchiveTimelineReceiptState.Paused : ArchiveTimelineReceiptState.Failed,
            TimelineReason(issue.ErrorCode), DateTimeOffset.UtcNow);

    private sealed class CoverageTimelineOperation(LiveDesktopSession owner, string[] keys, DateTimeOffset start, DateTimeOffset end) : IDisposable
    {
        private readonly HashSet<string> _completed = new(StringComparer.Ordinal);
        private bool _closed;
        internal IEnumerable<CoverageTimelineActivity> Activities => keys.Where(key => !_completed.Contains(key))
            .Select(key => new CoverageTimelineActivity(key, start, end, true));
        internal void Observe(string scopeKey, HistoryFailureCode errorCode, bool requestFinished = false)
        {
            if (_closed || !keys.Contains(scopeKey, StringComparer.Ordinal)) return;
            var finished = requestFinished && errorCode is HistoryFailureCode.None or HistoryFailureCode.MessageIdentityConflict;
            if (finished) lock (owner._timelineState) _completed.Add(scopeKey);
            // Called for every page; only a conversation finishing changes its activity.
            owner.NotifyTimelineChanged(progress: !finished);
        }
        internal void Complete(ArchiveRangeReadiness result, Func<ArchiveSyncIssue, bool>? emptyConversation = null)
        {
            if (_closed) return;
            Close(result.Issues.Select(issue => BuildTimelineIssue(issue, start, end, emptyConversation?.Invoke(issue) == true)).ToArray());
        }
        internal void Pause() => Close(keys.Where(key => !_completed.Contains(key))
            .Select(key => Outcome(key, ArchiveTimelineReceiptState.Paused, ArchiveTimelineReason.None)).ToArray());
        internal void Fail(HistoryFailureCode code) => Close(keys.Where(key => !_completed.Contains(key))
            .Select(key => Outcome(key, ArchiveTimelineReceiptState.Failed, TimelineReason(code))).ToArray());
        private CoverageTimelineActivity Outcome(string key, ArchiveTimelineReceiptState state, ArchiveTimelineReason reason) =>
            new(key, start, end, false, state, reason, DateTimeOffset.UtcNow);
        private void Close(IReadOnlyList<CoverageTimelineActivity> outcomes)
        {
            if (_closed) return;
            _closed = true;
            owner.CloseTimelineOperation(this, outcomes.Where(item => keys.Contains(item.ScopeKey, StringComparer.Ordinal)).ToArray());
        }
        public void Dispose() { if (!_closed) Pause(); }
    }

    private static ArchiveTimelineReason TimelineReason(HistoryFailureCode code) => code switch
    {
        HistoryFailureCode.MessageIdentityConflict => ArchiveTimelineReason.ContentConflict,
        HistoryFailureCode.SourceUnavailable => ArchiveTimelineReason.SourceUnavailable,
        HistoryFailureCode.StorageWriteDenied => ArchiveTimelineReason.StorageDenied,
        HistoryFailureCode.InvalidData or HistoryFailureCode.InvalidRequest => ArchiveTimelineReason.InvalidData,
        HistoryFailureCode.AccessDenied => ArchiveTimelineReason.AccessDenied,
        HistoryFailureCode.StorageIo => ArchiveTimelineReason.StorageIo,
        HistoryFailureCode.StateInvalid => ArchiveTimelineReason.StateInvalid,
        HistoryFailureCode.CursorMissing => ArchiveTimelineReason.CursorMissing,
        HistoryFailureCode.CursorRepeated => ArchiveTimelineReason.CursorRepeated,
        HistoryFailureCode.Incomplete or HistoryFailureCode.RateLimitDeferred => ArchiveTimelineReason.Incomplete,
        HistoryFailureCode.SourceTimeout => ArchiveTimelineReason.SourceTimeout,
        HistoryFailureCode.SourceTransport => ArchiveTimelineReason.SourceTransport,
        HistoryFailureCode.SourceHttpRejected => ArchiveTimelineReason.SourceHttpRejected,
        HistoryFailureCode.SourceApiRejected => ArchiveTimelineReason.SourceApiRejected,
        HistoryFailureCode.SourceUnsupported => ArchiveTimelineReason.SourceUnsupported,
        HistoryFailureCode.SourceNoHistoryAnchor => ArchiveTimelineReason.SourceNoHistoryAnchor,
        HistoryFailureCode.SourcePayloadTooLarge or HistoryFailureCode.SourceInvalidJson or HistoryFailureCode.SourceInvalidShape or
            HistoryFailureCode.SourceIdentityMismatch or HistoryFailureCode.SourceInvalidMessage => ArchiveTimelineReason.SourceInvalidResponse,
        _ => ArchiveTimelineReason.Unknown
    };
}
