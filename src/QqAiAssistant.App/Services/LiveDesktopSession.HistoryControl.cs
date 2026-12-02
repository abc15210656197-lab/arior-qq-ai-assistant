using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

internal sealed record GroupBackfillControlResult(string State, long? ArchivedMessages = null,
    DateTimeOffset? ReceiptObservedUtc = null, HistoryFailureCode? Failure = null, int ConflictWarnings = 0);

public sealed partial class LiveDesktopSession
{
    /// <summary>Unfinished (failed or paused) exact request windows of the given groups in the last 14 days, newest first.</summary>
    internal IReadOnlyList<ArchiveTimelineReceipt> ListUnfinishedGroupBackfills(IReadOnlyCollection<string> groupIds)
    {
        if (_disposed || groupIds.Count == 0 || _archive.BoundAccountId is null) return [];
        var known = _archive.GetConversationDescriptors().Where(item => item.IsCurrent && item.Identity.Kind == ConversationKind.Group)
            .Select(item => item.Identity.ScopeKey).ToHashSet(StringComparer.Ordinal);
        var keys = groupIds.Where(known.Contains).ToArray();
        return keys.Length == 0 ? [] : _archive.ListUnfinishedHistoryRequests(keys, DateTimeOffset.UtcNow.AddDays(-14), 100);
    }

    internal Task<GroupBackfillControlResult> RetryExactGroupBackfillAsync(ArchiveRequestedInterval window, CancellationToken token,
        CancellationToken requestToken) =>
        HistoryBackgroundWork.RunAsync(() => RetryExactGroupBackfillCoreAsync(window, token, requestToken), token);

    private async Task<GroupBackfillControlResult> RetryExactGroupBackfillCoreAsync(ArchiveRequestedInterval window, CancellationToken token,
        CancellationToken requestToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        if (!await _operation.WaitAsync(0, lifetime.Token).ConfigureAwait(false)) return new("background_busy");
        try
        {
            if (_client is null || _archive.BoundAccountId is not { } account) return new("not_connected");
            var conversation = _archive.GetConversationDescriptors().SingleOrDefault(item => item.IsCurrent &&
                item.Identity.Kind == ConversationKind.Group && item.Identity.AccountId == account &&
                item.Identity.ScopeKey == window.ScopeKey);
            if (conversation is null) return new("group_unavailable");
            var receipt = ReadReceipt();
            if (receipt?.State == ArchiveTimelineReceiptState.Finished)
                return Finished("already_finished", receipt);
            if (receipt?.State is not (ArchiveTimelineReceiptState.Failed or ArchiveTimelineReceiptState.Paused))
                return new("no_failed_receipt");
            // Use the normal serialized, checkpointed worker, including source and retry-circuit backoff.
            requestToken.ThrowIfCancellationRequested();
            _historyCancellation?.Dispose();
            _historyCancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var readiness = await BackfillConversationsAsync([conversation], window.StartUtc, window.EndUtc,
                _historyCancellation.Token, returnFailureResult: true).ConfigureAwait(false);
            var observed = ReadReceipt();
            if (readiness.RequestsFinished && observed?.State == ArchiveTimelineReceiptState.Finished)
                return Finished("completed", observed, readiness.Warnings.Count);
            if (readiness.Issues.Any(issue => issue.ErrorCode == HistoryFailureCode.SourceIdentityMismatch))
                return new("failed", Failure: HistoryFailureCode.SourceIdentityMismatch);
            return new("unfinished", ReceiptObservedUtc: observed?.ObservedUtc,
                Failure: readiness.Issues.FirstOrDefault()?.ErrorCode ?? HistoryFailureCode.Incomplete,
                ConflictWarnings: readiness.Warnings.Count);
        }
        finally { _operation.Release(); }

        ArchiveTimelineReceipt? ReadReceipt() => _archive.GetExactHistoryRequestReceipt(window.ScopeKey, window.StartUtc, window.EndUtc);
        GroupBackfillControlResult Finished(string state, ArchiveTimelineReceipt receipt, int conflictWarnings = 0) =>
            new(state, _archive.GetRangeSummary(new QueryScope([window.ScopeKey], window.StartUtc, window.EndUtc)).Messages,
                receipt.ObservedUtc, ConflictWarnings: conflictWarnings);
    }
}
