using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicDrawerLayoutTests
{
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly XNamespace Presentation = "clr-namespace:QqAiAssistant.App.Presentation";

    [Fact]
    public void SubjectEvidenceSurvivesReloadAndOpensItsSourceWhenTimeIsUnknown()
    {
        var now = DateTimeOffset.UnixEpoch.AddDays(10);
        var reminder = new AcademicSource("reminder", "group", "通知群", now);
        var announcement = reminder with { MessageId = "announcement", SentAtUtc = now.AddDays(-1) };
        var value = new AcademicCandidate("来参加讲座", AcademicItemKind.Event, "请参加讲座。")
        {
            SubjectEvidence = new(announcement, "流体力学专题讲座")
        };
        var item = new AcademicItem("event", value, AcademicItemStatus.Review, [reminder]);
        var saved = System.Text.Json.JsonSerializer.Serialize(item);
        var reopened = System.Text.Json.JsonSerializer.Deserialize<AcademicItem>(saved)!;
        var row = new AcademicDrawer.AcademicDrawerRow(reopened, null);
        Assert.False(row.HasScheduleEvidence);
        Assert.Contains(value.Evidence, row.Evidence);
        Assert.Contains(value.SubjectEvidence.Quote, row.Evidence);
        Assert.Equal(announcement, Assert.Single(row.Sources, source => source.IsSubjectEvidence).Source);
        Assert.Equal("通知群", row.CardSourceShort);
        var course = new AcademicDrawer.AcademicDrawerRow(reopened with { Value = reopened.Value with { Course = "流体力学" } }, null);
        Assert.Empty(course.CardContextPills);
        Assert.True(course.HasRelatedEvidence);
        var originals = Assert.IsType<AcademicEvidenceBadgeEntry>(course.RelatedEvidenceBadge);
        Assert.Contains(originals.Excerpts, excerpt =>
            excerpt.Source == announcement && excerpt.Quote == value.SubjectEvidence.Quote);
        var same = new AcademicDrawer.AcademicDrawerRow(item with { Value = value with
            { ScheduleEvidence = value.SubjectEvidence } }, null);
        Assert.True(same.HasScheduleEvidence);
        Assert.Equal(value.Evidence, same.Evidence);
        Assert.DoesNotContain(same.Sources, source => source.IsSubjectEvidence);
        var legacy = new AcademicDrawer.AcademicDrawerRow(item with { Value = value with { SubjectEvidence = null } }, null);
        Assert.Equal(value.Evidence, legacy.Evidence);
        Assert.Single(legacy.Sources);
    }

    [Fact]
    public void WeekDetailsBeginsAtTheClickedCardAndUsesACenteredFallback()
    {
        var target = new Rect(320, 120, 480, 300);
        var source = new Rect(680, 28, 120, 60);
        Assert.Equal((0.25, 0.2, 360d, -92d), AcademicDrawer.WeekDetailsStartTransform(source, target));
        var tall = new Rect(900, 52, 24, 395);
        var transform = AcademicDrawer.WeekDetailsStartTransform(tall, target);
        Assert.Equal(tall.Size.Width, transform.ScaleX * target.Width, precision: 8);
        Assert.Equal(tall.Size.Height, transform.ScaleY * target.Height, precision: 8);
        Assert.NotEqual(transform.ScaleX, transform.ScaleY);
        var fallback = AcademicDrawer.WeekDetailsStartTransform(null, target);
        Assert.Equal(0.94, fallback.ScaleX);
        Assert.Equal(target.Width * 0.03, fallback.X);
        Assert.Equal(target.Height * 0.03, fallback.Y);
    }

    [Fact]
    public void Academic_drawer_lifts_off_from_the_preview_and_overshoots_before_settling()
    {
        var preview = new Rect(790, 125, 110, 440);
        var workspace = new Rect(0, 0, 900, 700);
        var frames = MainWindow.AcademicDrawerPop(preview, workspace).KeyFrames;
        Assert.Equal(preview, frames[0].Value);
        Assert.True(frames[1].Value.Top < preview.Top);
        Assert.True(frames[1].Value.Width > preview.Width);
        Assert.True(frames[2].KeyTime.TimeSpan - frames[1].KeyTime.TimeSpan >= TimeSpan.FromMilliseconds(300));
        Assert.Contains(frames.Cast<RectKeyFrame>(),
            frame => frame.Value.Width > workspace.Width && frame.Value.Height > workspace.Height);
        Assert.Equal(workspace, frames[frames.Count - 1].Value);
    }

    [Fact]
    public void Expanded_checklist_reaches_every_workspace_edge_except_its_inner_corner()
    {
        var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AcademicDrawer.layout.xaml"));
        var frame = layout.Descendants(Ui + "Border").Single(border =>
            (string?)border.Attribute(Xaml + "Name") == "ChecklistFrame");
        Assert.Equal("{StaticResource AcademicGoldPaper}", (string?)frame.Attribute("Background"));
        Assert.Null(frame.Attribute("BorderThickness"));
        Assert.Null(frame.Attribute("CornerRadius"));
        Assert.Null(frame.Attribute("Margin"));
        Assert.Null(frame.Parent!.Attribute("Margin"));
        Assert.Contains(frame.Descendants(Ui + "Button"), button =>
            (string?)button.Attribute("Click") == "CloseDrawer_OnClick");

        var clip = MainWindow.CreateAcademicWorkspaceClip(new Size(900, 700));
        Assert.Equal(new Rect(0, 0, 900, 700), clip.Bounds);
        Assert.False(clip.FillContains(new Point(1, 1)));
        Assert.True(clip.FillContains(new Point(17, 1)));
        Assert.True(clip.FillContains(new Point(899, 1)));
        Assert.True(clip.FillContains(new Point(1, 699)));
        Assert.True(clip.FillContains(new Point(899, 699)));
    }

    [Fact]
    public void Future_schedule_keeps_date_only_and_ongoing_events_but_excludes_elapsed_deadlines()
    {
        var today = new DateOnly(2026, 11, 8);
        var now = new TimeOnly(15, 0);
        var eventToday = new AcademicCandidate("讲座", AcademicItemKind.Event, "讲座", Date: today);
        Assert.False(AcademicDrawer.IsPastSchedule(eventToday, today, now));
        Assert.False(AcademicDrawer.IsPastSchedule(eventToday with { Time = new(14, 0), EndTime = new(16, 0) }, today, now));
        Assert.True(AcademicDrawer.IsPastSchedule(eventToday with { Time = new(14, 0), EndTime = new(15, 0) }, today, now));
        Assert.True(AcademicDrawer.IsPastSchedule(eventToday with { Time = now }, today, now));
        Assert.True(AcademicDrawer.IsPastSchedule(eventToday with { Kind = AcademicItemKind.Task, Time = new(14, 0) }, today, now));
        Assert.True(AcademicDrawer.IsPastSchedule(eventToday with { Date = today.AddDays(-1) }, today, now));
    }

    [Fact]
    public void Unrepresentable_range_stays_in_review_until_its_verified_end_and_never_enters_week_grid()
    {
        var today = new DateOnly(2026, 11, 14);
        var range = new AcademicUnrepresentableRange(new DateTimeOffset(2026, 11, 13, 16, 30, 0, TimeSpan.Zero));
        var value = new AcademicCandidate("观测活动", AcademicItemKind.Event, "11月13日23:30至次日00:30", NeedsReview: true)
        {
            UnrepresentableRange = range
        };
        var item = new AcademicItem("range", value, AcademicItemStatus.Review, []);
        var preview = item with { Status = AcademicItemStatus.Preview };
        var accepted = item with { Value = value.ClearReview(), Status = AcademicItemStatus.Active };
        var inProgress = new TimeOnly(0, 29);
        var finished = new TimeOnly(0, 30);

        Assert.Single(AcademicDrawer.InConfirmationOrder([item], today, inProgress));
        Assert.Empty(AcademicDrawer.InConfirmationOrder([item], today, finished));
        Assert.True(AcademicDrawer.IsCurrentPreviewItem(preview, today, inProgress));
        Assert.False(AcademicDrawer.IsCurrentPreviewItem(preview, today, finished));
        Assert.Empty(AcademicDrawer.WeekCalendarItems([item, accepted], today.AddDays(-6), today, today, inProgress));
        Assert.True(AcademicDrawer.IsPastSchedule(accepted.Value, today, finished));
        Assert.False(AcademicDrawer.IsPastSchedule(value with { UnrepresentableRange = new(null) }, today.AddDays(1), finished));
    }

    [Fact]
    public void Timeline_hides_regular_classes_but_keeps_special_notices_and_user_entries()
    {
        var today = new DateOnly(2026, 11, 8);
        var value = new AcademicCandidate("线性代数正常上课", AcademicItemKind.Event, "本周照常上课", Course: "线性代数", Date: today);
        var source = new AcademicSource("notice", "course", "线性代数群", DateTimeOffset.UnixEpoch);
        var item = new AcademicItem("item", value, AcademicItemStatus.Active, [source]);
        Assert.True(AcademicDrawer.IsRoutineClass(item));
        Assert.True(AcademicDrawer.IsRoutineClass(item with
        {
            Timetable = new("term", "学期", "https://example.test", DateTimeOffset.UnixEpoch,
                new("线性代数", today, new(10, 0), new(11, 0)))
        }));
        Assert.False(AcademicDrawer.IsRoutineClass(item with { IsManual = true }));
        Assert.False(AcademicDrawer.IsRoutineClass(item with { Status = AcademicItemStatus.Review }));
        Assert.False(AcademicDrawer.IsRoutineClass(item with { Value = value with { Date = null } }));
        Assert.False(AcademicDrawer.IsRoutineClass(item with { Value = value with { Kind = AcademicItemKind.Task } }));
        Assert.False(AcademicDrawer.IsRoutineClass(item with { Value = value with { Change = AcademicChange.Update } }));
        Assert.False(AcademicDrawer.IsRoutineClass(item with { Value = value with { Change = AcademicChange.Cancel } }));
        Assert.False(AcademicDrawer.IsRoutineClass(item with { Value = value with { Title = "线性代数补课" } }));
        Assert.False(AcademicDrawer.IsRoutineClass(item with { Value = value with { Evidence = "本周照常上课，课后考试。" } }));
    }

    [Fact]
    public void TimelineGroupsOnlyByConfirmationAndKeepsTheScheduleOrderInsideEachGroup()
    {
        var today = new DateOnly(2026, 11, 8);
        var now = new TimeOnly(15, 0);
        var pendingDated = Item("pending-dated", AcademicItemStatus.Review, today.AddDays(1));
        var pendingUndated = Item("pending-undated", AcademicItemStatus.Review, null);
        var confirmedDated = Item("confirmed-dated", AcademicItemStatus.Active, today.AddDays(2));
        var confirmedLater = Item("confirmed-later", AcademicItemStatus.Active, today.AddDays(9));
        var confirmedUndated = Item("confirmed-undated", AcademicItemStatus.Active, null);
        var confirmedPast = Item("confirmed-past", AcademicItemStatus.Active, today.AddDays(-1)) with { IsCompleted = true };
        var pendingPast = Item("pending-past", AcademicItemStatus.Review, today) with
        {
            Value = new("过期的待办", AcademicItemKind.Task, "今天 14:00 截止", Date: today, Time: new(14, 0))
        };
        var items = new[] { confirmedPast, pendingPast, pendingDated, confirmedUndated,
            confirmedLater, pendingUndated, confirmedDated };

        var rows = AcademicDrawer.InConfirmationOrder(items, today, now).ToArray();

        Assert.Equal(new[] { pendingUndated, pendingDated, confirmedDated, confirmedLater, confirmedUndated },
            rows.Select(row => row.Item));
        Assert.Equal(new string?[] { "待确认", null, "已确定", null, null }, rows.Select(row => row.Heading));
        var fromCalendar = AcademicDrawer.InConfirmationOrder(items, today, now, confirmedPast.Id).Select(row => row.Item);
        Assert.DoesNotContain(confirmedPast, fromCalendar);
        Assert.DoesNotContain(pendingPast, fromCalendar);

        static AcademicItem Item(string id, AcademicItemStatus status, DateOnly? date) =>
            new(id, new("测试事项", AcademicItemKind.Task, "测试原文", Date: date), status, []);
    }

    [Fact]
    public void CurrentPreviewKeepsAnUndatedItemAndUsesTheLastPossibleDate()
    {
        var today = new DateOnly(2026, 11, 8);
        var now = new TimeOnly(23, 59);
        var item = new AcademicItem("preview", new("志愿活动", AcademicItemKind.Event, "测试原文", NeedsReview: true),
            AcademicItemStatus.Preview, []);

        Assert.True(AcademicDrawer.IsCurrentPreviewItem(item, today, now));
        Assert.True(AcademicDrawer.IsCurrentPreviewItem(item with
        {
            Value = item.Value with { DateOptions = [today.AddDays(-2), today] }
        }, today, now));
        Assert.True(AcademicDrawer.IsCurrentPreviewItem(item with
        {
            Value = item.Value with { DateOptions = [today.AddDays(-2), today.AddDays(1)] }
        }, today, now));
        Assert.False(AcademicDrawer.IsCurrentPreviewItem(item with
        {
            Value = item.Value with { DateOptions = [today.AddDays(-2), today.AddDays(-1)] }
        }, today, now));
    }

    [Theory]
    [InlineData(AcademicReviewReasonOrigin.Model, "通知没有明确适用班级。", null, "模型判断 · 通知没有明确适用班级。")]
    [InlineData(AcademicReviewReasonOrigin.Rule, "原文没有写明日程日期。", null, "系统核对 · 原文没有写明日程日期。")]
    [InlineData(AcademicReviewReasonOrigin.Rule, "模型给出的日期无法核实。", "两组分别有自己的场次。", "模型判断 · 两组分别有自己的场次。")]
    [InlineData(AcademicReviewReasonOrigin.Rule, "独立复核认为与原文不符：通知只写了报名日期。", null, "模型复核 · 通知只写了报名日期。")]
    [InlineData(null, null, null, "待确认原因 · 这条记录未保存具体原因。")]
    public void PendingReasonDistinguishesModelJudgmentFromSystemChecks(AcademicReviewReasonOrigin? origin,
        string? reason, string? modelReason, string expected)
    {
        var item = new AcademicItem("pending", new("活动", AcademicItemKind.Event, "测试原文", NeedsReview: true)
        {
            ReviewReason = reason, ReviewReasonOrigin = origin, PendingModelReason = modelReason
        }, AcademicItemStatus.Review, []);

        Assert.Equal(expected, AcademicDrawer.ReviewReasonText(item));
        Assert.Equal(expected, AcademicDrawer.ReviewReasonText(item with { Status = AcademicItemStatus.Preview }));
        Assert.Null(AcademicDrawer.ReviewReasonText(item with { Status = AcademicItemStatus.Active }));
    }

    [Theory]
    [InlineData(2026, 11, 8, 2026, 11, 2)]
    [InlineData(2026, 11, 9, 2026, 11, 9)]
    [InlineData(2027, 1, 1, 2026, 12, 28)]
    public void Calendar_weeks_start_on_monday(int year, int month, int day, int expectedYear, int expectedMonth, int expectedDay)
    {
        Assert.Equal(new DateOnly(expectedYear, expectedMonth, expectedDay), AcademicDrawer.StartOfWeek(new(year, month, day)));
    }

    [Fact]
    public void WeekCalendarPlacesCurrentGroundedSingleDates()
    {
        var monday = new DateOnly(2026, 11, 9);
        var date = monday.AddDays(2);
        var plain = new AcademicCandidate("普通事项", AcademicItemKind.Event, "普通事项", Date: date);
        var untimed = Item("untimed", plain);
        var scheduled = Item("precise", plain with { Time = new(14, 0), NeedsReview = true }, AcademicItemStatus.Review);
        var deadline = Item("day-cutoff", plain with { Kind = AcademicItemKind.Task, DateRole = AcademicDateRole.Deadline });
        var dayPart = Item("fuzzy", plain with { ScheduleWording = "中午" });
        var relative = Item("relative", plain with
        { Kind = AcademicItemKind.Task, DateRole = AcademicDateRole.Deadline, ScheduleWording = "明天中午前" });
        var ambiguous = Item("ambiguous", plain with { Date = null, DateOptions = [date, date.AddDays(1)] });
        var undated = Item("no-date", plain with { Date = null, ScheduleWording = "中午" });
        var pendingDeadline = Item("unverified-cutoff", plain with { DateRole = AcademicDateRole.PublishedDeadlinePending });
        var dismissed = Item("dismissed", scheduled.Value, AcademicItemStatus.Dismissed);
        var cancelled = Item("cancelled", scheduled.Value, AcademicItemStatus.Cancelled);
        var completed = Item("completed", scheduled.Value) with { IsCompleted = true };
        var items = new[] { untimed, scheduled, deadline, dayPart, relative, ambiguous, undated, pendingDeadline,
            dismissed, cancelled, completed };

        Assert.Equal(new[] { untimed, scheduled, deadline, dayPart, relative },
            AcademicDrawer.WeekCalendarItems(items, monday, monday.AddDays(6), date, new(13, 0)));
        Assert.True(AcademicDrawer.IsPastSchedule(scheduled.Value, monday.AddDays(7), new(8, 0)));
        Assert.DoesNotContain(scheduled, AcademicDrawer.InConfirmationOrder(items, monday.AddDays(7), new(8, 0)).Select(row => row.Item));
        Assert.Empty(AcademicDrawer.WeekCalendarItems(items, monday, monday.AddDays(6), monday.AddDays(7), new(8, 0)));
        // The drawer's week view keeps the week's past and completed items (dimmed); ignored, cancelled
        // and not-projectable items stay out exactly as before.
        var pastWeek = AcademicDrawer.WeekCalendarItems(items, monday, monday.AddDays(6), monday.AddDays(7), new(8, 0),
            includePast: true).ToArray();
        Assert.Equal(new[] { untimed, scheduled, deadline, dayPart, relative, completed }, pastWeek);
        Assert.All(pastWeek, item => Assert.True(AcademicDrawer.IsPastWeekItem(item, monday.AddDays(7), new(8, 0))));
        Assert.True(AcademicDrawer.IsPastWeekItem(completed, date, new(13, 0)));
        Assert.False(AcademicDrawer.IsPastWeekItem(scheduled, date, new(13, 0)));
        Assert.Equal("当日截止", AcademicDrawer.ScheduleTimeLabel(deadline.Value));
        Assert.Equal("中午", AcademicDrawer.ScheduleTimeLabel(dayPart.Value));
        Assert.Equal("明天中午前", AcademicDrawer.ScheduleTimeLabel(relative.Value));
        var dayBoundary = relative.Value with { ScheduleWording = "今天前" };
        Assert.Equal("今天前", AcademicDrawer.ScheduleTimeLabel(dayBoundary));
        Assert.False(AcademicDrawer.IsPastSchedule(dayBoundary, date.AddDays(-1), new(23, 59)));
        Assert.True(AcademicDrawer.IsPastSchedule(dayBoundary, date, new(0, 0)));
        Assert.True(AcademicDrawer.IsPastSchedule(relative.Value with { ScheduleWording = "明天以前" }, date, new(0, 0)));
        Assert.True(AcademicDrawer.IsPastSchedule(relative.Value with { ScheduleWording = "11月11日前" }, date, new(0, 0)));
        Assert.False(AcademicDrawer.IsPastSchedule(relative.Value, date, new(23, 59)));
        Assert.False(AcademicDrawer.IsPastSchedule(relative.Value with { ScheduleWording = "今天结束前" }, date, new(23, 59)));
        Assert.True(AcademicDrawer.IsPastSchedule(relative.Value, date.AddDays(1), new(0, 0)));

        static AcademicItem Item(string id, AcademicCandidate candidate, AcademicItemStatus status = AcademicItemStatus.Active) =>
            new(id, candidate, status, []);
    }

    [Fact]
    public void TaskTimeWindowShowsBothBoundsAndRemainsCurrentThroughItsEnd()
    {
        var day = new DateOnly(2026, 11, 11);
        var candidate = new AcademicCandidate("提交承诺书", AcademicItemKind.Task, "12:45–13:15", Date: day,
            Time: new(12, 45), EndTime: new(13, 15), DateRole: AcademicDateRole.Deadline);

        Assert.Equal("办理时段 12:45–13:15", AcademicDrawer.ScheduleTimeLabel(candidate));
        Assert.False(AcademicDrawer.IsPastSchedule(candidate, day, new(13, 0)));
        Assert.True(AcademicDrawer.IsPastSchedule(candidate, day, new(13, 16)));
    }

    [Theory]
    [InlineData("讲座11月11日举行。\n时间：暂定9:00", null, false)]
    [InlineData("讲座暂定11月11日9:00举行。", null, false)]
    [InlineData("讲座11月11日9:00（暂定）举行。", null, false)]
    [InlineData("讲座11月11日举行。", "时间暂定为9:00。", false)]
    [InlineData("讲座11月11日9:00开始，地点暂定。", null, true)]
    [InlineData("地点暂定为教102，讲座11月11日9:00开始。", null, true)]
    [InlineData("讲座11月11日9:00开始，参加人员待确认。", null, true)]
    public void WeekCalendarOnlyExcludesUncertaintyAboutTheScheduleItself(string evidence, string? linked, bool visible)
    {
        var day = new DateOnly(2026, 11, 11);
        var source = new AcademicSource("linked", "group", "测试群", DateTimeOffset.UnixEpoch);
        var candidate = new AcademicCandidate("讲座", AcademicItemKind.Event, evidence, Date: day,
            Time: new(9, 0), NeedsReview: true, ScheduleEvidence: linked is null ? null : new(source, linked));
        var item = new AcademicItem("lecture", candidate, AcademicItemStatus.Review, []);

        Assert.Equal(visible, AcademicDrawer.WeekCalendarItems([item], day, day, day, new(8, 0)).Any());
    }

    [Theory]
    [InlineData("00010011A", "微积分Ⅰ（第一层次）（健雄2班）", 0xEBF1FF)]
    [InlineData("00030250", "智能程序设计（C语言）02班", 0xFFFFDB)]
    [InlineData("00010011C", "线性代数", 0xFFF3DD)]
    [InlineData("90311101", "信息科学中的物理学（上）02班", 0xECFAE0)]
    [InlineData("00020032A", "基础学术英语-听说32班", 0xF8EDFE)]
    [InlineData("00020022A", "基础学术英语-读写53班", 0xFFE5E4)]
    [InlineData("00040050A", "鼓楼排球初级14", 0xFFEBF4)]
    [InlineData("00040050A", "排球初级", 0xFFEBF4)]
    [InlineData("00399190", "“科学之光”——认识与战胜疾病", 0xDAFAF5)]
    [InlineData("00600010", "人工智能通识与应用27班", 0xFFEBE0)]
    [InlineData("17010960", "追梦大气未解之谜01班", 0xFFF8DB)]
    public void WeeklyCourseColorMatchesMobileTimetableWithoutRecoloringNotices(string courseCode, string title, int rgb)
    {
        var day = new DateOnly(2026, 11, 11);
        var occurrence = new AcademicCourseOccurrence(title, day, new(8, 0), new(9, 50), CourseCode: courseCode);
        var origin = new AcademicCourseOrigin("term", "学期", "https://example.test", DateTimeOffset.UnixEpoch, occurrence);
        var item = new AcademicItem("item", new(title, AcademicItemKind.Event, "", Course: title),
            AcademicItemStatus.Active, [], Timetable: origin);

        var brush = Assert.IsType<SolidColorBrush>(AcademicDrawer.WeekCourseBackground(item));
        Assert.Equal(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb), brush.Color);
        Assert.Same(brush, AcademicDrawer.WeekCourseBackground(item with
        {
            Timetable = origin with { Occurrence = occurrence with { CourseCode = null, Date = day.AddDays(7) } }
        }));
        Assert.Null(AcademicDrawer.WeekCourseBackground(item with { Timetable = null }));
    }

    [Fact]
    public void Agenda_exposes_the_pending_timeline_held_tray_and_seven_day_calendar()
    {
        var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AcademicDrawer.layout.xaml"));
        var names = layout.Descendants().Select(element => (string?)element.Attribute(Xaml + "Name")).ToArray();
        Assert.Contains("TimelineViewButton", names);
        Assert.Contains("WeeklyViewButton", names);
        Assert.Contains("AllAgendaTab", names);
        Assert.Contains("ReviewCount", names);
        Assert.Contains("PreviewTab", names);
        Assert.DoesNotContain("UpcomingTab", names);
        Assert.DoesNotContain("ReviewTab", names);
        Assert.DoesNotContain("TasksTab", names);
        Assert.DoesNotContain("CalendarTab", names);
        var week = Assert.Single(layout.Descendants(Ui + "ScrollViewer"), element =>
            (string?)element.Attribute(Xaml + "Name") == "WeekCalendar");
        Assert.Equal("Disabled", (string?)week.Attribute("HorizontalScrollBarVisibility"));
        var weekGrid = Assert.Single(week.Elements(Ui + "Grid"));
        Assert.Null(weekGrid.Attribute("Width"));
        Assert.Null(weekGrid.Attribute("MinWidth"));
        var weekColumns = Assert.Single(weekGrid.Elements(Ui + "Grid.ColumnDefinitions")).Elements(Ui + "ColumnDefinition").ToArray();
        Assert.Equal(new[] { "44", "*" }, weekColumns.Select(column => (string?)column.Attribute("Width")));
        var days = Assert.Single(week.Descendants(Ui + "ItemsControl"), element =>
            (string?)element.Attribute(Xaml + "Name") == "WeekDays");
        Assert.Equal("{StaticResource WeekDayColumns}", (string?)days.Attribute("ItemsPanel"));
        var columns = Assert.Single(layout.Descendants(Ui + "ItemsPanelTemplate"), element =>
            (string?)element.Attribute(Xaml + "Key") == "WeekDayColumns");
        Assert.Equal("7", (string?)Assert.Single(columns.Descendants(Ui + "UniformGrid")).Attribute("Columns"));
        Assert.Contains(week.Descendants(Ui + "Button"), button => (string?)button.Attribute("Click") == "WeekItemDetails_OnClick");
        Assert.Contains(week.Descendants(Ui + "Setter"), setter => (string?)setter.Attribute("Property") == "Background" &&
            (string?)setter.Attribute("Value") == "{Binding Row.WeekBackground}");
        Assert.Contains(week.Descendants(Ui + "Setter"), setter => (string?)setter.Attribute("Property") == "BorderBrush" &&
            (string?)setter.Attribute("Value") == "{Binding Row.WeekAccent}");
        Assert.Empty(week.Descendants(Ui + "Expander"));
        var weekBody = Assert.Single(week.Descendants(Ui + "Grid"), element =>
            (string?)element.Attribute(Xaml + "Name") == "WeekCalendarBody");
        Assert.Equal("True", (string?)weekBody.Attribute("AllowDrop"));
        Assert.Equal("HeldWeek_OnPreviewDrop", (string?)weekBody.Attribute("PreviewDrop"));
        var navigation = Assert.Single(layout.Descendants(Ui + "Grid"), element =>
            (string?)element.Attribute(Xaml + "Name") == "AcademicSidebarVisual");
        var weekNavigation = Assert.Single(layout.Descendants(Ui + "Border"), element =>
            (string?)element.Attribute(Xaml + "Name") == "WeekNavigation");
        Assert.DoesNotContain(weekNavigation.Descendants(Ui + "ItemsControl"), element =>
            (string?)element.Attribute(Xaml + "Name") == "HeldWeekTray");
        var heldScroll = Assert.Single(navigation.Descendants(Ui + "ScrollViewer"), element =>
            (string?)element.Attribute(Xaml + "Name") == "HeldWeekScroll");
        Assert.Equal("Auto", (string?)heldScroll.Attribute("VerticalScrollBarVisibility"));
        Assert.Equal("Disabled", (string?)heldScroll.Attribute("HorizontalScrollBarVisibility"));
        var heldTray = Assert.Single(navigation.Descendants(Ui + "ItemsControl"), element =>
            (string?)element.Attribute(Xaml + "Name") == "HeldWeekTray");
        var heldPanel = Assert.Single(heldTray.Descendants(Ui + "StackPanel"), element =>
            element.Attribute("Orientation") is not null);
        Assert.Equal("Vertical", (string?)heldPanel.Attribute("Orientation"));
        var heldTrayItem = Assert.Single(heldTray.Descendants(Ui + "Button"));
        Assert.Equal("HeldWeekItem_OnPreviewMouseLeftButtonDown", (string?)heldTrayItem.Attribute("PreviewMouseLeftButtonDown"));
        Assert.Equal("HeldWeekItem_OnPreviewMouseMove", (string?)heldTrayItem.Attribute("PreviewMouseMove"));
        Assert.Equal("HeldWeekItem_OnClick", (string?)heldTrayItem.Attribute("Click"));
        var details = Assert.Single(layout.Descendants(Ui + "StackPanel"), element =>
            (string?)element.Attribute(Xaml + "Name") == "WeekDetailsForm");
        Assert.Contains(details.Descendants(Ui + "Button"), button => (string?)button.Attribute("Click") == "PlaceHeldWeekFromDetails_OnClick");
        Assert.Contains(details.Descendants(Ui + "Button"), button => (string?)button.Attribute("Click") == "CompleteItem_OnClick");
        var detailsFolderActions = details.Descendants(Ui + "Button")
            .Where(button => (string?)button.Attribute("Click") == "ItemDisposition_OnClick");
        Assert.Equal(new (string?, string?)[] { ("Read", "移至已读"), ("Pending", "移回待确认") },
            detailsFolderActions.Select(button => ((string?)button.Attribute("Tag"), (string?)button.Attribute("Content"))));
        var timeline = Assert.Single(layout.Descendants(Ui + "ListBox"), element =>
            (string?)element.Attribute(Xaml + "Name") == "ItemList");
        var card = Assert.Single(timeline.Descendants(Ui + "DataTemplate"), element =>
            (string?)element.Attribute(Xaml + "Key") == "ChecklistItemTemplate");
        var context = Assert.Single(card.Descendants(Ui + "ItemsControl"), element =>
            (string?)element.Attribute("ItemsSource") == "{Binding CardContextPills}");
        Assert.Contains(context.Descendants(Ui + "TextBlock"), element => (string?)element.Attribute("Text") == "{Binding Text}");
        Assert.Contains(card.Descendants(Ui + "TextBlock"), element => (string?)element.Attribute("Text") == "{Binding CardSourceShort}");
        var divider = Assert.Single(card.Descendants(Presentation + "AcademicSlantedDivider"));
        Assert.Equal("Stretch", (string?)divider.Attribute("VerticalAlignment"));
        Assert.Equal("True", (string?)divider.Attribute("FadeEnds"));
        var dividerColumn = Assert.Single(divider.Parent!.Elements(Ui + "Grid.ColumnDefinitions")).Elements().ElementAt(3);
        Assert.Equal("17", (string?)dividerColumn.Attribute("Width"));
        Assert.Equal("3", (string?)divider.Attribute("Grid.Column"));
        var summary = Assert.Single(card.Descendants(Ui + "TextBlock"), element =>
            (string?)element.Attribute(Presentation + "LinkText.Text") == "{Binding CardDetails}");
        Assert.Equal("{Binding CardDetailsMaxHeight}", (string?)summary.Attribute("MaxHeight"));
        Assert.Contains(summary.Parent!.Elements(Ui + "ToggleButton"), button =>
            (string?)button.Attribute("IsChecked") == "{Binding IsDetailsTextExpanded, Mode=TwoWay}");
        Assert.DoesNotContain(card.Descendants().Attributes(), attribute =>
            attribute.Value is "{Binding LayeredCardKeyPoints}" or "{Binding LatestVersionSummary}");
        var history = Assert.Single(card.Descendants(Presentation + "AcademicCardUpdateHistory"));
        var clip = Assert.Single(history.Ancestors(Presentation + "AcademicRoundedClipHost"));
        var historyRow = Assert.IsType<XElement>(history.Parent);
        Assert.Equal("{StaticResource AcademicCardBottomBars}", (string?)historyRow.Attribute("Style"));
        Assert.Equal("0", (string?)historyRow.Attribute("Margin"));
        Assert.Same(historyRow.Parent, Assert.Single(clip.Descendants(Presentation + "AcademicCardHaloSurface")).Parent);
        Assert.DoesNotContain(layout.Descendants(Ui + "Button"), button => (string?)button.Attribute("Content") == "关联卡片");
        var linkedButton = Assert.Single(layout.Descendants(Ui + "DataTemplate"), template =>
            (string?)template.Attribute(Xaml + "Key") == "AcademicRelatedItemButtonTemplate");
        Assert.Equal("OpenLinkedItem_OnClick", (string?)Assert.Single(linkedButton.Elements(Ui + "Button")).Attribute("Click"));
        Assert.DoesNotContain(layout.Descendants(Ui + "Button"), button => (string?)button.Attribute("Content") == "查看整件事");
        Assert.DoesNotContain(layout.Descendants(), element => (string?)element.Attribute(Xaml + "Name") == "ActivityThreadPage");
        Assert.Contains(layout.Descendants(Ui + "Button"), button => (string?)button.Attribute("Click") == "AcademicSettings_OnClick");
    }

    [Fact]
    public void Academic_navigation_keeps_unrelated_notices_and_clarifications_without_duplicate_memory_entries()
    {
        var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AcademicDrawer.layout.xaml"));
        var sidebarRoot = Assert.Single(layout.Descendants(Ui + "Grid"), element =>
            (string?)element.Attribute(Xaml + "Name") == "AcademicSidebarVisual");
        Assert.Equal("学业日程", (string?)sidebarRoot.Elements(Ui + "TextBlock").Single().Attribute("Text"));
        var navigation = Assert.Single(sidebarRoot.Descendants(Ui + "ScrollViewer"), element =>
            (string?)element.Attribute(Xaml + "Name") == "AcademicSidebarNavScroll");
        Assert.DoesNotContain(navigation.Descendants(Ui + "ToggleButton"), element =>
            (string?)element.Attribute("Content") is "个人资料与背景" or "群聊背景");
        Assert.DoesNotContain(navigation.Descendants(Ui + "ToggleButton"), element =>
            (string?)element.Attribute(Xaml + "Name") == "ClarificationsTab");
        Assert.Contains(navigation.Descendants(Ui + "ToggleButton"), element =>
            (string?)element.Attribute(Xaml + "Name") == "HeldTab");
        Assert.Contains(navigation.Descendants(Ui + "ToggleButton"), element =>
            (string?)element.Attribute(Xaml + "Name") == "ReadTab");
        var unrelated = Assert.Single(navigation.Descendants(Ui + "ToggleButton"), element =>
            (string?)element.Attribute("Click") == "UnrelatedTab_OnClick");
        Assert.All(navigation.Descendants(Ui + "ToggleButton"), tab =>
            Assert.False(string.IsNullOrWhiteSpace((string?)tab.Attribute("Tag"))));
        Assert.DoesNotContain(navigation.Descendants(Ui + "TextBlock"), element => (string?)element.Attribute("Text") == "时间范围");
        Assert.DoesNotContain(navigation.Descendants(Ui + "StackPanel"), element =>
            (string?)element.Attribute(Xaml + "Name") == "CardMigrationPanel");
        Assert.Empty(navigation.Descendants(Ui + "Button"));
        var sidebar = Assert.Single(navigation.Elements(Ui + "StackPanel"));
        var glance = Assert.Single(sidebar.Elements(Ui + "StackPanel"), panel =>
            panel.Elements(Presentation + "AcademicFlipClock").Any(clock =>
                (string?)clock.Attribute(Xaml + "Name") == "SidebarFlipClock"));
        Assert.Equal("WorkflowStatus", (string?)glance.ElementsAfterSelf().First().Attribute(Xaml + "Name"));
        Assert.Collection(glance.Elements(),
            clock => Assert.Equal("AcademicFlipClock", clock.Name.LocalName),
            weather => Assert.Equal("AcademicWeatherCard", weather.Name.LocalName));
        Assert.DoesNotContain(layout.Descendants().Attributes(), attribute =>
            attribute.Value.Contains("北京时间", StringComparison.Ordinal));
        Assert.Contains(unrelated.Descendants(Ui + "TextBlock"), element =>
            (string?)element.Attribute(Xaml + "Name") == "UnrelatedCount");
        var profile = Assert.Single(layout.Descendants(Ui + "ScrollViewer"), element =>
            (string?)element.Attribute(Xaml + "Name") == "ProfilePage");
        Assert.Contains(profile.Descendants(Ui + "Button"), button => (string?)button.Attribute("Click") == "SaveProfile_OnClick");
        Assert.Contains(profile.Descendants(Ui + "Button"), button => (string?)button.Attribute("Click") == "DiscoverProfile_OnClick");
        var timeline = Assert.Single(layout.Descendants(Ui + "ListBox"), element =>
            (string?)element.Attribute(Xaml + "Name") == "ItemList");
        Assert.Contains(timeline.Descendants(Ui + "TextBlock"), element => (string?)element.Attribute("Text") == "{Binding UnrelatedReason}");
        var folderActions = timeline.Descendants(Ui + "Button")
            .Where(button => (string?)button.Attribute("Click") == "ItemDisposition_OnClick");
        Assert.Equal(new (string?, string?)[] { ("Read", "已读"), ("Held", "挂起"), ("Unrelated", "忽略"), ("Pending", "移回待确认") },
            folderActions.Select(button => ((string?)button.Attribute("Tag"), (string?)button.Attribute("Content"))));
        Assert.Contains(timeline.Descendants(Ui + "Button"), button => (string?)button.Attribute("Click") == "RestoreReadItem_OnClick");
        Assert.Contains(timeline.Descendants(Ui + "Button"), button => (string?)button.Attribute("Click") == "OpenHeldWeek_OnClick");
        var card = Assert.Single(timeline.Descendants(Ui + "DataTemplate"), element =>
            (string?)element.Attribute(Xaml + "Key") == "ChecklistItemTemplate");
        Assert.Empty(card.Descendants(Presentation + "AcademicEvidenceBadge"));
        var evidence = Assert.Single(card.Descendants(Ui + "Button"), button => (string?)button.Attribute("Content") == "依据");
        Assert.Equal("OpenCardEvidence_OnClick", (string?)evidence.Attribute("Click"));
        Assert.Equal("Bottom", (string?)evidence.Attribute("DockPanel.Dock"));
        Assert.Equal("0", (string?)evidence.Parent!.Attribute("Grid.Column"));
        Assert.Empty(card.Descendants(Ui + "ContextMenu"));
        foreach (var (handler, property) in new[]
        {
            ("EditItem_OnClick", "CanEdit"),
            ("RecheckItem_OnClick", "CanRecheck"),
            ("DeleteUnrelatedItem_OnClick", "CanDeleteUnrelated")
        })
        {
            var button = Assert.Single(card.Descendants(Ui + "Button"), element => (string?)element.Attribute("Click") == handler);
            Assert.Equal("{Binding " + property + ", Converter={StaticResource BooleanVisibility}}",
                (string?)button.Attribute("Visibility"));
            if (handler == "RecheckItem_OnClick")
            {
                Assert.Equal("重新核对", (string?)button.Attribute("AutomationProperties.Name"));
                Assert.Single(button.Elements(Ui + "Path"));
            }
        }
    }

    [Theory]
    [InlineData(AcademicItemDisposition.Pending, "已读|挂起|忽略")]
    [InlineData(AcademicItemDisposition.Unrelated, "已读|挂起|移回待确认")]
    [InlineData(AcademicItemDisposition.Held, "已读|移回待确认|排入周历")]
    [InlineData(AcademicItemDisposition.Read, "还原")]
    public void Academic_folder_rows_offer_only_applicable_actions(AcademicItemDisposition folder, string expected)
    {
        var item = new AcademicItem("synthetic", new("合成校内活动", AcademicItemKind.Event, "活动通知"),
            AcademicItemStatus.Active, []) { Disposition = folder };
        var row = new AcademicDrawer.AcademicDrawerRow(item, null);
        var actions = new (bool Visible, string Label)[]
        {
            (row.CanMarkRead, "已读"),
            (row.CanHold, "挂起"),
            (row.CanIgnore, "忽略"),
            (row.CanReturnPending, "移回待确认"),
            (row.CanRestoreRead, "还原"),
            (row.CanPlaceInWeek, "排入周历")
        };

        Assert.Equal(expected.Split('|'), actions.Where(action => action.Visible).Select(action => action.Label));
    }

    [Fact]
    public void Academic_authorization_lives_in_rules_view_and_deadlines_keep_a_separate_quote()
    {
        var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AcademicDrawer.layout.xaml"));
        var settings = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        Assert.DoesNotContain(settings.Descendants(Ui + "Button"), element =>
            (string?)element.Attribute(Xaml + "Name") == "AcademicReadingScopeButton");
        Assert.Contains(settings.Descendants(), element => element.Name.LocalName == "AcademicReadingRulesView");
        var card = Assert.Single(layout.Descendants(Ui + "DataTemplate"), element =>
            (string?)element.Attribute(Xaml + "Key") == "ChecklistItemTemplate");
        var statusChips = Assert.Single(card.Descendants(Ui + "ItemsControl"), element =>
            (string?)element.Attribute("ItemsSource") == "{Binding StatusChips}");
        Assert.Empty(statusChips.Descendants(Presentation + "AcademicEvidenceBadge"));
        var weekDetails = Assert.Single(layout.Descendants(Ui + "StackPanel"), element =>
            (string?)element.Attribute(Xaml + "Name") == "WeekDetailsForm");
        var schedule = Assert.Single(weekDetails.Descendants(Ui + "Border"), element =>
            (string?)element.Attribute("Visibility") == "{Binding HasScheduleEvidence, Converter={StaticResource BooleanVisibility}}");
        Assert.Contains(schedule.Descendants(Ui + "TextBlock"), element =>
            (string?)element.Attribute(Presentation + "LinkText.Text") == "{Binding ScheduleEvidence.RawQuote}");
        Assert.Contains(schedule.Descendants(Ui + "Button"), element =>
            (string?)element.Attribute("DataContext") == "{Binding ScheduleEvidence}" &&
            (string?)element.Attribute("Click") == "OpenEvidence_OnClick");
    }

    [Fact]
    public void Academic_drawer_shows_a_clipped_schedule_column_above_the_composer_and_covers_only_the_white_workspace()
    {
        var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        var layer = layout.Descendants(Ui + "Grid").Single(node => (string?)node.Attribute(Xaml + "Name") == "AcademicDrawerLayer");
        Assert.Equal("1", (string?)layer.Attribute("Grid.Column"));
        Assert.Equal("2", (string?)layer.Attribute("Grid.RowSpan"));
        Assert.Null(layer.Attribute("Grid.ColumnSpan"));
        Assert.Equal("True", (string?)layer.Attribute("ClipToBounds"));
        Assert.Collection(layer.Descendants(Ui + "MultiDataTrigger"),
            trigger => Assert.Equal(new[] { "{Binding IsWorkspaceVisible}", "{Binding IsAiMode}", "{Binding IsChatEmpty}" },
                trigger.Descendants(Ui + "Condition").Select(condition => (string?)condition.Attribute("Binding"))),
            trigger => Assert.Equal(new[] { "{Binding IsWorkspaceVisible}", "{Binding IsMemoryManagementVisible}" },
                trigger.Descendants(Ui + "Condition").Select(condition => (string?)condition.Attribute("Binding"))));

        var previewLayer = layout.Descendants(Ui + "Grid").Single(node =>
            (string?)node.Attribute(Xaml + "Name") == "AcademicSchedulePeekLayer");
        Assert.Equal("ConversationStage", (string?)previewLayer.Parent?.Attribute(Xaml + "Name"));
        Assert.Equal("True", (string?)previewLayer.Attribute("ClipToBounds"));
        Assert.Contains(previewLayer.Descendants(Ui + "DataTrigger"), trigger =>
            (string?)trigger.Attribute("Binding") == "{Binding IsChatEmpty}");
        var preview = previewLayer.Elements(Ui + "Button").Single();
        Assert.Equal("Right", (string?)preview.Attribute("HorizontalAlignment"));
        Assert.Equal("Stretch", (string?)preview.Attribute("VerticalAlignment"));
        Assert.InRange(double.Parse(preview.Attribute("MaxHeight")!.Value, CultureInfo.InvariantCulture), 400, 480);
        var width = double.Parse(preview.Attribute("Width")!.Value, CultureInfo.InvariantCulture);
        var offsets = preview.Element(Ui + "Button.RenderTransform")!.Element(Ui + "TransformGroup")!
            .Elements(Ui + "TranslateTransform").ToArray();
        Assert.Collection(offsets,
            resting => Assert.Equal("AcademicSchedulePeekOffset", (string?)resting.Attribute(Xaml + "Name")),
            entrance =>
            {
                Assert.Equal("AcademicSchedulePeekEntranceOffset", (string?)entrance.Attribute(Xaml + "Name"));
                Assert.Null(entrance.Attribute("X"));
            });
        var rightOffset = double.Parse(offsets[0].Attribute("X")!.Value, CultureInfo.InvariantCulture);
        Assert.InRange(rightOffset, width / 2, width - 1);
        var exposedWidth = width - rightOffset;
        Assert.InRange(exposedWidth, 96, 144);
        var slide = MainWindow.CreateAcademicPeekSlide(exposedWidth);
        Assert.Equal(width, rightOffset + slide.From!.Value);
        Assert.Equal(0d, slide.To!.Value);
        Assert.InRange(slide.EasingFunction!.Ease(0.5) * exposedWidth, 1, exposedWidth - 1);
        var halfwayIn = exposedWidth / 2;
        var exit = MainWindow.CreateAcademicPeekExit(halfwayIn, exposedWidth);
        Assert.Equal(halfwayIn, exit.From!.Value);
        Assert.Equal(width, rightOffset + exit.To!.Value);
        Assert.InRange(exit.EasingFunction!.Ease(0.5), 0.01, 0.99);
        var rows = preview.Descendants(Ui + "ItemsControl").Single();
        Assert.Equal("1", (string?)rows.Descendants(Ui + "UniformGrid").Single().Attribute("Columns"));
        Assert.Contains(rows.Descendants(Ui + "Run"), run =>
            (string?)run.Attribute("Text") == "{Binding DateLabel, Mode=OneWay}");
        Assert.Contains(rows.Descendants(Ui + "TextBlock"), text =>
            (string?)text.Attribute("Text") == "{Binding ItemCountLabel}");
        var panel = layer.Elements(Ui + "ContentControl").Single();
        Assert.Equal("Collapsed", (string?)panel.Attribute("Visibility"));
        Assert.Equal("Stretch", (string?)panel.Attribute("HorizontalContentAlignment"));
        Assert.Equal("Stretch", (string?)panel.Attribute("VerticalContentAlignment"));
    }

    [Fact]
    public void Academic_drawer_transition_uses_the_preview_gold_frame_in_workspace_coordinates()
    {
        const string goldFrameResource = "{StaticResource AcademicGoldFrame}";
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var styles = XDocument.Load(Path.Combine(fixtures, "App.styles.xaml"));
        Assert.Single(styles.Descendants(Ui + "SolidColorBrush"), brush =>
            (string?)brush.Attribute(Xaml + "Key") == "AcademicGoldFrame");

        var layout = XDocument.Load(Path.Combine(fixtures, "MainWindow.layout.xaml"));
        var preview = layout.Descendants(Ui + "Button").Single(button =>
            (string?)button.Attribute(Xaml + "Name") == "AcademicSchedulePeek");
        var previewFrame = preview.Descendants(Ui + "Border").Single(border =>
            (string?)border.Attribute(Xaml + "Name") == "ScheduleSurface");
        Assert.Equal(goldFrameResource, (string?)previewFrame.Attribute("BorderBrush"));

        var layer = layout.Descendants(Ui + "Grid").Single(grid =>
            (string?)grid.Attribute(Xaml + "Name") == "AcademicDrawerLayer");
        var panel = layer.Elements(Ui + "ContentControl").Single();
        Assert.Null(panel.Element(Ui + "ContentControl.RenderTransform"));

        var motion = layer.Elements().Single(element => (string?)element.Attribute(Xaml + "Name") == "AcademicDrawerMotion");
        var edge = layer.Elements().Single(element => (string?)element.Attribute(Xaml + "Name") == "AcademicDrawerEdge");
        Assert.Same(motion, panel.ElementsBeforeSelf().Last());
        Assert.Same(edge, panel.ElementsAfterSelf().First());
        Assert.Equal("AcademicDrawerMotionView", motion.Name.LocalName);
        Assert.Equal("AcademicDrawerMotionView", edge.Name.LocalName);
        Assert.Equal("Collapsed", (string?)motion.Attribute("Visibility"));
        Assert.Equal("False", (string?)motion.Attribute("IsHitTestVisible"));
        Assert.Equal("False", (string?)edge.Attribute("IsHitTestVisible"));
        Assert.Empty(layer.Elements(Ui + "Border"));
    }
}
