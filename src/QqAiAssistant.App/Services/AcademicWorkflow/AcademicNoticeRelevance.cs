namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal static class AcademicNoticeRelevance
{
    internal const string LearnedReasonPrefix = "根据你的处理习惯 · ";
    internal const string RejectRuleReasonPrefix = "命中你的拒收规则 · ";
    internal const int MaximumUnrelatedQuoteLength = 240;
    internal const int MaximumUnrelatedReasonLength = 160;

    // Whether a notice is addressed to the user is the extraction model's judgment (ModelUnrelated), made from the
    // user's profile, learned rules and the original. The profile and memory parameters are kept for the callers.
    internal static IReadOnlyDictionary<string, string> Classify(AcademicWorkflowSnapshot workflow,
        AcademicProfile profile, IReadOnlySet<string> kept, string? workspaceMemory = null,
        IReadOnlySet<string>? communityGroupIds = null, IReadOnlyDictionary<string, AcademicLearnedMemory>? learnedRules = null,
        string? onlyItemId = null)
    {
        var groups = workflow.GroupIds.ToHashSet(StringComparer.Ordinal);
        var unrelated = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in workflow.Items)
        {
            if (onlyItemId is not null && item.Id != onlyItemId) continue;
            if (FindReason(item, groups, communityGroupIds, kept, learnedRules) is { } reason)
                unrelated[item.Id] = reason;
        }
        return unrelated;
    }

    internal static string? FindReason(AcademicItem item, IReadOnlySet<string> groups, IReadOnlySet<string>? communityGroupIds,
        IReadOnlySet<string> kept, IReadOnlyDictionary<string, AcademicLearnedMemory>? learnedRules)
    {
        if (item.Disposition is AcademicItemDisposition.Unrelated)
            return item.MarkedUnrelated ? "你已将这条通知移到与我无关。" : "此事项归入与我无关。";
        if (item.Disposition is not null) return null;
        if (item.IsManual || item.Timetable is not null || item.IsCompleted ||
            item.Status is AcademicItemStatus.Dismissed or AcademicItemStatus.Cancelled || item.Sources.Count == 0 ||
            !IsInRelevantSourceScope(item, groups, communityGroupIds)) return null;
        if (item.MarkedUnrelated) return "你已将这条通知移到与我无关。";
        if (item.IsAdopted || kept.Contains(item.Id)) return null;
        var value = item.Value;
        string? reason = null;
        if (value.ModelUnrelated is { } mark && IsValidModelUnrelated(mark))
            reason = mark.RejectRuleId is null ? mark.Reason : RejectRuleReasonPrefix + mark.Reason;
        if (reason is null && value.LearnedRelevance is { } learned &&
            IsValidLearnedHint(value, learned) && learnedRules?.GetValueOrDefault(learned.RuleId) is { } rule &&
            rule.GroupIds is [var group] && group == learned.GroupId &&
            item.Sources.All(source => source.GroupId == learned.GroupId) &&
            item.Sources.Any(source => source.MessageId == learned.MessageId))
            reason = LearnedReasonPrefix + learned.Reason;
        return reason;
    }

    internal static bool CanMarkUnrelated(AcademicItem item) => !item.IsManual && item.Timetable is null &&
        !item.IsCompleted && item.Sources.Count != 0 &&
        item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review;

    // Fact checks only: clean single-line fields within their bounds, and the quote verbatim in the card's evidence.
    internal static bool IsValidLearnedHint(AcademicCandidate candidate, AcademicLearnedRelevance hint) =>
        IsSingleLine(hint.RuleId, 160) && IsSingleLine(hint.GroupId, 160) && IsSingleLine(hint.MessageId, 160) &&
        !string.IsNullOrWhiteSpace(hint.Quote) && hint.Quote.Length <= 1200 && IsSingleLine(hint.Reason, 160) &&
        candidate.Evidence.Contains(hint.Quote, StringComparison.Ordinal);

    internal static AcademicLearnedRelevance? CarryLearnedHint(AcademicCandidate candidate, AcademicLearnedRelevance? hint) =>
        hint is not null && IsValidLearnedHint(candidate, hint) ? hint : null;

    /// <summary>
    /// The stored shape of a model unrelated mark. Whether the quote is in the original is checked when the notice is
    /// read; a stored card keeps only its evidence, which need not contain the audience wording.
    /// </summary>
    internal static bool IsValidModelUnrelated(AcademicModelUnrelated mark) =>
        !string.IsNullOrWhiteSpace(mark.Quote) && mark.Quote.Length <= MaximumUnrelatedQuoteLength &&
        !mark.Quote.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t')) &&
        IsSingleLine(mark.Reason, MaximumUnrelatedReasonLength) &&
        (mark.RejectRuleId is null || IsSingleLine(mark.RejectRuleId, 160));

    private static bool IsInRelevantSourceScope(AcademicItem item, IReadOnlySet<string> officialGroupIds,
        IReadOnlySet<string>? communityGroupIds)
    {
        var official = item.Sources.Where(source => !source.IsCommunity).ToArray();
        // A corroborated item's current value comes from its official notice. Other sources remain attached for reference.
        return official.Length != 0 ? official.All(source => officialGroupIds.Contains(source.GroupId)) :
            communityGroupIds is not null && item.Sources.All(source => communityGroupIds.Contains(source.GroupId));
    }

    private static bool IsSingleLine(string? value, int maxLength) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= maxLength && !value.Any(char.IsControl);
}
