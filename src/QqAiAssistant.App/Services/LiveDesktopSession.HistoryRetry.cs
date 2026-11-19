using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.App.Models;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession : IHistoryRetrySession, IQuestionArchiveReadinessSession
{
    private readonly Lock _historyRetryLock = new();
    private HistoryRetryCircuit? _historyRetryCircuit;
    private HistoryRetryCircuit? HistoryRetries
    {
        get
        {
            lock (_historyRetryLock)
                return _historyRetryCircuit ??= _archive.BoundAccountId is { } account
                    ? new(account, () => _archive.GetState(HistoryRetryCircuit.StateKey), value => _archive.SetState(HistoryRetryCircuit.StateKey, value)) : null;
        }
    }
    public Task ResetHistoryRetryAsync(IReadOnlyList<string> conversationIds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var current = _archive.GetConversationDescriptors().Select(item => item.Identity.ScopeKey).ToHashSet(StringComparer.Ordinal);
        if (conversationIds.Any(id => !current.Contains(id))) throw new ArgumentException("Only verified conversations can be retried.");
        // An explicit retry also ends the back-off after repeated QQ timeouts.
        _sourceBackoffUntil = null;
        HistoryRetries?.Reset(conversationIds); return Task.CompletedTask;
    }

    public Task<ArchiveRangeReadiness> EnsureQuestionArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> conversations,
        DateTimeOffset start, DateTimeOffset end, CancellationToken token, bool retryFromCheckpoint = false)
    {
        ArgumentNullException.ThrowIfNull(conversations);
        var captured = conversations.ToArray();
        return HistoryBackgroundWork.RunAsync(() => EnsureQuestionArchiveRangeCoreAsync(captured, start, end, token,
            retryFromCheckpoint), token);
    }

    private async Task<ArchiveRangeReadiness> EnsureQuestionArchiveRangeCoreAsync(
        IReadOnlyList<DesktopCollectionChoice> conversations, DateTimeOffset start, DateTimeOffset end, CancellationToken token,
        bool retryFromCheckpoint)
    {
        _ = new QueryScope(conversations.Select(item => item.GroupId), start, end);
        var recentStart = ArchiveRangeReadinessPlanner.QuestionFreshStart(start, end);
        var budget = HistoryPageBudget.WithoutPageLimit();
        var readOptions = new HistoryBackfillReadOptions(start, end, StartFromNewest: true,
            RetryFromCheckpoint: retryFromCheckpoint);
        // Successful receipts describe earlier requests, not the current QQ source.
        // Start newest for a new question; the retry of this same question may resume its exact window.
        // Retain all authorized messages on those pages, including late-arriving older ones.
        var freshStartedUtc = DateTimeOffset.UtcNow;
        var fresh = await RefreshArchiveRangeCoreAsync(conversations, recentStart, end, token,
            budget: budget, readOptions: readOptions).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        RecordUnreportedQuestionCoverageIssues(fresh.Issues, recentStart, end, freshStartedUtc);
        // Storage/identity failures forbid subsequent automatic writes in this question.
        if (fresh.Issues.Any(item => item.ErrorCode is HistoryFailureCode.MessageIdentityConflict or
                HistoryFailureCode.StorageWriteDenied or HistoryFailureCode.StorageIo or HistoryFailureCode.AccessDenied or
                HistoryFailureCode.InvalidData or HistoryFailureCode.SourceIdentityMismatch))
            return fresh;
        var unfinished = fresh.Issues.Select(item => item.ScopeKey).ToHashSet(StringComparer.Ordinal);
        var checkedConversations = conversations.Where(item => !unfinished.Contains(item.GroupId)).ToArray();
        // These operations acquire the range and history locks in the same order. Call them
        // sequentially; holding the range lock here would deadlock their own acquisition.
        var remaining = checkedConversations.Length == 0 ? ArchiveRangeReadiness.Ready :
            await EnsureArchiveRangeCoreAsync(checkedConversations, start, end, token, budget,
                readOptions with { StartFromNewest = false }).ConfigureAwait(false);
        // A failed fresh request must remain failed even if an older receipt covers it.
        return new(fresh.RequestsFinished && remaining.RequestsFinished,
            fresh.Issues.Concat(remaining.Issues).Distinct().ToArray())
        {
            Warnings = fresh.Warnings.Concat(remaining.Warnings).Distinct().ToArray()
        };
    }

    private async Task<ArchiveRangeReadiness> BackfillConversationsAsync(IReadOnlyList<ConversationDescriptor> selected,
        DateTimeOffset start, DateTimeOffset end, CancellationToken token, bool returnFailureResult = false,
        HistoryPageBudget? budget = null, HistoryBackfillReadOptions? readOptions = null)
    {
        var retry = HistoryRetries;
        if (retry is null) return await BackfillConversationsCoreAsync(selected, start, end, token, returnFailureResult, budget, readOptions).ConfigureAwait(false);
        return await retry.RunAsync(selected.Select(item => item.Identity.ScopeKey).ToArray(),
            (allowed, cancellation) => BackfillConversationsCoreAsync(selected.Where(item => allowed.Contains(item.Identity.ScopeKey,
                StringComparer.Ordinal)).ToArray(), start, end, cancellation, returnFailureResult, budget, readOptions), token).ConfigureAwait(false);
    }

}
