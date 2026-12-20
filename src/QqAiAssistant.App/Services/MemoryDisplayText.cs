using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services;

internal static partial class MemoryDisplayText
{
    /// <summary>Prepare plain memory prose. The original citations are stored separately.</summary>
    internal static string Clean(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var cleaned = ReferenceDefinition().Replace(text, "");
        cleaned = MarkdownLink().Replace(cleaned, match =>
        {
            var label = match.Groups["label"].Value;
            return ReferenceMarker().IsMatch("[" + label + "]") ? "" : label;
        });
        cleaned = HtmlLink().Replace(cleaned, "${label}");
        cleaned = ReferenceMarker().Replace(cleaned, "");
        cleaned = AutoLink().Replace(cleaned, "");
        cleaned = BareLink().Replace(cleaned, match => LinkPunctuation(match.Value));
        if (cleaned == text) return text;
        // Clean up punctuation around a removed URL and leave ordinary paragraph breaks intact.
        cleaned = EmptyParentheses().Replace(cleaned, "");
        return SpaceBeforeBoundary().Replace(cleaned, "").Trim();
    }

    private static string LinkPunctuation(string link)
    {
        var index = link.TrimEnd('.', ',', ';', '!', '?').Length;
        var unmatched = link.AsSpan(0, index).Count(')') - link.AsSpan(0, index).Count('(');
        while (unmatched-- > 0 && index > 0 && link[index - 1] == ')') index--;
        return link[index..];
    }

    [GeneratedRegex(@"(?m)^[ \t]{0,3}\[[^\]\r\n]+\]:[ \t]*<?(?:https?://|ftp://|file://|www\.|mailto:|//)[^\r\n]*(?:\r?\n|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex ReferenceDefinition();

    [GeneratedRegex(@"!?\[(?<label>[^\[\]\r\n]*)\]\((?:[^()\r\n]|\([^()\r\n]*\))*\)|!?\[(?<label>[^\[\]\r\n]+)\]\[[^\[\]\r\n]*\]", RegexOptions.CultureInvariant, 500)]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"<a\b[^<>\r\n]*>(?<label>[^<>\r\n]*)</a\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex HtmlLink();

    [GeneratedRegex(@"[\[［【][ \t]*(?:(?:message_id|record_id)[ \t]*[:：][^\]］】\r\n]+|\^?[0-9０-９]+(?:[ \t]*[、,，–—-][ \t]*[0-9０-９]+)*)[ \t]*[\]］】]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex ReferenceMarker();

    [GeneratedRegex(@"<(?:https?://|ftp://|file://|www\.|mailto:)[^<>\s]+>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex AutoLink();

    [GeneratedRegex(@"(?:https?://|ftp://|file://|www\.|mailto:)[^\s<>\[\]\""'`（）《》【】。，、；：？！]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
    private static partial Regex BareLink();

    [GeneratedRegex(@"\([ \t]*\)|（[ \t]*）", RegexOptions.None, 500)]
    private static partial Regex EmptyParentheses();

    [GeneratedRegex(@"[ \t]+(?=[\r\n]|[，。；！？、,.;!?]|$)", RegexOptions.None, 500)]
    private static partial Regex SpaceBeforeBoundary();
}
