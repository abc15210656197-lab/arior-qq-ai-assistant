using System.Globalization;
using System.Windows;
using System.Windows.Media;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    private const double HourHeight = 52;
    private const double HourLabelHeight = 16;
    private const double TimelineBottomPadding = 24;
    private const int DefaultFirstHour = 8;
    private const int DefaultLastHour = 22;
    private const double AxisWidth = 44;
    private const double ScrollGutterWidth = 7;
    private const double MinimumLaneWidth = 55;
    private const int MinimumCardMinutes = 44;
    private int _weekLaneLimit;

    private void JumpToAllDay_OnClick(object sender, RoutedEventArgs args)
    {
        if (WeekAllDaySection.IsVisible)
            WeekCalendar.ScrollToVerticalOffset(WeekAllDaySection.TranslatePoint(new Point(), WeekCalendarBody).Y);
    }

    internal static int WeekLaneLimit(double width) =>
        Math.Max(1, (int)((width - AxisWidth - ScrollGutterWidth) / (7 * MinimumLaneWidth)));

    private void WeekCalendar_OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (!args.WidthChanged || !_showWeek || _page != DrawerPage.Agenda || _weekLaneLimit == WeekLaneLimit(args.NewSize.Width))
            return;
        var (today, now) = AcademicScheduleClock.BeijingNow(DateTimeOffset.UtcNow);
        RefreshRows(_snapshot.Workflow?.Items ?? [], today, now);
    }

    internal static AcademicDrawerWeek BuildWeekLayout(DateOnly start, DateOnly today, TimeOnly now,
        IReadOnlyList<AcademicItem> agenda, bool showTimetable = true, int maxLanes = int.MaxValue)
    {
        var end = DateOnly.FromDayNumber(Math.Min(start.DayNumber + 6, DateOnly.MaxValue.DayNumber));
        var dated = WeekCalendarItems(agenda, start, end, today, now, showTimetable, includePast: true)
            .ToLookup(item => item.Value.Date!.Value);
        var plans = Enumerable.Range(0, end.DayNumber - start.DayNumber + 1).Select(start.AddDays).Select(date =>
        {
            var rows = InAgendaOrder(dated[date]).Select(item => new AcademicDrawerRow(item, null,
                isPast: IsPastWeekItem(item, today, now))).ToArray();
            var intervals = new List<(AcademicDrawerRow Row, AcademicWeekTime Time)>();
            var allDay = new List<AcademicDrawerRow>();
            var dateOnly = new List<AcademicDrawerRow>();
            foreach (var row in rows)
            {
                var value = row.Item.Value;
                if (AcademicWeekLayout.Project(value) is { } time)
                    intervals.Add((row, time));
                else if (AcademicWeekLayout.IsAllDay(value)) allDay.Add(row);
                else dateOnly.Add(row);
            }
            var placements = AcademicWeekLayout.PlaceDay(intervals, row => row.Item.Status == AcademicItemStatus.Active,
                maxLanes, MinimumCardMinutes);
            var placed = placements.Select(entry => entry.Item).ToHashSet();
            dateOnly.AddRange(intervals.Where(entry => !placed.Contains(entry.Row)).Select(entry => entry.Row));
            return (Date: date, Items: rows, AllDay: allDay.ToArray(), DateOnly: dateOnly.ToArray(),
                Placements: placements);
        }).ToArray();

        var times = plans.SelectMany(day => day.Placements).Select(entry => entry.Time).ToArray();
        var firstHour = Math.Min(DefaultFirstHour, times.Select(time => time.StartMinute / 60).DefaultIfEmpty(DefaultFirstHour).Min());
        var lastMinute = times.Select(time => time.EndMinute).DefaultIfEmpty(60 * DefaultLastHour).Max();
        var lastHour = Math.Clamp((lastMinute + 59) / 60, DefaultLastHour, AcademicWeekLayout.MinutesPerDay / 60);
        var days = plans.Select(day => new AcademicDrawerDay(day.Date, day.Date == today, day.Items,
            day.Placements.Select(entry => new AcademicDrawerTimedCard(entry.Item,
                (entry.Time.StartMinute - 60 * firstHour) * HourHeight / 60,
                (entry.Time.EndMinute - entry.Time.StartMinute) * HourHeight / 60,
                entry.LeftFraction, entry.WidthFraction, entry.Time.HasApproximateStart, entry.Time.HasApproximateEnd,
                entry.IsOffset, entry.Time.IsCutoff)).ToArray(),
            day.AllDay, day.DateOnly)).ToArray();
        // Preserve the clock grid and leave space below both its last tick and late cards.
        var timelineHeight = (Math.Max(lastMinute, lastHour * 60) - firstHour * 60) * HourHeight / 60 + TimelineBottomPadding;
        var hourMarks = Enumerable.Range(firstHour, lastHour - firstHour + 1).Select(hour =>
        {
            var top = (hour - firstHour) * HourHeight;
            return new AcademicDrawerHour(hour.ToString("00", CultureInfo.InvariantCulture) + ":00",
                top, Math.Max(0, top - HourLabelHeight / 2));
        }).ToArray();
        return new(days, hourMarks, timelineHeight,
            days.Any(day => day.AllDayItems.Length != 0), days.Any(day => day.DateOnlyItems.Length != 0));
    }

    private static AcademicItem ReadStoredWeekWording(AcademicItem item)
    {
        var value = item.Value;
        if (value.Time is not null || value.EndTime is not null || value.ScheduleWording is not null ||
            value.Kind != AcademicItemKind.Event || value.DateRole is AcademicDateRole.Deadline or AcademicDateRole.ExamStartCutoff)
            return item;
        if (item.IsManual && item.Sources.Count == 0)
            return item with { Value = value with { ScheduleWording = "全天" } };
        var wording = value.ScheduleEvidence is { } exact
            ? AcademicNoticeExtractor.ReadStoredAllDayWording(value, exact.Quote, exact.Source.SentAtUtc)
            : null;
        if (wording is null && item.Sources.Count == 1)
            wording = AcademicNoticeExtractor.ReadStoredAllDayWording(value, value.Evidence, item.Sources[0].SentAtUtc);
        return wording is null ? item : item with { Value = value with { ScheduleWording = wording } };
    }

    internal sealed record AcademicDrawerWeek(IReadOnlyList<AcademicDrawerDay> Days,
        AcademicDrawerHour[] HourMarks, double TimelineHeight, bool HasAllDayItems, bool HasDateOnlyItems)
    {
        internal bool HasDropCandidates { get; init; }
        public bool HasAllDayArea => HasAllDayItems || HasDropCandidates;

        internal bool HasSameFrame(AcademicDrawerWeek other) => TimelineHeight == other.TimelineHeight &&
            HasAllDayItems == other.HasAllDayItems && HasDropCandidates == other.HasDropCandidates &&
            HasDateOnlyItems == other.HasDateOnlyItems && HourMarks[0] == other.HourMarks[0];
    }

    internal sealed record AcademicDrawerDay(DateOnly Date, bool IsToday, AcademicDrawerRow[] Items,
        AcademicDrawerTimedCard[] TimedItems, AcademicDrawerRow[] AllDayItems, AcademicDrawerRow[] DateOnlyItems)
    {
        public string WeekdayLabel => BeijingTime.Weekday(Date.DayOfWeek);
        public string DateLabel => Date.ToString("M/d", CultureInfo.InvariantCulture);
        public string Label => WeekdayLabel + " " + DateLabel;

        internal bool SameContent(AcademicDrawerDay other) => Date == other.Date && IsToday == other.IsToday &&
            Items.Length == other.Items.Length && Items.Zip(other.Items).All(pair => pair.First.SameContent(pair.Second)) &&
            TimedItems.Length == other.TimedItems.Length && TimedItems.Zip(other.TimedItems).All(pair =>
                (pair.First with { Row = pair.Second.Row }) == pair.Second);
    }

    internal sealed record AcademicDrawerHour(string Label, double Top, double LabelTop);

    internal sealed record AcademicDrawerTimedCard(AcademicDrawerRow Row, double Top, double Height,
        double Left, double Width, bool HasApproximateStart, bool HasApproximateEnd, bool IsOffset, bool IsCutoff = false)
    {
        public bool IsShort => Height < 44;
        public bool IsNarrow => Width <= 0.5;
        public bool CanWrapTitle => Height >= 61;
        public bool HasRoomForLocation => Height >= 78 && !string.IsNullOrWhiteSpace(Row.WeekLocation);
        public string ClockLabel => IsNarrow && !IsCutoff && Row.Item.Value.Time is not null
            ? FormatInputTime(Row.Item.Value.Time) : Row.TimeLabel;

        public Brush? FeatherMask
        {
            get
            {
                if (!HasApproximateStart && !HasApproximateEnd && !IsOffset) return null;

                // Use a consistent distance on screen, including when a fuzzy event covers several hours.
                // A short card can use only part of its height so that some of the fill remains opaque.
                var fade = Math.Min(0.45, 18 / Math.Max(1, Height - 4));
                var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
                brush.GradientStops.Add(new(HasApproximateStart || IsOffset ? Colors.Transparent : Colors.White, 0));
                if (HasApproximateStart || IsOffset) brush.GradientStops.Add(new(Colors.White, fade));
                if (HasApproximateEnd) brush.GradientStops.Add(new(Colors.White, 1 - fade));
                brush.GradientStops.Add(new(HasApproximateEnd ? Colors.Transparent : Colors.White, 1));
                brush.Freeze();
                return brush;
            }
        }
    }
}
