using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal static class AcademicItemTitle
{
    internal static string Display(AcademicItem item)
    {
        var title = Named(item.Value.DisplayTitle) ?? item.Value.Title;
        if (item.IsManual || item.Timetable is not null || !IsLegacyPlaceholder(title)) return title;

        // Older records store the program-generated placeholder beside the original title.
        var original = Named(item.Value.Title);
        return original is not null && !IsLegacyPlaceholder(original) ? original : title;
    }

    internal static bool IsLegacyPlaceholder(string title) =>
        title is "日程待核对" or "待核对的学业事项" or "事项待核对";

    /// <summary>
    /// The course or platform an item belongs to: the one its notice names, otherwise the one its group
    /// is dedicated to. Both come from the extraction, which checks them against the notice text and the
    /// group's name; nothing here recognises particular courses.
    /// </summary>
    internal static string? Subject(AcademicItem item) => Named(item.Value.Course) ?? Named(item.Value.GroupCourse);

    internal static bool IsPlatformSubject(string subject) => subject.EndsWith("平台", StringComparison.Ordinal);

    private static string? Named(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
