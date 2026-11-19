using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.LocalAi;

internal static class PublicWebText
{
    private const int MaximumPageCharacters = 24_000;
    internal const int MaximumNoticeImages = 10;
    private static readonly TimeSpan ParseTimeout = TimeSpan.FromSeconds(2);
    private const RegexOptions HtmlOptions = RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant;
    private static readonly Regex Title = new("""<title\b[^>]*>(.*?)</title\s*>""", HtmlOptions, ParseTimeout);
    private static readonly Regex RawBlock = new("""<(script|style|head|svg|template|noscript)\b[^>]*>.*?(?:</\1\s*>|$)""",
        HtmlOptions, ParseTimeout);
    private static readonly Regex Main = new("""<main\b[^>]*>(.*?)</main\s*>""", HtmlOptions, ParseTimeout);
    private static readonly Regex Article = new("""<article\b[^>]*>(.*?)</article\s*>""", HtmlOptions, ParseTimeout);
    private static readonly Regex Tag = new("""<!--.*?(?:-->|$)|<![^>]*>|<(?<end>/?)\s*(?<name>[a-z][a-z0-9:-]*)(?:[^<>'"]|"[^"]*"|'[^']*')*>""",
        HtmlOptions, ParseTimeout);
    private static readonly Regex Charset = new("""<meta\b[^>]*\bcharset\s*=\s*['"]?(?<name>[\w-]+)""", HtmlOptions, ParseTimeout);
    private static readonly Regex Attribute = new("""\G\s+(?<name>[^\s=<>/'"]+)(?:\s*=\s*(?:"(?<value>[^"]*)"|'(?<value>[^']*)'|(?<value>[^\s>'"]+)))?""",
        HtmlOptions, ParseTimeout);
    private static readonly Regex RunsOfSpaces = new(@"[^\S\r\n]+", RegexOptions.NonBacktracking);

    internal static bool IsWideEncoding(ReadOnlySpan<byte> bytes, string? charset) =>
        bytes.StartsWith<byte>([0xff, 0xfe]) || bytes.StartsWith<byte>([0xfe, 0xff]) ||
        bytes.StartsWith<byte>([0x00, 0x00, 0xfe, 0xff]) ||
        charset?.Trim(' ', '"', '\'').StartsWith("utf-16", StringComparison.OrdinalIgnoreCase) == true ||
        charset?.Trim(' ', '"', '\'').StartsWith("utf-32", StringComparison.OrdinalIgnoreCase) == true;

    internal static (string Title, string Text, IReadOnlyList<Uri> ImageUrls) DecodePage(
        byte[] bytes, string? type, string? charset, string host, Uri? imageBase = null)
    {
        try
        {
            var html = type is "text/html" or "application/xhtml+xml";
            if (html && string.IsNullOrWhiteSpace(charset))
            {
                var header = Encoding.Latin1.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
                var match = Charset.Match(header);
                if (match.Success) charset = match.Groups["name"].Value;
            }
            var text = ReadEncoding(bytes, charset).GetString(bytes).TrimStart('\ufeff');
            html |= type is null && text.AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal);
            if (!html) return (host, Bound(CleanText(text), MaximumPageCharacters, markTruncated: true), []);

            var titleMatch = Title.Match(text);
            var title = titleMatch.Success ? Bound(CleanText(WebUtility.HtmlDecode(titleMatch.Groups[1].Value)), 240) : host;
            var body = RawBlock.Replace(text, "");
            if (imageBase is not null)
            {
                var articleHeadline = ReadIdRegion(body, "activity-name");
                if (articleHeadline is not null && ReadHtmlText(articleHeadline) is { Length: > 0 } headline)
                    title = Bound(headline, 240);
                var region = ReadIdRegion(body, "js_content") ?? MatchRegion(Main, body) ?? MatchRegion(Article, body) ?? body;
                return (title.Length == 0 ? host : title, Bound(ReadHtmlText(region), MaximumPageCharacters, markTruncated: true),
                    ReadNoticeImages(region, imageBase));
            }
            var main = ReadRegion(Main, body);
            var article = ReadRegion(Article, body);
            var content = main.Length >= 20 ? main : article.Length >= 20 ? article : ReadHtmlText(body);
            return (title.Length == 0 ? host : title, Bound(content, MaximumPageCharacters, markTruncated: true), []);
        }
        catch (RegexMatchTimeoutException)
        {
            throw new PublicWebException("web_unsupported_content", "网页格式过于复杂，暂时无法提取正文。");
        }
    }

    private static Encoding ReadEncoding(ReadOnlySpan<byte> bytes, string? charset)
    {
        if (bytes.StartsWith<byte>([0xff, 0xfe, 0x00, 0x00])) return Encoding.UTF32;
        if (bytes.StartsWith<byte>([0x00, 0x00, 0xfe, 0xff])) return new UTF32Encoding(bigEndian: true, byteOrderMark: true);
        if (bytes.StartsWith<byte>([0xff, 0xfe])) return Encoding.Unicode;
        if (bytes.StartsWith<byte>([0xfe, 0xff])) return Encoding.BigEndianUnicode;
        if (bytes.StartsWith<byte>([0xef, 0xbb, 0xbf]) || string.IsNullOrWhiteSpace(charset)) return Encoding.UTF8;
        var name = charset.Trim(' ', '"', '\'');
        try { return Encoding.GetEncoding(name); }
        catch (ArgumentException)
        {
            return CodePagesEncodingProvider.Instance.GetEncoding(name) ?? Encoding.UTF8;
        }
    }

    private static string ReadRegion(Regex matcher, string html)
    {
        var region = MatchRegion(matcher, html);
        return region is null ? "" : ReadHtmlText(region);
    }

    private static string? MatchRegion(Regex matcher, string html)
    {
        var match = matcher.Match(html);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string? ReadIdRegion(string html, string id)
    {
        string? container = null;
        var start = 0;
        var depth = 0;
        foreach (Match token in Tag.Matches(html))
        {
            var name = token.Groups["name"];
            if (!name.Success) continue;
            var closing = token.Groups["end"].Length > 0;
            if (container is null)
            {
                if (closing || !Attributes(token).TryGetValue("id", out var value) || value != id) continue;
                container = name.Value;
                start = token.Index + token.Length;
                depth = 1;
            }
            else if (name.Value.Equals(container, StringComparison.OrdinalIgnoreCase))
            {
                if (closing && --depth == 0) return html[start..token.Index];
                if (!closing && !token.Value.EndsWith("/>", StringComparison.Ordinal)) depth++;
            }
        }
        return null;
    }

    private static IReadOnlyList<Uri> ReadNoticeImages(string html, Uri page)
    {
        var images = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match token in Tag.Matches(html))
        {
            if (!token.Groups["name"].Value.Equals("img", StringComparison.OrdinalIgnoreCase) ||
                token.Groups["end"].Length != 0) continue;
            var attributes = Attributes(token);
            foreach (var attribute in new[] { "data-src", "data-original", "data-lazy-src", "src" })
            {
                if (!attributes.TryGetValue(attribute, out var address) || address.Length == 0 ||
                    !Uri.TryCreate(page, address, out var resolved) ||
                    !PublicWebService.TryNormalizeUrl(resolved.AbsoluteUri, out var image)) continue;
                if (seen.Add(image.AbsoluteUri)) images.Add(image);
                break;
            }
            if (images.Count > MaximumNoticeImages) break;
        }
        return images;
    }

    private static Dictionary<string, string> Attributes(Match token)
    {
        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var name = token.Groups["name"];
        foreach (Match match in Attribute.Matches(token.Value, name.Index - token.Index + name.Length))
            if (match.Groups["value"].Success)
                attributes.TryAdd(match.Groups["name"].Value, WebUtility.HtmlDecode(match.Groups["value"].Value).Trim());
        return attributes;
    }

    private static string ReadHtmlText(string html)
    {
        var result = new StringBuilder(Math.Min(html.Length, MaximumPageCharacters));
        string? suppressed = null;
        var offset = 0;
        foreach (Match token in Tag.Matches(html))
        {
            if (suppressed is null) result.Append(html.AsSpan(offset, token.Index - offset));
            offset = token.Index + token.Length;
            var name = token.Groups["name"].Value.ToLowerInvariant();
            var closing = token.Groups["end"].Length > 0;
            if (suppressed is not null)
            {
                if (closing && name == suppressed) suppressed = null;
                continue;
            }
            if (!closing && name is ("nav" or "footer" or "aside")) suppressed = name;
            if (name is "br" or "div" or "p" or "li" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or
                "table" or "tr" or "section" or "article" or "main" or "pre" or "figcaption" or "blockquote")
                result.Append('\n');
            if (closing && name is ("td" or "th")) result.Append(' ');
        }
        if (suppressed is null) result.Append(html.AsSpan(offset));
        return CleanText(WebUtility.HtmlDecode(result.ToString()));
    }

    internal static IReadOnlyList<PublicWebResult> ReadSearchResults(string payload, int maximum)
    {
        try
        {
            using var envelope = ReadSearchEnvelope(payload);
            var root = envelope.RootElement;
            if (!IsSearchReply(root) || root.TryGetProperty("error", out _)) throw SearchUnavailable();
            if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                throw SearchUnavailable();
            if (result.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True)
                throw SearchUnavailable();

            var results = new List<PublicWebResult>();
            var urls = new HashSet<string>(StringComparer.Ordinal);
            var hadList = TryReadStructuredResults(result, results, urls, maximum);
            if (!hadList && result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                hadList = content.GetArrayLength() == 0;
                foreach (var part in content.EnumerateArray())
                {
                    if (ReadString(part, "text") is not { } text) continue;
                    var recognized = ReadSearchText(text, results, urls, maximum);
                    hadList |= recognized || text.StartsWith("No results", StringComparison.OrdinalIgnoreCase) ||
                        text.StartsWith("No search results", StringComparison.OrdinalIgnoreCase);
                    if (results.Count >= maximum) break;
                }
            }
            if (!hadList) throw SearchUnavailable();
            return results;
        }
        catch (JsonException) { throw SearchUnavailable(); }
    }

    private static JsonDocument ReadSearchEnvelope(string body)
    {
        var trimmed = body.TrimStart('\ufeff', ' ', '\r', '\n', '\t');
        if (trimmed.StartsWith('{')) return JsonDocument.Parse(trimmed);
        var frame = new StringBuilder();
        foreach (var line in trimmed.Split('\n'))
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
                frame.AppendLine(line[5..].TrimStart().TrimEnd('\r'));
            else if (frame.Length > 0 && string.IsNullOrWhiteSpace(line))
            {
                var message = JsonDocument.Parse(frame.ToString());
                if (IsSearchReply(message.RootElement)) return message;
                message.Dispose();
                frame.Clear();
            }
        }
        return frame.Length > 0 ? JsonDocument.Parse(frame.ToString()) : throw SearchUnavailable();
    }

    private static bool IsSearchReply(JsonElement document) =>
        document.ValueKind == JsonValueKind.Object && document.TryGetProperty("id", out var id) &&
        id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var number) && number == 1;

    private static bool TryReadStructuredResults(JsonElement result, List<PublicWebResult> results,
        HashSet<string> urls, int maximum)
    {
        if (result.TryGetProperty("structuredContent", out var structured) && structured.ValueKind == JsonValueKind.Object)
            result = structured;
        if (!result.TryGetProperty("results", out var rows) || rows.ValueKind != JsonValueKind.Array) return false;
        foreach (var row in rows.EnumerateArray())
        {
            var text = ReadString(row, "text") ?? ReadString(row, "snippet") ?? "";
            if (text.Length == 0 && row.ValueKind == JsonValueKind.Object &&
                row.TryGetProperty("highlights", out var highlights) && highlights.ValueKind == JsonValueKind.Array)
                text = string.Join('\n', highlights.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString()));
            AddResult(ReadString(row, "title"), ReadString(row, "url"), text, results, urls);
            if (results.Count >= maximum) break;
        }
        return true;
    }

    private static bool ReadSearchText(string text, List<PublicWebResult> results, HashSet<string> urls, int maximum)
    {
        // The hosted tool's legacy response separates results with consecutive Title/URL headers.
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var headers = new List<int>();
        for (var index = 0; index + 1 < lines.Length; index++)
            if (lines[index].StartsWith("Title: ", StringComparison.Ordinal) &&
                lines[index + 1].StartsWith("URL: ", StringComparison.Ordinal)) headers.Add(index);
        for (var index = 0; index < headers.Count && results.Count < maximum; index++)
        {
            var start = headers[index];
            var stop = index + 1 < headers.Count ? headers[index + 1] : lines.Length;
            var snippetStart = start + 2;
            while (snippetStart < stop && (lines[snippetStart].StartsWith("Published:", StringComparison.Ordinal) ||
                lines[snippetStart].StartsWith("Author:", StringComparison.Ordinal))) snippetStart++;
            var snippet = string.Join('\n', lines[snippetStart..stop]);
            AddResult(lines[start][7..], lines[start + 1][5..], snippet, results, urls);
        }
        return headers.Count > 0;
    }

    private static void AddResult(string? title, string? link, string text, List<PublicWebResult> results,
        HashSet<string> urls)
    {
        if (!PublicWebService.TryNormalizeUrl(link?.Trim(), out var url) || !urls.Add(url.AbsoluteUri)) return;
        var label = Bound(CleanText(title ?? ""), 240);
        results.Add(new(url.AbsoluteUri, label.Length > 0 ? label : url.IdnHost, Bound(CleanText(text), 900)));
    }

    private static string? ReadString(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static PublicWebException SearchUnavailable() =>
        new("web_search_unavailable", "搜索服务暂时没有返回可用结果，请稍后再试。");

    private static string CleanText(string value)
    {
        var safe = new string(value.Where(character => !char.IsControl(character) || character is '\n' or '\r' or '\t').ToArray());
        var lines = safe.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        return string.Join('\n', lines.Select(line => RunsOfSpaces.Replace(line, " ").Trim())
            .Where(line => line.Length > 0));
    }

    private static string Bound(string value, int maximum, bool markTruncated = false)
    {
        if (value.Length <= maximum) return value;
        var suffix = markTruncated ? "\n（网页正文较长，已截取开头。）" : "…";
        var cut = maximum - suffix.Length;
        if (char.IsHighSurrogate(value[cut - 1])) cut--;
        return value[..cut].TrimEnd() + suffix;
    }
}
