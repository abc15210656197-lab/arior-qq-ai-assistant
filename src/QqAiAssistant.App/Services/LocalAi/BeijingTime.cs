using System.Globalization;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>
/// Fixed UTC+8 rendering for text the model reads, so it never converts time zones or works out
/// weekdays itself. Fixed rather than the machine's zone, matching the answer view's citation cards.
/// </summary>
internal static class BeijingTime
{
    internal static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    internal static DateTimeOffset Of(DateTimeOffset instant) => instant.ToOffset(Offset);

    internal static string Weekday(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "周一",
        DayOfWeek.Tuesday => "周二",
        DayOfWeek.Wednesday => "周三",
        DayOfWeek.Thursday => "周四",
        DayOfWeek.Friday => "周五",
        DayOfWeek.Saturday => "周六",
        _ => "周日"
    };

    /// <summary>For example "2026-11-06 周五".</summary>
    internal static string DateWithWeekday(DateTimeOffset instant)
    {
        var local = Of(instant);
        return local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " " + Weekday(local.DayOfWeek);
    }

    /// <summary>For example "2026-11-06 07:30:12 周五".</summary>
    internal static string DateTimeWithWeekday(DateTimeOffset instant)
    {
        var local = Of(instant);
        return local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " + Weekday(local.DayOfWeek);
    }

    /// <summary>For example "07:30:12".</summary>
    internal static string Clock(DateTimeOffset instant) => Of(instant).ToString("HH:mm:ss", CultureInfo.InvariantCulture);
}
