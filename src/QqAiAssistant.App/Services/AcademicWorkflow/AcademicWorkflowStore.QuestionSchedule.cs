using System.Globalization;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    internal const string ScheduleHeading =
        "user_academic_schedule 是本机学业日程，供回答“我哪天有课、有哪些截止或安排”等问题。" +
        "timetable_courses 来自用户导入的教务课表，每行是一门课在一周中固定的一次上课，weeks 为教学周次，first_date/last_date 为首末日期；" +
        "academic_items 是本轮范围内待确认的通知或用户挂起的事项。status 为“已排入周历”才表示日程已安排；“待确认”或“已挂起·未排入周历”中的日期来自通知或草稿。" +
        "participation=有意报名 表示用户计划报名，提交、入选或出席情况需另行核实。" +
        "placement=personal 表示日期时刻是用户排入周历的时间，不能当作官方活动时间；community_lead=true 时原通知未经官方确认。" +
        "completed=true 表示用户已标为完成。日程是整理结果，不是 QQ 原文，不能给它附 [message_id] 引用；需要通知原话时仍以本轮原文为准。\n";

    /// <summary>
    /// The imported timetable and the schedule items of the question's groups, for ordinary questions.
    /// The timetable is summarized as weekly patterns, so a whole term fits; rows that do not fit are counted, not dropped silently.
    /// </summary>
    internal string? BuildQuestionSchedulePrompt(QueryScope scope, DateTimeOffset now, int maximumBytes,
        IReadOnlySet<string>? autoUnrelatedIds = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (maximumBytes <= 0) return null;
        AcademicTimetable[] timetables;
        AcademicItem[] items;
        lock (_sync)
        {
            timetables = _state.Timetables.ToArray();
            items = _state.Items.Where(item => item.Timetable is null &&
                    item.GetDisposition(autoUnrelatedIds?.Contains(item.Id) == true) is AcademicItemDisposition.Pending or AcademicItemDisposition.Held &&
                    item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review or AcademicItemStatus.Preview &&
                    // A merged title or detail may use any contributing group. Older chat imports
                    // can contain attachments or quoted cards without recording the original group.
                    (item.Sources.Count == 0 ? item.IsManual && !item.IsChatImported :
                        item.Sources.All(source => scope.GroupIds.Contains(source.GroupId))) &&
                    CandidateScheduleEvidence(item.Value).All(evidence => scope.GroupIds.Contains(evidence.Source.GroupId)))
                .Select(item => CopyItem(ScopeRegistrationEvidence(item, scope.GroupIds))).ToArray();
        }
        var today = DateOnly.FromDateTime(BeijingTime.Of(now).DateTime);
        var courses = TimetablePatterns(timetables, today).ToArray();
        // Upcoming first, then undated, then the most recent past ones: the rows a question most likely needs.
        var entries = items.SelectMany(item => item.GetCalendarItems()
            .Select(placed => (Item: item, CalendarItem: (AcademicItem?)placed))
            .DefaultIfEmpty((Item: item, CalendarItem: (AcademicItem?)null))).ToArray();
        var ordered = entries.Where(entry => (entry.CalendarItem ?? entry.Item).Value.Date >= today)
            .OrderBy(entry => (entry.CalendarItem ?? entry.Item).Value.Date?.DayNumber ?? int.MinValue)
            .ThenBy(entry => (entry.CalendarItem ?? entry.Item).Value.Time?.Ticks ?? long.MinValue)
            .Concat(entries.Where(entry => (entry.CalendarItem ?? entry.Item).Value.Date is null))
            .Concat(entries.Where(entry => (entry.CalendarItem ?? entry.Item).Value.Date < today)
                .OrderByDescending(entry => (entry.CalendarItem ?? entry.Item).Value.Date?.DayNumber ?? int.MinValue))
            .ToArray();
        if (courses.Length == 0 && ordered.Length == 0) return null;

        var result = new StringBuilder(ScheduleHeading)
            .Append("today_beijing=").Append(today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            .Append('（').Append(BeijingTime.Weekday(today.DayOfWeek)).Append("）\n");
        const string omittedFormat = "另有 {0} 行日程因本轮容量未放入，不能据此认为没有这些安排。\n";
        var reserve = Encoding.UTF8.GetByteCount(string.Format(CultureInfo.InvariantCulture, omittedFormat, 99999));
        var bytes = Encoding.UTF8.GetByteCount(result.ToString());
        if (bytes + reserve > maximumBytes) return null;
        var omitted = 0;
        void Append(object row)
        {
            var line = JsonSerializer.Serialize(row, JsonOptions) + "\n";
            var size = Encoding.UTF8.GetByteCount(line);
            if (bytes + size + reserve > maximumBytes) { omitted++; return; }
            result.Append(line);
            bytes += size;
        }
        foreach (var course in courses) Append(course);
        foreach (var (item, calendarItem) in ordered) Append(ScheduleRow(item, calendarItem, scope.GroupIds));
        if (omitted > 0) result.Append(string.Format(CultureInfo.InvariantCulture, omittedFormat, omitted));
        return result.ToString();
    }

    private static IEnumerable<object> TimetablePatterns(IReadOnlyList<AcademicTimetable> timetables, DateOnly today)
    {
        // The current term(s); when every term has ended, the latest one still answers "what did I take".
        var current = timetables.Where(table => table.Occurrences.Any(occurrence => occurrence.Date >= today.AddDays(-7))).ToArray();
        if (current.Length == 0 && timetables.Count > 0) current = [timetables.MaxBy(table => table.ImportedAtUtc)!];
        return current.SelectMany(table => table.Occurrences.GroupBy(occurrence => (occurrence.Course, occurrence.Teacher,
                occurrence.Location, occurrence.Date.DayOfWeek, occurrence.StartTime, occurrence.EndTime))
            .OrderBy(group => ((int)group.Key.DayOfWeek + 6) % 7).ThenBy(group => group.Key.StartTime)
            .Select(group => (object)new
            {
                kind = "timetable_course",
                term = table.TermName,
                course = group.Key.Course,
                teacher = group.Key.Teacher,
                weekday = BeijingTime.Weekday(group.Key.DayOfWeek),
                start = group.Key.StartTime.ToString("HH:mm", CultureInfo.InvariantCulture),
                end = group.Key.EndTime.ToString("HH:mm", CultureInfo.InvariantCulture),
                location = group.Key.Location,
                weeks = group.Select(occurrence => occurrence.TeachingWeek).OfType<int>().Distinct().Order().ToArray(),
                first_date = group.Min(occurrence => occurrence.Date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                last_date = group.Max(occurrence => occurrence.Date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            }));
    }

    private static object ScheduleRow(AcademicItem item, AcademicItem? placed, IReadOnlySet<string> scopeGroups)
    {
        var value = placed?.Value ?? item.Value;
        // Only a source inside the question's scope may be named: another group's name and time must not reach the model.
        var source = item.Sources.Where(entry => scopeGroups.Contains(entry.GroupId)).OrderByDescending(entry => entry.SentAtUtc).FirstOrDefault();
        return new
        {
            kind = value.Kind switch
            {
                AcademicItemKind.Task => "待办",
                AcademicItemKind.Notice => "通知",
                _ => "日程"
            },
            title = value.DisplayTitle ?? value.Title,
            status = placed is not null ? "已排入周历" : item.GetDisposition() == AcademicItemDisposition.Held ? "已挂起·未排入周历" : "待确认",
            placement = placed?.CalendarPlacement is { PreserveSourceTiming: false } ? "personal" : null,
            participation = item.Participation == AcademicParticipationDecision.Participating ? "有意报名" : null,
            community_lead = item.Sources.Count > 0 && item.Sources.All(entry => entry.IsCommunity) && !item.IsAdopted,
            completed = (placed ?? item).IsCompleted,
            course = value.Course ?? value.GroupCourse,
            date = value.Date is { } date
                ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "（" + BeijingTime.Weekday(date.DayOfWeek) + "）" : null,
            date_options = value.DateOptions is { IsDefaultOrEmpty: false } options
                ? options.Select(option => option.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray() : null,
            time = AcademicClockTime.Format(value.Time),
            end_time = AcademicClockTime.Format(value.EndTime),
            time_wording = value.ScheduleWording,
            location = value.Location,
            details = value.Details,
            source = source is null ? (item.IsManual ? "用户手动添加" : null)
                : source.GroupName + " · " + BeijingTime.DateTimeWithWeekday(source.SentAtUtc)
        };
    }
}
