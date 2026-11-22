using System.Text;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal static class AcademicQuoteGrounding
{
    internal static bool IsEquivalent(string left, string right) =>
        left == right || Normalize(left) == Normalize(right);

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

    // Text recognized on this computer from an image differs from what the image shows in
    // predictable ways: "Session 2 · 2" for "Session 2.2", "I.5" for "1.5", "tO" for "to", and
    // spaces between characters. Used only for such text, and only after an exact search failed.
    // The match must still be unique and is returned as the recognized span, never the quote.
    internal const int MinimumRecognizedQuoteLength = 8;

    internal static string? FindInRecognizedText(string recognized, string quote, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(quote) || quote.Length > maximumLength) return null;
        var query = Canonical(quote);
        if (query.Length < MinimumRecognizedQuoteLength) return null;
        var offsets = new List<int>(recognized.Length);
        var source = Canonical(recognized, offsets);
        var start = source.IndexOf(query, StringComparison.Ordinal);
        if (start < 0 || source.IndexOf(query, start + 1, StringComparison.Ordinal) >= 0) return null;
        var from = offsets[start];
        var to = offsets[start + query.Length - 1] + 1;
        return to - from > maximumLength ? null : recognized[from..to];
    }

    private static string Canonical(string text, List<int>? offsets = null)
    {
        var result = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (char.IsWhiteSpace(character)) continue;
            // Full-width ASCII forms become their ASCII counterparts.
            if (character is >= '！' and <= '～') character = (char)(character - 0xFEE0);
            character = char.ToLowerInvariant(character) switch
            {
                '0' => 'o',
                '1' or 'i' or '|' => 'l',
                '·' or '•' or '・' or '‧' => '.',
                '、' => ',',
                var other => other
            };
            result.Append(character);
            offsets?.Add(index);
        }
        return result.ToString();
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
                var lineBreaks = CountLineBreak(text, index);
                while (index + 1 < text.Length && char.IsWhiteSpace(text[index + 1]))
                    lineBreaks += CountLineBreak(text, ++index);
                if (offset == 0 || index == text.Length - 1) continue;
                if (lineBreaks < 2 && IsHan(text[offset - 1]) && IsHan(text[index + 1])) continue;
                // Keep a boundary between paragraphs. One CRLF is just one wrap.
                character = lineBreaks >= 2 ? '\n' : ' ';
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

    private static int CountLineBreak(string text, int index) => text[index] switch
    {
        '\r' or '\u2028' => 1,
        '\n' when index == 0 || text[index - 1] != '\r' => 1,
        '\u2029' => 2,
        _ => 0
    };

    private static bool SplitsWord(string text, int boundary) => boundary > 0 && boundary < text.Length &&
        IsWordCharacter(text[boundary - 1]) && IsWordCharacter(text[boundary]);

    private static bool IsWordCharacter(char character) => char.IsLetterOrDigit(character) && !IsHan(character);

    private static bool IsHan(char character) => character is >= '\u3400' and <= '\u4DBF' or >= '\u4E00' and <= '\u9FFF';
}
