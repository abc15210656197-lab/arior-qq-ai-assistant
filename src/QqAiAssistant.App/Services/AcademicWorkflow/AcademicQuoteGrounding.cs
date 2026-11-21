using System.Text;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal static class AcademicQuoteGrounding
{
    // Return a span of the original text, never the normalized rendering. If the fallback
    // cannot locate exactly one span in this source, the citation remains unverified.
    internal static string? Find(string original, string quote, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(quote) || quote.Length > maximumLength) return null;
        if (original.Contains(quote, StringComparison.Ordinal)) return quote;

        var query = Normalize(quote);
        if (query.Length == 0) return null;
        var offsets = new List<int>(original.Length);
        var source = Normalize(original, offsets);
        string? match = null;
        for (var start = source.IndexOf(query, StringComparison.Ordinal); start >= 0;
             start = source.IndexOf(query, start + 1, StringComparison.Ordinal))
        {
            var end = start + query.Length;
            if (SplitsWord(source, start) || SplitsWord(source, end)) continue;
            if (match is not null) return null;
            var from = offsets[start];
            var to = offsets[end - 1] + 1;
            if (to - from > maximumLength) return null;
            match = original[from..to];
        }
        return match;
    }

    private static string Normalize(string text, List<int>? offsets = null)
    {
        var result = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            var offset = index;
            if (char.IsWhiteSpace(character))
            {
                while (index + 1 < text.Length && char.IsWhiteSpace(text[index + 1])) index++;
                if (offset == 0 || index == text.Length - 1 || IsHan(text[offset - 1]) && IsHan(text[index + 1])) continue;
                character = ' ';
            }
            result.Append(character switch
            {
                '，' => ',', '：' => ':', '；' => ';', '！' => '!', '？' => '?', '（' => '(', '）' => ')',
                _ => character
            });
            offsets?.Add(offset);
        }
        return result.ToString();
    }

    private static bool SplitsWord(string text, int boundary) => boundary > 0 && boundary < text.Length &&
        IsWordCharacter(text[boundary - 1]) && IsWordCharacter(text[boundary]);

    private static bool IsWordCharacter(char character) => char.IsLetterOrDigit(character) && !IsHan(character);

    private static bool IsHan(char character) => character is >= '\u3400' and <= '\u4DBF' or >= '\u4E00' and <= '\u9FFF';
}
