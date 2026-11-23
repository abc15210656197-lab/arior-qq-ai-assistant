using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    // A specific day: an absolute date, a relative day, or a weekday tied to one week (下周三, 本周五). A bare weekday
    // or 每周三 is a standing pattern, which stable knowledge may state.
    private static readonly Regex SpecificDay = Pattern(AbsoluteDatePattern +
        "|今天|今日|今晚|明天|明日|明晚|大?后天|昨天|前天|(?:上上|下下|上|本|这|下)(?:个)?(?:周|星期|礼拜)(?:[一二三四五六日天末])?|月底|月初");

    /// <summary>Whether a card's text names a specific date, which belongs to the schedule rather than to knowledge.</summary>
    internal static bool MentionsSpecificDate(string? text) =>
        !string.IsNullOrWhiteSpace(text) && SpecificDay.IsMatch(text);
}
