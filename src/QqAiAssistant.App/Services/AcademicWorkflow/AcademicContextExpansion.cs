using System.IO;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>Execute the model's per-notice requests within the rule group's authorized lookup budget.</summary>
internal static class AcademicContextExpansion
{
    private const int MaximumConsecutiveEmptyLookupRounds = 3;
    private static readonly AsyncLocal<Func<AcademicNotice, AcademicLookupRequest, bool>?> CanDefer = new();

    internal static bool CanDeferFinalization(AcademicNotice notice, AcademicLookupRequest lookup) =>
        !lookup.Complete && CanDefer.Value?.Invoke(notice, lookup) == true;

    internal static async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> RunAsync(
        List<AcademicNotice> notices,
        Func<IReadOnlyList<AcademicNotice>, Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>>> extract,
        Func<AcademicNotice, AcademicContextExpansionRequest, CancellationToken, Task<AcademicNotice?>> expand,
        CancellationToken token, Func<AcademicNotice, AcademicLookupLimits>? limits = null, AcademicLookupCounters? counters = null)
    {
        token.ThrowIfCancellationRequested();
        var initial = await ExtractRoundAsync(notices, 0).ConfigureAwait(false);
        var accepted = AcademicExtractionResult.Merge(initial, new AcademicExtractionResult());
        var unfinished = new Dictionary<string, string>(StringComparer.Ordinal);
        var earlierCandidates = new Dictionary<string, IReadOnlyList<AcademicCandidate>>(StringComparer.Ordinal);
        // Each successful supplemental round can add one fallback, within the notice's lookup budget.
        var previousVersions = new Dictionary<string, Stack<NoticeVersion>>(StringComparer.Ordinal);
        var consecutiveEmptyRounds = new Dictionary<string, int>(StringComparer.Ordinal);
        var active = notices.ToArray();
        for (var round = 1; active.Length > 0; round++)
        {
            token.ThrowIfCancellationRequested();
            var supplemental = new List<AcademicNotice>();
            foreach (var notice in active)
            {
                token.ThrowIfCancellationRequested();
                var id = notice.Source.MessageId;
                if (AcademicExtractionResult.RequestedLookup(accepted, id) is not { Complete: false } request) continue;
                var limit = limits?.Invoke(notice) ?? AcademicLookupLimits.SinglePass;
                var remaining = limit.MaxTotalMessages - (notice.Context?.Count ?? 0) - (notice.RelatedContext?.Count ?? 0);
                var expandIds = request.RequestedExpandItems;
                var direction = request.Direction ?? (request.Terms.Count > 0 ? AcademicLookupDirection.Search : (AcademicLookupDirection?)null);
                var hasItemExpansion = expandIds.Count > 0 || direction == AcademicLookupDirection.SavedItems && request.Terms.Count > 0;
                var hasMessageLookup = direction is AcademicLookupDirection.Earlier or AcademicLookupDirection.Later ||
                    direction == AcademicLookupDirection.Search && request.Terms.Count > 0;
                if (round > limit.Rounds || (!hasItemExpansion && remaining <= 0))
                {
                    MarkUnfinished(id, round > limit.Rounds ? "已达到规则组的补查轮数，模型仍有信息需要核对。" :
                        "已用完规则组允许的补查消息条数，模型仍有信息需要核对。");
                    continue;
                }

                var expanded = notice;
                string feedback;
                if (!hasMessageLookup && !hasItemExpansion)
                {
                    var empty = consecutiveEmptyRounds.GetValueOrDefault(id) + 1;
                    consecutiveEmptyRounds[id] = empty;
                    if (empty >= MaximumConsecutiveEmptyLookupRounds)
                    {
                        MarkUnfinished(id, "连续多轮补查未提供有效检索条件，已停止继续补查，请基于已有材料核对。");
                        continue;
                    }
                    feedback = "请指定 earlier 或 later，或提供 terms 用 search 查消息、用 saved_items 查目录外旧卡。已知事项编号可用 expand_items 展开。";
                }
                else
                {
                    var canFetchMessages = hasMessageLookup && remaining > 0;
                    try
                    {
                        var allowance = canFetchMessages ? Math.Min(remaining, request.MaxMessages ?? remaining) : 0;
                        expanded = await expand(notice with { LookupStatus = null }, new(request.Missing, request.Terms,
                            direction ?? AcademicLookupDirection.Search, round, allowance, request.WindowMinutes,
                            hasItemExpansion ? expandIds : null, canFetchMessages), token).ConfigureAwait(false)
                            ?? notice with { LookupStatus = null };
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception)
                    {
                        expanded = notice with { LookupStatus = "本轮未能读取归档，无法判断是否存在匹配材料。" };
                    }
                    var freshMessages = NewEvidence(notice, expanded);
                    var freshItems = NewExpandedItems(notice, expanded);
                    if (freshMessages == 0 && freshItems == 0)
                    {
                        var empty = consecutiveEmptyRounds.GetValueOrDefault(id) + 1;
                        consecutiveEmptyRounds[id] = empty;
                        if (empty >= MaximumConsecutiveEmptyLookupRounds)
                        {
                            MarkUnfinished(id, "连续多轮补查未取回新的材料，已停止继续补查，请基于已有材料核对。");
                            continue;
                        }
                    }
                    else
                    {
                        consecutiveEmptyRounds.Remove(id);
                    }
                    if (canFetchMessages)
                    {
                        feedback = freshMessages == 0 ? "本轮未取回新的材料。" : $"本轮查得 {freshMessages} 条新的材料。";
                        if (hasItemExpansion && freshItems > 0) feedback += $"已展开 {freshItems} 项已存事项详情。";
                        if (expanded.LookupStatus is { } coverage) feedback += coverage;
                        if (counters is not null) counters.MessagesAdded += freshMessages;
                    }
                    else
                    {
                        feedback = expanded.LookupStatus ?? (freshItems == 0
                            ? "本轮未展开新的已存事项详情。"
                            : $"本轮已展开 {freshItems} 项已存事项详情。");
                        if (hasMessageLookup && remaining <= 0)
                            feedback += "已用完规则组允许的补查消息条数，本次仅展开了请求的已存事项详情。";
                    }
                }
                var left = limit.MaxTotalMessages - (expanded.Context?.Count ?? 0) - (expanded.RelatedContext?.Count ?? 0);
                feedback += round >= limit.Rounds ? "已用完本条消息的补查轮数，请基于已有材料作答。" :
                    left <= 0 ? $"还可补查 {limit.Rounds - round} 轮（可按需查找或展开已存事项，已无额外消息额度）。" :
                    $"还可补查 {limit.Rounds - round} 轮，最多再取 {left} 条消息。";
                supplemental.Add(expanded with { LookupStatus = feedback });
            }

            if (supplemental.Count == 0) break;
            if (counters is not null) counters.Rounds++;
            token.ThrowIfCancellationRequested();
            IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> next;
            try { next = await ExtractRoundAsync(supplemental, round).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                // A rejected re-read still cost tokens; keep them in the run's total.
                accepted.TokenUsage = AcademicRunTokenUsage.Sum(accepted.TokenUsage, AcademicNoticeExtractor.ReplyUsage(error));
                foreach (var notice in supplemental) MarkUnfinished(notice.Source.MessageId, "补查后重新提炼未完成，保留前次结果待核对。");
                break;
            }
            token.ThrowIfCancellationRequested();
            // A re-read answer that failed verification even after its repair must not replace the earlier answer.
            var rejectedRereads = AcademicExtractionResult.FailedNotices(next).Keys.ToArray();
            if (next is AcademicExtractionResult rereads)
                foreach (var id in rejectedRereads) rereads.Withdraw(id);
            var merged = AcademicExtractionResult.Merge(accepted, next);
            foreach (var notice in supplemental)
            {
                var id = notice.Source.MessageId;
                if (!next.TryGetValue(id, out var revised)) continue;
                var before = accepted.GetValueOrDefault(id) ?? [];
                var index = notices.FindIndex(n => n.Source.MessageId == id);
                if (merged.PendingFinalizations.ContainsKey(id))
                {
                    if (index >= 0 && accepted.ContainsKey(id))
                    {
                        if (!previousVersions.TryGetValue(id, out var versions)) previousVersions[id] = versions = new();
                        versions.Push(new(index, notices[index], accepted.CaptureNotice(id), earlierCandidates.GetValueOrDefault(id)));
                    }
                    earlierCandidates[id] = before;
                }
                else
                {
                    earlierCandidates.Remove(id);
                    previousVersions.Remove(id);
                    merged[id] = FlagConflicts(before, revised);
                }
                if (index >= 0) notices[index] = notice;
            }
            accepted = merged;
            foreach (var id in rejectedRereads) MarkUnfinished(id, "补查后重新提炼未通过核验，保留前次结果待核对。");
            active = supplemental.Where(n => next.ContainsKey(n.Source.MessageId)).ToArray();
        }
        await FinalizeRetainedVersionsAsync().ConfigureAwait(false);
        foreach (var (id, before) in earlierCandidates)
            if (accepted.TryGetValue(id, out var candidates)) accepted[id] = FlagConflicts(before, candidates);
        foreach (var (id, reason) in unfinished)
            if (accepted.TryGetValue(id, out var items)) accepted[id] = items.Select(item => WithReview(item, reason)).ToArray();
        return accepted;

        void MarkUnfinished(string id, string reason) => unfinished[id] = reason;

        async Task FinalizeRetainedVersionsAsync()
        {
            token.ThrowIfCancellationRequested();
            while (accepted.PendingFinalizations.Count > 0)
            {
                // An exception rejects the review group. Keep notices with an older version separate
                // from those whose first version must still obey the original review failure policy.
                var groups = accepted.PendingFinalizations.GroupBy(pair => (Finalize: pair.Value,
                    CanRestore: previousVersions.TryGetValue(pair.Key, out var versions) && versions.Count > 0), pair => pair.Key).ToArray();
                foreach (var group in groups)
                {
                    token.ThrowIfCancellationRequested();
                    var ids = group.ToHashSet(StringComparer.Ordinal);
                    try
                    {
                        await accepted.FinalizeSelectionAsync(ids, group.Key.Finalize, token, includeEarlierUsage: false)
                            .ConfigureAwait(false);
                    }
                    catch (Exception error) when (group.Key.CanRestore &&
                        error is LocalAiException or InvalidDataException or TimeoutException)
                    {
                        token.ThrowIfCancellationRequested();
                        accepted.TokenUsage = AcademicRunTokenUsage.Sum(accepted.TokenUsage, AcademicNoticeExtractor.ReplyUsage(error));
                        foreach (var id in ids) RestorePrevious(id);
                        continue;
                    }
                    catch (Exception error)
                    {
                        AcademicNoticeExtractor.IncludeEarlierReplyUsage(error, accepted.TokenUsage);
                        throw;
                    }

                    foreach (var id in ids)
                    {
                        accepted.PendingFinalizations.Remove(id);
                        if (group.Key.CanRestore && accepted.Failures.ContainsKey(id)) RestorePrevious(id);
                        else previousVersions.Remove(id);
                    }
                }
            }
        }

        void RestorePrevious(string id)
        {
            var previous = previousVersions[id].Pop();
            accepted.RestoreNotice(id, previous.Result);
            notices[previous.Index] = previous.Notice;
            if (previous.Comparison is { } comparison) earlierCandidates[id] = comparison;
            else earlierCandidates.Remove(id);
            const string reason = "较新的补查结果未通过最终复核，已保留更早的结果待核对。";
            var existing = unfinished.GetValueOrDefault(id);
            if (existing?.StartsWith(reason, StringComparison.Ordinal) != true)
                MarkUnfinished(id, existing is null ? reason : reason + " " + existing);
        }

        async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> ExtractRoundAsync(
            IReadOnlyList<AcademicNotice> inputs, int round)
        {
            var previous = CanDefer.Value;
            CanDefer.Value = (notice, lookup) =>
            {
                var limit = limits?.Invoke(notice) ?? AcademicLookupLimits.SinglePass;
                return round < limit.Rounds && (lookup.RequestedExpandItems.Count > 0 ||
                    lookup.Direction == AcademicLookupDirection.SavedItems && lookup.Terms.Count > 0 ||
                    limit.MaxTotalMessages > (notice.Context?.Count ?? 0) + (notice.RelatedContext?.Count ?? 0));
            };
            try { return await extract(inputs).ConfigureAwait(false); }
            finally { CanDefer.Value = previous; }
        }
    }

    private sealed record NoticeVersion(int Index, AcademicNotice Notice, AcademicExtractionResult Result,
        IReadOnlyList<AcademicCandidate>? Comparison);

    private static int NewEvidence(AcademicNotice before, AcademicNotice after)
    {
        var known = (before.Context ?? []).Concat(before.RelatedContext ?? [])
            .Select(item => (item.Source.GroupId, item.Source.MessageId, item.Text)).ToHashSet();
        return (after.Context ?? []).Concat(after.RelatedContext ?? [])
            .Count(item => !known.Contains((item.Source.GroupId, item.Source.MessageId, item.Text)));
    }

    private static int NewExpandedItems(AcademicNotice before, AcademicNotice after)
    {
        var known = before.ExpandedSavedItems.Select(item => item.ItemId).ToHashSet(StringComparer.Ordinal);
        return after.ExpandedSavedItems.Count(item => !known.Contains(item.ItemId));
    }

    // A later read may add, remove or rename activities. Preserve its answer. Only flag a
    // disagreement when the earlier proposal can be identified without choosing between siblings.
    private static IReadOnlyList<AcademicCandidate> FlagConflicts(IReadOnlyList<AcademicCandidate> before,
        IReadOnlyList<AcademicCandidate> after)
    {
        if (before.Count == 0) return after;
        return after.Select(candidate =>
        {
            var matches = before.Where(item => item.Kind == candidate.Kind && item.Change == candidate.Change &&
                (item.Title == candidate.Title || item.Evidence == candidate.Evidence)).Take(2).ToArray();
            if (matches is not [var prior]) return candidate;
            var previous = new List<string>();
            if (prior.Date is { } d && candidate.Date is { } otherDate && d != otherDate) previous.Add(d.ToString("yyyy-MM-dd"));
            if (prior.Time is { } t && candidate.Time is { } otherTime && t != otherTime) previous.Add("开始 " + t.ToString("HH:mm"));
            if (prior.EndTime is { } e && candidate.EndTime is { } otherEnd && e != otherEnd) previous.Add("结束 " + e.ToString("HH:mm"));
            if (prior.Location is { } l && candidate.Location is { } otherPlace && l != otherPlace) previous.Add(l);
            return previous.Count == 0 ? candidate : WithReview(candidate, "补查前后的提议有分歧，前次为" + string.Join("、", previous) + "。");
        }).ToArray();
    }

    private static AcademicCandidate WithReview(AcademicCandidate candidate, string reason)
    {
        if (candidate.ReviewReason is { Length: > 0 } explanation) reason += " " + explanation;
        return candidate.RequireReview(reason.Length > AcademicCandidate.MaximumReviewReasonLength ?
            reason[..AcademicCandidate.MaximumReviewReasonLength] : reason);
    }
}
