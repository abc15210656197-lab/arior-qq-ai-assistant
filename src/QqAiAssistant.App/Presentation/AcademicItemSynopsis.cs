using System.Globalization;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal static class AcademicItemSynopsis
{
    internal static string Display(AcademicItem item)
    {
        var title = AcademicItemTitle.Display(item).Trim();
        if (item.Timetable is not null) return title;
        var statement = CombineTitleAndDetails(item, title);
        var value = item.Value;
        if (value is not { Kind: AcademicItemKind.Event, HasSingleDayCalendarSchedule: true, Date: { } date,
                Time: null, ScheduleWording: null } || AcademicWeekLayout.IsAllDay(value))
            return statement;

        var monthDay = date.ToString("M月d日", CultureInfo.InvariantCulture);
        var calendarDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var chineseDate = FormattableString.Invariant($@"(?<![0-9])0?{date.Month}\s*月\s*0?{date.Day}\s*[日号]");
        return statement.Contains(calendarDate, StringComparison.Ordinal) || Regex.IsMatch(statement, chineseDate)
            ? statement : $"{monthDay} · {statement}";
    }

    private static string CombineTitleAndDetails(AcademicItem item, string title)
    {
        var details = item.Value.Details?.Trim();
        if (string.IsNullOrEmpty(details) || title.Contains(details, StringComparison.Ordinal)) return title;
        if (title.Length == 0 || details.Contains(title, StringComparison.Ordinal) ||
            !item.IsManual && AcademicItemTitle.IsLegacyPlaceholder(title)) return details;
        var separator = title[^1] is '。' or '！' or '？' or '.' or '!' or '?' or '：' or ':' ? " " : "：";
        return title + separator + details;
    }

    internal static string? WeekDetails(AcademicItem item, string? details)
    {
        details = details?.Trim();
        return string.IsNullOrEmpty(details) || AcademicItemTitle.Display(item).Contains(details, StringComparison.Ordinal) ||
            item.Value.Evidence.Contains(details, StringComparison.Ordinal)
            ? null : details;
    }
}
