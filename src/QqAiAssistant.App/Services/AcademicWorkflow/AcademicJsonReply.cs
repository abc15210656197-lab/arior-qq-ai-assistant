namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal static class AcademicJsonReply
{
    // Accept one complete Markdown block. Keep the original reply for diagnostics and leave JSON validation to the caller.
    internal static ReadOnlySpan<char> Payload(string answer)
    {
        var text = answer.AsSpan().Trim();
        if (text.IsEmpty || text[0] is not ('`' or '~')) return answer;
        var openingEnd = text.IndexOfAny('\r', '\n');
        if (openingEnd < 3) return answer;
        var opening = text[..openingEnd];
        var width = opening.IndexOfAnyExcept(text[0]);
        if (width < 0) width = opening.Length;
        if (width < 3) return answer;
        var language = opening[width..].Trim();
        if (!language.IsEmpty && !language.Equals("json", StringComparison.OrdinalIgnoreCase)) return answer;

        var payload = text[(openingEnd + 1)..];
        if (text[openingEnd] == '\r' && payload.StartsWith("\n")) payload = payload[1..];
        var remaining = payload;
        while (!remaining.IsEmpty)
        {
            var lineEnd = remaining.IndexOfAny('\r', '\n');
            var line = (lineEnd < 0 ? remaining : remaining[..lineEnd]).Trim();
            if (line.Length >= width && line.IndexOfAnyExcept(text[0]) < 0)
                return lineEnd < 0 ? payload[..(payload.Length - remaining.Length)] : answer;
            if (lineEnd < 0) break;
            remaining = remaining[(lineEnd + 1)..];
        }
        return answer;
    }
}
