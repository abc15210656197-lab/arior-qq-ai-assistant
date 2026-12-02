using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services;

public sealed record FullReadOverviewItem(string Text, IReadOnlyList<string> FindingIds)
{
    public IReadOnlyList<string> FindingIds { get; init; } = FindingIds.ToImmutableArray();
}

public sealed record FullReadDuplicateGroup(string PrimaryId, IReadOnlyList<string> DuplicateIds)
{
    public IReadOnlyList<string> DuplicateIds { get; init; } = DuplicateIds.ToImmutableArray();
}

public sealed record FullReadAnswerDraft(IReadOnlyList<FullReadFinding> Findings,
    IReadOnlyList<FullReadFindingSection> Sections, IReadOnlyList<FullReadOverviewItem> Overview,
    IReadOnlyList<FullReadDuplicateGroup> DuplicateGroups)
{
    public IReadOnlyList<FullReadFinding> Findings { get; init; } = Findings.ToImmutableArray();
    public IReadOnlyList<FullReadFindingSection> Sections { get; init; } = Sections.ToImmutableArray();
    public IReadOnlyList<FullReadOverviewItem> Overview { get; init; } = Overview.ToImmutableArray();
    public IReadOnlyList<FullReadDuplicateGroup> DuplicateGroups { get; init; } = DuplicateGroups.ToImmutableArray();
}

internal sealed record FullReadArrangement(IReadOnlyList<FullReadFindingSection> Sections,
    IReadOnlyList<FullReadOverviewItem> Overview, IReadOnlyList<FullReadDuplicateGroup> DuplicateGroups);

public static partial class FullReadFindings
{
    internal const string OverviewHeading = "综合总览";
    internal const string DraftHeading = "完整原始发现底稿";
    private static readonly Regex OverviewCitation = new(
        @"[\[［【]\s*(?:message_id\s*[:：]|[0-9]+\s*[\]］】])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex KeywordRuns = new(@"[\u3400-\u9fff]+|[A-Za-z][A-Za-z0-9_]{2,}",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool ShouldBuildOverview(int originalReadParts, int findingCount) =>
        originalReadParts > 1 && findingCount >= 12;

    public static IReadOnlyList<FullReadFindingSection> ParseArrangement(string json,
        IReadOnlyList<FullReadFinding> findings) => ParseArrangement(json, findings, includeOverview: false).Sections;

    internal static FullReadArrangement ParseArrangement(string json, IReadOnlyList<FullReadFinding> findings,
        bool includeOverview)
    {
        ArgumentNullException.ThrowIfNull(findings);
        using var document = ReadDocument(json, InvalidArrangement);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw InvalidArrangement();
        var sectionFields = root.EnumerateObject().Where(field => field.NameEquals("sections")).ToArray();
        if (sectionFields.Length != 1) throw InvalidArrangement();
        if (!includeOverview) ReadObject(root, ["sections"], ["sections"], InvalidArrangement);

        var byId = findings.ToDictionary(finding => finding.Id, StringComparer.Ordinal);
        IReadOnlyList<FullReadFindingSection> sections;
        try { sections = ReadSections(sectionFields[0].Value, id => byId.ContainsKey(id) ? id : null, InvalidArrangement); }
        catch (InvalidOperationException) { throw InvalidArrangement(); }
        var normalized = NormalizeSections(findings, sections);
        if (!includeOverview) return new FullReadArrangement(normalized, [], []);

        try
        {
            var fields = ReadObject(root, ["sections", "overview", "duplicate_groups"], ["sections", "overview"], InvalidArrangement);
            var overview = ReadOverview(fields["overview"], byId);
            var groups = fields.TryGetValue("duplicate_groups", out var groupRows) ? ReadDuplicateGroups(groupRows, byId) : [];
            return new FullReadArrangement(normalized, overview, groups);
        }
        catch (Exception exception) when (exception is InvalidOperationException or JsonException ||
            exception is LocalAiException { Code: "full_read_invalid_arrangement" })
        {
            // The grouping and all original findings can still be shown when the extra fields fail.
            return new FullReadArrangement(normalized, [], []);
        }
    }

    private static IReadOnlyList<FullReadOverviewItem> ReadOverview(JsonElement value,
        IReadOnlyDictionary<string, FullReadFinding> byId)
    {
        var rows = ReadArray(value, InvalidArrangement);
        if (rows.GetArrayLength() == 0) throw InvalidArrangement();
        var overview = new List<FullReadOverviewItem>(rows.GetArrayLength());
        foreach (var row in rows.EnumerateArray())
        {
            var fields = ReadObject(row, ["text", "finding_ids"], ["text", "finding_ids"], InvalidArrangement);
            var text = ReadText(fields["text"], multiline: false, InvalidArrangement).Trim();
            if (OverviewCitation.IsMatch(text) || CitationAliasTransport.TransportId.IsMatch(text)) throw InvalidArrangement();
            var ids = ReadArrangementIds(fields["finding_ids"], byId);
            if (!ids.Any(id => byId[id].Sources.Count > 0)) throw InvalidArrangement();
            overview.Add(new(text, ids));
        }
        return overview.ToImmutableArray();
    }

    private static IReadOnlyList<FullReadDuplicateGroup> ReadDuplicateGroups(JsonElement value,
        IReadOnlyDictionary<string, FullReadFinding> byId)
    {
        var rows = ReadArray(value, InvalidArrangement);
        var members = new HashSet<string>(StringComparer.Ordinal);
        var groups = new List<FullReadDuplicateGroup>(rows.GetArrayLength());
        foreach (var row in rows.EnumerateArray())
        {
            var fields = ReadObject(row, ["primary_id", "duplicate_ids"], ["primary_id", "duplicate_ids"], InvalidArrangement);
            var primary = ReadText(fields["primary_id"], multiline: false, InvalidArrangement);
            var duplicates = ReadArrangementIds(fields["duplicate_ids"], byId);
            if (!byId.ContainsKey(primary) || !members.Add(primary) || duplicates.Any(id => !members.Add(id)))
                throw InvalidArrangement();
            groups.Add(new(primary, duplicates));
        }
        return groups.ToImmutableArray();
    }

    private static IReadOnlyList<string> ReadArrangementIds(JsonElement value,
        IReadOnlyDictionary<string, FullReadFinding> byId)
    {
        var array = ReadArray(value, InvalidArrangement);
        if (array.GetArrayLength() == 0) throw InvalidArrangement();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ids = new List<string>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            var id = ReadText(item, multiline: false, InvalidArrangement);
            if (!byId.ContainsKey(id) || !seen.Add(id)) throw InvalidArrangement();
            ids.Add(id);
        }
        return ids;
    }

    internal static string RenderOverviewItem(FullReadOverviewItem item, IReadOnlyDictionary<string, FullReadFinding> byId) =>
        item.Text + string.Concat(item.FindingIds.SelectMany(id => byId[id].Sources)
            .Select(source => source.MessageId).Distinct(StringComparer.Ordinal).Select(id => " [message_id:" + id + "]"));

    public static string Render(FullReadAnswerDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var byId = draft.Findings.ToDictionary(finding => finding.Id, StringComparer.Ordinal);
        var markdown = new StringBuilder().Append("## ").Append(OverviewHeading).Append("\n\n");
        foreach (var item in draft.Overview)
            markdown.Append("- ").Append(RenderOverviewItem(item, byId)).Append('\n');
        markdown.Append("\n## ").Append(DraftHeading).Append("\n\n");
        return markdown.Append(Render(draft.Findings, draft.Sections)).ToString();
    }

    internal static IReadOnlyList<FullReadFinding> ClusterForArrangement(IReadOnlyList<FullReadFinding> findings,
        IReadOnlyList<FullReadFindingSection> sections, IReadOnlyDictionary<string, AiEvidence> sources)
    {
        var topics = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var section in sections)
        {
            var title = section.Title.Trim();
            if (title.Length == 0 || title == OtherInformation) continue;
            foreach (var id in section.FindingIds) topics.TryAdd(id, title);
        }

        var documentTerms = findings.Select(finding => ArrangementTerms(finding.Text)
            .Distinct(StringComparer.Ordinal).Take(128).ToArray()).ToArray();
        var termCounts = documentTerms.SelectMany(terms => terms)
            .CountBy(term => term, StringComparer.Ordinal).ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);

        return findings.Select((finding, index) =>
        {
            topics.TryGetValue(finding.Id, out var topic);
            var group = finding.Sources.Select(source => sources.GetValueOrDefault(source.MessageId)?.Metadata)
                .OfType<AiSourceMetadata>()
                .Select(metadata => string.IsNullOrWhiteSpace(metadata.GroupDisplayName) ? metadata.GroupId : metadata.GroupDisplayName)
                .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));
            var keyword = documentTerms[index].Where(term => termCounts[term] >= 2 && termCounts[term] < findings.Count)
                .OrderByDescending(term => termCounts[term]).ThenByDescending(term => term.Length).FirstOrDefault();
            return (Finding: finding, Key: (topic, Group: topic is null ? group : null), Keyword: topic is null ? keyword : null);
        }).GroupBy(entry => entry.Key)
            .SelectMany(cluster => cluster.GroupBy(entry => entry.Keyword).SelectMany(words => words.Select(entry => entry.Finding)))
            .ToImmutableArray();
    }

    private static IEnumerable<string> ArrangementTerms(string text)
    {
        // Bound classification work for unusually long findings. Packing still uses their full text.
        var sample = text.Length > 2_048 ? text[..2_048] : text;
        foreach (Match word in KeywordRuns.Matches(sample))
        {
            if (word.ValueSpan[0] <= '\u007f')
            {
                yield return word.Value.ToUpperInvariant();
                continue;
            }
            for (var index = 0; index + 1 < word.Length; index++)
                yield return text.Substring(word.Index + index, 2);
        }
    }
}
