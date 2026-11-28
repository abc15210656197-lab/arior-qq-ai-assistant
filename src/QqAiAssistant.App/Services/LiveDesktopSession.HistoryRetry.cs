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
                    ? new(account, () => _archive.GetState(HistoryRetryCircuit.StateKey),
                        value => _archive.SetState(HistoryRetryCircuit.StateKey, value),
                        cooldown: CurrentQqRequestIntensity.RetryCircuitCooldown) : null;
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
        var fullScope = new QueryScope(conversations.Select(item => item.GroupId), start, end);
        var recentStart = ArchiveRangeReadinessPlanner.QuestionFreshStart(start, end);
        var budget = HistoryPageBudget.WithoutPageLimit();
        var readOptions = new HistoryBackfillReadOptions(start, end, StartFromNewest: true,
            RetryFromCheckpoint: retryFromCheckpoint) { IsQuestionPreflight = true };

        // When live reception has been continuously healthy without gaps and a conversation just
        // finished syncing moments ago, reuse that fresh receipt instead of re-paging 24h of QQ history.
        // For conversations whose earlier prefix already has valid Finished receipts, narrow the refresh
        // to the uncovered tail + 5-minute safety overlap rather than re-walking all 24 hours.
        // Explicit user retries (retryFromCheckpoint) never reuse or narrow and always re-query the full window.
        var toRefresh = conversations;
        var reusedCoveredEnds = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var tailRefreshStarts = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var realtimeHealthy = !retryFromCheckpoint && _client is not null && _allInboxRequested &&
            _receptionRun?.Health is { State: ReceptionHealthState.Receiving, HasPotentialGap: false };
        if (!retryFromCheckpoint && _client is not null && recentStart < end)
        {
            try
            {
                var recentScope = new QueryScope(conversations.Select(item => item.GroupId), recentStart, end);
                var timeline = _archive.ReadCoverageTimeline(recentScope, 1, token);
                var freshPlan = ArchiveRangeReadinessPlanner.PlanFreshQuestionRefresh(
                    recentScope, DateTimeOffset.UtcNow, timeline, realtimeReceivingWithoutGap: realtimeHealthy);
                if (freshPlan.ReusedCoveredEndUtc.Count > 0)
                {
                    var refreshSet = freshPlan.ScopeKeysToRefresh.ToHashSet(StringComparer.Ordinal);
                    toRefresh = conversations.Where(item => refreshSet.Contains(item.GroupId)).ToArray();
                    foreach (var pair in freshPlan.ReusedCoveredEndUtc) reusedCoveredEnds[pair.Key] = pair.Value;
                }
                foreach (var pair in freshPlan.TailRefreshStartUtc) tailRefreshStarts[pair.Key] = pair.Value;
            }
            catch (OperationCanceledException) { throw; }
            catch { /* Fail closed: fall back to full 24h QQ refresh when coverage metadata cannot be read. */ }
        }

        // Successful receipts describe earlier requests, not the current QQ source.
        // Start newest for a new question; the retry of this same question may resume its exact window.
        // Retain all authorized messages on those pages, including late-arriving older ones.
        ArchiveRangeReadiness fresh;
        if (toRefresh.Count > 0)
        {
            var freshFinished = true;
            var freshIssues = new List<ArchiveSyncIssue>();
            var freshWarnings = new List<ArchiveSyncIssue>();
            var refreshBuckets = toRefresh
                .GroupBy(item => tailRefreshStarts.TryGetValue(item.GroupId, out var narrowed) &&
                    narrowed > recentStart && narrowed < end ? narrowed : recentStart)
                .OrderByDescending(group => group.Key);
            foreach (var bucket in refreshBuckets)
            {
                token.ThrowIfCancellationRequested();
                var batch = bucket.ToArray();
                var freshStartedUtc = DateTimeOffset.UtcNow;
                var part = await RefreshArchiveRangeCoreAsync(batch, bucket.Key, end, token,
                    budget: budget, readOptions: readOptions).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                RecordUnreportedQuestionCoverageIssues(part.Issues, bucket.Key, end, freshStartedUtc);
                freshFinished &= part.RequestsFinished;
                freshIssues.AddRange(part.Issues);
                freshWarnings.AddRange(part.Warnings);
                // Storage/identity failures forbid subsequent automatic writes in this question.
                if (part.Issues.Any(item => item.ErrorCode is HistoryFailureCode.MessageIdentityConflict or
                        HistoryFailureCode.StorageWriteDenied or HistoryFailureCode.StorageIo or HistoryFailureCode.AccessDenied or
                        HistoryFailureCode.InvalidData or HistoryFailureCode.SourceIdentityMismatch))
                {
                    return new(false, freshIssues.Distinct().ToArray())
                    {
                        Warnings = freshWarnings.Distinct().ToArray()
                    };
                }
            }
            fresh = new(freshFinished, freshIssues.Distinct().ToArray())
            {
                Warnings = freshWarnings.Distinct().ToArray()
            };
        }
        else
        {
            fresh = ArchiveRangeReadiness.Ready with { ReusedRecentSync = true };
        }

        var unfinished = fresh.Issues.Select(item => item.ScopeKey).ToHashSet(StringComparer.Ordinal);
        var refreshedChecked = toRefresh.Where(item => !unfinished.Contains(item.GroupId)).ToArray();
        // These operations acquire the range and history locks in the same order. Call them
        // sequentially; holding the range lock here would deadlock their own acquisition.
        var remainingFinished = true;
        var remainingIssues = new List<ArchiveSyncIssue>();
        var remainingWarnings = new List<ArchiveSyncIssue>();
        if (refreshedChecked.Length > 0)
        {
            var remaining = await EnsureArchiveRangeCoreAsync(refreshedChecked, start, end, token, budget,
                readOptions with { StartFromNewest = false }).ConfigureAwait(false);
            remainingFinished &= remaining.RequestsFinished;
            remainingIssues.AddRange(remaining.Issues);
            remainingWarnings.AddRange(remaining.Warnings);
        }
        if (reusedCoveredEnds.Count > 0)
        {
            // For conversations that reused a fresh receipt up to coveredEnd, still check any older
            // uncovered history in [start, coveredEnd) while avoiding re-paging the live-covered tail.
            var reusedByEnd = conversations
                .Where(item => reusedCoveredEnds.TryGetValue(item.GroupId, out var coveredEnd) && start < coveredEnd)
                .GroupBy(item => reusedCoveredEnds[item.GroupId]);
            foreach (var group in reusedByEnd)
            {
                token.ThrowIfCancellationRequested();
                var batch = group.ToArray();
                var remaining = await EnsureArchiveRangeCoreAsync(batch, start, group.Key, token, budget,
                    readOptions with { StartFromNewest = false }).ConfigureAwait(false);
                remainingFinished &= remaining.RequestsFinished;
                remainingIssues.AddRange(remaining.Issues);
                remainingWarnings.AddRange(remaining.Warnings);
            }
            foreach (var conflict in _archive.GetHistoryContentConflictCounts(fullScope))
                remainingWarnings.Add(new ArchiveSyncIssue(conflict.Key, HistoryFailureCode.MessageIdentityConflict));
        }

        // A failed fresh request must remain failed even if an older receipt covers it.
        var allFinished = fresh.RequestsFinished && remainingFinished;
        return new(allFinished, fresh.Issues.Concat(remainingIssues).Distinct().ToArray())
        {
            Warnings = fresh.Warnings.Concat(remainingWarnings).Distinct().ToArray(),
            ReusedRecentSync = allFinished && toRefresh.Count == 0 && reusedCoveredEnds.Count == conversations.Count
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
