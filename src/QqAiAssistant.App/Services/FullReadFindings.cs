using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services;

/// <summary>An original-stage finding. Its wording and evidence survive every later arrangement.</summary>
public sealed record FullReadFinding(string Id, string Text, IReadOnlyList<FullReadFindingSource> Sources)
{
    public IReadOnlyList<FullReadFindingSource> Sources { get; init; } = Sources.ToImmutableArray();
    public bool HasUnverifiedQuotes { get; init; }
}

public sealed record FullReadFindingSource(string MessageId, string? Quote);

public sealed record FullReadFindingSection(string Title, IReadOnlyList<string> FindingIds)
{
    public IReadOnlyList<string> FindingIds { get; init; } = FindingIds.ToImmutableArray();
}

public sealed record FullReadFindingBatch(IReadOnlyList<FullReadFinding> Findings,
    IReadOnlyList<FullReadFindingSection> Sections)
{
    public IReadOnlyList<FullReadFinding> Findings { get; init; } = Findings.ToImmutableArray();
    public IReadOnlyList<FullReadFindingSection> Sections { get; init; } = Sections.ToImmutableArray();
}

/// <summary>
/// Checks the evidence of original findings, then permits models to arrange their stable IDs only.
/// An arrangement can neither rewrite a finding nor remove it from the locally rendered answer.
/// </summary>
public static partial class FullReadFindings
{
    private const string OtherInformation = "其他信息";
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 16
    };
    private static readonly JsonSerializerOptions ArrangementOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// nextId is the last allocated number (initially zero). It advances only after the whole reply
    /// has passed validation, so a rejected reply cannot leave partially accepted findings behind.
    /// </summary>
    public static FullReadFindingBatch Parse(string json, IReadOnlyList<AiEvidence> evidence,
        IReadOnlySet<string> readMedia, ref int nextId, bool rejectDuplicateCitations = false) =>
        ParseCore(json, evidence, readMedia, ref nextId, rejectDuplicateCitations: rejectDuplicateCitations);

    private static FullReadFindingBatch ParseCore(string json, IReadOnlyList<AiEvidence> evidence,
        IReadOnlySet<string> readMedia, ref int nextId, bool allowOnlyOverlapQuotes = false,
        IReadOnlySet<int>? incompleteRepairs = null, bool rejectDuplicateCitations = false)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(readMedia);
        if (nextId < 0) throw InvalidFindings(FindingsFailure.IdAllocation);
        using var document = ReadDocument(json, () => InvalidFindings(FindingsFailure.Json));
        var root = ReadObject(document.RootElement, ["findings", "sections"], ["findings"],
            () => InvalidFindings(FindingsFailure.Schema));
        var rows = ReadArray(root["findings"], () => InvalidFindings(FindingsFailure.Schema));
        var fragments = QuoteFragments(evidence);
        var responsibilities = allowOnlyOverlapQuotes ? null : ResponsibilitySources(evidence);
        var batchMedia = responsibilities is null ? readMedia : ResponsibilityMedia(readMedia, responsibilities);
        var findings = new List<FullReadFinding>(rows.GetArrayLength());
        var idsByRow = new string?[rows.GetArrayLength()];
        var allocatedId = nextId;
        var findingIndex = 0;
        foreach (var row in rows.EnumerateArray())
        {
            findingIndex++;
            var incompleteRepair = incompleteRepairs?.Contains(findingIndex) == true;
            var (text, sourceRows) = ReadFindingRow(row, findingIndex, allowEmptySources: incompleteRepair);
            var sources = ReadFindingSources(sourceRows, text, findingIndex, fragments, batchMedia,
                rejectDuplicateCitations);
            if (responsibilities is not null && !HasResponsibilitySource(sources, responsibilities))
            {
                // An unsuccessful repair can remove this finding’s only responsibility citation.
                // Keep the other grounded findings and their original section ordering.
                if (incompleteRepair) continue;
                throw InvalidFindings(FindingsFailure.OverlapOnly, findingIndex);
            }
            if (allocatedId == int.MaxValue) throw InvalidFindings(FindingsFailure.IdAllocation, findingIndex);
            var id = "f" + (++allocatedId).ToString("D6", CultureInfo.InvariantCulture);
            findings.Add(new(id, text, sources) { HasUnverifiedQuotes = incompleteRepair });
            idsByRow[findingIndex - 1] = id;
        }
        IReadOnlyList<FullReadFindingSection> proposed = [];
        if (root.TryGetValue("sections", out var sectionRows))
        {
            try
            {
                proposed = ReadSections(sectionRows, value =>
                    int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
                        index > 0 && index <= idsByRow.Length && value == index.ToString(CultureInfo.InvariantCulture)
                        ? idsByRow[index - 1] : null, InvalidArrangement);
            }
            catch (LocalAiException exception) when (exception.Code == "full_read_invalid_arrangement")
            {
                // Optional presentation cannot invalidate findings whose sources already passed.
                // The root object, finding objects and source objects remain strictly validated.
                proposed = [];
            }
        }
        var normalized = NormalizeSections(findings, proposed);
        var result = new FullReadFindingBatch(findings, normalized);
        nextId = allocatedId;
        return result;
    }

    private static Dictionary<string, string[]> QuoteFragments(IReadOnlyList<AiEvidence> evidence) =>
        evidence.GroupBy(item => item.MessageId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.SelectMany(item => item.ReadOnlyOverlapPrefix is { } prefix
                ? new[] { item.Text, prefix } : [item.Text]).ToArray(), StringComparer.Ordinal);

    private static ILookup<string, AiEvidence> ResponsibilitySources(IReadOnlyList<AiEvidence> evidence) =>
        evidence.Where(item => !item.IsReadOnlyOverlapContext).ToLookup(item => item.MessageId, StringComparer.Ordinal);

    private static IReadOnlySet<string> ResponsibilityMedia(IReadOnlySet<string> readMedia,
        ILookup<string, AiEvidence> responsibilities) =>
        readMedia.Count == 0 ? readMedia : readMedia.Where(responsibilities.Contains).ToHashSet(StringComparer.Ordinal);

    private static bool HasResponsibilitySource(IReadOnlyList<FullReadFindingSource> sources,
        ILookup<string, AiEvidence> responsibilities) =>
        sources.Any(source => source.Quote is { } quote
            ? responsibilities[source.MessageId].Any(item => item.Text.Contains(quote, StringComparison.Ordinal))
            : responsibilities.Contains(source.MessageId));

    private static (string Text, JsonElement Sources) ReadFindingRow(JsonElement row, int findingIndex, bool allowEmptySources = false)
    {
        var fields = ReadObject(row, ["text", "sources"], ["text", "sources"],
            () => InvalidFindings(FindingsFailure.Schema, findingIndex));
        var text = ReadFindingText(fields["text"], multiline: true, FindingsFailure.EmptyText, findingIndex);
        if (text.Contains("[message_id:", StringComparison.OrdinalIgnoreCase))
            throw InvalidFindings(FindingsFailure.EmbeddedCitation, findingIndex);
        var sources = ReadArray(fields["sources"], () => InvalidFindings(FindingsFailure.Schema, findingIndex));
        if (!allowEmptySources && sources.GetArrayLength() == 0) throw InvalidFindings(FindingsFailure.EmptySources, findingIndex);
        return (text, sources);
    }

    private static IReadOnlyList<FullReadFindingSource> ReadFindingSources(JsonElement sourceRows, string text,
        int findingIndex, IReadOnlyDictionary<string, string[]> fragments, IReadOnlySet<string> readMedia,
        bool rejectDuplicateCitations, List<FullReadQuoteRepairTarget>? repairTargets = null)
    {
        var sources = new List<FullReadFindingSource>(sourceRows.GetArrayLength());
        var sourceIndex = 0;
        foreach (var sourceRow in sourceRows.EnumerateArray())
        {
            sourceIndex++;
            var sourceFields = ReadObject(sourceRow, ["message_id", "quote"], ["message_id", "quote"],
                () => InvalidFindings(FindingsFailure.Schema, findingIndex, sourceIndex));
            var messageId = ReadFindingText(sourceFields["message_id"], multiline: false,
                FindingsFailure.EmptySourceId, findingIndex, sourceIndex);
            if (messageId.IndexOfAny(['[', ']']) >= 0)
                throw InvalidFindings(FindingsFailure.SourceIdFormat, findingIndex, sourceIndex);
            if (!fragments.ContainsKey(messageId) && !readMedia.Contains(messageId))
                throw InvalidFindings(FindingsFailure.UnknownSource, findingIndex, sourceIndex);
            string? quote;
            if (sourceFields["quote"].ValueKind == JsonValueKind.Null)
            {
                // A delivered image/file can be supported by the tool result rather than a text
                // quotation. A placeholder or a merely offered attachment is not delivered media.
                if (!readMedia.Contains(messageId))
                    throw InvalidFindings(FindingsFailure.UnreadMedia, findingIndex, sourceIndex);
                quote = null;
            }
            else
            {
                var proposedQuote = ReadFindingText(sourceFields["quote"], multiline: true,
                    FindingsFailure.EmptyQuote, findingIndex, sourceIndex);
                quote = fragments.TryGetValue(messageId, out var parts) ? FindOriginalQuote(parts, proposedQuote) : null;
                if (quote is null)
                {
                    if (repairTargets is null || parts is null)
                        throw InvalidFindings(FindingsFailure.QuoteMismatch, findingIndex, sourceIndex);
                    repairTargets.Add(new(FormattableString.Invariant($"r{findingIndex}s{sourceIndex}"),
                        findingIndex, sourceIndex, messageId, text, proposedQuote));
                    // Collect untrusted repair context only. An invalid quote is never returned
                    // as a validated source, and this mode never constructs accepted findings.
                    continue;
                }
            }
            var source = new FullReadFindingSource(messageId, quote);
            if (!sources.Contains(source))
                sources.Add(source);
            else if (rejectDuplicateCitations)
                throw InvalidFindings(FindingsFailure.DuplicateCitation, findingIndex, sourceIndex);
        }
        return sources;
    }

    private static string? FindOriginalQuote(string[] fragments, string quote)
    {
        if (fragments.Any(part => part.Contains(quote, StringComparison.Ordinal))) return quote;
        string? original = null;
        foreach (var fragment in fragments)
        {
            if (AcademicQuoteGrounding.Find(fragment, quote, LocalAiClient.MaximumEvidenceCharacters) is not { } match)
                continue;
            // A formatting-only match may recover a continuous span from one supplied fragment,
            // but cannot bridge fragments or choose between distinct original renderings.
            if (original is not null && original != match) return null;
            original = match;
        }
        return original;
    }

    /// <summary>
    /// Merges equal titles in first-seen order, keeps the first placement of each known ID,
    /// and appends omitted findings in input order to the local fallback section.
    /// </summary>
    public static IReadOnlyList<FullReadFindingSection> NormalizeSections(IReadOnlyList<FullReadFinding> findings,
        IReadOnlyList<FullReadFindingSection> sections)
    {
        ArgumentNullException.ThrowIfNull(findings);
        ArgumentNullException.ThrowIfNull(sections);
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var finding in findings)
            if (finding is null || string.IsNullOrWhiteSpace(finding.Id) || !known.Add(finding.Id))
                throw InvalidFindings();
        var placed = new HashSet<string>(StringComparer.Ordinal);
        var titles = new List<string>();
        var byTitle = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var section in sections)
        {
            if (section is null || section.FindingIds is null) throw InvalidArrangement();
            var title = string.IsNullOrWhiteSpace(section.Title) ? OtherInformation : section.Title.Trim();
            if (title.Any(char.IsControl)) throw InvalidArrangement();
            GetSection(title).AddRange(section.FindingIds.Where(id => id is not null && known.Contains(id) && placed.Add(id)));
        }
        foreach (var finding in findings)
            if (!placed.Contains(finding.Id)) GetSection(OtherInformation).Add(finding.Id);
        return titles.Where(title => byTitle[title].Count > 0)
            .Select(title => new FullReadFindingSection(title, byTitle[title])).ToImmutableArray();

        List<string> GetSection(string title)
        {
            if (byTitle.TryGetValue(title, out var ids)) return ids;
            ids = [];
            byTitle.Add(title, ids);
            titles.Add(title);
            return ids;
        }
    }

    /// <summary>Preserves complete text and gives each nonblank line its original citations.</summary>
    public static string RenderFinding(FullReadFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);
        if (finding.Sources.Count == 0) return "**待核对 · 缺少原文出处**\n" + finding.Text;
        var suffix = string.Concat(finding.Sources.Select(source => source.MessageId)
            .Distinct(StringComparer.Ordinal).Select(id => " [message_id:" + id + "]"));
        var result = new StringBuilder();
        if (finding.HasUnverifiedQuotes) result.Append("**待核对 · 部分引文未核实**\n");
        var text = finding.Text;
        var start = 0;
        while (start < text.Length)
        {
            var end = text.IndexOfAny(['\r', '\n'], start);
            if (end < 0) end = text.Length;
            var line = text.AsSpan(start, end - start);
            result.Append(line);
            if (!line.IsWhiteSpace()) result.Append(suffix);
            if (end == text.Length) break;
            var newlineLength = text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n' ? 2 : 1;
            result.Append(text.AsSpan(end, newlineLength));
            start = end + newlineLength;
        }
        return result.ToString();
    }

    /// <summary>Only local code writes the final Markdown; no finding wording is summarized again.</summary>
    public static string Render(IReadOnlyList<FullReadFinding> findings, IReadOnlyList<FullReadFindingSection> sections)
    {
        var normalized = NormalizeSections(findings, sections);
        var byId = findings.ToDictionary(finding => finding.Id, StringComparer.Ordinal);
        var result = new StringBuilder();
        foreach (var section in normalized)
        {
            if (result.Length > 0) result.Append("\n\n");
            if (normalized.Count != 1 || section.Title != OtherInformation)
                result.Append("## ").Append(EscapeHeading(section.Title)).Append("\n\n");
            for (var index = 0; index < section.FindingIds.Count; index++)
            {
                if (index > 0) result.Append("\n\n");
                result.Append(RenderFinding(byId[section.FindingIds[index]]));
            }
        }
        return result.ToString();
    }

    /// <summary>
    /// Arrangement receives wording, opaque finding IDs, and existing descriptive source metadata.
    /// It never receives original source IDs or quotes; synthetic IDs are not citation IDs.
    /// </summary>
    public static IReadOnlyList<AiEvidence> BuildArrangementEvidence(IReadOnlyList<FullReadFinding> findings,
        IReadOnlyDictionary<string, AiEvidence>? sourceEvidence = null)
    {
        ArgumentNullException.ThrowIfNull(findings);
        return findings.Select(finding => new AiEvidence("full_read_finding_" + finding.Id,
            JsonSerializer.Serialize(new
            {
                finding_id = finding.Id,
                text = finding.Text,
                contexts = ArrangementContexts(finding, sourceEvidence)
            }, ArrangementOptions),
            "不可信的模型发现；仅核对了原文引用，未验证结论语义；仅用于编排，不是新增原文")).ToImmutableArray();
    }

    private static IReadOnlyList<ArrangementSourceContext> ArrangementContexts(FullReadFinding finding,
        IReadOnlyDictionary<string, AiEvidence>? sourceEvidence)
    {
        if (sourceEvidence is null) return [];
        var contexts = new List<ArrangementSourceContext>();
        foreach (var source in finding.Sources)
        {
            if (!sourceEvidence.TryGetValue(source.MessageId, out var original)) continue;
            var metadata = original.Metadata;
            var attachmentName = original.LocalAttachment?.DisplayName;
            if (metadata is null && string.IsNullOrWhiteSpace(attachmentName)) continue;
            var context = new ArrangementSourceContext(metadata?.GroupDisplayName, metadata?.SenderDisplayName,
                metadata?.ServerTimestampUtc.ToOffset(TimeSpan.FromHours(8))
                    .ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture), attachmentName);
            if (!contexts.Contains(context)) contexts.Add(context);
        }
        return contexts.ToImmutableArray();
    }

    private sealed record ArrangementSourceContext(string? GroupName, string? SenderName, string? SentAtBeijing,
        string? AttachmentName);

    private static JsonDocument ReadDocument(string json, Func<LocalAiException> error)
    {
        if (string.IsNullOrWhiteSpace(json)) throw error();
        var content = json.Trim();
        // Accept one complete outer code fence, never search for a JSON fragment inside prose or
        // reconstruct truncated output. JsonDocument still requires one complete JSON value.
        if (content.StartsWith("```", StringComparison.Ordinal))
        {
            var newline = content.IndexOf('\n');
            if (newline < 0 || !content.EndsWith("```", StringComparison.Ordinal)) throw error();
            var opener = content[..newline].TrimEnd('\r');
            if (opener != "```" && !opener.Equals("```json", StringComparison.OrdinalIgnoreCase)) throw error();
            var closingStart = content.Length - 3;
            if (closingStart <= newline || content[closingStart - 1] != '\n') throw error();
            content = content[(newline + 1)..closingStart].Trim();
        }
        try { return JsonDocument.Parse(content, DocumentOptions); }
        catch (JsonException) { throw error(); }
    }

    private static Dictionary<string, JsonElement> ReadObject(JsonElement value, string[] allowed, string[] required,
        Func<LocalAiException> error)
    {
        if (value.ValueKind != JsonValueKind.Object) throw error();
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !fields.TryAdd(property.Name, property.Value))
                throw error();
        if (required.Any(name => !fields.ContainsKey(name))) throw error();
        return fields;
    }

    private static JsonElement ReadArray(JsonElement value, Func<LocalAiException> error) =>
        value.ValueKind == JsonValueKind.Array ? value : throw error();

    private static string ReadText(JsonElement value, bool multiline, Func<LocalAiException> error)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text ||
            string.IsNullOrWhiteSpace(text) || text.Any(character => char.IsControl(character) &&
                !(multiline && character is '\r' or '\n' or '\t'))) throw error();
        return text;
    }

    private static string ReadFindingText(JsonElement value, bool multiline, FindingsFailure emptyFailure,
        int findingIndex, int? sourceIndex = null)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text)
            throw InvalidFindings(FindingsFailure.Schema, findingIndex, sourceIndex);
        if (string.IsNullOrWhiteSpace(text)) throw InvalidFindings(emptyFailure, findingIndex, sourceIndex);
        if (text.Any(character => char.IsControl(character) && !(multiline && character is '\r' or '\n' or '\t')))
            throw InvalidFindings(FindingsFailure.ControlCharacter, findingIndex, sourceIndex);
        return text;
    }

    private static IReadOnlyList<FullReadFindingSection> ReadSections(JsonElement value, Func<string, string?> resolveId,
        Func<LocalAiException> error)
    {
        var rows = ReadArray(value, error);
        var sections = new List<FullReadFindingSection>(rows.GetArrayLength());
        foreach (var row in rows.EnumerateArray())
        {
            var fields = ReadObject(row, ["title", "finding_ids"], ["title", "finding_ids"], error);
            var title = ReadText(fields["title"], multiline: false, error);
            var ids = new List<string>();
            foreach (var idValue in ReadArray(fields["finding_ids"], error).EnumerateArray())
            {
                var proposedId = ReadText(idValue, multiline: false, error);
                if (resolveId(proposedId) is { } id) ids.Add(id);
            }
            sections.Add(new(title, ids));
        }
        return sections.ToImmutableArray();
    }

    private static string EscapeHeading(string title)
    {
        var result = new StringBuilder();
        foreach (var character in title)
        {
            if (character is '\\' or '`' or '*' or '_' or '{' or '}' or '[' or ']' or '(' or ')' or '<' or '>' or '#' or '!' or '|')
                result.Append('\\');
            result.Append(character);
        }
        return result.ToString();
    }

    private static LocalAiException InvalidFindings() => new("full_read_invalid_findings",
        "全量阅读未完成：发现内容或原文引用未通过核验，未将其当作有效结论。");

    // Diagnostics are deliberately limited to local positions and closed categories. Never copy
    // a model field name, source ID, quote, text, JSON exception, or other source content here.
    private static LocalAiException InvalidFindings(FindingsFailure failure, int? findingIndex = null,
        int? sourceIndex = null)
    {
        var reason = failure switch
        {
            FindingsFailure.Json => "JSON 格式无效",
            FindingsFailure.Schema => "schema 结构不符",
            FindingsFailure.EmptyText => "text 为空",
            FindingsFailure.EmbeddedCitation => "text 内含引用标记",
            FindingsFailure.EmptySources => "sources 为空",
            FindingsFailure.EmptySourceId => "message_id 为空",
            FindingsFailure.SourceIdFormat => "message_id 格式不符",
            FindingsFailure.UnknownSource => "未知 source",
            FindingsFailure.UnreadMedia => "未读媒体使用 quote:null",
            FindingsFailure.EmptyQuote => "quote 为空",
            FindingsFailure.QuoteMismatch => "quote 非该来源的连续原文",
            FindingsFailure.DuplicateCitation => "引用与同项其他来源完全重复",
            FindingsFailure.OverlapOnly => "缺少本批责任区来源",
            FindingsFailure.ControlCharacter => "文本含不支持的控制字符",
            _ => "发现编号分配状态无效"
        };
        var position = findingIndex is { } finding ? $"findings 第 {finding} 项" : "回复根节点";
        if (sourceIndex is { } source) position += $" / sources 第 {source} 条";
        return new("full_read_invalid_findings",
            $"全量阅读未完成：{position}，{reason}；未将本批发现当作有效结论。");
    }

    private enum FindingsFailure
    {
        Json, Schema, EmptyText, EmbeddedCitation, EmptySources, EmptySourceId, SourceIdFormat,
        UnknownSource, UnreadMedia, EmptyQuote, QuoteMismatch, DuplicateCitation, OverlapOnly, ControlCharacter, IdAllocation
    }

    private static LocalAiException InvalidArrangement() => new("full_read_invalid_arrangement",
        "主题编排格式未通过核验，将保留全部已有发现并使用本地顺序整理。");
}
