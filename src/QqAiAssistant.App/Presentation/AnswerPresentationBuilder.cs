using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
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
    private static readonly Regex HeadingPattern = new(@"^\s{0,3}#{1,6}\s+(.+?)\s*#*\s*$",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
    private static readonly Regex NumberedHeadingPattern = new(@"^\s{0,3}(\d{1,3}[.、]\s*\S.*)$",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
    private static readonly Regex SourceUrlPattern = new("https?://[^\\s<>\"'\\[\\]{}]+",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static PresentationDocument Build(string answer, IReadOnlyList<AiEvidence>? sources = null)
    {
        answer ??= string.Empty;
        var verified = new Dictionary<string, AiEvidence>(StringComparer.Ordinal);
        if (sources is not null)
            foreach (var source in sources.Take(MaximumSources))
                if (source is not null && !string.IsNullOrEmpty(source.MessageId) && source.MessageId.Length <= 512)
                    verified.TryAdd(source.MessageId, source);

        var citations = new Dictionary<string, PresentationCitation>(StringComparer.Ordinal);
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
                    if (!verified.TryGetValue(token.Id, out var source)) continue;
                    if (!citations.TryGetValue(token.Id, out var citation))
                    {
                        citation = new PresentationCitation(citations.Count + 1, token.Id,
                            SourceLabel(source), source.Text ?? string.Empty);
                        citations.Add(token.Id, citation);
                    }
                    if (seen.Add(token.Id)) { sectionSources.Add(source); sectionCitations.Add(citation); }
                }
            }

            var allowedLinks = new HashSet<string>(StringComparer.Ordinal);
            var resources = new List<PresentationResource>();
            var seenResources = new HashSet<string>(StringComparer.Ordinal);
            var omittedResources = false;
            foreach (var source in sectionSources)
            {
                var number = citations[source.MessageId].Number;
                if (source.Metadata?.Resources is not null)
                {
                    if (source.Metadata.Resources.Count > MaximumResourcesPerSection) omittedResources = true;
                    foreach (var resource in source.Metadata.Resources.Take(MaximumResourcesPerSection + 1))
                    {
                        if (resource is null) continue;
                        var title = string.IsNullOrWhiteSpace(resource.Title) ? "附件" : resource.Title;
                        var safe = AnswerLinkPolicy.TryGetWebUri(resource.Url, out var uri);
                        if (safe) allowedLinks.Add(resource.Url!);
                        AddResource(title, safe ? uri!.AbsoluteUri : null, resource.Kind ?? "file", number);
                    }
                }
                foreach (Match match in SourceUrlPattern.Matches(source.Text ?? string.Empty))
                {
                    var raw = TrimUrlPunctuation(match.Value);
                    if (!AnswerLinkPolicy.TryGetWebUri(raw, out var uri)) continue;
                    allowedLinks.Add(raw);
                    AddResource(uri!.IdnHost, uri.AbsoluteUri, "web", number);
                    if (omittedResources) break;
                }
            }
            void AddResource(string title, string? url, string kind, int number)
            {
                // A share URL can occur in both the canonical element metadata and visible text.
                // Keep the first (usually human-readable) descriptor instead of showing two cards.
                if (!seenResources.Add(url is not null ? "url:" + url : "title:" + title + "\0" + kind)) return;
                if (resources.Count >= MaximumResourcesPerSection || resourceCount >= MaximumResourcesPerDocument)
                {
                    omittedResources = true;
                    return;
                }
                resources.Add(new PresentationResource(title, url, kind, number));
                resourceCount++;
            }

            var blocks = new List<PresentationBlock>();
            foreach (var line in pending)
            {
                var content = line;
                var trimmed = line.TrimStart();
                var bullet = trimmed.Length >= 2 && trimmed[0] is '-' or '*' or '•' && char.IsWhiteSpace(trimmed[1]);
                if (bullet) content = trimmed[2..];
                blocks.Add(new PresentationBlock(ParseInlines(content, citations, allowedLinks), bullet));
            }
            var cleanHeading = heading is null ? null : string.Concat(ParseInlines(heading, citations, allowedLinks).Select(value => value.Text));
            sections.Add(new PresentationSection(cleanHeading, blocks, sectionCitations, resources,
                omittedResources ? "资料较多，部分入口未展开；可从本章原文查看完整列表。" : string.Empty));
            pending.Clear();
        }

        // StringReader avoids a second complete split array for oversized but otherwise valid answers.
        using var reader = new StringReader(answer);
        while (reader.ReadLine() is { } line)
        {
            var nextHeading = GetHeading(line);
            if (nextHeading is not null)
            {
                FinishSection();
                heading = nextHeading;
            }
            else if (!string.IsNullOrWhiteSpace(line)) pending.Add(line);
        }
        FinishSection();
        var resultCitations = citations.Values.OrderBy(value => value.Number).ToArray();
        return new PresentationDocument(sections, resultCitations, BuildCopyText(sections, resultCitations));
    }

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
        IReadOnlyDictionary<string, PresentationCitation> citations, HashSet<string> allowedLinks)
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
                var safe = allowedLinks.Contains(link) && AnswerLinkPolicy.TryGetWebUri(link, out _);
                result.Add(new PresentationInline(safe ? label : $"{label}（{link}）", bold, false,
                    Url: safe ? new Uri(link).AbsoluteUri : null));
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
                while (urlEnd < text.Length && !char.IsWhiteSpace(text[urlEnd]) && text[urlEnd] is not ('<' or '>' or '"' or '\'' or '[' or ']' or '{' or '}')) urlEnd++;
                var raw = TrimUrlPunctuation(text[index..urlEnd]);
                if (allowedLinks.Contains(raw) && AnswerLinkPolicy.TryGetWebUri(raw, out var uri))
                {
                    Flush(); result.Add(new PresentationInline(raw, bold, false, Url: uri!.AbsoluteUri));
                    index += raw.Length; continue;
                }
            }
            plain.Append(text[index++]);
        }
        Flush();
        return result;
    }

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

    private static string SourceLabel(AiEvidence source)
    {
        if (source.Metadata is not { } metadata) return "已核实原文";
        var group = SafeLabel(metadata.GroupDisplayName, "所选群聊", source.MessageId);
        var sender = SafeLabel(metadata.SenderDisplayName, "群成员", source.MessageId);
        string time;
        try { time = metadata.ServerTimestampUtc.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture); }
        catch (ArgumentOutOfRangeException) { time = "时间未提供"; }
        return $"{group} · {sender} · {time}（北京时间）";
    }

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
                if (block.IsBullet) copy.Append("• ");
                foreach (var inline in block.Inlines) copy.Append(inline.Text);
                copy.AppendLine();
            }
            foreach (var resource in section.Resources)
                copy.AppendLine($"{resource.Title}：{resource.Url ?? "暂无可用链接"} [{resource.CitationNumber}]");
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
