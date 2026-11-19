using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicTimetableVisibilityTests
{
    private static readonly DateOnly Monday = new(2026, 11, 9);

    [Fact]
    public void FullWeekRetainsPastAndCompletedCoursesWhileNoticesStillExpire()
    {
        var monday = Course("monday", Monday);
        var completed = Course("completed", Monday.AddDays(1)) with { IsCompleted = true };
        var today = Course("today", Monday.AddDays(3));
        var upcoming = Course("friday", Monday.AddDays(4));
        var oldNotice = monday with { Id = "old-notice", Timetable = null };
        var futureNotice = upcoming with { Id = "future-notice", Timetable = null };
        var nextWeek = Course("next-week", Monday.AddDays(7));
        var items = new[] { monday, completed, today, upcoming, oldNotice, futureNotice, nextWeek };

        Assert.Equal(new[] { "monday", "completed", "today", "friday", "future-notice" },
            Week(items).Select(item => item.Id));
        Assert.Equal(new[] { "monday", "completed", "today", "friday" },
            AcademicDrawer.WeekCalendarItems(items, Monday, Monday.AddDays(6), Monday.AddDays(90), new(18, 0)).Select(item => item.Id));
        Assert.Equal("next-week", Assert.Single(AcademicDrawer.WeekCalendarItems(items, Monday.AddDays(7), Monday.AddDays(13),
            Monday.AddDays(3), new(18, 0))).Id);
    }

    [Fact]
    public void HideAndShowOnlyChangeTimetableProjectionAndPreserveTheSource()
    {
        var course = Course("course", Monday.AddDays(4));
        var notice = course with { Id = "notice", Timetable = null };
        var items = new[] { course, notice };
        var before = items.ToArray();

        Assert.Equal(new[] { "course", "notice" }, Week(items).Select(item => item.Id));
        Assert.Equal("notice", Assert.Single(Week(items, show: false)).Id);
        Assert.Equal(new[] { "course", "notice" }, Week(items).Select(item => item.Id));
        Assert.Equal(before, items);
    }

    [Fact]
    public void TimetableRetentionDoesNotRestoreWithdrawnOrUnacceptedOccurrences()
    {
        var course = Course("active", Monday);
        var items = new[]
        {
            course,
            course with { Id = "dismissed", Status = AcademicItemStatus.Dismissed },
            course with { Id = "cancelled", Status = AcademicItemStatus.Cancelled },
            course with { Id = "preview", Status = AcademicItemStatus.Preview },
            course with { Id = "review-change", Status = AcademicItemStatus.Review, Value = course.Value with { Change = AcademicChange.Update } },
            course with { Id = "cancel-change", Value = course.Value with { Change = AcademicChange.Cancel } }
        };

        Assert.Equal("active", Assert.Single(Week(items)).Id);
    }

    [Fact]
    public void HomePreviewUsesRemainingCoursesAndSharesTheVisibilityChoice()
    {
        var today = Monday.AddDays(3);
        var ended = Course("ended", today);
        var upcoming = Course("upcoming", today.AddDays(1));
        var notice = upcoming with { Id = "notice", Timetable = null, IsAdopted = true };
        var snapshot = new AcademicDrawerSnapshot(
            new(true, DateTimeOffset.UnixEpoch, [], [ended, upcoming, notice], 0, 0, true, true, null, 1), [], "", false);
        var instant = new DateTimeOffset(today.ToDateTime(new(18, 0)), TimeSpan.FromHours(8));

        var visible = MainWindow.BuildAcademicSchedulePeekRows(snapshot, instant);
        var hidden = MainWindow.BuildAcademicSchedulePeekRows(snapshot, instant, showTimetable: false);
        Assert.Equal("—", visible[0].ItemCountLabel);
        Assert.Equal("2项", visible[1].ItemCountLabel);
        Assert.Equal("1项", hidden[1].ItemCountLabel);
        Assert.Equal(3, snapshot.Workflow!.Items.Count);
    }

    private static IEnumerable<AcademicItem> Week(IEnumerable<AcademicItem> items, bool show = true) =>
        AcademicDrawer.WeekCalendarItems(items, Monday, Monday.AddDays(6), Monday.AddDays(3), new(18, 0), showTimetable: show);

    private static AcademicItem Course(string id, DateOnly date) => new(id,
        new("合成长期课程", AcademicItemKind.Event, "", Date: date, Time: new(8, 0), EndTime: new(9, 50)),
        AcademicItemStatus.Active, [], Timetable: new("term", "合成学期", "https://example.test", DateTimeOffset.UnixEpoch,
            new("合成长期课程", date, new(8, 0), new(9, 50))));
}
