using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

/// <summary>
/// Deliberately small, literal-first Markdown renderer model. Only original, verified sources confer
/// citation and link authority; model-authored HTML, paths and URLs never confer authority themselves.
/// </summary>
public static class AnswerPresentationBuilder
{
    private const string CitationPrefix = "[message_id:";
    private const int MaximumSources = 100_000;
    private const int MaximumResourcesPerSection = 50;
    private const int MaximumResourcesPerDocument = 512;
    private const string ChineseSentencePunctuation = "。．，；：！？、（）《》〈〉【】「」『』“”‘’";
    private static readonly Regex HeadingPattern = new(@"^\s{0,3}#{1,6}\s+(.+?)\s*#*\s*$",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
    private static readonly Regex NumberedHeadingPattern = new(@"^\s{0,3}(\d{1,3}[.、]\s*\S.*)$",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
    // Chinese sentence punctuation also terminates a bare link when there is no space before the next clause.
    private static readonly Regex SourceUrlPattern = new("https?://[^\\s<>\"'\\[\\]{}" + ChineseSentencePunctuation + "]+",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static PresentationDocument Build(string answer, IReadOnlyList<AiEvidence>? sources = null,
        IReadOnlyList<AiPublicWebSource>? webSources = null) =>
        Build(answer, sources, streaming: false, webSources);

    public static PresentationDocument Build(FullReadAnswerDraft draft, IReadOnlyList<AiEvidence>? sources = null,
        IReadOnlyList<AiPublicWebSource>? webSources = null)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return Build(string.Empty, sources, streaming: false, webSources, draft);
    }

    internal static PresentationDocument BuildStreaming(string answer) => Build(answer, null, streaming: true, null);

    // Ids of alias-shaped text that the cited sources themselves contain, in their text or label.
    private static HashSet<string> SourceLiterals(IReadOnlyList<AiEvidence>? sources)
    {
        var literals = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in (sources ?? []).Take(MaximumSources))
        {
            if (source is null) continue;
            foreach (Match match in CitationAliasTransport.TransportId.Matches(source.Text ?? string.Empty))
                literals.Add(match.Groups["id"].Value);
            if (source.SourceLabel is { } label)
                foreach (Match match in CitationAliasTransport.TransportId.Matches(label)) literals.Add(match.Groups["id"].Value);
        }
        return literals;
    }

    private static PresentationDocument Build(string answer, IReadOnlyList<AiEvidence>? sources, bool streaming,
        IReadOnlyList<AiPublicWebSource>? webSources, FullReadAnswerDraft? draft = null)
    {
        answer ??= string.Empty;
        // Request-local transport ids mean nothing to the reader. A streaming draft is not restored yet, so
        // every alias shape is hidden there (the final answer restores them). In a finished answer a shape
        // that a cited source itself contains is that source's wording and stays; any other is left over
        // from an answer saved before ids written without the prefix were restored: hidden and disclosed.
        var hiddenIds = 0;
        var sourceLiterals = streaming ? null : SourceLiterals(sources);
        string CleanChunk(string chunk) => CitationAliasTransport.TransportIdRun.Replace(chunk, match =>
        {
            // Leave the placeholder in an in-progress citation until the final answer restores it.
            if (streaming && chunk.AsSpan(0, match.Index).TrimEnd().EndsWith("message_id:", StringComparison.Ordinal)) return match.Value;
            var ids = match.Groups["id"].Captures.Select(capture => capture.Value).ToArray();
            if (sourceLiterals is not null && ids.Any(sourceLiterals.Contains)) return match.Value;
            hiddenIds += ids.Length;
            return string.Empty;
        });
        var verified = new Dictionary<string, AiEvidence>(StringComparer.Ordinal);
        if (sources is not null)
            foreach (var source in sources.Take(MaximumSources))
                if (source is not null && !string.IsNullOrEmpty(source.MessageId) && source.MessageId.Length <= 512)
                    verified.TryAdd(source.MessageId, source);

        var citations = new Dictionary<string, PresentationCitation>(StringComparer.Ordinal);
        var publicSources = AnswerLinkPolicy.CapturePublicSources(webSources);
        var publicReferences = new HashSet<string>(StringComparer.Ordinal);
        var sections = new List<PresentationSection>();
        var pending = new List<string>();
        string? heading = null;
        var resourceCount = 0;
        void FinishSection()
        {
            if (heading is null && pending.Count == 0) return;
            var sectionSources = new List<AiEvidence>();
            var sectionCitations = new List<PresentationCitation>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            IEnumerable<string> sectionLines = pending;
            if (heading is not null) sectionLines = new[] { heading }.Concat(pending);
            foreach (var line in sectionLines)
            {
                foreach (var token in ReadCitationTokens(line))
                {
                    if (streaming)
                    {
                        if (token.Id.Length != 0 && !citations.ContainsKey(token.Id))
                            citations.Add(token.Id, new PresentationCitation(citations.Count + 1, string.Empty, string.Empty, string.Empty));
                        continue;
                    }
                    if (!verified.TryGetValue(token.Id, out var source)) continue;
                    if (!citations.TryGetValue(token.Id, out var citation))
                    {
                        citation = CreateCitation(citations.Count + 1, source);
                        citations.Add(token.Id, citation);
                    }
                    if (seen.Add(token.Id)) { sectionSources.Add(source); sectionCitations.Add(citation); }
                }
            }

            var allowedLinks = new HashSet<string>(publicSources.SelectMany(source =>
                new[] { source.Url, AnswerLinkPolicy.PublicSourceIdentity(source.Url) }), StringComparer.Ordinal);
            var linkTitles = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var publicSource in publicSources)
            {
                if (AnswerLinkPolicy.TryGetWebUri(publicSource.Url, out var pubUri) && pubUri is not null)
                    linkTitles.TryAdd(pubUri.AbsoluteUri, LinkDisplayFormatter.FormatCardTitle(publicSource.Title, pubUri, maxLength: 36));
            }
            var resources = new List<PresentationResource>();
            var seenResources = new HashSet<string>(StringComparer.Ordinal);
            var attachmentUrls = sectionSources.SelectMany(source => source.Metadata?.Resources ?? [])
                .Where(resource => resource is not null && IsAttachmentKind(resource.Kind))
                .Select(resource => AnswerLinkPolicy.TryGetWebUri(resource.Url, out var uri) ? uri!.AbsoluteUri : null)
                .OfType<string>().ToHashSet(StringComparer.Ordinal);
            var omittedResources = false;
            foreach (var source in sectionSources)
            {
                var number = citations[source.MessageId].Number;
                if (source.LocalAttachment is { } local)
                    AddResource(local.DisplayName, null, local.IsImage ? "图片" : "文件", number,
                        new PresentationAttachment(source.MessageId, null, local.DisplayName, local.IsImage)
                        {
                            DocumentId = local.DocumentId
                        });
                if (source.Metadata?.Resources is not null)
                {
                    if (source.Metadata.Resources.Count > MaximumResourcesPerSection) omittedResources = true;
                    foreach (var resource in source.Metadata.Resources.Take(MaximumResourcesPerSection + 1))
                    {
                        if (resource is null) continue;
                        var title = string.IsNullOrWhiteSpace(resource.Title) ? "附件" : resource.Title;
                        var kind = resource.Kind ?? "file";
                        if (IsAttachmentKind(kind))
                        {
                            AddResource(title, null, kind, number,
                                new PresentationAttachment(source.MessageId, resource.ElementPosition, resource.Title ?? string.Empty,
                                    kind.Equals("image", StringComparison.OrdinalIgnoreCase) || kind == "图片"));
                            continue;
                        }
                        var safe = TryGetResourceWebUri(resource.Url, out var uri);
                        if (safe)
                        {
                            allowedLinks.Add(resource.Url!);
                            var cleanTitle = LinkDisplayFormatter.FormatCardTitle(title, uri, maxLength: 36);
                            if (cleanTitle.Length > 0) linkTitles.TryAdd(uri!.AbsoluteUri, cleanTitle);
                            AddResource(cleanTitle, uri!.AbsoluteUri, kind, number);
                        }
                        else
                        {
                            AddResource(title, null, kind, number);
                        }
                    }
                }
                foreach (Match match in SourceUrlPattern.Matches(source.Text ?? string.Empty))
                {
                    var raw = TrimUrlPunctuation(match.Value);
                    if (!TryGetResourceWebUri(raw, out var uri)) continue;
                    allowedLinks.Add(raw);
                    var friendly = LinkDisplayFormatter.FriendlySiteName(uri!);
                    linkTitles.TryAdd(uri!.AbsoluteUri, friendly);
                    AddResource(friendly, uri.AbsoluteUri, "web", number);
                    if (omittedResources) break;
                }
            }
            bool TryGetResourceWebUri(string? raw, out Uri? uri) =>
                AnswerLinkPolicy.TryGetWebUri(raw, out uri) && !IsAttachmentLink(uri!, attachmentUrls);

            void AddResource(string title, string? url, string kind, int number, PresentationAttachment? attachment = null)
            {
                // A share URL can occur in both the canonical element metadata and visible text.
                // Keep the first (usually human-readable) descriptor instead of showing two cards.
                var key = attachment is null
                    ? url is not null ? "url:" + url : "title:" + title + "\0" + kind
                    : attachment.DocumentId is { } documentId ? "document:" + documentId
                    : $"attachment:{number}:{attachment.ElementPosition?.ToString(CultureInfo.InvariantCulture) ?? title}:{kind}";
                if (!seenResources.Add(key)) return;
                if (resources.Count >= MaximumResourcesPerSection || resourceCount >= MaximumResourcesPerDocument)
                {
                    omittedResources = true;
                    return;
                }
                resources.Add(new PresentationResource(title, url, kind, number) { Attachment = attachment });
                resourceCount++;
            }

            var blocks = new List<PresentationBlock>();
            for (var lineIndex = 0; lineIndex < pending.Count; lineIndex++)
            {
                var line = pending[lineIndex];
                if (line.Length == 0) continue;
                if (IsTableLine(line))
                {
                    var tableLines = new List<string>();
                    while (lineIndex < pending.Count && IsTableLine(pending[lineIndex])) tableLines.Add(pending[lineIndex++]);
                    lineIndex--;
                    if (TryBuildTable(tableLines, citations, allowedLinks, attachmentUrls, linkTitles) is { } table)
                    {
                        blocks.Add(table);
                        continue;
                    }
                    // Not a table (e.g. "|x - 1| < 2" or a "||" code line): every line verbatim.
                    foreach (var literal in tableLines)
                        blocks.Add(new PresentationBlock(ParseInlines(literal, citations, allowedLinks, attachmentUrls, linkTitles)));
                    continue;
                }
                var content = line;
                var trimmed = line.TrimStart();
                var bullet = trimmed.Length >= 2 && trimmed[0] is '-' or '*' or '•' && char.IsWhiteSpace(trimmed[1]);
                if (bullet) content = trimmed[2..];
                blocks.Add(new PresentationBlock(ParseInlines(content, citations, allowedLinks, attachmentUrls, linkTitles), bullet));
            }
            var headingInlines = heading is null ? null : ParseInlines(heading, citations, allowedLinks, attachmentUrls, linkTitles);
            var cleanHeading = headingInlines is null ? null : string.Concat(headingInlines.Select(value => value.Text));
            sections.Add(new PresentationSection(cleanHeading, blocks, sectionCitations, resources,
                omittedResources ? "资料较多，部分入口未展开；可从本章原文查看完整列表。" : string.Empty)
                { HeadingInlines = headingInlines });
            pending.Clear();
        }

        void AppendMarkdown(string markdown)
        {
            markdown = CleanChunk(markdown);
            if (publicSources.Length != 0)
                foreach (Match match in SourceUrlPattern.Matches(markdown))
                    publicReferences.Add(AnswerLinkPolicy.PublicSourceIdentity(TrimUrlPunctuation(match.Value)));

            // StringReader avoids a second complete split array for oversized but otherwise valid answers.
            using var reader = new StringReader(markdown);
            while (reader.ReadLine() is { } line)
            {
                var nextHeading = GetHeading(line);
                if (nextHeading is not null)
                {
                    FinishSection();
                    heading = nextHeading;
                }
                else if (!string.IsNullOrWhiteSpace(line)) pending.Add(line);
                // Preserve one blank line as a boundary between adjacent tables.
                else if (pending.Count > 0 && pending[^1].Length != 0) pending.Add(string.Empty);
            }
            FinishSection();
            heading = null;
        }

        List<PresentationSection>? overviewSections = null;
        PresentationFullReadDraft? fullReadDraft = null;
        if (draft is null)
        {
            AppendMarkdown(answer);
        }
        else
        {
            var byId = draft.Findings.ToDictionary(finding => finding.Id, StringComparer.Ordinal);
            var duplicates = draft.DuplicateGroups.ToDictionary(group => group.PrimaryId, group => group.DuplicateIds, StringComparer.Ordinal);
            var duplicateIds = draft.DuplicateGroups.SelectMany(group => group.DuplicateIds).ToHashSet(StringComparer.Ordinal);
            var overviewMarkdown = "## " + FullReadFindings.OverviewHeading + "\n\n" + string.Join("\n",
                draft.Overview.Select(item => "- " + FullReadFindings.RenderOverviewItem(item, byId)));
            AppendMarkdown(overviewMarkdown);
            overviewSections = new List<PresentationSection>(sections);

            sections.Add(new PresentationSection(FullReadFindings.DraftHeading, [], [], []));
            var draftSections = new List<PresentationFullReadSection>();
            foreach (var section in FullReadFindings.NormalizeSections(draft.Findings, draft.Sections))
            {
                var primaryIds = section.FindingIds.Where(id => !duplicateIds.Contains(id)).ToArray();
                if (primaryIds.Length == 0) continue;
                var title = CleanChunk(section.Title);
                sections.Add(new PresentationSection(title, [], [], []));
                var findings = new List<PresentationFullReadFinding>(primaryIds.Length);
                foreach (var id in primaryIds)
                {
                    var primary = ReadFinding(id);
                    var forwards = duplicates.TryGetValue(id, out var duplicateGroup) ? duplicateGroup : [];
                    findings.Add(primary with { Duplicates = forwards.Select(ReadFinding).ToArray() });
                }
                draftSections.Add(new(title, findings));
            }
            fullReadDraft = new(draft.Findings.Count, draftSections);

            PresentationFullReadFinding ReadFinding(string id)
            {
                var start = sections.Count;
                AppendMarkdown(FullReadFindings.RenderFinding(byId[id]));
                return new(sections.GetRange(start, sections.Count - start), []);
            }
        }
        if (streaming) return new PresentationDocument(sections, [], string.Empty);
        if (publicSources.Length != 0)
        {
            var selected = publicSources.Where(source => source.WasOpened || publicReferences.Contains(AnswerLinkPolicy.PublicSourceIdentity(source.Url))).ToArray();
            var resources = selected.Length == 0 ? publicSources.Take(4) : selected;
            var publicResources = new PresentationSection(null, [], [], resources.Select(source =>
            {
                var parsed = AnswerLinkPolicy.TryGetWebUri(source.Url, out var pubUri) ? pubUri : null;
                return new PresentationResource(LinkDisplayFormatter.FormatCardTitle(source.Title, parsed, maxLength: 36),
                    source.Url, source.WasOpened ? "web" : "搜索出处", 0);
            }).ToArray());
            sections.Add(publicResources);
            overviewSections?.Add(publicResources);
        }
        var resultCitations = citations.Values.OrderBy(value => value.Number).ToArray();
        return new PresentationDocument(overviewSections ?? sections, resultCitations, BuildCopyText(sections, resultCitations))
        {
            Notice = hiddenIds == 0 ? string.Empty : $"有 {hiddenIds} 处内部引用编号未能还原为原文出处，已隐藏。",
            FullReadDraft = fullReadDraft
        };
    }

    private static bool IsAttachmentKind(string? kind) => kind?.ToLowerInvariant() is "file" or "文件" or "群文件" or "image" or "图片";

    private static bool IsAttachmentLink(Uri uri, HashSet<string> attachmentUrls) =>
        AnswerLinkPolicy.IsQqAttachmentHost(uri) || attachmentUrls.Contains(uri.AbsoluteUri);

    private static string? GetHeading(string line)
    {
        var match = HeadingPattern.Match(line);
        if (match.Success) return match.Groups[1].Value;
        var trimmed = line.Trim();
        if (trimmed.Length > 4 && trimmed.StartsWith("**", StringComparison.Ordinal) &&
            trimmed.EndsWith("**", StringComparison.Ordinal) && !trimmed[2..^2].Contains("**", StringComparison.Ordinal))
            return trimmed[2..^2];
        match = NumberedHeadingPattern.Match(line);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static IReadOnlyList<PresentationInline> ParseInlines(string text,
        IReadOnlyDictionary<string, PresentationCitation> citations, HashSet<string> allowedLinks, HashSet<string> attachmentUrls,
        IReadOnlyDictionary<string, string> linkTitles)
    {
        var result = new List<PresentationInline>();
        var plain = new StringBuilder();
        var bold = false;
        var code = false;
        void Flush()
        {
            if (plain.Length == 0) return;
            result.Add(new PresentationInline(plain.ToString(), bold, code));
            plain.Clear();
        }
        for (var index = 0; index < text.Length;)
        {
            if (text.AsSpan(index).StartsWith(CitationPrefix, StringComparison.Ordinal))
            {
                Flush();
                var token = ReadCitationToken(text, index);
                if (citations.TryGetValue(token.Id, out var citation))
                    result.Add(new PresentationInline($"[{citation.Number}]", bold, code, citation.Number));
                else result.Add(new PresentationInline("未核实引用", bold, code));
                index = token.End;
                continue;
            }
            if (!code && text[index] == '[' && TryReadMarkdownLink(text, index, out var end, out var label, out var link))
            {
                Flush();
                var valid = AnswerLinkPolicy.TryGetWebUri(link, out var uri);
                var attachment = valid && IsAttachmentLink(uri!, attachmentUrls);
                var safe = valid && !attachment && allowedLinks.Contains(link);
                var displayLabel = safe
                    ? LinkDisplayFormatter.FormatInlineLinkLabel(label, uri!)
                    : attachment ? label : $"{label}（{link}）";
                result.Add(new PresentationInline(displayLabel, bold, false,
                    Url: safe ? uri!.AbsoluteUri : null));
                index = end;
                continue;
            }
            if (!code && text.AsSpan(index).StartsWith("**", StringComparison.Ordinal) &&
                (bold || text.IndexOf("**", index + 2, StringComparison.Ordinal) >= 0))
            {
                Flush(); bold = !bold; index += 2; continue;
            }
            if (text[index] == '`' && (code || text.IndexOf('`', index + 1) >= 0))
            {
                Flush(); code = !code; index++; continue;
            }
            if (!code && (text.AsSpan(index).StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                text.AsSpan(index).StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
            {
                var urlEnd = index;
                while (urlEnd < text.Length && !char.IsWhiteSpace(text[urlEnd]) &&
                    text[urlEnd] is not ('<' or '>' or '"' or '\'' or '[' or ']' or '{' or '}') &&
                    !ChineseSentencePunctuation.Contains(text[urlEnd])) urlEnd++;
                var raw = TrimUrlPunctuation(text[index..urlEnd]);
                if (AnswerLinkPolicy.TryGetWebUri(raw, out var uri))
                {
                    var attachment = IsAttachmentLink(uri!, attachmentUrls);
                    if (attachment || allowedLinks.Contains(raw))
                    {
                        Flush();
                        var knownTitle = !attachment && linkTitles.TryGetValue(uri!.AbsoluteUri, out var found) ? found : null;
                        var displayText = attachment ? "QQ 附件" : LinkDisplayFormatter.FormatInlineLinkLabel(knownTitle, uri!);
                        result.Add(new PresentationInline(displayText, bold, false,
                            Url: attachment ? null : uri!.AbsoluteUri));
                        index += raw.Length;
                        continue;
                    }
                }
            }
            plain.Append(text[index++]);
        }
        Flush();
        return result;
    }

    private static bool IsTableLine(string line)
    {
        var trimmed = line.Trim();
        return trimmed.Length >= 2 && trimmed[0] == '|';
    }

    /// <summary>
    /// GitHub-style pipe tables, conservatively. A table is either (a) a header row followed by a delimiter
    /// row (|---|:--:|) with the same number of cells, or (b) a headerless continuation after a blank line:
    /// at least two rows, each fully enclosed in pipes, all with the same number (>= 2) of cells. Anything
    /// else (e.g. "|x - 1| < 2", a "||" code line) is not a table and the caller keeps it verbatim.
    /// A later "---" row carries no text and is skipped; a data row of single "-" cells stays data.
    /// </summary>
    private static PresentationBlock? TryBuildTable(IReadOnlyList<string> lines,
        IReadOnlyDictionary<string, PresentationCitation> citations, HashSet<string> allowedLinks, HashSet<string> attachmentUrls,
        IReadOnlyDictionary<string, string> linkTitles)
    {
        if (lines.Count < 2) return null;
        var rows = lines.Select(SplitTableRow).ToList();
        var header = rows[0].Count >= 2 && rows[1].Count == rows[0].Count && IsDelimiterRow(rows[1], minimumDashes: 1);
        if (!header && !(rows.All(row => row.Count >= 2 && row.Count == rows[0].Count) &&
            lines.All(line => line.Trim() is { Length: >= 2 } trimmed && trimmed[^1] == '|' && trimmed[^2] != '\\')))
            return null;
        var data = rows.Where((row, index) => !(header && index == 1) && !IsDelimiterRow(row, minimumDashes: 3)).ToList();
        if (data.Count == 0) return null;
        var columns = Math.Min(MaximumTableColumns, data.Max(row => row.Count));
        return new PresentationBlock([])
        {
            TableHasHeader = header,
            TableRows = data.Select(row => (IReadOnlyList<IReadOnlyList<PresentationInline>>)Enumerable.Range(0, columns)
                .Select(column => column < row.Count
                    // Cells beyond the column cap are kept in the last column, never dropped.
                    ? ParseInlines(column == columns - 1 && row.Count > columns ? string.Join(" | ", row.Skip(column)) : row[column],
                        citations, allowedLinks, attachmentUrls, linkTitles)
                    : (IReadOnlyList<PresentationInline>)[])
                .ToArray()).ToArray()
        };
    }

    private const int MaximumTableColumns = 12;

    private static List<string> SplitTableRow(string line)
    {
        var trimmed = line.Trim();
        var cells = new List<string>();
        var cell = new StringBuilder();
        var code = false;
        for (var index = 1; index < trimmed.Length; index++)
        {
            var character = trimmed[index];
            if (character == '\\' && index + 1 < trimmed.Length && trimmed[index + 1] == '|') { cell.Append('|'); index++; continue; }
            // Same rule as inline code: an unmatched backtick is literal and does not swallow later pipes.
            if (character == '`' && (code || trimmed.IndexOf('`', index + 1) >= 0)) code = !code;
            if (character == '|' && !code) { cells.Add(cell.ToString().Trim()); cell.Clear(); continue; }
            cell.Append(character);
        }
        // A row without a closing pipe still ends its last cell.
        if (cell.ToString().Trim() is { Length: > 0 } last) cells.Add(last);
        return cells;
    }

    private static bool IsDelimiterRow(IReadOnlyList<string> cells, int minimumDashes) => cells.Count > 0 && cells.All(cell =>
        cell.Trim(':') is { Length: > 0 } dashes && dashes.Length >= minimumDashes && dashes.All(character => character == '-'));

    private static bool TryReadMarkdownLink(string text, int index, out int end, out string label, out string url)
    {
        end = index; label = url = string.Empty;
        var searchLength = Math.Min(2048, text.Length - index - 1);
        var closeOffset = text.AsSpan(index + 1, searchLength).IndexOf("](", StringComparison.Ordinal);
        if (closeOffset < 0) return false;
        var close = index + 1 + closeOffset;
        var finalOffset = text.AsSpan(close + 2, Math.Min(8192, text.Length - close - 2)).IndexOf(')');
        if (finalOffset < 0) return false;
        var final = close + 2 + finalOffset;
        label = text[(index + 1)..close]; url = text[(close + 2)..final]; end = final + 1;
        // No recursive Markdown/HTML interpretation, and malformed cross-line labels remain literal.
        return !label.Contains('[') && !label.Contains('\r') && !label.Contains('\n');
    }

    private static IEnumerable<CitationToken> ReadCitationTokens(string text)
    {
        var index = 0;
        while ((index = text.IndexOf(CitationPrefix, index, StringComparison.Ordinal)) >= 0)
        {
            var token = ReadCitationToken(text, index);
            yield return token;
            index = token.End;
        }
    }

    private static CitationToken ReadCitationToken(string text, int index)
    {
        var start = index + CitationPrefix.Length;
        var close = text.IndexOf(']', start);
        if (close >= 0) return new CitationToken(text[start..close], close + 1);
        var end = start;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        return new CitationToken(string.Empty, end);
    }

    private static PresentationCitation CreateCitation(int number, AiEvidence source)
    {
        var isLocalAttachment = IsLocalAttachmentSource(source);
        var label = "已核实原文";
        string? conversationName = null;
        string? senderName = null;
        DateTimeOffset? sentAt = null;
        if (isLocalAttachment)
        {
            label = SafeLabel(source.SourceLabel, source.LocalAttachment?.DisplayName ?? "本地附件", source.MessageId);
        }
        else if (source.Metadata is { } metadata)
        {
            conversationName = SafeLabel(metadata.GroupDisplayName, "所选群聊", source.MessageId);
            senderName = SafeLabel(metadata.SenderDisplayName, "群成员", source.MessageId);
            try { sentAt = metadata.ServerTimestampUtc.ToOffset(TimeSpan.FromHours(8)); }
            catch (ArgumentOutOfRangeException) { }
            var time = sentAt?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "时间未提供";
            label = $"{conversationName} · {senderName} · {time}";
        }

        return new PresentationCitation(number, source.MessageId, label, source.Text ?? string.Empty)
        {
            GroupId = source.Metadata?.GroupId,
            IsLocalAttachment = isLocalAttachment,
            ConversationName = conversationName,
            SenderName = senderName,
            SentAt = sentAt
        };
    }

    // Earlier saved turns have the verified attachment evidence ID but lack the new display metadata.
    private static bool IsLocalAttachmentSource(AiEvidence source) => source.LocalAttachment is not null ||
        source.Metadata is null && source.MessageId.StartsWith("attachment_", StringComparison.Ordinal);

    private static string SafeLabel(string? label, string fallback, string id)
    {
        if (string.IsNullOrWhiteSpace(label)) return fallback;
        var safe = label.Replace(id, string.Empty, StringComparison.Ordinal)
            .Replace("[message_id:", string.Empty, StringComparison.Ordinal);
        safe = string.Concat(safe.Where(value => !char.IsControl(value))).Trim();
        return string.IsNullOrWhiteSpace(safe) ? fallback : safe;
    }

    private static string TrimUrlPunctuation(string value) => value.TrimEnd('.', ',', ';', ':', '!', '?', '。', '，', '；', '：', '！', '？', '、', ')', '）');

    private static string BuildCopyText(IReadOnlyList<PresentationSection> sections, IReadOnlyList<PresentationCitation> citations)
    {
        var copy = new StringBuilder();
        foreach (var section in sections)
        {
            if (section.Heading is not null) copy.AppendLine(section.Heading);
            foreach (var block in section.Blocks)
            {
                if (block.TableRows is { } rows)
                {
                    foreach (var row in rows)
                        copy.AppendLine(string.Join(" | ", row.Select(cell => string.Concat(cell.Select(inline => inline.Text)))));
                    continue;
                }
                if (block.IsBullet) copy.Append("• ");
                foreach (var inline in block.Inlines) copy.Append(inline.Text);
                copy.AppendLine();
            }
            foreach (var resource in section.Resources)
            {
                copy.Append($"{resource.Title}：{resource.Url ?? (resource.Attachment switch
                {
                    null => "查看引用原文",
                    { DocumentId: not null } => "本地附件",
                    _ => "QQ 附件"
                })}");
                if (resource.CitationNumber > 0) copy.Append($" [{resource.CitationNumber}]");
                copy.AppendLine();
            }
            if (section.ResourceNotice.Length > 0) copy.AppendLine(section.ResourceNotice);
            copy.AppendLine();
        }
        if (citations.Count > 0)
        {
            copy.AppendLine("原文出处");
            foreach (var citation in citations) copy.AppendLine($"[{citation.Number}] {citation.Label}");
        }
        return copy.ToString().TrimEnd();
    }

    private readonly record struct CitationToken(string Id, int End);
}
