namespace QqAiAssistant.App.Services.LocalAi;

internal static class AcademicRuleModules
{
    private const string LinkedMaterial = "linked_material";
    private const string LearnedRelevance = "learned_relevance";
    private const string LookupRepair = "lookup_repair";
    private const string PendingQuestions = "pending_questions";
    private const string OpenFragments = "open_fragments";
    private const string GroupReading = "group_reading";
    private const string RecheckExisting = "recheck_existing";
    internal const string FinishWithoutAdditions = "本轮请求没有新增细则。请依据已有说明和原材料直接返回完整整理结果。";

    internal const string Catalog = $"""
        专项细则：{LinkedMaterial} 网页图片文件，{LearnedRelevance} 相关性规则，{LookupRepair} 补查核验，{PendingQuestions} 待确认问题，{OpenFragments} 旧碎片，{GroupReading} 群阅读规则，{RecheckExisting} 原卡复核。
        通常直接整理。若需未附细则，返回含当前 notice 的 source 和 request_rule_modules（编号数组）的行，再用原材料完成全批。仅在原适用条件下使用细则。
        """;

    private static readonly (string Id, string Text)[] Modules =
    [
        (LinkedMaterial, AcademicExtractionPrompt.LinkedMaterialRules),
        (LearnedRelevance, AcademicExtractionPrompt.RelevanceRuleModule),
        (LookupRepair, AcademicExtractionPrompt.RepairAndLookupModule),
        (PendingQuestions, AcademicExtractionPrompt.ResolveQuestionModule),
        (OpenFragments, AcademicExtractionPrompt.OpenFragmentsModule),
        (GroupReading, AcademicExtractionPrompt.UserReadingRuleModule),
        (RecheckExisting, AcademicExtractionPrompt.RecheckExisting)
    ];

    /// <summary>Returns the updated batch rules, or null if the request adds no new instructions.</summary>
    internal static string? AppendRequested(string? includedRules, IEnumerable<string> requestedIds)
    {
        var requested = requestedIds.ToHashSet(StringComparer.Ordinal);
        var additions = Modules
            .Where(module => requested.Contains(module.Id))
            .Select(module => module.Text.Trim())
            .Where(text => includedRules?.Contains(text, StringComparison.Ordinal) != true)
            .ToList();
        if (additions.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(includedRules)) additions.Insert(0, includedRules);
        return string.Join("\n\n", additions);
    }
}
