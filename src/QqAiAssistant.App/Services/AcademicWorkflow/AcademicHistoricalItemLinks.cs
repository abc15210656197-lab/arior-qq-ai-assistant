using System.Text.Json;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal static class AcademicHistoricalItemLinks
{
    // Older releases cleared same_saved_item when saving a notice against a task or event.
    // Recover only links explicitly returned by the model and corroborated by a saved source.
    internal static IReadOnlyDictionary<string, string> Build(IReadOnlyList<AcademicItem> visibleItems,
        IReadOnlyList<AcademicProcessingRunRecord> visibleRuns)
    {
        var itemIds = visibleItems.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var shortIds = itemIds.Where(id => Guid.TryParseExact(id, "N", out _)).ToLookup(id => id[..8]);
        var notices = visibleItems.Where(item => item.Value.Kind == AcademicItemKind.Notice && item.Sources.Count > 0)
            .ToLookup(item => (item.Sources[0].GroupId, item.Sources[0].MessageId, item.Sources[0].SentAtUtc));
        var links = new Dictionary<string, string>();
        var ambiguous = new HashSet<string>();
        foreach (var run in visibleRuns)
        {
            if (run.Mode is not (AcademicProcessingRunMode.Official or AcademicProcessingRunMode.Community) ||
                run.Status != AcademicProcessingRunStatus.Succeeded || string.IsNullOrWhiteSpace(run.RawModelOutput)) continue;
            var recordedTitles = run.Entries.Where(entry => entry.Outcome is AcademicProcessingEntryOutcome.Notice
                    or AcademicProcessingEntryOutcome.Created or AcademicProcessingEntryOutcome.Updated)
                .SelectMany(entry => entry.ItemTitles.Distinct().Select(title => (title, entry)))
                .ToLookup(pair => pair.title, pair => pair.entry);
            foreach (var modelNotices in ReadNotices(run.RawModelOutput).GroupBy(notice => notice.Title))
            {
                if (modelNotices.Take(2).ToArray() is not [{ Target: { Length: > 0 } target }]) continue;
                var title = modelNotices.Key;
                // Wire aliases m1, m2, ... refer to messages sent to extraction. Ledger entries can also include
                // rejected or skipped messages, so their ordinal positions are not the wire mapping.
                if (recordedTitles[title].Take(2).ToArray() is not [var entry]) continue;
                var candidates = notices[(run.GroupId, entry.MessageId, entry.SentAtUtc)]
                    .Where(item => (item.Value.DisplayTitle ?? item.Value.Title) == title).Take(2).ToArray();
                if (candidates is not [var child]) continue;
                var parentId = itemIds.Contains(target) ? target :
                    shortIds[target].Take(2).ToArray() is [var expanded] ? expanded : null;
                if (parentId is null || child.Id == parentId) continue;
                if (!links.TryAdd(child.Id, parentId) && links[child.Id] != parentId)
                    ambiguous.Add(child.Id);
            }
        }
        foreach (var id in ambiguous) links.Remove(id);
        foreach (var item in visibleItems)
            if (item.RelatedDeclinedRegistrationId is { } parentId && parentId != item.Id && itemIds.Contains(parentId))
                links[item.Id] = parentId;
        return links;
    }

    private static IEnumerable<(string Title, string? Target)> ReadNotices(string rawOutput)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(rawOutput); }
        catch (JsonException) { yield break; } // Older or truncated ledger records may not contain a full reply.
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array) yield break;
            foreach (var row in document.RootElement.EnumerateArray())
            {
                if (StringField(row, "source") is null || !row.TryGetProperty("items", out var items) ||
                    items.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in items.EnumerateArray())
                {
                    if (StringField(item, "kind") == "notice" &&
                        (StringField(item, "display_title") ?? StringField(item, "title")) is { Length: > 0 } title)
                        yield return (title, StringField(item, "change") == "create" ? StringField(item, "same_saved_item") : null);
                }
            }
        }
    }

    private static string? StringField(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
}
