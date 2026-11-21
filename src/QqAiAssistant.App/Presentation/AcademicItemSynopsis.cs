using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal static class AcademicItemSynopsis
{
    internal static string Display(AcademicItem item)
    {
        var title = AcademicItemTitle.Display(item).Trim();
        if (item.Timetable is not null) return title;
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
