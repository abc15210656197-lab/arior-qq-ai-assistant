using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services;

internal sealed record FullReadEvidenceReviewPlan(FullReadFindingBatch Draft,
    IReadOnlyList<AiEvidenceReviewFinding> Items);

internal sealed record FullReadEvidenceReviewResult(FullReadFindingBatch Batch,
    int Added, int Replaced, int Excluded);

/// <summary>
/// Applies one explicit revision, not another lossy summary. Untouched findings keep their complete
/// text and sources. New/replaced statements must pass the same original-text citation validator.
/// A structurally valid review is still a model judgment, not proof of semantic completeness.
/// </summary>
public static partial class FullReadFindings
{
    internal static FullReadEvidenceReviewPlan PrepareEvidenceReview(FullReadFindingBatch draft,
        IReadOnlyList<AiEvidence> evidence)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(evidence);
        var originalIds = evidence.Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal);
        var topics = draft.Sections.SelectMany(section => section.FindingIds.Select(id => (id, section.Title)))
            .ToDictionary(item => item.id, item => item.Title, StringComparer.Ordinal);
        var items = draft.Findings.Select(finding =>
        {
            // Actual media is not re-read in this text-only pass. Even mixed text/media findings
            // are locked, rather than letting a verifier pretend it saw the omitted image/page.
            var editable = finding.Sources.All(source => source.Quote is not null && originalIds.Contains(source.MessageId));
            return new AiEvidenceReviewFinding(finding.Id, finding.Text, topics.GetValueOrDefault(finding.Id) ?? OtherInformation,
                editable ? finding.Sources.Select(source => new AiEvidenceReviewSource(source.MessageId, source.Quote!)).ToImmutableArray() : [],
                editable);
        }).ToImmutableArray();
        return new(draft, items);
    }

    internal static FullReadEvidenceReviewResult ApplyEvidenceReview(FullReadEvidenceReviewPlan plan,
        string json, IReadOnlyList<AiEvidence> evidence, ref int nextId, bool rejectDuplicateCitations = false)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(evidence);
        if (nextId < 0) throw InvalidEvidenceReview();
        using var document = ReadDocument(json, InvalidEvidenceReview);
        var root = ReadObject(document.RootElement, ["findings", "exclude", "placements"],
            ["findings", "exclude", "placements"], InvalidEvidenceReview);
        var originals = plan.Draft.Findings.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var editable = plan.Items.Where(item => item.Editable).Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        var changedKeys = new List<string>();
        var changedSet = new HashSet<string>(StringComparer.Ordinal);
        var projected = new JsonArray();
        foreach (var row in ReadArray(root["findings"], InvalidEvidenceReview).EnumerateArray())
        {
            var fields = ReadObject(row, ["key", "text", "sources"], ["key", "text", "sources"], InvalidEvidenceReview);
            var key = ReviewString(fields["key"], 80);
            if (!changedSet.Add(key) || (originals.ContainsKey(key) ? !editable.Contains(key) : !IsAdditionKey(key)))
                throw InvalidEvidenceReview();
            changedKeys.Add(key);
            projected.Add(new JsonObject
            {
                ["text"] = JsonNode.Parse(fields["text"].GetRawText()),
                ["sources"] = JsonNode.Parse(fields["sources"].GetRawText())
            });
        }
        // No readMedia allowance: a revision can only cite this request's actual original text.
        var temporaryId = 0;
        var checkedChanges = Parse(new JsonObject { ["findings"] = projected }.ToJsonString(), evidence,
            ImmutableHashSet<string>.Empty, ref temporaryId, rejectDuplicateCitations).Findings;

        var excluded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in ReadArray(root["exclude"], InvalidEvidenceReview).EnumerateArray())
        {
            var fields = ReadObject(row, ["key", "reason"], ["key", "reason"], InvalidEvidenceReview);
            var key = ReviewString(fields["key"], 80);
            var reason = ReviewString(fields["reason"], 40);
            if (!editable.Contains(key) || changedSet.Contains(key) || !excluded.Add(key) ||
                reason is not ("unsupported" or "outside_question")) throw InvalidEvidenceReview();
        }

        var finalByKey = new Dictionary<string, FullReadFinding>(StringComparer.Ordinal);
        foreach (var original in plan.Draft.Findings)
            if (!excluded.Contains(original.Id)) finalByKey.Add(original.Id, original);
        var allocatedId = nextId;
        var added = 0;
        var replaced = 0;
        for (var index = 0; index < changedKeys.Count; index++)
        {
            var key = changedKeys[index];
            var change = checkedChanges[index];
            if (originals.TryGetValue(key, out var original))
            {
                finalByKey[key] = original with { Text = change.Text, Sources = change.Sources };
                replaced++;
            }
            else
            {
                if (allocatedId == int.MaxValue) throw InvalidEvidenceReview();
                finalByKey.Add(key, change with { Id = "f" + (++allocatedId).ToString("D6", CultureInfo.InvariantCulture) });
                added++;
            }
        }

        var placed = new Dictionary<string, string>(StringComparer.Ordinal);
        var orderedFindings = new List<FullReadFinding>();
        var topicOrder = new List<string>();
        var topicIds = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var row in ReadArray(root["placements"], InvalidEvidenceReview).EnumerateArray())
        {
            var fields = ReadObject(row, ["key", "topic"], ["key", "topic"], InvalidEvidenceReview);
            var key = ReviewString(fields["key"], 80);
            var topic = ReviewString(fields["topic"], 160);
            if (!finalByKey.TryGetValue(key, out var finding)) throw InvalidEvidenceReview();
            if (!placed.TryAdd(key, topic))
            {
                if (!string.Equals(placed[key], topic, StringComparison.Ordinal)) throw InvalidEvidenceReview();
                continue;
            }
            if (!topicIds.TryGetValue(topic, out var ids))
            {
                topicIds.Add(topic, ids = []);
                topicOrder.Add(topic);
            }
            ids.Add(finding.Id);
            orderedFindings.Add(finding);
        }
        // An identical placement does not count toward coverage of another finding.
        if (placed.Count != finalByKey.Count) throw InvalidEvidenceReview();
        var sections = topicOrder.Select(topic => new FullReadFindingSection(topic, topicIds[topic])).ToImmutableArray();
        var result = new FullReadEvidenceReviewResult(new(orderedFindings, sections), added, replaced, excluded.Count);
        nextId = allocatedId;
        return result;
    }

    private static bool IsAdditionKey(string key) => key.Length is >= 2 and <= 7 && key[0] == 'a' &&
        key[1] is >= '1' and <= '9' && key.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0;

    private static string ReviewString(JsonElement element, int limit)
    {
        if (element.ValueKind != JsonValueKind.String) throw InvalidEvidenceReview();
        var value = element.GetString();
        if (string.IsNullOrWhiteSpace(value) || value.Length > limit || value.Any(char.IsControl) ||
            value != value.Trim()) throw InvalidEvidenceReview();
        return value;
    }

    private static LocalAiException InvalidEvidenceReview() => new("full_read_invalid_evidence_review",
        "文字复核结果未通过完整性或来源检查，已保留原回答。可稍后重新复核。");
}
