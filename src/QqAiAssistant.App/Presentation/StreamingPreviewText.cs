using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Presentation;

/// <summary>Normalizes complete draft markers while hiding partially received transport tokens.</summary>
public static class StreamingPreviewText
{
    internal const int MaximumCharacters = 24000;
    private static readonly Regex References = new(@"[\[［【][ \t]*message_id[ \t]*[:：](?<ids>[^\r\n\[［【\]］】]*)(?<end>[\]］】]|$)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
    public static string Format(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaximumCharacters) return string.Empty;
        var clean = References.Replace(text, match => match.Groups["end"].Length == 0 ? string.Empty :
            string.Concat(match.Groups["ids"].Value.Split([' ', '\t', ',', '，', '、', ';', '；'], StringSplitOptions.RemoveEmptyEntries)
                .Where(id => id.Length <= 512 && id.All(c => c is >= '!' and <= '~'))
                .Select(id => $"[message_id:{id}]")));
        // Hide a transport reference whose label is itself still arriving.
        var bracket = clean.LastIndexOfAny(['[', '［', '【']);
        if (bracket >= 0 && "message_id:".StartsWith(clean[(bracket + 1)..].Trim().Replace('：', ':'), StringComparison.OrdinalIgnoreCase))
            clean = clean[..bracket];
        return clean.Trim();
    }
}
