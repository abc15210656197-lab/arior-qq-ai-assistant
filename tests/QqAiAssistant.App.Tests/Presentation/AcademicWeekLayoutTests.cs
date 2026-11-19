using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicWeekLayoutTests
{
    private static readonly AcademicCandidate Dated = new("虚拟事项", AcademicItemKind.Event, "",
        Date: new DateOnly(2026, 11, 12));

    [Fact]
    public void PreciseEntriesKeepTheirMinutesAndPointMarkersDoNotImplyAnEndTime()
    {
        var course = Dated with { Time = new TimeOnly(8, 10), EndTime = new TimeOnly(9, 55) };
        Assert.Equal(new AcademicWeekTime(490, 595), AcademicWeekLayout.Project(course));

        var startOnly = Dated with { DateRole = AcademicDateRole.Start, Time = new TimeOnly(14, 0) };
        Assert.Equal(new AcademicWeekTime(840, 960, HasApproximateEnd: true, IsPoint: true), AcademicWeekLayout.Project(startOnly));
        Assert.Null(startOnly.EndTime);
        Assert.Equal("开始 14:00", AcademicDrawer.ScheduleTimeLabel(startOnly));

        var deadline = Dated with { Kind = AcademicItemKind.Task, DateRole = AcademicDateRole.Deadline, Time = new TimeOnly(23, 55) };
        Assert.Equal(new AcademicWeekTime(1315, 1435, HasApproximateStart: true, IsPoint: true), AcademicWeekLayout.Project(deadline));
        Assert.Null(deadline.EndTime);
        Assert.Equal("截止 23:55", AcademicDrawer.ScheduleTimeLabel(deadline));
    }

    [Fact]
    public void EndOfDayDeadlineEndsAtTheLastBoundaryOfItsOwnDate()
    {
        var deadline = Dated with { Kind = AcademicItemKind.Task, DateRole = AcademicDateRole.Deadline,
            Time = AcademicClockTime.EndOfDay };
        var date = deadline.Date!.Value;
        var item = new AcademicItem("day-end", deadline, AcademicItemStatus.Active, []);
        var week = AcademicDrawer.BuildWeekLayout(date.AddDays(-3), date, new TimeOnly(23, 59), [item]);

        Assert.False(AcademicDrawer.IsPastSchedule(deadline, date, TimeOnly.MaxValue));
        Assert.True(AcademicDrawer.IsPastSchedule(deadline, date.AddDays(1), TimeOnly.MinValue));
        Assert.Equal(new AcademicWeekTime(1320, 1440, HasApproximateStart: true, IsPoint: true),
            AcademicWeekLayout.Project(deadline));
        Assert.Equal("截止 24:00", AcademicDrawer.ScheduleTimeLabel(deadline));
        Assert.Single(Assert.Single(week.Days, day => day.Date == date).TimedItems);
    }

    [Fact]
    public void OpenEventsStopAtConfirmedStartsAndDayPartCardsStayBesideOverlaps()
    {
        (string Item, AcademicWeekTime Time)[] entries =
        [
            ("下午活动", new(720, 1080, HasApproximateStart: true, HasApproximateEnd: true)),
            ("已定课程", new(840, 950)),
            ("16:10 开场", new(970, 1090, HasApproximateEnd: true, IsPoint: true)),
            ("已定答疑", new(1040, 1110)),
            ("20:00 开场", new(1200, 1320, HasApproximateEnd: true, IsPoint: true))
        ];
        var byTitle = AcademicWeekLayout.PlaceDay(entries, item => item.StartsWith("已定", StringComparison.Ordinal),
            maxLanes: 2, minimumMinutes: 44).ToDictionary(entry => entry.Item);

        Assert.Equal(entries[0].Time, byTitle["下午活动"].Time);
        Assert.Equal(new AcademicWeekTime(970, 1040, HasApproximateEnd: true, IsPoint: true), byTitle["16:10 开场"].Time);
        Assert.Equal(entries[^1].Time, byTitle["20:00 开场"].Time);
        Assert.Equal(entries[1].Time, byTitle["已定课程"].Time);
        Assert.Equal(entries[3].Time, byTitle["已定答疑"].Time);
        Assert.All(byTitle.Values.Where(entry => entry.Item != "20:00 开场"), entry => Assert.Equal(.5, entry.WidthFraction));
        Assert.Equal(1, byTitle["20:00 开场"].WidthFraction);
    }

    [Fact]
    public void CrowdedDayPartDoesNotHideOrMoveTheKnownBlock()
    {
        var date = Dated.Date!.Value;
        var fuzzy = new AcademicItem("fuzzy", Dated with { ScheduleWording = "下午" }, AcademicItemStatus.Active, []);
        var exact = new AcademicItem("exact", Dated with { Time = new(12, 0), EndTime = new(18, 0) }, AcademicItemStatus.Active, []);
        var week = AcademicDrawer.BuildWeekLayout(date, date, new(8, 0), [fuzzy, exact], maxLanes: 1);
        var day = week.Days[0];

        Assert.Equal(exact.Id, Assert.Single(day.TimedItems).Row.Item.Id);
        Assert.Equal(fuzzy.Id, Assert.Single(day.DateOnlyItems).Item.Id);
        Assert.Equal("下午", day.DateOnlyItems[0].TimeLabel);
    }

    [Fact]
    public void StartOnlyCardUsesTheNextColumnWhenItsConfirmedNeighborIsTooClose()
    {
        (string Item, AcademicWeekTime Time)[] entries =
        [
            ("只注明开始", new(970, 1090, HasApproximateEnd: true, IsPoint: true)),
            ("已定课程", new(990, 1090))
        ];
        var placed = AcademicWeekLayout.PlaceDay(entries, item => item == "已定课程", maxLanes: 2, minimumMinutes: 44);

        Assert.Equal(entries[0].Time, placed[0].Time);
        Assert.Equal(entries[1].Time, placed[1].Time);
        Assert.All(placed, entry =>
        {
            Assert.False(entry.IsOffset);
            Assert.Equal(.5, entry.WidthFraction);
        });
    }

    [Fact]
    public void DeadlineUsesTwoHoursWhenPossibleAndKeepsItsEndWhenOneColumnIsCrowded()
    {
        (string Item, AcademicWeekTime Time)[] entries =
        [
            ("截止 17:00", new(900, 1020, HasApproximateStart: true, IsPoint: true)),
            ("已定课程", new(880, 945))
        ];
        var single = AcademicWeekLayout.PlaceDay(entries, _ => true, maxLanes: 1, minimumMinutes: 44);
        var clipped = Assert.Single(single, entry => entry.Time.IsCutoff);
        Assert.Equal((945, 1020), (clipped.Time.StartMinute, clipped.Time.EndMinute));
        var doubleColumn = AcademicWeekLayout.PlaceDay(entries, _ => true, maxLanes: 2, minimumMinutes: 44);
        Assert.Equal(entries[0].Time, Assert.Single(doubleColumn, entry => entry.Time.IsCutoff).Time);
        Assert.All(doubleColumn, entry => Assert.Equal(.5, entry.WidthFraction));
    }

    [Theory]
    [InlineData("凌晨", 0, 6)]
    [InlineData("上午", 8, 12)]
    [InlineData("明天中午前", 11, 14)]
    [InlineData("下午", 12, 18)]
    [InlineData("今晚之前", 18, 24)]
    public void ApproximateWordingUsesAVisualRangeAndKeepsTheSourceLabel(string wording, int startHour, int endHour)
    {
        var candidate = Dated with { ScheduleWording = wording };
        Assert.Equal(new AcademicWeekTime(startHour * 60, endHour * 60, true, true), AcademicWeekLayout.Project(candidate));
        Assert.Equal(wording, AcademicDrawer.ScheduleTimeLabel(candidate));
    }

    [Theory]
    [InlineData("全天", true)]
    [InlineData("整天", true)]
    [InlineData("全日", true)]
    [InlineData("今天前", false)]
    [InlineData(null, false)]
    public void DatedEntriesWithoutClockEvidenceNeverAcquireATimePosition(string? wording, bool allDay)
    {
        var candidate = Dated with { ScheduleWording = wording };
        Assert.Equal(allDay, AcademicWeekLayout.IsAllDay(candidate));
        Assert.Null(AcademicWeekLayout.Project(candidate));
        Assert.Null(AcademicWeekLayout.Project(candidate with { Date = null, Time = new TimeOnly(9, 0) }));
        Assert.Null(AcademicWeekLayout.Project(candidate with { DateOptions = [Dated.Date!.Value], Time = new TimeOnly(9, 0) }));
        Assert.Null(AcademicWeekLayout.Project(candidate with { UnrepresentableRange = new(null), Time = new TimeOnly(9, 0) }));
    }

    [Fact]
    public void DisjointClustersUseFullWidthAndAdjacentCardsShareAColumn()
    {
        (string Title, AcademicWeekTime Time)[] entries =
        [
            ("尾部事项", new(790, 820)),
            ("贯穿上午", new(480, 720)),
            ("短会", new(510, 540)),
            ("实验准备", new(525, 555)),
            ("第二门课", new(555, 690)),
            ("午后课程", new(720, 790))
        ];
        var byTitle = AcademicWeekLayout.Place(entries, entry => entry.Time).ToDictionary(placement => placement.Item.Title);

        Assert.Equal(3, byTitle["贯穿上午"].ColumnCount);
        Assert.Equal(1, byTitle["短会"].Column);
        Assert.Equal(2, byTitle["实验准备"].Column);
        Assert.Equal(1, byTitle["第二门课"].Column);
        Assert.Equal(2, byTitle["第二门课"].ColumnSpan);
        Assert.Equal(2d / 3, byTitle["第二门课"].WidthFraction);
        Assert.Equal(1, byTitle["午后课程"].WidthFraction);
        Assert.Equal(1, byTitle["尾部事项"].WidthFraction);
    }

    [Fact]
    public void DenseSyntheticDayUsesExactlyItsPeakOverlapAndNeverDrawsTwoCardsInTheSameSlot()
    {
        var random = new Random(20261114);
        var entries = Enumerable.Range(0, 140).Select(index =>
        {
            var start = random.Next(480, 1320);
            return (Index: index, Time: new AcademicWeekTime(start, start + random.Next(1, 120)));
        }).ToArray();
        var result = AcademicWeekLayout.Place(entries, entry => entry.Time);
        var peak = Enumerable.Range(0, AcademicWeekLayout.MinutesPerDay)
            .Max(minute => entries.Count(entry => entry.Time.StartMinute <= minute && minute < entry.Time.EndMinute));

        Assert.Equal(entries.Length, result.Length);
        Assert.Equal(peak, result.Max(entry => entry.ColumnCount));
        for (var index = 0; index < result.Length; index++)
        {
            var entry = result[index];
            Assert.InRange(entry.ColumnSpan, 1, entry.ColumnCount - entry.Column);
            foreach (var other in result.AsSpan(index + 1))
            {
                if (entry.Time.EndMinute <= other.Time.StartMinute || other.Time.EndMinute <= entry.Time.StartMinute) continue;
                Assert.Equal(entry.ColumnCount, other.ColumnCount);
                Assert.True(entry.Column + entry.ColumnSpan <= other.Column || other.Column + other.ColumnSpan <= entry.Column);
            }
        }
    }

    [Theory]
    [InlineData(560, 1)]
    [InlineData(960, 2)]
    [InlineData(1380, 3)]
    public void CrowdedDayKeepsEveryCardInTheAvailableLanes(double width, int limit)
    {
        Assert.Equal(limit, AcademicDrawer.WeekLaneLimit(width));
        AcademicWeekTime[] times = [new(540, 660), new(545, 650), new(545, 635), new(550, 600), new(820, 870)];
        var placements = AcademicWeekLayout.Place(times, time => time, limit, compactMinutes: 44);

        Assert.Equal(times.Length, placements.Length);
        Assert.Equal(times, placements.Select(entry => entry.Item));
        Assert.Contains(placements, entry => entry.IsOffset);
        Assert.All(placements, entry =>
        {
            Assert.InRange(entry.ColumnCount, 1, limit);
            Assert.Equal(entry.Time.StartMinute != entry.Item.StartMinute, entry.IsOffset);
            Assert.True(entry.Time.StartMinute >= entry.Item.StartMinute);
            Assert.True(entry.Time.EndMinute - entry.Time.StartMinute >= 44);
        });
        Assert.Equal(times[^1], placements[^1].Time);
        for (var index = 0; index < placements.Length; index++)
        {
            var entry = placements[index];
            foreach (var other in placements.AsSpan(index + 1))
            {
                if (entry.Time.EndMinute <= other.Time.StartMinute || other.Time.EndMinute <= entry.Time.StartMinute) continue;
                Assert.True(entry.LeftFraction + entry.WidthFraction <= other.LeftFraction + 1e-9 ||
                            other.LeftFraction + other.WidthFraction <= entry.LeftFraction + 1e-9);
            }
        }
    }
}
