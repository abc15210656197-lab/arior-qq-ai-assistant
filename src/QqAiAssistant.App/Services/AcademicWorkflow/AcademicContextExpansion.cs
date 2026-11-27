namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>Execute the model's per-notice requests within the rule group's authorized lookup budget.</summary>
internal static class AcademicContextExpansion
{
    internal static async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> RunAsync(
        List<AcademicNotice> notices,
        Func<IReadOnlyList<AcademicNotice>, Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>>> extract,
        Func<AcademicNotice, AcademicContextExpansionRequest, CancellationToken, Task<AcademicNotice?>> expand,
        CancellationToken token, Func<AcademicNotice, AcademicLookupLimits>? limits = null, AcademicLookupCounters? counters = null)
    {
        token.ThrowIfCancellationRequested();
        var initial = await extract(notices).ConfigureAwait(false);
        var accepted = AcademicExtractionResult.Merge(initial, new AcademicExtractionResult());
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
            try { next = await extract(supplemental).ConfigureAwait(false); }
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
                merged[id] = FlagConflicts(accepted.GetValueOrDefault(id) ?? [], revised);
                var index = notices.FindIndex(n => n.Source.MessageId == id);
                if (index >= 0) notices[index] = notice;
            }
            accepted = merged;
            foreach (var id in rejectedRereads) MarkUnfinished(id, "补查后重新提炼未通过核验，保留前次结果待核对。");
            active = supplemental.Where(n => next.ContainsKey(n.Source.MessageId)).ToArray();
        }
        return accepted;

        void MarkUnfinished(string id, string reason)
        {
            if (accepted.TryGetValue(id, out var items)) accepted[id] = items.Select(item => WithReview(item, reason)).ToArray();
        }
    }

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
