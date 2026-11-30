using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static Dictionary<string, string> ReadLearnedRelevanceRules(string? memory)
    {
        var rules = new Dictionary<string, string>(StringComparer.Ordinal);
        if (memory is null) return rules;
        foreach (var line in memory.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (!line.Contains("\"kind\":\"relevance_rule\"", StringComparison.Ordinal)) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement is { ValueKind: JsonValueKind.Object } entry &&
                    entry.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String &&
                    kind.GetString() == "relevance_rule" && entry.TryGetProperty("id", out var id) &&
                    id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } ruleId &&
                    entry.TryGetProperty("group_ids", out var groups) && groups.ValueKind == JsonValueKind.Array &&
                    groups.GetArrayLength() == 1 && groups[0].ValueKind == JsonValueKind.String &&
                    groups[0].GetString() is { Length: > 0 } group)
                    rules.TryAdd(ruleId, group);
            }
            catch (JsonException) { }
        }
        return rules;
    }

    /// <summary>The ids of the user's manual reject rules sent with this batch.</summary>
    private static HashSet<string> ReadManualRejectRuleIds(string? memory)
    {
        var rules = new HashSet<string>(StringComparer.Ordinal);
        if (memory is null) return rules;
        foreach (var line in memory.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (!line.Contains("\"kind\":\"manual_reject_rule\"", StringComparison.Ordinal)) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                if (document.RootElement is { ValueKind: JsonValueKind.Object } entry &&
                    entry.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String &&
                    kind.GetString() == "manual_reject_rule" && entry.TryGetProperty("id", out var id) &&
                    id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } ruleId)
                    rules.Add(ruleId);
            }
            catch (JsonException) { }
        }
        return rules;
    }

    // Whether a learned rule applies is the model's call. Only facts are checked: the rule belongs to this message's
    // group, the quote is verbatim in the original, and the quote and reason are clean and bounded.
    private static AcademicLearnedRelevance? ReadLearnedRelevance(ReplyItem reply, AcademicNotice notice,
        AcademicCandidate candidate, IReadOnlyDictionary<string, string> rules)
    {
        if (reply.LearnedRelevance is not { } entry || entry.RuleId is not { } id ||
            rules.GetValueOrDefault(id) != AcademicExtractionWire.BackgroundGroupId(notice.Source.GroupId) ||
            !IsText(entry.Quote, 1200, multiline: true) || !IsText(entry.Reason, 160) ||
            !notice.Text.Contains(entry.Quote, StringComparison.Ordinal) || ContainsCitation(entry.Reason))
            return null;
        var hint = new AcademicLearnedRelevance(id, notice.Source.GroupId, notice.Source.MessageId, entry.Quote, entry.Reason);
        return AcademicNoticeRelevance.IsValidLearnedHint(candidate, hint) ? hint : null;
    }

    private sealed class LearnedRelevanceReply
    {
        public string? RuleId { get; init; }
        public string? Quote { get; init; }
        public string? Reason { get; init; }
    }

    /// <summary>{"quote":"verbatim audience or condition","reason":"why it is not addressed to the user"}.</summary>
    private sealed class UnrelatedReply
    {
        public string? Quote { get; init; }
        public string? Reason { get; init; }
    }
}
