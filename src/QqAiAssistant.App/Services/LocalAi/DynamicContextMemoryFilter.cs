using System.Text;
using System.Text.Json;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// Filters dynamic context memory to only the actually selected/present groups while preserving
/// global personal context (global knowledge cards, timetable courses, manual items, and user mentions).
/// </summary>
internal static class DynamicContextMemoryFilter
{
    private static readonly string[] GroupSectionHeadings =
    [
        "群聊背景用于理解当前消息",
        "以下 user_confirmed_clarifications",
        "relevance_rule 是根据用户明确处理过的反馈"
    ];

    private static readonly string[] SectionTrailerNotices =
    [
        "另有相关群背景未放入本轮材料",
        "另有已保存的问题或已确认答案未放入本轮材料",
        "answered_in_memory 表示这个问题的答复已并入"
    ];

    internal static string? FilterForGroups(string? dynamicContextMemory, IReadOnlyCollection<string>? activeGroupIds)
    {
        if (string.IsNullOrWhiteSpace(dynamicContextMemory) || activeGroupIds is null || activeGroupIds.Count == 0)
            return dynamicContextMemory;

        var activeBgIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var groupId in activeGroupIds)
        {
            if (string.IsNullOrWhiteSpace(groupId)) continue;
            activeBgIds.Add(groupId);
            activeBgIds.Add(AcademicExtractionWire.BackgroundGroupId(groupId));
        }
        if (activeBgIds.Count == 0) return dynamicContextMemory;

        var lines = dynamicContextMemory.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var kept = new List<string>(lines.Length);
        var pendingHeadings = new List<string>();
        var inGroupSection = false;
        var currentSectionKeptRows = 0;

        void FlushPendingSection()
        {
            if (inGroupSection && currentSectionKeptRows == 0)
            {
                pendingHeadings.Clear();
            }
            else if (pendingHeadings.Count > 0)
            {
                kept.AddRange(pendingHeadings);
                pendingHeadings.Clear();
            }
            inGroupSection = false;
            currentSectionKeptRows = 0;
        }

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                if (!inGroupSection) kept.Add(rawLine);
                continue;
            }

            if (StartsWithAny(trimmed, GroupSectionHeadings))
            {
                FlushPendingSection();
                inGroupSection = true;
                pendingHeadings.Add(rawLine);
                continue;
            }

            if (inGroupSection && StartsWithAny(trimmed, SectionTrailerNotices))
            {
                if (currentSectionKeptRows > 0) kept.Add(rawLine);
                else pendingHeadings.Add(rawLine);
                continue;
            }

            if (trimmed[0] == '{' && trimmed[^1] == '}')
            {
                var decision = ClassifyJsonLine(trimmed, activeBgIds);
                if (decision == RowDecision.Drop) continue;

                if (inGroupSection)
                {
                    if (pendingHeadings.Count > 0)
                    {
                        kept.AddRange(pendingHeadings);
                        pendingHeadings.Clear();
                    }
                    currentSectionKeptRows++;
                }
                kept.Add(rawLine);
                continue;
            }

            // Plain text line (e.g., schedule heading, user mention context, or custom notes).
            FlushPendingSection();
            kept.Add(rawLine);
        }

        FlushPendingSection();
        var result = string.Join("\n", kept).Trim();
        return result.Length == 0 ? null : result;
    }

    private enum RowDecision { Keep, Drop }

    private static RowDecision ClassifyJsonLine(string json, HashSet<string> activeBgIds)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return RowDecision.Keep;

            // knowledge_card: keep scope="global", filter scope="group" by group_id.
            if (root.TryGetProperty("knowledge_card", out var card) && card.ValueKind == JsonValueKind.Object)
            {
                if (card.TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.String &&
                    string.Equals(scope.GetString(), "global", StringComparison.OrdinalIgnoreCase))
                    return RowDecision.Keep;
                if (TryGetNonEmptyString(card, "group_id", out var cardGroupId))
                    return activeBgIds.Contains(cardGroupId) ? RowDecision.Keep : RowDecision.Drop;
                return RowDecision.Keep;
            }

            // question_registry: filter by group_id.
            if (root.TryGetProperty("question_registry", out var registry) && registry.ValueKind == JsonValueKind.Object)
            {
                if (TryGetNonEmptyString(registry, "group_id", out var regGroupId))
                    return activeBgIds.Contains(regGroupId) ? RowDecision.Keep : RowDecision.Drop;
                return RowDecision.Keep;
            }

            // Root group_id (clarification answer, derived_group_background, user_group_note, user_group_memory_revision).
            if (TryGetNonEmptyString(root, "group_id", out var rootGroupId))
                return activeBgIds.Contains(rootGroupId) ? RowDecision.Keep : RowDecision.Drop;

            // Root group_ids array (e.g., relevance_rule).
            if (root.TryGetProperty("group_ids", out var groupIds) && groupIds.ValueKind == JsonValueKind.Array &&
                groupIds.GetArrayLength() > 0)
            {
                foreach (var entry in groupIds.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.String &&
                        entry.GetString() is { Length: > 0 } id &&
                        activeBgIds.Contains(id))
                        return RowDecision.Keep;
                }
                return RowDecision.Drop;
            }

            return RowDecision.Keep;
        }
        catch (JsonException)
        {
            return RowDecision.Keep;
        }
    }

    private static bool TryGetNonEmptyString(JsonElement obj, string name, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String) return false;
        var text = prop.GetString();
        if (string.IsNullOrWhiteSpace(text)) return false;
        value = text;
        return true;
    }

    private static bool StartsWithAny(string text, string[] prefixes)
    {
        foreach (var prefix in prefixes)
            if (text.StartsWith(prefix, StringComparison.Ordinal)) return true;
        return false;
    }
}
