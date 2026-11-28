using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class AcademicScheduleProjectionTests
{
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void BeijingClockRollsOverAtLocalMidnightAndRefreshesOnTheMinute()
    {
        var before = new DateTimeOffset(2026, 12, 31, 15, 59, 59, 999, TimeSpan.Zero);
        var midnight = before.AddMilliseconds(1);

        Assert.Equal((new DateOnly(2026, 12, 31), new TimeOnly(23, 59, 59, 999)), AcademicScheduleClock.BeijingNow(before));
        Assert.Equal((new DateOnly(2027, 1, 1), TimeOnly.MinValue), AcademicScheduleClock.BeijingNow(midnight));
        Assert.Equal(TimeSpan.FromMilliseconds(1), AcademicScheduleClock.UntilNextMinute(before));
        Assert.Equal(TimeSpan.FromMinutes(1), AcademicScheduleClock.UntilNextMinute(midnight));
        Assert.Equal(AcademicScheduleClock.BeijingNow(before), AcademicScheduleClock.BeijingNow(before.ToOffset(TimeSpan.FromHours(-7))));
        Assert.Equal(TimeSpan.FromMilliseconds(1), AcademicScheduleClock.UntilNextMinute(before.ToOffset(TimeSpan.FromHours(-7))));
    }

    [Theory]
    [InlineData(2026, 11, 1, "2026-10-26")]
    [InlineData(2026, 11, 2, "2026-11-02")]
    [InlineData(2027, 1, 1, "2026-12-28")]
    [InlineData(2027, 1, 4, "2027-01-04")]
    public void CalendarWeeksBeginOnMondayAcrossMonthAndYearBoundaries(int year, int month, int day, string expected)
    {
        var date = new DateOnly(year, month, day);
        var start = AcademicDrawer.StartOfWeek(date);
        Assert.Equal(DateOnly.ParseExact(expected, "yyyy-MM-dd", CultureInfo.InvariantCulture), start);
        Assert.Equal(DayOfWeek.Monday, start.DayOfWeek);
        Assert.InRange(date.DayNumber - start.DayNumber, 0, 6);
    }

    [Fact]
    public void PeekAndWeekShareHeldItemsAndKeepPendingItemsOutOfTheCalendar()
    {
        var date = new DateOnly(2027, 2, 3);
        var confirmed = Item("confirmed", date, new(10, 0)) with { IsAdopted = true };
        var pending = Item("pending", date, new(9, 0), AcademicItemStatus.Review);
        var automatic = Item("automatic", date, new(8, 30));
        var deadline = Item("deadline", date, null) with
        {
            IsAdopted = true,
            Value = new("合成材料截止", AcademicItemKind.Task, "2月3日截止", Date: date, DateRole: AcademicDateRole.Deadline)
        };
        var held = Item("held", date, new(8, 45)) with { Disposition = AcademicItemDisposition.Held };
        var heldUpdate = Item("held-update", date, new(11, 30), AcademicItemStatus.Review, AcademicChange.Update)
            with { Disposition = AcademicItemDisposition.Held };
        var placed = held with { Id = "placed", CalendarPlacement = new(date.AddDays(1), new(15, 30)) };
        var placedAllDay = Item("placed-all-day", date, null) with
        {
            Disposition = AcademicItemDisposition.Held,
            CalendarPlacement = new(date, null)
        };
        var items = new[]
        {
            confirmed, pending, automatic, deadline, held, placed, placedAllDay, heldUpdate,
            Item("update", date, new(11, 0), AcademicItemStatus.Review, AcademicChange.Update),
            Item("cancel-proposal", date, new(12, 0), AcademicItemStatus.Review, AcademicChange.Cancel),
            Item("cancelled", date, new(13, 0), AcademicItemStatus.Cancelled),
            Item("dismissed", date, new(14, 0), AcademicItemStatus.Dismissed),
            Item("preview", date, new(15, 0), AcademicItemStatus.Preview),
            Item("completed", date, new(16, 0)) with { IsCompleted = true },
            Item("unrelated", date, new(17, 0)),
            Item("no-time", date, null) with { IsAdopted = true },
            Item("not-dated", null, null) with { IsManual = true }
        };
        var snapshot = Snapshot(items) with { UnrelatedItems = new Dictionary<string, string> { ["unrelated"] = "合成测试的其他班级" } };
        var scheduled = AcademicDrawer.PlacedCalendarItems(snapshot).ToArray();
        var current = AcademicDrawer.WeekCalendarItems(scheduled, date, date.AddDays(6), date, new(8, 0)).ToArray();
        var peek = MainWindow.BuildAcademicSchedulePeekRows(snapshot, Local(date, new(8, 0)));

        Assert.Equal(new[] { "confirmed", "deadline", "held", "placed", "placed-all-day", "held-update", "no-time" },
            current.Select(item => item.Id));
        Assert.Equal("6项", peek[0].ItemCountLabel);
        Assert.Equal(AcademicItemTitle.Display(held), peek[0].Summary);
        Assert.Equal("1项", peek[1].ItemCountLabel);
        Assert.Equal(AcademicItemTitle.Display(placed), peek[1].Summary);
        Assert.All(peek.Skip(2), row => Assert.Equal("—", row.ItemCountLabel));
        Assert.Equal(date, placed.Value.Date);
        var moved = Assert.Single(current, item => item.Id == placed.Id);
        Assert.Equal(date.AddDays(1), moved.Value.Date);
        Assert.Equal(new TimeOnly(15, 30), moved.Value.Time);
        Assert.True(AcademicWeekLayout.IsAllDay(Assert.Single(current, item => item.Id == placedAllDay.Id).Value));
    }

    [Fact]
    public void WeekAndPeekIncludeSavedAllDayEventsAndDistinguishUnknownTimes()
    {
        var date = new DateOnly(2027, 2, 3);
        var sent = Local(date.AddDays(-1), new(8, 0));
        var source = new AcademicSource("notice", "group", "合成通知群", sent);
        var oldEvent = new AcademicItem("archived", new("校园展览", AcademicItemKind.Event, "2月3日（全天）举行校园展览。", Date: date),
            AcademicItemStatus.Active, [source], IsAdopted: true);
        var newEvent = oldEvent with { Id = "new", Value = oldEvent.Value with { ScheduleWording = "全天" } };
        var manual = Item("manual", date, null) with { IsManual = true };
        var noTime = oldEvent with { Id = "no-time", Value = oldEvent.Value with { Evidence = "2月3日举行校园展览，时刻待通知。" } };
        AcademicItem[] items = [oldEvent, newEvent, manual, noTime];

        var week = AcademicDrawer.BuildWeekLayout(AcademicDrawer.StartOfWeek(date), date, new(12, 0),
            AcademicDrawer.PlacedCalendarItems(Snapshot(items)).ToArray());
        var day = Assert.Single(week.Days, entry => entry.Date == date);
        Assert.True(week.HasAllDayItems);
        Assert.All(day.AllDayItems, row => Assert.Equal("全天", row.TimeLabel));
        Assert.Equal(new[] { "archived", "manual", "new" }, day.AllDayItems.Select(row => row.Item.Id).Order());
        Assert.Equal("no-time", Assert.Single(day.DateOnlyItems).Item.Id);
        Assert.Equal("4项", MainWindow.BuildAcademicSchedulePeekRows(Snapshot(items), Local(date, new(12, 0)))[0].ItemCountLabel);
    }

    [Fact]
    public void SevenDayPeekDropsDateOnlyDeadlineAndAdvancesItsLabelsAtMidnight()
    {
        var date = new DateOnly(2026, 12, 31);
        var old = Item("old", date, null) with
        {
            IsAdopted = true,
            Value = new("合成跨年截止", AcademicItemKind.Task, "12月31日截止", Date: date, DateRole: AcademicDateRole.Deadline)
        };
        var next = Item("new", date.AddDays(1), new(10, 0)) with { IsAdopted = true };
        var snapshot = Snapshot([old, next]);
        var before = MainWindow.BuildAcademicSchedulePeekRows(snapshot, Local(date, new(23, 59, 59)));
        var after = MainWindow.BuildAcademicSchedulePeekRows(snapshot, Local(date.AddDays(1), TimeOnly.MinValue));

        Assert.Equal(7, before.Length);
        Assert.Equal(new[] { "12/31", "1/1", "1/2", "1/3", "1/4", "1/5", "1/6" }, before.Select(row => row.DateLabel));
        Assert.Equal(new[] { "1/1", "1/2", "1/3", "1/4", "1/5", "1/6", "1/7" }, after.Select(row => row.DateLabel));
        Assert.Equal("1项", before[0].ItemCountLabel);
        Assert.Equal("1项", after[0].ItemCountLabel);
        Assert.Equal(AcademicItemTitle.Display(next), after[0].Summary);
        Assert.DoesNotContain(after, row => row.Summary.Contains("跨年截止", StringComparison.Ordinal));
        Assert.True(after[0].IsToday);
        Assert.All(after.Skip(1), row => Assert.False(row.IsToday));
    }

    [Theory]
    [InlineData(AcademicItemStatus.Active)]
    [InlineData(AcademicItemStatus.Review)]
    public void RunningIntervalExpiresAtItsEndAndOnlyAdoptedIntervalsReachThePeek(AcademicItemStatus status)
    {
        var date = new DateOnly(2027, 2, 3);
        var item = Item("interval", date, new(9, 0), status);
        item = item with { IsAdopted = status == AcademicItemStatus.Active, Value = item.Value with { EndTime = new(10, 0) } };
        var snapshot = Snapshot([item]);

        Assert.Single(AcademicDrawer.WeekCalendarItems([item], date, date.AddDays(6), date, new(9, 59, 59)));
        Assert.Equal(status == AcademicItemStatus.Active ? "1项" : "—",
            MainWindow.BuildAcademicSchedulePeekRows(snapshot, Local(date, new(9, 59, 59)))[0].ItemCountLabel);
        Assert.Empty(AcademicDrawer.WeekCalendarItems([item], date, date.AddDays(6), date, new(10, 0)));
        Assert.Empty(AcademicDrawer.InConfirmationOrder([item], date, new(10, 0), item.Id));
        Assert.Equal("—", MainWindow.BuildAcademicSchedulePeekRows(snapshot, Local(date, new(10, 0)))[0].ItemCountLabel);
    }

    [Fact]
    public void LastRepresentableDayDoesNotOverflowSevenDayPeek()
    {
        var date = DateOnly.MaxValue;
        var item = Item("last-day", date, new(10, 0)) with { IsManual = true };
        var rows = MainWindow.BuildAcademicSchedulePeekRows(Snapshot([item]), Local(date, new(8, 0)));
        Assert.Equal("12/31", Assert.Single(rows).DateLabel);
        Assert.Equal("1项", rows[0].ItemCountLabel);
        Assert.Single(AcademicDrawer.WeekCalendarItems([item], AcademicDrawer.StartOfWeek(date), date, date, new(8, 0)));
    }

    [Theory]
    [InlineData(560)]
    [InlineData(1100)]
    public void ActualWeekTemplatePlacesMonthDatesAndTimedCardsOnOneReachableAxis(double width) => InSta(() =>
    {
        var (frame, calendar, days) = CreateSyntheticWeek();
        calendar.DataContext = CreateWeekLayout(width);
        Layout(frame, width);

        Assert.Equal(7, days.Items.Count);
        Assert.True(days.ActualWidth > 0);
        var containers = Enumerable.Range(0, 7).Select(index =>
            Assert.IsAssignableFrom<FrameworkElement>(days.ItemContainerGenerator.ContainerFromIndex(index))).ToArray();
        Assert.All(containers, container => Assert.InRange(container.ActualWidth, days.ActualWidth / 7 - 1, days.ActualWidth / 7 + 1));
        for (var index = 1; index < containers.Length; index++)
            Assert.True(containers[index].TranslatePoint(new Point(), days).X > containers[index - 1].TranslatePoint(new Point(), days).X);
        var text = Descendants(frame).OfType<TextBlock>().Select(block => block.Text).ToArray();
        Assert.Equal("周一", FindNamed<TextBlock>(containers[0], "WeekDayName").Text);
        Assert.Equal("12/28", FindNamed<TextBlock>(containers[0], "WeekDayDate").Text);
        Assert.Equal("周日", FindNamed<TextBlock>(containers[^1], "WeekDayName").Text);
        Assert.Equal("1/3", FindNamed<TextBlock>(containers[^1], "WeekDayDate").Text);
        Assert.Contains("09:00", text);
        Assert.Contains("10:00", text);
        Assert.Contains("14:00–15:50", text);
        Assert.True(calendar.ScrollableHeight > 0);
        var weekdayContentWidth = days.ActualWidth;
        var weekdayPositions = containers.Select(container => container.TranslatePoint(new Point(), days).X).ToArray();
        calendar.ScrollToRightEnd();
        Layout(frame, width);
        var last = containers[^1].TransformToAncestor(calendar).TransformBounds(new Rect(containers[^1].RenderSize));
        Assert.InRange(last.Right, 0, calendar.ActualWidth + 1);
        Assert.True(last.Left < calendar.ViewportWidth);
        Assert.Equal(weekdayContentWidth, days.ActualWidth, 3);
        Assert.Equal(weekdayPositions, containers.Select(container => container.TranslatePoint(new Point(), days).X));
        Assert.InRange(calendar.ScrollableWidth, 0, .75);
        Assert.InRange(last.Right, calendar.ViewportWidth - 1, calendar.ViewportWidth + 1);
        foreach (var name in new[] { "WeekDateOnlyDays", "WeekAllDayDays" })
        {
            var section = FindNamed<ItemsControl>(calendar, name);
            for (var index = 0; index < containers.Length; index++)
            {
                var day = Assert.IsAssignableFrom<FrameworkElement>(section.ItemContainerGenerator.ContainerFromIndex(index));
                Assert.Equal(containers[index].ActualWidth, day.ActualWidth, 1);
                Assert.Equal(Bounds(containers[index], calendar).Left, Bounds(day, calendar).Left, 1);
            }
        }
    });

    [Fact]
    public void ActualWeekTemplateRendersOverlappingLanesFuzzyEdgesAndAllDayItemsBelowTheAxis() => InSta(() =>
    {
        var (frame, calendar, days) = CreateSyntheticWeek();
        Layout(frame, 1200, 1000);
        if (calendar.ScrollableWidth > 0 || calendar.ScrollableHeight > 0)
            Layout(frame, Math.Ceiling(1200 + calendar.ScrollableWidth), Math.Ceiling(1000 + calendar.ScrollableHeight));
        var monday = DayTimeline(days, 0);
        var wednesday = DayTimeline(days, 2);
        var mondayCards = Enumerable.Range(0, monday.Items.Count).Select(index =>
            Assert.IsAssignableFrom<FrameworkElement>(monday.ItemContainerGenerator.ContainerFromIndex(index))).ToArray();
        Assert.Equal(6, mondayCards.Length);

        var lecture = CardContaining(mondayCards, "数值方法");
        var seminar = CardContaining(mondayCards, "课程讨论");
        var tutorial = CardContaining(mondayCards, "答疑");
        var lab = CardContaining(mondayCards, "实作讲解");
        var lateSession = CardContaining(mondayCards, "研讨会");
        var adjacent = CardContaining(mondayCards, "午间讲座");
        var overlapRects = new[] { lecture, seminar, lab }.Select(card => Bounds(card, monday)).OrderBy(rect => rect.Left).ToArray();
        var overlapStart = overlapRects.Max(rect => rect.Top);
        Assert.All(overlapRects, rect => Assert.True(rect.Top <= overlapStart && rect.Bottom > overlapStart));
        for (var index = 1; index < overlapRects.Length; index++)
            Assert.True(overlapRects[index - 1].Right <= overlapRects[index].Left + .5);
        var reusedLanes = new[] { lecture, seminar, lab, tutorial, lateSession }
            .Select(card => Math.Round(Bounds(card, monday).Left, 1)).Distinct();
        Assert.Equal(3, reusedLanes.Count());
        Assert.Equal(Bounds(lab, monday).Bottom, Bounds(tutorial, monday).Top, 1);
        Assert.Equal(Bounds(lecture, monday).Bottom, Bounds(adjacent, monday).Top, 1);
        Assert.InRange(adjacent.ActualWidth, monday.ActualWidth - 4, monday.ActualWidth);

        var ticks = FindNamed<ItemsControl>(calendar, "WeekHourTicks");
        var atNine = HourPosition(ticks, "09:00", calendar);
        var atTen = HourPosition(ticks, "10:00", calendar);
        var hourHeight = atTen - atNine;
        Assert.True(hourHeight >= 30);
        Assert.Equal(hourHeight, seminar.ActualHeight, 1);
        var seminarTitle = FindNamed<TextBlock>(seminar, "WeekCardTitleText");
        var seminarClock = FindNamed<TextBlock>(seminar, "WeekCardTimeText");
        Assert.True(seminarTitle.FontSize >= 14);
        Assert.Equal(TextWrapping.NoWrap, seminarTitle.TextWrapping);
        Assert.Equal("课程讨论", seminarTitle.Text);
        Assert.Equal("09:00", seminarClock.Text);
        Assert.Equal(Visibility.Visible, seminarClock.Visibility);
        Assert.True(seminarClock.FontSize >= 10.5);
        var seminarButton = FindNamed<Button>(seminar, "WeekTimedCard");
        Assert.Equal("09:00–10:00", AutomationProperties.GetHelpText(seminarButton));
        Assert.DoesNotContain(Descendants(seminar).OfType<TextBlock>(), text => text.Text == "日程");
        var lectureLocation = FindNamed<TextBlock>(lecture, "WeekCardLocationText");
        Assert.Equal("教 202", lectureLocation.Text);
        Assert.Equal(Visibility.Visible, lectureLocation.Visibility);
        var adjacentFill = FindNamed<Border>(adjacent, "WeekTimedCardBackground");
        Assert.Equal(new Thickness(2, 0, 0, 0), adjacentFill.BorderThickness);
        Assert.True(Bounds(adjacentFill, adjacent).Left >= 4);
        Assert.True(Bounds(adjacentFill, adjacent).Top >= 2);
        Assert.Equal(atNine + 8, Bounds(seminar, calendar).Top, 1);
        Assert.Equal(hourHeight / 2, Bounds(seminar, calendar).Top - Bounds(lecture, calendar).Top, 1);

        var fuzzyCard = Assert.IsAssignableFrom<FrameworkElement>(wednesday.ItemContainerGenerator.ContainerFromIndex(0));
        Assert.Contains(Descendants(fuzzyCard).OfType<TextBlock>(), text => text.Text == "上午");
        Assert.Equal(wednesday.ActualWidth, fuzzyCard.ActualWidth, 1);
        Assert.Equal(4 * hourHeight, fuzzyCard.ActualHeight, 1);
        var courseBackground = FindNamed<Border>(lecture, "WeekTimedCardBackground");
        Assert.Null(courseBackground.OpacityMask);
        Assert.Equal(Color.FromRgb(0xEB, 0xF1, 0xFF), Assert.IsType<SolidColorBrush>(courseBackground.Background).Color);
        var fuzzyBackground = FindNamed<Border>(fuzzyCard, "WeekTimedCardBackground");
        var feather = Assert.IsType<LinearGradientBrush>(fuzzyBackground.OpacityMask);
        Assert.Equal(0, feather.GradientStops[0].Color.A);
        Assert.Equal(0, feather.GradientStops[^1].Color.A);
        Assert.InRange(fuzzyBackground.ActualHeight * feather.GradientStops[1].Offset, 17.5, 18.5);
        Assert.InRange(fuzzyBackground.ActualHeight * (1 - feather.GradientStops[^2].Offset), 17.5, 18.5);
        Assert.Contains(feather.GradientStops, stop => stop.Color.A == 255 && stop.Offset > 0 && stop.Offset < 1);
        Assert.DoesNotContain(Descendants(fuzzyBackground).OfType<TextBlock>(), text => text.Text == "上午");

        var startsOnly = DayTimeline(days, 1);
        var openEndCard = Assert.IsAssignableFrom<FrameworkElement>(startsOnly.ItemContainerGenerator.ContainerFromIndex(1));
        Assert.Equal(2 * hourHeight, openEndCard.ActualHeight, 1);
        var openEndBackground = FindNamed<Border>(openEndCard, "WeekTimedCardBackground");
        var openEndFeather = Assert.IsType<LinearGradientBrush>(openEndBackground.OpacityMask);
        Assert.Equal(255, openEndFeather.GradientStops[0].Color.A);
        Assert.Equal(0, openEndFeather.GradientStops[^1].Color.A);
        Assert.Contains(Descendants(openEndCard).OfType<TextBlock>(), text => text.Text == "开始 17:00");

        var sunday = DayTimeline(days, 6);
        var shortCard = Assert.IsAssignableFrom<FrameworkElement>(sunday.ItemContainerGenerator.ContainerFromIndex(0));
        var shortTitle = FindNamed<TextBlock>(shortCard, "WeekCardTitleText");
        var shortClock = FindNamed<TextBlock>(shortCard, "WeekCardTimeText");
        Assert.Equal("材料领取", shortTitle.Text);
        Assert.Equal("09:00–09:10", shortClock.Text);
        Assert.InRange(shortCard.ActualHeight, 37, 41);
        Assert.True(Bounds(shortClock, shortCard).Bottom <= shortCard.ActualHeight);
        Assert.True(Bounds(shortTitle, shortCard).Top >= 0);

        var allDayHeading = FindNamed<FrameworkElement>(calendar, "WeekAllDaySection");
        var dateOnlyHeading = FindNamed<FrameworkElement>(calendar, "WeekDateOnlySection");
        var allDayDays = FindNamed<ItemsControl>(calendar, "WeekAllDayDays");
        var dateOnlyDays = FindNamed<ItemsControl>(calendar, "WeekDateOnlyDays");
        var allDayEvent = Assert.Single(Descendants(allDayDays).OfType<TextBlock>(), text => text.Text == "社团开放日");
        var dueOnlyEvent = Assert.Single(Descendants(dateOnlyDays).OfType<TextBlock>(), text => text.Text == "上传材料");
        Assert.InRange(Bounds(monday, calendar).Bottom, 0, Bounds(dateOnlyHeading, calendar).Top + .5);
        var lastTick = Assert.Single(Descendants(ticks).OfType<TextBlock>(), text => text.Text == "22:00");
        var lastTickBounds = Bounds(lastTick, calendar);
        Assert.InRange(Bounds(ticks, calendar).Bottom - lastTickBounds.Bottom, 15, 17);
        Assert.Equal(atTen + 12 * hourHeight, lastTickBounds.Top, 1);
        Assert.True(Bounds(allDayEvent, calendar).Top > Bounds(allDayHeading, calendar).Top);
        Assert.True(Bounds(dueOnlyEvent, calendar).Top > Bounds(dateOnlyHeading, calendar).Top);
        Assert.True(Bounds(allDayHeading, calendar).Top > Bounds(dueOnlyEvent, calendar).Bottom);
        Assert.DoesNotContain(Descendants(days).OfType<TextBlock>(), text => text.Text is "社团开放日" or "上传材料");
        CaptureWhenRequested(frame, "academic-week-timeline-synthetic.png");

        static FrameworkElement CardContaining(IEnumerable<FrameworkElement> cards, string title) =>
            Assert.Single(cards, card => Descendants(card).OfType<TextBlock>().Any(text => text.Text == title));

        static double HourPosition(ItemsControl ticks, string label, UIElement relativeTo)
        {
            var text = Assert.Single(Descendants(ticks).OfType<TextBlock>(), block => block.Text == label);
            return text.TranslatePoint(new Point(), relativeTo).Y;
        }
    });

    [Fact]
    public void ActualWeekTemplateRendersFullAfternoonBesideAClassAndFadesOnlyTheUnknownEdges() => InSta(() =>
    {
        const double width = 1100;
        var monday = new DateOnly(2026, 11, 9);
        var activityDate = monday.AddDays(2);
        var source = new AcademicSource("synthetic", "synthetic-group", "合成活动群", Local(monday, new(8, 0)));
        var activity = new AcademicItem("fuzzy", new("体魄强健活动", AcademicItemKind.Event, "周三下午举行活动。", Date: activityDate)
            { ScheduleWording = "下午" }, AcademicItemStatus.Active, [source]);
        var course = new AcademicItem("course", new("智能程序设计", AcademicItemKind.Event, "周三14:00–15:50上课。",
            Date: activityDate, Time: new(14, 0), EndTime: new(15, 50)), AcademicItemStatus.Active, [])
        {
            Timetable = new("term", "合成学期", "https://example.test", DateTimeOffset.UnixEpoch,
                new("智能程序设计", activityDate, new(14, 0), new(15, 50), "馆3-103", CourseCode: "00030250"))
        };
        var deadline = new AcademicItem("deadline", new("讲座报名", AcademicItemKind.Task, "周四17:00截止。",
            Date: monday.AddDays(3), Time: new(17, 0), DateRole: AcademicDateRole.Deadline), AcademicItemStatus.Active, [source]);
        var startOnly = new AcademicItem("start", new("书院讲座", AcademicItemKind.Event, "周五16:00开始。",
            Date: monday.AddDays(4), Time: new(16, 0), DateRole: AcademicDateRole.Start), AcademicItemStatus.Active, [source]);
        var (frame, calendar, days) = CreateSyntheticWeek();
        calendar.DataContext = AcademicDrawer.BuildWeekLayout(monday, monday, new(8, 0), [activity, course, deadline, startOnly],
            maxLanes: AcademicDrawer.WeekLaneLimit(width));
        Layout(frame, width, 820);

        var wednesday = DayTimeline(days, 2);
        Assert.Equal(2, wednesday.Items.Count);
        var afternoonCard = CardFor(wednesday, "体魄强健活动");
        var courseCard = CardFor(wednesday, "智能程序设计");
        var sides = new[] { Bounds(afternoonCard, wednesday), Bounds(courseCard, wednesday) }.OrderBy(rect => rect.Left).ToArray();
        foreach (var rect in sides) Assert.Equal(wednesday.ActualWidth / 2, rect.Width, 1);
        Assert.InRange(sides[1].Left - sides[0].Right, -.5, .5);
        Assert.Equal(Tick("12:00"), Bounds(afternoonCard, calendar).Top, 1);
        Assert.Equal(Tick("18:00"), Bounds(afternoonCard, calendar).Bottom, 1);
        Assert.Equal(Tick("14:00"), Bounds(courseCard, calendar).Top, 1);
        Assert.Equal("下午", FindNamed<TextBlock>(afternoonCard, "WeekCardTimeText").Text);
        AssertFade(afternoonCard, top: 0, bottom: 0);
        Assert.Null(FindNamed<Border>(courseCard, "WeekTimedCardBackground").OpacityMask);

        var deadlineCard = CardFor(DayTimeline(days, 3), "讲座报名");
        var deadlineBounds = Bounds(deadlineCard, calendar);
        Assert.Equal(Tick("15:00"), deadlineBounds.Top, 1);
        Assert.Equal(Tick("17:00"), deadlineBounds.Bottom, 1);
        AssertFade(deadlineCard, top: 0, bottom: 255);
        var clock = FindNamed<TextBlock>(deadlineCard, "WeekCardTimeText");
        Assert.Equal("截止 17:00", clock.Text);
        Assert.InRange(Bounds(clock, calendar).Bottom, deadlineBounds.Bottom - 14, deadlineBounds.Bottom);

        var startCard = CardFor(DayTimeline(days, 4), "书院讲座");
        Assert.Equal(Tick("16:00"), Bounds(startCard, calendar).Top, 1);
        Assert.Equal(Tick("18:00"), Bounds(startCard, calendar).Bottom, 1);
        AssertFade(startCard, top: 255, bottom: 0);
        Assert.Equal("开始 16:00", FindNamed<TextBlock>(startCard, "WeekCardTimeText").Text);
        CaptureWhenRequested(frame, "academic-week-soft-time-two-columns.png");

        const double narrowWidth = 560;
        calendar.DataContext = AcademicDrawer.BuildWeekLayout(monday, monday, new(8, 0), [activity, course, deadline, startOnly],
            maxLanes: AcademicDrawer.WeekLaneLimit(narrowWidth));
        Layout(frame, narrowWidth, 820);
        var narrowWednesday = DayTimeline(days, 2);
        var narrowCourse = Bounds(CardFor(narrowWednesday, "智能程序设计"), calendar);
        var narrowAfternoon = Bounds(CardFor(narrowWednesday, "体魄强健活动"), calendar);
        Assert.Equal(Tick("14:00"), narrowCourse.Top, 1);
        Assert.Equal(Tick("16:00") - (Tick("16:00") - Tick("15:00")) / 6, narrowCourse.Bottom, 1);
        Assert.True(narrowAfternoon.Bottom <= narrowCourse.Top + .5 || narrowAfternoon.Top >= narrowCourse.Bottom - .5);
        Assert.True(narrowAfternoon.Height >= 2 * (Tick("16:00") - Tick("15:00")) - .5);

        double Tick(string hour)
        {
            var ruler = FindNamed<ItemsControl>(calendar, "WeekHourTicks");
            var label = Assert.Single(Descendants(ruler).OfType<TextBlock>(), text => text.Text == hour);
            var rect = Bounds(label, calendar);
            return rect.Top + rect.Height / 2;
        }

        static FrameworkElement CardFor(ItemsControl timeline, string title) => Assert.Single(
            Enumerable.Range(0, timeline.Items.Count).Select(index =>
                Assert.IsAssignableFrom<FrameworkElement>(timeline.ItemContainerGenerator.ContainerFromIndex(index))),
            card => FindNamed<TextBlock>(card, "WeekCardTitleText").Text == title);

        static void AssertFade(FrameworkElement card, byte top, byte bottom)
        {
            var background = FindNamed<Border>(card, "WeekTimedCardBackground");
            var gradient = Assert.IsType<LinearGradientBrush>(background.OpacityMask);
            Assert.Equal(top, gradient.GradientStops[0].Color.A);
            Assert.Equal(bottom, gradient.GradientStops[^1].Color.A);
        }
    });

    private static AcademicItem Item(string id, DateOnly? date, TimeOnly? time,
        AcademicItemStatus status = AcademicItemStatus.Active, AcademicChange change = AcademicChange.Create) =>
        new(id, new("合成日程 " + id, AcademicItemKind.Event, "用于日历布局与时间边界验证的合成文本。",
            Date: date, Time: time, NeedsReview: status == AcademicItemStatus.Review, Change: change), status, []);

    private static AcademicDrawerSnapshot Snapshot(IReadOnlyList<AcademicItem> items) =>
        new(new(true, DateTimeOffset.UnixEpoch, [], items, 0, 0, true, true, null, 1), [], "合成日历测试", false);

    private static DateTimeOffset Local(DateOnly date, TimeOnly time) => new(date.ToDateTime(time), TimeSpan.FromHours(8));

    private static (Border Frame, ScrollViewer Calendar, ItemsControl Days) CreateSyntheticWeek()
    {
        var frame = LoadWeekTemplate();
        var calendar = Assert.IsType<ScrollViewer>(frame.Child);
        calendar.DataContext = CreateWeekLayout(1250);
        var days = Assert.IsType<ItemsControl>(calendar.FindName("WeekDays"));
        return (frame, calendar, days);
    }

    private static AcademicDrawer.AcademicDrawerWeek CreateWeekLayout(double width)
    {
        var monday = new DateOnly(2026, 12, 28);
        AcademicItem Timed(string id, string title, int day, TimeOnly start, TimeOnly end) =>
            new(id, new(title, AcademicItemKind.Event, title, Date: monday.AddDays(day), Time: start, EndTime: end), AcademicItemStatus.Active, []);
        var course = Timed("course", "数值方法", 0, new(8, 30), new(11, 45)) with
        {
            Timetable = new("term", "合成学期", "https://example.test", DateTimeOffset.UnixEpoch,
                new("数值方法", monday, new(8, 30), new(11, 45), "教 202", CourseCode: "00010011A"))
        };
        var items = new AcademicItem[]
        {
            course,
            Timed("seminar", "课程讨论", 0, new(9, 0), new(10, 0)),
            Timed("lab", "实作讲解", 0, new(9, 20), new(10, 15)),
            Timed("tutorial", "答疑", 0, new(10, 15), new(10, 50)),
            Timed("late", "研讨会", 0, new(10, 50), new(11, 45)),
            Timed("adjacent", "午间讲座", 0, new(11, 45), new(12, 35)),
            Timed("english", "英语写作", 1, new(14, 0), new(15, 50)),
            new("start-only", new("讲座开场", AcademicItemKind.Event, "周二 17:00 开始", Date: monday.AddDays(1),
                Time: new(17, 0), DateRole: AcademicDateRole.Start), AcademicItemStatus.Active, []),
            new("morning", new("实验开放时段", AcademicItemKind.Event, "周三上午实验开放", Date: monday.AddDays(2))
            { ScheduleWording = "上午" }, AcademicItemStatus.Active, []),
            Timed("presentation", "实验展示", 3, new(13, 30), new(15, 0)),
            Timed("project", "项目沟通", 4, new(16, 30), new(17, 45)),
            Timed("training", "社团训练", 4, new(16, 30), new(17, 45)),
            Timed("short", "材料领取", 6, new(9, 0), new(9, 10)),
            Timed("read", "阅读交流", 6, new(18, 30), new(20, 20)),
            new("all-day", new("社团开放日", AcademicItemKind.Event, "周六全天开放", Date: monday.AddDays(5))
            { ScheduleWording = "全天" }, AcademicItemStatus.Active, []),
            new("date-only", new("上传材料", AcademicItemKind.Task, "周五当天截止", Date: monday.AddDays(4),
                DateRole: AcademicDateRole.Deadline), AcademicItemStatus.Active, [])
        };
        return AcademicDrawer.BuildWeekLayout(monday, monday, new(7, 0), items, maxLanes: AcademicDrawer.WeekLaneLimit(width));
    }

    private static T FindNamed<T>(DependencyObject root, string name) where T : FrameworkElement =>
        Assert.Single(Descendants(root).OfType<T>(), element => element.Name == name);

    private static ItemsControl DayTimeline(ItemsControl days, int index) =>
        FindNamed<ItemsControl>(days.ItemContainerGenerator.ContainerFromIndex(index), "WeekDayTimeline");

    private static Rect Bounds(FrameworkElement item, Visual ancestor) =>
        item.TransformToAncestor(ancestor).TransformBounds(new Rect(item.RenderSize));

    private static Border LoadWeekTemplate()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var document = XDocument.Load(Path.Combine(path, "AcademicDrawer.layout.xaml"));
        var markup = new XElement(document.Descendants(Ui + "ScrollViewer").Single(element => (string?)element.Attribute(Xaml + "Name") == "WeekCalendar"));
        markup.SetAttributeValue("Visibility", "Visible");
        markup.Attribute("Grid.Row")?.Remove();
        var styles = XDocument.Load(Path.Combine(path, "App.styles.xaml"));
        var wrapper = new XElement(Ui + "Border", new XAttribute("Background", "#F3EEE6"), new XAttribute(XNamespace.Xmlns + "x", Xaml),
            new XAttribute(XNamespace.Xmlns + "p", "clr-namespace:QqAiAssistant.App.Presentation;assembly=QqAiAssistant.App"),
            new XElement(Ui + "Border.Resources", new XElement(Ui + "ResourceDictionary",
                // The application and the drawer are separate resource scopes in the app, so both may define
                // an implicit style for the same control. Merging keeps them apart, as the visual tree does.
                new XElement(Ui + "ResourceDictionary.MergedDictionaries", new XElement(Ui + "ResourceDictionary",
                    styles.Root!.Element(Ui + "Application.Resources")!.Elements().Select(element => new XElement(element)))),
                document.Root!.Element(Ui + "UserControl.Resources")!.Elements().Select(element => new XElement(element)))), markup);
        // The loose fixture uses production templates without the drawer's code-behind.
        string[] handlers =
            ["Click", "AttachmentClick", "PreviewDragOver", "PreviewDragLeave", "PreviewDrop", "PreviewMouseLeftButtonDown", "PreviewMouseMove"];
        foreach (var element in wrapper.Descendants())
            foreach (var handler in handlers)
                element.Attribute(handler)?.Remove();
        WpfFixtureMarkup.LinkApplicationControls(wrapper);
        return (Border)XamlReader.Parse(wrapper.ToString());
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static void Layout(FrameworkElement frame, double width, double height = 620)
    {
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);
        for (var pass = 0; pass < 3; pass++)
        {
            frame.Measure(new(width, height));
            frame.Arrange(new Rect(0, 0, width, height));
            frame.UpdateLayout();
        }
    }

    private static void CaptureWhenRequested(FrameworkElement frame, string name)
    {
        if (Environment.GetEnvironmentVariable("QQAI_LAYOUT_CAPTURE_DIR") is not { Length: > 0 } folder) return;
        if (!Path.GetFullPath(folder).StartsWith(@"D:\QQ-AI-Assistant\Temp\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Synthetic layout captures must stay in the test output folder.");
        Directory.CreateDirectory(folder);
        var bitmap = new RenderTargetBitmap((int)frame.ActualWidth, (int)frame.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(frame);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name));
        encoder.Save(stream);
    }

    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Synthetic weekly calendar layout timed out.");
        failure?.Throw();
    }
}
