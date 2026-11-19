using System.Text.RegularExpressions;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>Bounds retrieval for an explicit reference to an earlier arrangement; retrieval is not proof.</summary>
internal static class AcademicHistoricalReference
{
    internal static readonly TimeSpan MaximumLookback = TimeSpan.FromDays(60);
    internal static readonly TimeSpan QuestionWindow = TimeSpan.FromHours(24);
    internal const int MaximumHistoryPages = 32;
    internal const int MaximumHistoryCharacters = 1_000_000;
    private static readonly Regex Reference = Pattern(
        @"(?:和|跟|与|按|照|沿用|还是).{0,8}(?:之前|以前|上次|原来|往常|原先|以往|此前)|(?:之前|以前|上次|原来|往常|原先|以往|此前).{0,8}(?:一样|不变|相同|照旧)|照旧|老时间|老地方");
    private static readonly Regex Question = Pattern(@"[？?]|请问|想问|还有.{0,18}(?:吗|么)|有无|什么时候|几点|(?:吗|么|嘛)\s*[。！!]*$");
    private static readonly Regex Schedule = Pattern(@"时间|地点|场地|地址|每(?:周|星期)|[0-9０-９][:：点时]");
    private static readonly Regex Words = Pattern(@"[\p{L}]{3,32}");
    private static readonly Regex Filler = Pattern(
        @"(?:有的|本周|这周|下周|周[一二三四五六日天]|星期[一二三四五六日天]|晚上|上午|下午|中午|今天|明天|之前|以前|上次|原来|一样|安排|还有|请问|想问|时间|地点|活动|同学们|大家)");
    private static readonly Regex ComparisonLead = Pattern(@"(?:形式|方式|流程|类似|如同|和|与|跟|像|参照|参考)[^，,。；;\r\n]{0,12}$");
    private static readonly Regex ComparisonTail = Pattern(@"^\s*(?:一样|相同|类似|一致)");
    private static readonly Regex FormatOnlyReference = Pattern(
        @"(?:形式|方式|流程|内容|规则|玩法|题型|风格).{0,12}(?:之前|以前|上次|一样|不变|照旧)");

    internal static bool NeedsLookup(string text) => Reference.IsMatch(text);
    internal static bool CanReuseSchedule(string text) => NeedsLookup(text) && !FormatOnlyReference.IsMatch(text);
    internal static bool LooksLikeQuestion(string text) => Question.IsMatch(text);

    internal static CanonicalMessage? ReferenceQuestion(CanonicalMessage anchor, IEnumerable<CanonicalMessage> messages,
        IReadOnlySet<string>? resolvedReplyIds = null)
    {
        var replies = resolvedReplyIds ?? LiveDesktopSession.AcademicReplyIds(anchor).ToHashSet(StringComparer.Ordinal);
        var candidates = messages.Where(message => message.GroupId == anchor.GroupId &&
                message.ServerTimestampUtc <= anchor.ServerTimestampUtc &&
                (replies.Contains(message.MessageId) || anchor.ServerTimestampUtc - message.ServerTimestampUtc <= QuestionWindow) &&
                Question.IsMatch(AcademicNoticeContextSelector.PlainText(message)))
            .OrderByDescending(message => message.ServerTimestampUtc).ToArray();
        var direct = candidates.Where(message => replies.Contains(message.MessageId)).ToArray();
        if (direct.Length != 0) return direct.Length == 1 ? direct[0] : null;
        return candidates.Select(AcademicNoticeContextSelector.PlainText).Distinct(StringComparer.Ordinal).Take(2).Count() == 1
            ? candidates.FirstOrDefault() : null;
    }

    internal static bool IsArrangement(string text) => Schedule.IsMatch(text) && !Question.IsMatch(text);

    internal static bool IsRelevant(string text, string referenceText)
    {
        if (!IsArrangement(text)) return false;
        foreach (Match word in Words.Matches(Filler.Replace(referenceText, " ")))
            for (var size = Math.Min(12, word.Length); size >= 3; size--)
                for (var offset = 0; offset + size <= word.Length; offset++)
                    if (text.Contains(word.Value.Substring(offset, size), StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    internal static bool HasSubject(AcademicNotice anchor, string title, IEnumerable<AcademicNotice> context)
    {
        if (!NeedsLookup(anchor.Text) || title.Length < 3) return false;
        if (anchor.Text.Contains(title, StringComparison.Ordinal)) return true;
        var related = context.Where(item => item.Source.GroupId == anchor.Source.GroupId &&
                item.Source.SentAtUtc <= anchor.Source.SentAtUtc).ToArray();
        if (related.Any(item => item.IsExplicitReplyContext && IsArrangement(item.Text) && IsPrimarySubject(item.Text, title))) return true;
        var questions = related.Where(item =>
                item.Source.SentAtUtc <= anchor.Source.SentAtUtc &&
                (item.IsExplicitReplyContext || anchor.Source.SentAtUtc - item.Source.SentAtUtc <= QuestionWindow) &&
                Question.IsMatch(item.Text))
            .OrderByDescending(item => item.Source.SentAtUtc).ToArray();
        var direct = questions.Where(item => item.IsExplicitReplyContext).ToArray();
        var question = direct.Length > 0 ? direct.Length == 1 ? direct[0] : null :
            questions.Select(item => item.Text).Distinct(StringComparer.Ordinal).Take(2).Count() == 1 ? questions.FirstOrDefault() : null;
        return question?.Text.Contains(title, StringComparison.Ordinal) == true;
    }

    internal static string SubjectWithoutCurrentLocation(string title, string? location)
    {
        if (string.IsNullOrWhiteSpace(location)) return title;
        if (title.StartsWith(location, StringComparison.Ordinal)) return title[location.Length..].Trim(' ', '·', '-', '：', ':');
        foreach (var suffix in new[] { "（" + location + "）", "(" + location + ")", "·" + location, " " + location })
            if (title.EndsWith(suffix, StringComparison.Ordinal)) return title[..^suffix.Length].TrimEnd();
        return title;
    }

    internal static bool IsPrimarySubject(string text, string title)
    {
        for (var start = 0; start < text.Length;)
        {
            var offset = text.IndexOf(title, start, StringComparison.Ordinal);
            if (offset < 0) return false;
            var prefix = text[Math.Max(0, offset - 24)..offset];
            if (!ComparisonLead.IsMatch(prefix) && !ComparisonTail.IsMatch(text[(offset + title.Length)..])) return true;
            start = offset + title.Length;
        }
        return false;
    }

    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        TimeSpan.FromSeconds(1));
}
