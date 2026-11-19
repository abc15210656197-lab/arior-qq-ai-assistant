using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal static class AcademicItemTitle
{
    private static readonly Regex GenericHomework = new(
        @"\A(?:请\s*)?(?<action>提交|上交|交|补交|完成|上传)?\s*(?:(?:所有|全部|课程)(?:的)?\s*)?作业[。！!]?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex GenericPractice = new(
        @"\A(?:请\s*)?(?<action>提交|上交|补交|完成|上传|做完|做|参加|进行|复习)?\s*(?<work>(?:第\s*[一二三四五六七八九十百零〇两0-9０-９]+\s*(?:章|节|讲|单元)\s*的?\s*)?(?:练习题|习题|练习|测验|测试|小测|阅读任务)|第\s*[一二三四五六七八九十百零〇两0-9０-９]+\s*(?:章|节|讲|单元)\s*的?\s*作业|期中考试|期末考试|考试)[。！!]?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly Regex ScheduleOnlyTitle = new(
        @"\A(?:(?:活动|报名|服务|提交|开始|结束|截止)?(?:时间|日期|时段|地点|地址|场地|对象|人员|联系方式|负责人|报名方式)\s*[：:]|(?:\d{4}年)?\d{1,2}月\d{1,2}[日号](?:\s*[（(][^）)]{1,8}[）)])?\s*\z)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string Display(AcademicItem item)
    {
        var title = item.Value.DisplayTitle ?? item.Value.Title;
        if (item.IsManual || item.Timetable is not null) return title;

        var subject = Subject(item);
        var shortTitle = title.Trim();
        if (ScheduleOnlyTitle.IsMatch(shortTitle)) return subject is null ? "待核对的学业事项" : subject + "安排";
        if (subject is null) return title;

        if (item.Value.Kind == AcademicItemKind.Task && GenericHomework.Match(shortTitle) is { Success: true } homework)
        {
            // A notice that names one course inside another course's group is ambiguous; leave its title as written.
            if (Named(item.Value.Course) is { } named && Named(item.Value.GroupCourse) is { } group &&
                !named.Contains(group, StringComparison.Ordinal) && !group.Contains(named, StringComparison.Ordinal))
                return title;
            return Action(homework) + subject + "作业";
        }
        var practice = GenericPractice.Match(shortTitle);
        return practice.Success ? Action(practice) + subject + practice.Groups["work"].Value : title;
    }

    /// <summary>
    /// The course or platform an item belongs to: the one its notice names, otherwise the one its group
    /// is dedicated to. Both come from the extraction, which checks them against the notice text and the
    /// group's name; nothing here recognises particular courses.
    /// </summary>
    internal static string? Subject(AcademicItem item) => Named(item.Value.Course) ?? Named(item.Value.GroupCourse);

    internal static bool IsPlatformSubject(string subject) => subject.EndsWith("平台", StringComparison.Ordinal);

    private static string? Named(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Action(Match match) => match.Groups["action"].Value switch
    {
        "上交" or "交" => "提交",
        var action => action
    };
}
