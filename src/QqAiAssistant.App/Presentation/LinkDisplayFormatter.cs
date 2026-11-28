using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Presentation;

public sealed record CompactWebLink(string Title, string Host, Uri Uri);

/// <summary>
/// Offline, deterministic formatter that turns raw URLs and QQ share titles into concise,
/// human-readable labels suitable for compact link chips and resource icon cards.
/// Never resolves hosts or performs network requests.
/// </summary>
public static class LinkDisplayFormatter
{
    private const string ChineseSentencePunctuation = "。，、；：！？“”‘’（）《》【】「」『』";
    internal static readonly Regex UrlPattern = new("https?://[^\\s<>\"'\\[\\]{}]+",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex MarkdownLinkPattern = new(@"\[([^\[\]\r\n]{1,120})\]\((https?://[^\s()<>""']+)\)",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string ShortHost(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var host = uri.IdnHost.TrimEnd('.');
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) && host.Length > 4)
            host = host[4..];
        else if (host.StartsWith("m.", StringComparison.OrdinalIgnoreCase) && host.Length > 2 && host.IndexOf('.', 2) > 0)
            host = host[2..];
        return host;
    }

    public static string FriendlySiteName(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        var path = uri.AbsolutePath ?? string.Empty;

        // Campus / NJU domains
        if (host == "table.nju.edu.cn")
            return path.Contains("/forms/", StringComparison.OrdinalIgnoreCase) ? "南大表单" : "南大表格";
        if (host == "box.nju.edu.cn") return "南大网盘";
        if (host is "jw.nju.edu.cn" or "xk.nju.edu.cn" or "elite.nju.edu.cn") return "南大教务";
        if (host is "ehall.nju.edu.cn" or "ehallapp.nju.edu.cn") return "南大办事大厅";
        if (host is "lms.nju.edu.cn" or "canvas.nju.edu.cn" or "teaching.applysquare.com") return "教学立方";
        if (host == "cs.nju.edu.cn") return "南大计科";
        if (host == "ai.nju.edu.cn") return "南大人工智能学院";
        if (host == "is.nju.edu.cn" || host == "software.nju.edu.cn") return "南大软院";
        if (host == "nju.edu.cn" || host.EndsWith(".nju.edu.cn", StringComparison.Ordinal)) return "南大网页";

        // Common Chinese forms, docs, social and media platforms
        if (host is "wjx.cn" or "wjx.top" || host.EndsWith(".wjx.cn", StringComparison.Ordinal) || host.EndsWith(".wjx.top", StringComparison.Ordinal))
            return "问卷星";
        if (host == "jinshuju.net" || host.EndsWith(".jinshuju.net", StringComparison.Ordinal)) return "金数据";
        if (host == "docs.qq.com")
        {
            if (path.StartsWith("/form/", StringComparison.OrdinalIgnoreCase)) return "腾讯收集表";
            if (path.StartsWith("/sheet/", StringComparison.OrdinalIgnoreCase)) return "腾讯表格";
            if (path.StartsWith("/slide/", StringComparison.OrdinalIgnoreCase)) return "腾讯幻灯片";
            return "腾讯文档";
        }
        if (host == "meeting.tencent.com") return "腾讯会议";
        if (host.EndsWith(".feishu.cn", StringComparison.Ordinal) || host == "feishu.cn" ||
            host.EndsWith(".larkoffice.com", StringComparison.Ordinal) || host == "larkoffice.com")
        {
            if (path.Contains("/base/", StringComparison.OrdinalIgnoreCase)) return "飞书多维表";
            if (path.Contains("/sheets/", StringComparison.OrdinalIgnoreCase)) return "飞书表格";
            if (path.Contains("/wiki/", StringComparison.OrdinalIgnoreCase)) return "飞书知识库";
            return "飞书文档";
        }
        if (host == "kdocs.cn" || host.EndsWith(".kdocs.cn", StringComparison.Ordinal)) return "金山文档";
        if (host == "shimo.im" || host.EndsWith(".shimo.im", StringComparison.Ordinal)) return "石墨文档";
        if (host == "mp.weixin.qq.com") return "微信文章";
        if (host is "xhslink.com" or "xiaohongshu.com" || host.EndsWith(".xiaohongshu.com", StringComparison.Ordinal))
            return "小红书";
        if (host is "bilibili.com" or "b23.tv" || host.EndsWith(".bilibili.com", StringComparison.Ordinal))
            return "B站";
        if (host == "zhihu.com" || host.EndsWith(".zhihu.com", StringComparison.Ordinal)) return "知乎";
        if (host == "pan.baidu.com") return "百度网盘";
        if (host is "aliyundrive.com" or "alipan.com" ||
            host.EndsWith(".aliyundrive.com", StringComparison.Ordinal) || host.EndsWith(".alipan.com", StringComparison.Ordinal))
            return "阿里云盘";
        if (host == "cowtransfer.com" || host.EndsWith(".cowtransfer.com", StringComparison.Ordinal)) return "奶牛快传";
        if (host == "yuque.com" || host.EndsWith(".yuque.com", StringComparison.Ordinal)) return "语雀";
        if (host == "csdn.net" || host.EndsWith(".csdn.net", StringComparison.Ordinal)) return "CSDN";
        if (host == "juejin.cn" || host.EndsWith(".juejin.cn", StringComparison.Ordinal)) return "掘金";

        // Developer & academic platforms
        if (host == "github.com")
        {
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2 && segments[0].Length <= 32 && segments[1].Length <= 40)
                return Truncate($"{segments[0]}/{segments[1]}", 22);
            return "GitHub";
        }
        if (host == "arxiv.org")
        {
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2 && segments[0] is "abs" or "pdf" && segments[1].Length <= 20)
                return "arXiv " + segments[1].Replace(".pdf", "", StringComparison.OrdinalIgnoreCase);
            return "arXiv";
        }
        if (host == "huggingface.co") return "Hugging Face";
        if (host == "colab.research.google.com") return "Google Colab";
        if (host == "docs.google.com") return "Google 文档";
        if (host == "drive.google.com") return "Google Drive";
        if (host == "notion.so" || host.EndsWith(".notion.site", StringComparison.Ordinal)) return "Notion";
        if (host is "openai.com" or "platform.openai.com" or "chatgpt.com") return "OpenAI";
        if (host == "gemini.google.com" || host == "ai.google.dev" || host == "aistudio.google.com") return "Google AI";
        if (host == "claude.ai" || host == "anthropic.com" || host == "docs.anthropic.com") return "Anthropic";

        return Truncate(ShortHost(uri), 22);
    }

    /// <summary>
    /// Strips embedded raw URLs and dangling share punctuation from a resource title
    /// (e.g. "Gemini会员居然能领H http://xhslink.com/m/8fGq0Si0x1m" -> "Gemini会员居然能领H").
    /// </summary>
    public static string CleanTitle(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle)) return string.Empty;
        var stripped = UrlPattern.Replace(rawTitle, " ");
        var collapsed = CollapseWhitespace(stripped);
        collapsed = collapsed.Trim(' ', '\t', '：', ':', '-', '—', '–', '|', '·', ',', '，', ';', '；');
        if (collapsed is "【】" or "[]" or "()" or "（）") return string.Empty;
        return collapsed;
    }

    public static string FormatCardTitle(string? rawTitle, Uri? uri, int maxLength = 24)
    {
        var cleaned = CleanTitle(rawTitle);
        if (uri is not null && (cleaned.Length == 0 || IsBareHostOrUrl(cleaned, uri)))
            cleaned = FriendlySiteName(uri);
        if (cleaned.Length == 0) cleaned = uri is not null ? ShortHost(uri) : "资料";
        return Truncate(cleaned, maxLength);
    }

    public static string FormatInlineLinkLabel(string? rawLabel, Uri uri, int maxLength = 20)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var cleaned = CleanTitle(rawLabel);
        if (cleaned.Length == 0 || IsBareHostOrUrl(cleaned, uri))
            cleaned = FriendlySiteName(uri);
        return Truncate(cleaned, maxLength);
    }

    /// <summary>
    /// Replaces raw verified web URLs in plain read-only text (e.g. a selectable evidence TextBox)
    /// with concise bracketed names so giant raw URLs do not clutter the view.
    /// Text without any verified web URL is returned verbatim.
    /// </summary>
    public static string ReplaceRawUrlsWithCompactLabels(string? text)
    {
        if (string.IsNullOrEmpty(text) ||
            text.IndexOf("http://", StringComparison.OrdinalIgnoreCase) < 0 &&
            text.IndexOf("https://", StringComparison.OrdinalIgnoreCase) < 0)
            return text ?? string.Empty;

        var changed = false;
        var replaced = UrlPattern.Replace(text, match =>
        {
            if (!TryGetBareWebUri(match.Value, out var uri, out var length, out _) || uri is null ||
                AnswerLinkPolicy.IsQqAttachmentHost(uri))
                return match.Value;
            changed = true;
            return $"「{FriendlySiteName(uri)}」{match.Value[length..]}";
        });
        return changed ? replaced : text;
    }

    /// <summary>
    /// Extracts unique verified web links from free text (Markdown links or bare URLs),
    /// each paired with a short readable title and host badge.
    /// </summary>
    public static IReadOnlyList<CompactWebLink> ExtractCompactLinks(string? text, int maxLinks = 12)
    {
        if (string.IsNullOrWhiteSpace(text) ||
            text.IndexOf("http://", StringComparison.OrdinalIgnoreCase) < 0 &&
            text.IndexOf("https://", StringComparison.OrdinalIgnoreCase) < 0)
            return [];

        var links = new List<CompactWebLink>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var titlesByUrl = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (Match md in MarkdownLinkPattern.Matches(text))
        {
            var raw = TrimUrlPunctuation(md.Groups[2].Value);
            if (!AnswerLinkPolicy.TryGetWebUri(raw, out var uri) || uri is null || AnswerLinkPolicy.IsQqAttachmentHost(uri))
                continue;
            var clean = CleanTitle(md.Groups[1].Value);
            if (clean.Length > 0 && !IsBareHostOrUrl(clean, uri))
                titlesByUrl.TryAdd(uri.AbsoluteUri, clean);
        }

        foreach (Match match in UrlPattern.Matches(text))
        {
            if (!TryGetBareWebUri(match.Value, out var uri, out _, out _) || uri is null || AnswerLinkPolicy.IsQqAttachmentHost(uri))
                continue;
            if (!seen.Add(uri.AbsoluteUri)) continue;
            var label = titlesByUrl.TryGetValue(uri.AbsoluteUri, out var mdLabel)
                ? FormatCardTitle(mdLabel, uri, maxLength: 22)
                : FriendlySiteName(uri);
            links.Add(new CompactWebLink(label, ShortHost(uri), uri));
            if (links.Count >= maxLinks) break;
        }
        return links;
    }

    public static string TrimUrlPunctuation(string value) =>
        value.TrimEnd('.', ',', ';', ':', '!', '?', '。', '，', '；', '：', '！', '？', '、', ')', '）', '】', '」', '』');

    internal static bool TryGetBareWebUri(string token, out Uri? uri, out int length, out bool malformed,
        bool compactProseLinks = false)
    {
        var hostStart = token.IndexOf("://", StringComparison.Ordinal) + 3;
        var pathStart = token.AsSpan(hostStart).IndexOfAny('/', '?', '#');
        var hostEnd = pathStart < 0 ? token.Length : hostStart + pathStart;
        var punctuation = token.AsSpan().IndexOfAny(ChineseSentencePunctuation);
        var punctuationInHost = punctuation >= hostStart && punctuation < hostEnd;
        var asciiHostPrefix = punctuationInHost && Ascii.IsValid(token.AsSpan(hostStart, punctuation - hostStart));

        if (compactProseLinks && punctuation >= 0)
        {
            // An ideographic full stop also serves as a valid IDN label separator.
            if (punctuationInHost && token[punctuation] == '。' &&
                (!asciiHostPrefix || pathStart >= 0 || !AnswerLinkPolicy.TryGetWebUri(token[..punctuation], out _)))
            {
                var pathPunctuation = token.AsSpan(hostEnd).IndexOfAny(ChineseSentencePunctuation);
                if (pathPunctuation >= 0) token = token[..(hostEnd + pathPunctuation)];
            }
            else token = token[..punctuation];
        }

        var raw = TrimUrlPunctuation(token);
        length = raw.Length;
        if (AnswerLinkPolicy.TryGetWebUri(raw, out uri, out malformed)) return true;
        if (!malformed || !asciiHostPrefix || punctuation >= raw.Length ||
            !AnswerLinkPolicy.TryGetWebUri(raw[..punctuation], out uri)) return false;

        // A URL at the end of a Chinese sentence may touch the following text.
        // Recover the valid address when that text made the whole host malformed.
        length = punctuation;
        malformed = false;
        return true;
    }

    public static string Truncate(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || maxLength < 2 || text.Length <= maxLength) return text;
        var cut = maxLength - 1;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut].TrimEnd() + "…";
    }

    public static bool OpenSafeWebUri(Uri? uri)
    {
        if (uri is null || !AnswerLinkPolicy.TryGetWebUri(uri.AbsoluteUri, out var safe) || safe is null ||
            AnswerLinkPolicy.IsQqAttachmentHost(safe))
            return false;
        try
        {
            _ = Process.Start(new ProcessStartInfo(safe.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Win32Exception) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    internal static string FileExtensionBadge(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return string.Empty;
        var ext = Path.GetExtension(fileName.Trim()).TrimStart('.').ToUpperInvariant();
        return ext.Length is >= 2 and <= 5 && ext.All(char.IsAsciiLetterOrDigit) ? ext : string.Empty;
    }

    private static bool IsBareHostOrUrl(string candidate, Uri uri)
    {
        if (candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return true;
        var host = uri.IdnHost.TrimEnd('.');
        var shortHost = ShortHost(uri);
        return candidate.Equals(host, StringComparison.OrdinalIgnoreCase) ||
            candidate.Equals(shortHost, StringComparison.OrdinalIgnoreCase) ||
            candidate.StartsWith(host + "/", StringComparison.OrdinalIgnoreCase) ||
            candidate.StartsWith(shortHost + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static string CollapseWhitespace(string value)
    {
        var sb = new StringBuilder(value.Length);
        var lastWasSpace = false;
        foreach (var ch in value)
        {
            if (char.IsControl(ch) && ch is not ('\r' or '\n' or '\t')) continue;
            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace) sb.Append(' ');
                lastWasSpace = true;
            }
            else
            {
                sb.Append(ch);
                lastWasSpace = false;
            }
        }
        return sb.ToString();
    }
}
