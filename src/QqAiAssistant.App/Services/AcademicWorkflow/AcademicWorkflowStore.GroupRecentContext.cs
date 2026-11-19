using System.Text.Json;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private const string DerivedSummaryMarker = "\n本次模型总结（派生内容，不可当作事实证据）：\n";

    internal IReadOnlyList<AcademicGroupRecentContext> ReadGroupRecentContexts(IReadOnlySet<string> visibleGroups)
    {
        ArgumentNullException.ThrowIfNull(visibleGroups);
        lock (_sync)
        {
            var learning = _state.Learning ?? new();
            var authorized = LearningGroups(_state);
            authorized.IntersectWith(visibleGroups);
            var records = learning.Records.Where(record => record.Sources.All(source => authorized.Contains(source.GroupId)))
                .ToDictionary(record => record.Id, StringComparer.Ordinal);
            var updates = records.Values.Where(record => record.Kind == "summary")
                .SelectMany(ProjectRecentSummary).ToArray();
            var result = new List<AcademicGroupRecentContext>();
            foreach (var group in authorized.Order(StringComparer.Ordinal))
            {
                // Do not display a cross-group learned conclusion as one group's background.
                var memories = learning.Memories.Where(memory => memory.GroupIds is [var only] && only == group &&
                        memory.Kind is "context" or "tentative" && memory.Citations.All(citation =>
                            records.TryGetValue(citation.RecordId, out var record) &&
                            record.Kind == "summary" &&
                            record.EvidenceText.Contains(citation.Quote, StringComparison.Ordinal)))
                    .OrderByDescending(memory => memory.UpdatedAtUtc).ToArray();
                // These are complete model-written conclusions, never snippets relabelled from QQ originals.
                var overview = string.Join("\n", memories.Select(memory =>
                        (memory.Kind == "tentative" ? "待核实：" : "") + memory.Summary.Trim())
                    .Where(text => text.Length is > 0 and <= 220).Take(1));
                var recent = updates.Where(entry => entry.Update.Source.GroupId == group)
                    .OrderByDescending(entry => entry.Update.Source.SentAtUtc)
                    .ThenByDescending(entry => entry.RecordedAtUtc)
                    .ThenByDescending(entry => entry.Update.Quote.Length > 0)
                    .DistinctBy(entry => (entry.Update.Source.MessageId, entry.Update.Text))
                    .Take(3).ToArray();
                var groupRecords = records.Values.Where(record => record.Kind == "summary" &&
                    record.Sources.Any(source => source.GroupId == group)).ToArray();
                if (groupRecords.Length == 0 && memories.Length == 0) continue;
                var refreshed = groupRecords.Select(record => record.RecordedAtUtc)
                    .Concat(memories.Select(memory => memory.UpdatedAtUtc)).Max();
                result.Add(new(group, overview, recent.Select(entry => entry.Update).ToArray(), refreshed));
            }
            return result;
        }
    }

    // Existing encrypted summary records already contain this bounded, application-written JSON suffix.
    // Reading it also makes summaries from the running/previous version immediately visible on upgrade.
    private static IEnumerable<(AcademicGroupRecentUpdate Update, DateTimeOffset RecordedAtUtc)> ProjectRecentSummary(
        AcademicLearningRecord record)
    {
        // Only the actual notice record can supply a recent update. An old context record must
        // not inherit the newer anchor's timestamp or duplicate the anchor's extracted actions.
        if (record.Sources is not [var source] ||
            !record.Text.StartsWith($"本次通知 {source.MessageId}；通知原文；", StringComparison.Ordinal)) return [];
        var marker = record.Text.LastIndexOf(DerivedSummaryMarker, StringComparison.Ordinal);
        if (marker < 0) return [];
        try
        {
            using var document = JsonDocument.Parse(record.Text[(marker + DerivedSummaryMarker.Length)..],
                new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() > MaximumResultsPerMessage)
                return [];
            var result = new List<(AcademicGroupRecentUpdate, DateTimeOffset)>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("title", out var titleValue) ||
                    titleValue.ValueKind != JsonValueKind.String || titleValue.GetString() is not { } title ||
                    string.IsNullOrWhiteSpace(title) || title.Length > 200 || title.Any(char.IsControl)) continue;
                var needsReview = item.TryGetProperty("NeedsReview", out var review) && review.ValueKind == JsonValueKind.True;
                if (item.TryGetProperty("Change", out var change) && change.ValueKind == JsonValueKind.Number &&
                    change.TryGetInt32(out var changeKind) &&
                    changeKind == (int)AcademicChange.Cancel) title = "取消：" + title;
                // Old records did not store per-candidate evidence; they can link the original
                // message without claiming an arbitrary long-message chunk proves this title.
                var quote = item.TryGetProperty("quote", out var quoted) && quoted.ValueKind == JsonValueKind.String &&
                    quoted.GetString() is { Length: > 0 and <= 1600 } exact &&
                    record.EvidenceText.Contains(exact, StringComparison.Ordinal) ? exact : "";
                result.Add((new(title, source, quote, needsReview), record.RecordedAtUtc));
            }
            return result;
        }
        catch (JsonException) { return []; }
    }
}
