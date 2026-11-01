using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Presentation;

/// <summary>Plain, non-interactive draft only. Formal references are available after final validation.</summary>
public static class StreamingPreviewText
{
    private static readonly Regex References = new(@"[\[［【]\s*message_id\s*[:：][^\]］】]*(?:[\]］】]|$)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
    private static readonly Regex Headings = new(@"(?m)^#{1,6}\s*",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
    public static string Format(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 24000) return string.Empty;
        var clean = References.Replace(text, string.Empty);
        // Hide a transport reference whose label is itself still arriving.
        var bracket = clean.LastIndexOf('[');
        if (bracket >= 0 && clean.IndexOf(']', bracket) < 0 &&
            "message_id:".StartsWith(clean[(bracket + 1)..].Trim(), StringComparison.OrdinalIgnoreCase))
            clean = clean[..bracket];
        clean = Headings.Replace(clean, string.Empty);
        return clean.Replace("**", string.Empty, StringComparison.Ordinal).Trim();
    }
}
