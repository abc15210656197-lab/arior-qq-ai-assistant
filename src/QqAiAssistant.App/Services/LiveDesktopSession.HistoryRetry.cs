using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.App.Models;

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
        DateTimeOffset start, DateTimeOffset end, CancellationToken token)
    {
        var captured = conversations.ToArray();
        return HistoryBackgroundWork.RunAsync(() => EnsureArchiveRangeCoreAsync(captured, start, end, token, skipIfBusy: true), token);
    }

    private async Task<ArchiveRangeReadiness> BackfillConversationsAsync(IReadOnlyList<ConversationDescriptor> selected,
        DateTimeOffset start, DateTimeOffset end, CancellationToken token, bool returnFailureResult = false,
        HistoryPageBudget? budget = null)
    {
        var retry = HistoryRetries;
        if (retry is null) return await BackfillConversationsCoreAsync(selected, start, end, token, returnFailureResult, budget).ConfigureAwait(false);
        return await retry.RunAsync(selected.Select(item => item.Identity.ScopeKey).ToArray(),
            (allowed, cancellation) => BackfillConversationsCoreAsync(selected.Where(item => allowed.Contains(item.Identity.ScopeKey,
                StringComparer.Ordinal)).ToArray(), start, end, cancellation, returnFailureResult, budget), token).ConfigureAwait(false);
    }

    private static ArchiveRangeReadiness HistoryBusy(IReadOnlyList<DesktopCollectionChoice> conversations) =>
        new(false, conversations.Select(item => new ArchiveSyncIssue(item.GroupId, HistoryFailureCode.StateInvalid)).ToArray()) { BackgroundBusy = true };
}
