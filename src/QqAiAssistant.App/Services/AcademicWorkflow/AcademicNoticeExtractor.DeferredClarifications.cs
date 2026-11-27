using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static IEnumerable<AcademicClarificationResolution> ReadDeferredClarificationReminders(JsonElement? value,
        AcademicNotice notice, string? dynamicContextMemory)
    {
        if (value is not { ValueKind: JsonValueKind.Array } questions) yield break;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        AddDismissedRegistryIds(dynamicContextMemory, AcademicExtractionWire.BackgroundGroupId(notice.Source.GroupId), ids);
        // This block was sent exclusively with this notice after an authorized same-activity match.
        AddDismissedRegistryIds(notice.ActivityClarificationContext, null, ids);
        if (ids.Count == 0) yield break;
        foreach (var item in questions.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != 3 ||
                !item.TryGetProperty("reopen_question_id", out var idField) || idField.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("reason", out var reasonField) || reasonField.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("evidence", out var quoteField) || quoteField.ValueKind != JsonValueKind.String) continue;
            var id = idField.GetString();
            var reason = reasonField.GetString();
            var evidence = quoteField.GetString();
            if (id is null || !ids.Contains(id) || !IsText(reason, 160) || ContainsCitation(reason) ||
                !IsText(evidence, 1200, multiline: true)) continue;
            var quote = AcademicQuoteGrounding.Find(notice.Text, evidence, 1200);
            if (!IsText(quote, 1200, multiline: true)) continue;
            ids.Remove(id);
            yield return new(id, reason.Trim(), notice.Source, quote) { ReopensDeferredQuestion = true };
        }
    }

    private static void AddDismissedRegistryIds(string? context, string? requiredGroup, HashSet<string> ids)
    {
        if (string.IsNullOrWhiteSpace(context)) return;
        foreach (var line in context.Split('\n'))
        {
            if (!line.TrimStart().StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var row = doc.RootElement;
                if (!row.TryGetProperty("question_registry", out var registry) || registry.ValueKind != JsonValueKind.Object ||
                    !registry.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String ||
                    status.GetString() != "dismissed" || !registry.TryGetProperty("group_id", out var group) ||
                    group.ValueKind != JsonValueKind.String || requiredGroup is not null && group.GetString() != requiredGroup ||
                    !registry.TryGetProperty("question_id", out var id) || id.ValueKind != JsonValueKind.String ||
                    !IsText(id.GetString(), 100)) continue;
                ids.Add(id.GetString()!);
            }
            catch (JsonException) { }
        }
    }
}
