using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    internal static string? BuildBatchExtraRules(
        IEnumerable<AcademicNotice> notices,
        IReadOnlyList<AiEvidence> evidence,
        IReadOnlyList<QqAiAssistant.App.Services.Harness.HarnessImageAsset> academicImages,
        IReadOnlyDictionary<string, string> relevanceRules,
        string? dynamicContextMemory,
        bool hasOpenFragments,
        bool recheckExisting)
    {
        var batch = notices as IReadOnlyList<AcademicNotice> ?? notices.ToArray();
        var hasLinkedOrImage = academicImages.Count > 0 ||
            evidence.Any(item => item.AcademicLinkedMaterial is not null) ||
            batch.Any(notice => notice.IsImageText);
        var hasRelevance = relevanceRules.Count > 0;
        var hasRepairOrLookup = batch.Any(notice => notice.RepairFeedback is not null || notice.LookupStatus is not null);
        var groupBackgroundIds = batch.Select(notice => AcademicExtractionWire.BackgroundGroupId(notice.Source.GroupId))
            .ToHashSet(StringComparer.Ordinal);
        var hasPendingQuestions = HasPendingQuestionRegistry(dynamicContextMemory, groupBackgroundIds);
        var hasUserReadingRule = HasUserAcademicReadingRule(dynamicContextMemory);
        var rules = AcademicExtractionPrompt.BuildBatchExtraRules(
            hasLinkedOrImageMaterial: hasLinkedOrImage,
            hasRelevanceRules: hasRelevance,
            hasRepairOrLookup: hasRepairOrLookup,
            hasPendingQuestions: hasPendingQuestions,
            hasOpenFragments: hasOpenFragments,
            hasUserReadingRule: hasUserReadingRule,
            recheckExisting: recheckExisting);
        if (!batch.Any(notice => notice.SavedItemsForComparison.Any(item => IsDeclinedRegistrationActions(item.RegistrationActions)) ||
                notice.ExpandedSavedItems.Any(item => IsDeclinedRegistrationActions(item.RegistrationActions)))) return rules;
        return string.IsNullOrEmpty(rules) ? DeclinedRegistrationRules : rules + "\n\n" + DeclinedRegistrationRules;
    }

    private const string DeclinedRegistrationRules = """
        已选不参加的报名卡：同一期的延期、重开、取消、结果、入选者手续和补发资料仅以 same_saved_item 关联原卡。只有原文明确要求即使未报名或不参加也须完成、且适用于用户的独立事项，才另报 create + task（无 registration），同样填 same_saved_item，并在 required_after_decline_quote 逐字引述该要求在当前消息 evidence 中的原话；具体截止只填独立事项自己的截止。
        """;

    private static bool IsDeclinedRegistrationActions(string? actions) =>
        actions?.StartsWith("已选不参加；", StringComparison.Ordinal) == true;

    private static bool IsRequiredAfterDecline(ReplyItem item, AcademicNotice notice, string? savedId, string? evidence) =>
        item is { Kind: "task", Change: "create", Registration: null, SourceOnly: false,
            RequiredAfterDeclineQuote: { Length: > 0 and <= 600 } quote } && savedId is not null && evidence is not null &&
        AcademicQuoteGrounding.Find(evidence, quote, 600) is { } grounded &&
        AcademicQuoteGrounding.Find(notice.Text, grounded, 600) is not null &&
        (notice.SavedItemsForComparison.Any(saved => saved.ItemId == savedId && IsDeclinedRegistrationActions(saved.RegistrationActions)) ||
            notice.ExpandedSavedItems.Any(saved => saved.ItemId == savedId && IsDeclinedRegistrationActions(saved.RegistrationActions)));

    private static bool HasPendingQuestionRegistry(string? dynamicContextMemory, HashSet<string> batchBackgroundGroupIds)
    {
        if (string.IsNullOrEmpty(dynamicContextMemory) ||
            !dynamicContextMemory.Contains("\"question_registry\"", StringComparison.Ordinal))
            return false;
        foreach (var line in dynamicContextMemory.Split('\n'))
        {
            if (!line.Contains("\"question_registry\"", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("question_registry", out var registry) &&
                    registry.ValueKind == JsonValueKind.Object &&
                    registry.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String &&
                    status.GetString() == "pending" &&
                    registry.TryGetProperty("group_id", out var group) && group.ValueKind == JsonValueKind.String &&
                    group.GetString() is { } groupId && batchBackgroundGroupIds.Contains(groupId))
                    return true;
            }
            catch (JsonException) { }
        }
        return false;
    }

    private static bool HasUserAcademicReadingRule(string? dynamicContextMemory)
    {
        if (string.IsNullOrEmpty(dynamicContextMemory) ||
            !dynamicContextMemory.Contains("\"user_academic_reading_rule\"", StringComparison.Ordinal))
            return false;
        foreach (var line in dynamicContextMemory.Split('\n'))
        {
            if (!line.Contains("\"user_academic_reading_rule\"", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("user_academic_reading_rule", out var rule) &&
                    rule.ValueKind == JsonValueKind.Object)
                    return true;
            }
            catch (JsonException) { }
        }
        return false;
    }
}
