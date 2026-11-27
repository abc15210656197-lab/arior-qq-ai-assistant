using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static readonly Regex HistoricalAbsoluteDate = Pattern(AbsoluteDatePattern + @"|[0-9０-９]{1,2}[日号]");
    private static readonly Regex HistoricalWeekday = Pattern(@"(?:周|星期|礼拜)(?<day>[一二三四五六日天])");
    private static readonly Regex RecurringSchedule = Pattern(@"每(?:周|星期|礼拜)|固定(?:时间|时段|安排)|长期安排");
    private static readonly Regex HistoricalScheduleContinuation = Pattern(
        @"^\s*(?:[•·-]\s*)?(?:每?(?:周|星期|礼拜)[一二三四五六日天]|(?:时间|日期|时刻)\s*[:：]|[0-9０-９]{1,2}[:：点时])");
    private static readonly Regex HistoricalNamedBranch = Pattern(
        @"[\p{L}]{2,24}(?:活动|讲座|会议|培训|比赛|竞赛|面试|考试|论坛|沙龙|课程|交流会)");

    private static bool HasHistoricalAbsoluteDate(string text) =>
        HistoricalAbsoluteDate.IsMatch(TimeToken.Replace(text, " "));

    private static string HistoricalSubject(ReplyItem item) => AcademicHistoricalReference.SubjectWithoutCurrentLocation(
        item.Title, Ground(item.Location, item.Evidence, 96));

    private static ScheduleEvidence[] HistoricalSchedules(AcademicNotice notice, AcademicNotice linked, string title,
        AcademicItemKind kind, DateOnly? existingDate, string? currentLocation, string? currentEvidence = null)
    {
        if (kind != AcademicItemKind.Event || existingDate is not { } date || linked.IsBackgroundOnlyContext ||
            !AcademicHistoricalReference.CanReuseSchedule(notice.Text) ||
            !linked.IsHistoricalReferenceContext || linked.Source.GroupId != notice.Source.GroupId ||
            linked.Source.SentAtUtc >= notice.Source.SentAtUtc ||
            notice.Source.SentAtUtc - linked.Source.SentAtUtc > AcademicHistoricalReference.MaximumLookback ||
            !AcademicHistoricalReference.HasSubject(notice, title, notice.Context ?? []) ||
            !AcademicHistoricalReference.IsPrimarySubject(linked.Text, title)) return [];

        // Dates always come from this notice. A dated, temporary occurrence is not a standing schedule.
        var datedOccurrence = HasHistoricalAbsoluteDate(linked.Text);
        var lines = linked.Text.Split(ClauseBreaks, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var timedLines = lines.Where(line => TimeToken.IsMatch(line)).ToArray();
        var branches = timedLines;
        var result = new List<ScheduleEvidence>();
        foreach (var branch in branches)
        {
            if (!IsText(branch, 1200, multiline: true) || HasHistoricalAbsoluteDate(branch) ||
                datedOccurrence && !RecurringSchedule.IsMatch(branch) ||
                PriorSchedule.IsMatch(branch) || Reschedule.IsMatch(branch) || Cancellation.IsMatch(branch) ||
                Uncertain.IsMatch(branch) || currentLocation is not null && !branch.Contains(currentLocation, StringComparison.Ordinal)) continue;
            if (HistoricalNamedBranch.Matches(branch).Any(match => !match.Value.Contains(title, StringComparison.Ordinal))) continue;
            if (!AcademicHistoricalReference.IsPrimarySubject(branch, title))
            {
                var continuation = currentLocation is not null && branch.StartsWith(currentLocation, StringComparison.Ordinal)
                    ? branch[currentLocation.Length..].TrimStart(' ', '：', ':', '，', ',') : branch;
                if (!HistoricalScheduleContinuation.IsMatch(continuation) || HistoricalNamedBranch.IsMatch(continuation)) continue;
            }
            var weekdays = HistoricalWeekday.Matches(branch).Select(match => match.Groups["day"].Value).Distinct().ToArray();
            if (weekdays.Length > 1 || weekdays is [var weekday] && Weekday(weekday) != date.DayOfWeek) continue;
            // A branch without a weekday or the current venue is ambiguous in a multi-session announcement.
            if (branches.Length > 1 && weekdays.Length == 0 && currentLocation is null) continue;
            var clocks = TimeToken.Matches(branch).ToArray();
            if (clocks.Length is < 1 or > 2 || ParseTime(clocks[0].Value) is not { } time) continue;
            if (currentEvidence is not null && DayPeriod.Matches(currentEvidence).Select(match => match.Value).Distinct().ToArray()
                is [var period] && !MatchesHistoricalPeriod(period, time)) continue;
            TimeOnly? end = null;
            if (clocks.Length == 2)
            {
                var separator = branch[(clocks[0].Index + clocks[0].Length)..clocks[1].Index];
                if (!TimeRange.IsMatch(separator) || ParseTime(clocks[1].Value) is not { } until || until <= time) continue;
                end = until;
            }
            result.Add(new(date, null, time, clocks[0].Value, end, clocks.Length == 2 ? clocks[1].Value : null, branch, true));
        }
        return result.Distinct().ToArray();
    }

    private static bool MatchesHistoricalPeriod(string period, TimeOnly time) => period switch
    {
        "凌晨" => time.Hour < 6, "清晨" or "早上" => time.Hour is >= 5 and < 12,
        "上午" => time.Hour < 12, "中午" => time.Hour is >= 11 and < 14,
        "下午" => time.Hour is >= 12 and < 19, "傍晚" => time.Hour is >= 16 and < 21,
        "晚上" => time.Hour >= 18, _ => false
    };

    private static DayOfWeek Weekday(string text) => text switch
    {
        "一" => DayOfWeek.Monday, "二" => DayOfWeek.Tuesday, "三" => DayOfWeek.Wednesday,
        "四" => DayOfWeek.Thursday, "五" => DayOfWeek.Friday, "六" => DayOfWeek.Saturday, _ => DayOfWeek.Sunday
    };
}
