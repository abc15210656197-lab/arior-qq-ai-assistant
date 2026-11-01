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
    private void OnTimelineStatus(DesktopSessionStatus status)
    {
        if (status.HistoryProgress is not null) NotifyTimelineChanged();
    }
    private void OnTimelineCatalog(IReadOnlyList<DesktopGroup> groups) => NotifyTimelineChanged();
    private void NotifyTimelineChanged()
    {
        if (_disposed) return;
        _dispatch(() =>
        {
            if (_disposed) return;
            try { CoverageTimelineChanged?.Invoke(); }
            catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException) { }
        });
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
            _timelineClosed.AddRange(outcomes);
            if (_timelineClosed.Count > 1000) _timelineClosed.RemoveRange(0, _timelineClosed.Count - 1000);
        }
        foreach (var outcome in outcomes)
        {
            try { _archive.RecordCoverageTimelineOutcome(outcome.ScopeKey, outcome.StartUtc, outcome.EndUtc, outcome.Outcome!.Value, outcome.Reason); }
            catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException)
            { /* Optional status metadata cannot mask a source or storage failure. The closed in-memory result remains visible. */ }
        }
        NotifyTimelineChanged();
    }

    private sealed class CoverageTimelineOperation(LiveDesktopSession owner, string[] keys, DateTimeOffset start, DateTimeOffset end) : IDisposable
    {
        private readonly HashSet<string> _completed = new(StringComparer.Ordinal);
        private bool _closed;
        internal IEnumerable<CoverageTimelineActivity> Activities => keys.Where(key => !_completed.Contains(key))
            .Select(key => new CoverageTimelineActivity(key, start, end, true));
        internal void Observe(string scopeKey, HistoryFailureCode errorCode, bool requestFinished = false)
        {
            if (_closed || !keys.Contains(scopeKey, StringComparer.Ordinal)) return;
            if (requestFinished && errorCode is HistoryFailureCode.None or HistoryFailureCode.MessageIdentityConflict)
                lock (owner._timelineState) _completed.Add(scopeKey);
            owner.NotifyTimelineChanged();
        }
        internal void Complete(ArchiveRangeReadiness result)
        {
            if (_closed) return;
            Close(result.Issues.Select(issue => Outcome(issue.ScopeKey,
                issue.ErrorCode is HistoryFailureCode.CursorMissing or HistoryFailureCode.CursorRepeated or HistoryFailureCode.Incomplete or
                    HistoryFailureCode.RateLimitDeferred
                    ? ArchiveTimelineReceiptState.Paused : ArchiveTimelineReceiptState.Failed, Map(issue.ErrorCode))).ToArray());
        }
        internal void Pause() => Close(keys.Where(key => !_completed.Contains(key))
            .Select(key => Outcome(key, ArchiveTimelineReceiptState.Paused, ArchiveTimelineReason.None)).ToArray());
        internal void Fail(HistoryFailureCode code) => Close(keys.Where(key => !_completed.Contains(key))
            .Select(key => Outcome(key, ArchiveTimelineReceiptState.Failed, Map(code))).ToArray());
        private CoverageTimelineActivity Outcome(string key, ArchiveTimelineReceiptState state, ArchiveTimelineReason reason) =>
            new(key, start, end, false, state, reason, DateTimeOffset.UtcNow);
        private void Close(IReadOnlyList<CoverageTimelineActivity> outcomes)
        {
            if (_closed) return;
            _closed = true;
            owner.CloseTimelineOperation(this, outcomes.Where(item => keys.Contains(item.ScopeKey, StringComparer.Ordinal)).ToArray());
        }
        public void Dispose() { if (!_closed) Pause(); }
        private static ArchiveTimelineReason Map(HistoryFailureCode code) => code switch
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
            HistoryFailureCode.SourcePayloadTooLarge or HistoryFailureCode.SourceInvalidJson or HistoryFailureCode.SourceInvalidShape or
                HistoryFailureCode.SourceIdentityMismatch or HistoryFailureCode.SourceInvalidMessage => ArchiveTimelineReason.SourceInvalidResponse,
            _ => ArchiveTimelineReason.Unknown
        };
    }
}
