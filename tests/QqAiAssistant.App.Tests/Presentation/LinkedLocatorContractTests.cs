using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using ShapePath = System.Windows.Shapes.Path;

namespace QqAiAssistant.App.Tests.Presentation;

/// <summary>Pure synthetic WPF controls; never opens the application, a window, storage, or a network client.</summary>
[Collection(WpfLayoutCollection.Name)]
public sealed class LinkedLocatorContractTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-20T00:00:00Z", CultureInfo.InvariantCulture);
    private static readonly TimeZoneInfo DisplayZone = TimeZoneInfo.CreateCustomTimeZone(
        "Synthetic UTC plus eight", TimeSpan.FromHours(8), "Synthetic UTC plus eight", "Synthetic UTC plus eight");
    private const double Width = 900;
    private const double RailWidth = Width - 2 * RangeTimeline.Gutter;

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 2)]
    public void CoarsePointerMotionFollowsTheSmoothCurveToExactTime(bool end, int section) => InSta(() =>
    {
        var now = Start.AddDays(10);
        var range = new TimeRangeViewModel(now.AddDays(-40), now.AddDays(1), now.AddDays(-15), now,
            DisplayZone, new FixedTimeProvider(now));
        var timeline = new RangeTimeline { DataContext = range };
        Layout(timeline);
        var frozen = timeline.DetailDomain;
        var origins = timeline.ConnectionGeometry.ToArray();
        var first = section switch
        {
            0 => now.AddHours(-18),
            1 => now.AddDays(-4),
            _ => now.AddDays(-10)
        };
        var detailPositions = new List<double>();

        timeline.BeginInteraction(fine: false, end);
        for (var index = 0; index <= 12; index++)
        {
            // Equal hours sit at gradually changing pointer distances on the logarithmic overview.
            timeline.MoveInteraction(timeline.OverviewX(first.AddHours(index).AddSeconds(30)));
            Layout(timeline);
            AssertTimeClose(first.AddHours(index).AddSeconds(30), timeline.ActiveLocatorTime!.Value);
            Assert.Same(frozen, timeline.DetailDomain);
            Assert.False(timeline.PreviewOutsideRange);
            Assert.Equal(origins[0], timeline.ConnectionGeometry[0]);
            Assert.Equal(origins[1], timeline.ConnectionGeometry[1]);
            Assert.Equal(3, timeline.ConnectionGeometry.Count);
            detailPositions.Add(timeline.PreviewDetailX!.Value);
        }
        var detailStep = detailPositions[1] - detailPositions[0];
        Assert.True(detailStep > 0);
        for (var index = 2; index < detailPositions.Count; index++)
            AssertClose(detailStep, detailPositions[index] - detailPositions[index - 1], .001);
        timeline.EndInteraction();
        Layout(timeline);
        AssertRefit(timeline, range);
    });

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 7)]
    [InlineData(true, 7)]
    public void CrossingTheDayAndWeekHasNoCornerAndKeepsExactTimeAndFrozenDetailGeometry(bool end, int boundaryDays) => InSta(() =>
    {
        var now = Start.AddDays(10);
        var range = new TimeRangeViewModel(now.AddDays(-40), now.AddDays(1), now.AddDays(-15), now,
            DisplayZone, new FixedTimeProvider(now));
        var timeline = new RangeTimeline { DataContext = range };
        Layout(timeline);
        var domain = timeline.DetailDomain;
        var origins = timeline.ConnectionGeometry.ToArray();
        var overviewPositions = new List<double>();
        var detailPositions = new List<double>();
        timeline.BeginInteraction(fine: false, end);
        for (var index = -2; index <= 2; index++)
        {
            var at = now.AddDays(-boundaryDays).AddSeconds(index * 5);
            var x = timeline.OverviewX(at);
            overviewPositions.Add(x);
            timeline.MoveInteraction(x);
            Layout(timeline);
            AssertTimeClose(at, timeline.ActiveLocatorTime!.Value);
            Assert.Same(domain, timeline.DetailDomain);
            Assert.Equal(origins[0], timeline.ConnectionGeometry[0]);
            Assert.Equal(origins[1], timeline.ConnectionGeometry[1]);
            Assert.Equal(3, timeline.ConnectionGeometry.Count);
            detailPositions.Add(timeline.PreviewDetailX!.Value);
        }
        var lowerStep = detailPositions[1] - detailPositions[0];
        for (var index = 2; index < detailPositions.Count; index++)
            AssertClose(lowerStep, detailPositions[index] - detailPositions[index - 1], .001);
        var before = overviewPositions[1] - overviewPositions[0];
        var after = overviewPositions[4] - overviewPositions[3];
        Assert.True(before > 0 && after > 0);
        // The former segment boundaries are ordinary points of one smooth curve now.
        AssertClose(1, after / before, .001);
        timeline.EndInteraction();
        Layout(timeline);
        AssertRefit(timeline, range);
    });

    [Theory]
    [InlineData(900, true)]
    [InlineData(620, true)]
    [InlineData(110, false)]
    public void OverviewLabelsSitWhereTheCurvePlacesTheirTimesAndCrowdedOnesAreOmitted(double width, bool hasLabels) => InSta(() =>
    {
        var now = Start.AddDays(10);
        var range = new TimeRangeViewModel(now.AddDays(-40), now.AddDays(1), now.AddDays(-15), now,
            DisplayZone, new FixedTimeProvider(now));
        var timeline = new RangeTimeline { DataContext = range };
        timeline.Measure(new Size(width, 132));
        timeline.Arrange(new Rect(0, 0, width, 132));
        timeline.UpdateLayout();
        var rail = width - 2 * RangeTimeline.Gutter;
        const double span = 30 * 1440; // the default month: fifteen days selected plus a day of margin is shorter
        var markers = timeline.OverviewMarkers;
        Assert.Equal(0, markers[0].Fraction);
        Assert.Equal(1, markers[^1].Fraction);
        Assert.Equal(hasLabels, markers.Any(item => item.Label == "一周"));
        Assert.Equal(hasLabels, markers.Any(item => item.Label == "一天"));
        if (hasLabels)
        {
            AssertClose(TimelineScale.ToFraction(7 * 1440, span), Assert.Single(markers, item => item.Label == "一周").Fraction, 1e-10);
            AssertClose(TimelineScale.ToFraction(1440, span), Assert.Single(markers, item => item.Label == "一天").Fraction, 1e-10);
        }
        for (var index = 1; index < markers.Count; index++)
            Assert.True((markers[index].Fraction - markers[index - 1].Fraction) * rail >= 28);
        AssertClose(rail * (1 - TimelineScale.ToFraction(1440, span)), timeline.OverviewX(now) - timeline.OverviewX(now.AddDays(-1)), 1e-6);
        // The recent day is wider than the six days before it would be at the same speed.
        Assert.True(timeline.OverviewX(now) - timeline.OverviewX(now.AddDays(-1)) >
            (timeline.OverviewX(now.AddDays(-1)) - timeline.OverviewX(now.AddDays(-7))) / 6 * 3);
    });

    [Fact]
    public void OverviewOnlyKeepsTheUpperRailAndDropsTheDetailRailItsHandlesAndStatus() => InSta(() =>
    {
        var range = Range();
        var timeline = new RangeTimeline { DataContext = range, IsOverviewOnly = true, SegmentsSource = new[] { Segment(Start, Start.AddDays(1)) } };
        timeline.Measure(new Size(Width, RangeTimeline.OverviewOnlyHeight));
        timeline.Arrange(new Rect(0, 0, Width, RangeTimeline.OverviewOnlyHeight));
        timeline.UpdateLayout();
        Assert.Equal(RangeTimeline.OverviewOnlyHeight, timeline.ActualHeight);
        var handles = Descendants(timeline).OfType<Thumb>().ToArray();
        Assert.Equal(2, handles.Count(handle => handle.Visibility == Visibility.Visible));
        Assert.All(handles.Where(handle => handle.Visibility == Visibility.Visible),
            handle => Assert.StartsWith("Overview", AutomationProperties.GetAutomationId(handle)));
        Assert.Equal(Visibility.Collapsed, Assert.Single(Descendants(timeline).OfType<Canvas>()).Visibility);

        // Dragging an end shows its exact time under the upper rail, with no locator line to a lower rail.
        timeline.BeginInteraction(fine: false, end: false);
        timeline.MoveInteraction(timeline.OverviewX(Start.AddDays(-3)));
        timeline.UpdateLayout();
        var label = Descendants(timeline).OfType<Border>().Single(border => border.Name == "TimelineLocatorLabel");
        Assert.Equal(Visibility.Visible, label.Visibility);
        Assert.Equal(Visibility.Collapsed, Descendants(timeline).OfType<Border>().Single(border => border.Name == "TimelineLocatorLine").Visibility);
        Assert.Equal(Visibility.Collapsed, Descendants(timeline).OfType<Border>().Single(border => border.Name == "TimelineOriginDetail").Visibility);
        Assert.InRange(label.Margin.Top, timeline.OverviewRailY, RangeTimeline.OverviewOnlyHeight);
        timeline.EndInteraction();
        Assert.Equal(Start.AddDays(-3), range.StartUtcInclusive);
    });

    [Fact]
    public void AnOlderOverviewRescalesTheSameCurveAndKeepsTheRecentDayAtLeastAsWide() => InSta(() =>
    {
        var now = Start.AddDays(100);
        var range = new TimeRangeViewModel(now.AddDays(-120), now.AddDays(1), now.AddDays(-90), now,
            DisplayZone, new FixedTimeProvider(now));
        var timeline = new RangeTimeline { DataContext = range };
        Layout(timeline);
        const double span = 91 * 1440; // ninety selected days plus a day of margin
        Assert.Equal("更早", timeline.OverviewMarkers[0].Label);
        AssertClose(TimelineScale.ToFraction(7 * 1440, span), Assert.Single(timeline.OverviewMarkers, marker => marker.Label == "一周").Fraction);
        AssertClose(TimelineScale.ToFraction(1440, span), Assert.Single(timeline.OverviewMarkers, marker => marker.Label == "一天").Fraction);
        AssertClose(RangeTimeline.Gutter + RailWidth * TimelineScale.ToFraction(1440, span), timeline.OverviewX(now.AddDays(-1)));
        Assert.True(TimelineScale.ToFraction(1440, span) > TimelineScale.ToFraction(1440, 30 * 1440));
        Assert.InRange(timeline.OverviewX(range.StartUtcInclusive), RangeTimeline.Gutter, timeline.OverviewX(now.AddDays(-7)));
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SubMinutePointerMotionIsContinuousAndOnlySnapsWhenReleased(bool fine, bool end) => InSta(() =>
    {
        var range = new TimeRangeViewModel(Start.AddDays(-40), Start.AddDays(40), Start, Start.AddMinutes(10),
            DisplayZone, new FixedTimeProvider(Start.AddDays(10)));
        var segment = Segment(Start, Start.AddMinutes(10));
        var timeline = new RangeTimeline { DataContext = range, SegmentsSource = new[] { segment } };
        Layout(timeline);
        var frozen = timeline.DetailDomain;
        var origins = timeline.ConnectionGeometry.ToArray();
        var button = Assert.Single(Buttons(timeline));
        var segmentGeometry = (Canvas.GetLeft(button), button.Width, button.Visibility);
        var segmentColor = button.Background;
        var first = Start.AddMinutes(2).AddSeconds(5);
        var pointerStart = fine ? timeline.DetailX(first) : timeline.OverviewX(first);
        var pointerNext = fine ? timeline.DetailX(first.AddSeconds(5)) : timeline.OverviewX(first.AddSeconds(5));
        var detailPositions = new List<double>();

        timeline.BeginInteraction(fine, end);
        for (var index = 0; index < 5; index++)
        {
            // The lower rail is linear; the upper rail is a curve, so its pointer follows the curve.
            timeline.MoveInteraction(fine ? pointerStart + (pointerNext - pointerStart) * index : timeline.OverviewX(first.AddSeconds(index * 5)));
            Layout(timeline);
            AssertTimeClose(first.AddSeconds(index * 5), timeline.ActiveLocatorTime!.Value);
            Assert.Same(frozen, timeline.DetailDomain);
            Assert.Equal(origins[0], timeline.ConnectionGeometry[0]);
            Assert.Equal(origins[1], timeline.ConnectionGeometry[1]);
            Assert.Equal(segmentGeometry, (Canvas.GetLeft(button), button.Width, button.Visibility));
            Assert.Same(segmentColor, button.Background);
            Assert.Same(segment, button.DataContext);
            detailPositions.Add(timeline.PreviewDetailX!.Value);
        }
        var expectedDetailStep = RailWidth * 5 / TimeSpan.FromMinutes(10).TotalSeconds;
        for (var index = 1; index < detailPositions.Count; index++)
            AssertClose(expectedDetailStep, detailPositions[index] - detailPositions[index - 1], .001);

        timeline.EndInteraction();
        Layout(timeline);
        Assert.Equal(Start.AddMinutes(2), end ? range.EndUtcExclusive : range.StartUtcInclusive);
        AssertRefit(timeline, range);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CoarseInwardDragMovesTheLinkedLocatorInsideTheFrozenDetailDomainAtExactUtc(bool end) => InSta(() =>
    {
        var range = Range();
        var timeline = new RangeTimeline { DataContext = range };
        Layout(timeline);
        var frozen = timeline.DetailDomain!;
        var originConnections = timeline.ConnectionGeometry.ToArray();
        var target = Start.AddHours(end ? 36 : 12).AddSeconds(30);
        var selectedBefore = end ? range.StartUtcInclusive : range.EndUtcExclusive;

        timeline.BeginInteraction(fine: false, end);
        timeline.MoveInteraction(timeline.OverviewX(target));
        Layout(timeline);

        Assert.True(range.IsTimelineInteracting);
        AssertTimeClose(target, timeline.ActiveLocatorTime!.Value);
        Assert.Equal(TimeSpan.Zero, timeline.ActiveLocatorTime!.Value.Offset);
        Assert.Equal(selectedBefore, end ? range.StartUtcInclusive : range.EndUtcExclusive);
        Assert.Same(frozen, timeline.DetailDomain);
        AssertOriginAndPreview(timeline, originConnections, target, end);
        Assert.InRange(frozen.Fraction(target), .01, .99);
        AssertClose(RangeTimeline.Gutter + RailWidth * ((end ? .75 : .25) + 30d / TimeSpan.FromDays(2).TotalSeconds), timeline.DetailX(target));
        AssertLocator(timeline, target, end);
        foreach (var handle in Descendants(timeline).OfType<Thumb>())
        {
            var isLinkedEndpoint = AutomationProperties.GetAutomationId(handle).EndsWith(end ? "End" : "Start", StringComparison.Ordinal);
            Assert.Equal(new Thickness(isLinkedEndpoint ? 3 : 2), handle.BorderThickness);
            Assert.Equal(isLinkedEndpoint ? Color.FromRgb(244, 228, 241) : Colors.White,
                Assert.IsType<SolidColorBrush>(handle.Background).Color);
        }

        timeline.EndInteraction();
        Layout(timeline);
        AssertRefit(timeline, range);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OutsideDragKeepsTheOriginalDomainAndLinesUntilReleaseAndShowsAnOutsidePreview(bool end) => InSta(() =>
    {
        var range = Range();
        var timeline = new RangeTimeline { DataContext = range };
        Layout(timeline);
        var initial = timeline.DetailDomain!;
        var originConnections = timeline.ConnectionGeometry.ToArray();
        var outside = (end ? Start.AddDays(7) : Start.AddDays(-2)).AddSeconds(30);
        var farther = (end ? Start.AddDays(9) : Start.AddDays(-6)).AddSeconds(30);
        var reversed = (end ? Start.AddDays(1) : Start.AddHours(12)).AddSeconds(30);

        timeline.BeginInteraction(fine: false, end);
        timeline.MoveInteraction(timeline.OverviewX(outside));
        Layout(timeline);
        Assert.Same(initial, timeline.DetailDomain);
        AssertTimeClose(outside, timeline.ActiveLocatorTime!.Value);
        Assert.True(timeline.PreviewOutsideRange);
        AssertClose(end ? Width - RangeTimeline.Gutter + 7 : RangeTimeline.Gutter - 7, timeline.PreviewDetailX!.Value);
        AssertOriginAndPreview(timeline, originConnections, outside, end);
        AssertLocator(timeline, outside, end);

        timeline.MoveInteraction(timeline.OverviewX(reversed));
        Layout(timeline);
        AssertTimeClose(reversed, timeline.ActiveLocatorTime!.Value);
        Assert.Same(initial, timeline.DetailDomain);
        Assert.False(timeline.PreviewOutsideRange);
        AssertOriginAndPreview(timeline, originConnections, reversed, end);
        AssertLocator(timeline, reversed, end);

        timeline.MoveInteraction(timeline.OverviewX(farther));
        Layout(timeline);
        Assert.Same(initial, timeline.DetailDomain);
        AssertTimeClose(farther, timeline.ActiveLocatorTime!.Value);
        Assert.True(timeline.PreviewOutsideRange);
        AssertOriginAndPreview(timeline, originConnections, farther, end);
        timeline.MoveInteraction(timeline.OverviewX(reversed));
        Layout(timeline);
        Assert.Same(initial, timeline.DetailDomain);

        timeline.EndInteraction();
        Layout(timeline);
        AssertRefit(timeline, range);
        Assert.NotSame(initial, timeline.DetailDomain);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void BothLayersAndEndpointsFreezeOriginalSegmentsAndUseAThirdConnectionForPreview(bool fine, bool end) => InSta(() =>
    {
        var range = Range();
        var first = Segment(Start, Start.AddDays(1));
        var second = Segment(Start.AddDays(1), Start.AddDays(2));
        var source = new ObservableCollection<CoverageTimelineSegment> { first, second };
        var timeline = new RangeTimeline { DataContext = range, SegmentsSource = source };
        Layout(timeline);
        var buttons = Buttons(timeline);
        var originConnections = timeline.ConnectionGeometry.ToArray();
        var geometry = buttons.Select(button => (Canvas.GetLeft(button), button.Width, button.Visibility)).ToArray();
        var colors = buttons.Select(button => button.Background).ToArray();
        var frozen = timeline.DetailDomain;
        var target = Start.AddHours(end ? 36 : 12).AddSeconds(30);

        timeline.BeginInteraction(fine, end);
        timeline.MoveInteraction(fine ? timeline.DetailX(target) : timeline.OverviewX(target));
        Layout(timeline);
        AssertOriginAndPreview(timeline, originConnections, target, end);
        Assert.Equal(4, Descendants(timeline).OfType<Thumb>().Count());

        // Both a collection notification and a new binding source can arrive
        // while held. Neither may mutate the displayed old status track.
        source[0] = first with { State = CoverageTimelineState.Failed };
        source.Add(Segment(Start.AddDays(2), Start.AddDays(3)));
        Drain();
        var replacement = new ObservableCollection<CoverageTimelineSegment>
        {
            first with { State = CoverageTimelineState.NeedsContinuation },
            second with { State = CoverageTimelineState.Failed }
        };
        timeline.SegmentsSource = replacement;
        replacement[0] = replacement[0] with { State = CoverageTimelineState.Failed };
        Drain();
        Layout(timeline);
        Assert.Same(frozen, timeline.DetailDomain);
        Assert.Equal(2, Buttons(timeline).Length);
        for (var index = 0; index < buttons.Length; index++)
        {
            Assert.Same(buttons[index], Buttons(timeline)[index]);
            Assert.Equal(geometry[index], (Canvas.GetLeft(buttons[index]), buttons[index].Width, buttons[index].Visibility));
            Assert.Same(colors[index], buttons[index].Background);
            Assert.Same(index == 0 ? first : second, buttons[index].DataContext);
        }
        AssertOriginAndPreview(timeline, originConnections, target, end);

        timeline.EndInteraction();
        Layout(timeline);
        AssertRefit(timeline, range);
        Assert.All(Enumerable.Range(0, 2), index =>
        {
            Assert.Same(buttons[index], Buttons(timeline)[index]);
            Assert.Same(replacement[index], buttons[index].DataContext);
        });
        AssertAllPathsFollowTheirButtonColors(buttons);
    });

    [Fact]
    public void AnAlreadyQueuedMetadataUpdateIsDeferredAndUnloadingClearsTheOriginMarkers() => InSta(() =>
    {
        var range = Range();
        var original = Segment(Start, Start.AddDays(2));
        var source = new ObservableCollection<CoverageTimelineSegment> { original };
        var timeline = new RangeTimeline { DataContext = range, SegmentsSource = source };
        Layout(timeline);
        var button = Assert.Single(Buttons(timeline));
        var color = button.Background;
        source[0] = original with { State = CoverageTimelineState.Failed };
        timeline.BeginInteraction(fine: true, end: false);
        timeline.MoveInteraction(timeline.DetailX(Start.AddHours(12).AddSeconds(30)));
        Drain();
        Layout(timeline);
        Assert.Same(original, button.DataContext);
        Assert.Same(color, button.Background);
        timeline.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        Layout(timeline);
        AssertRefit(timeline, range);
        Assert.Same(source[0], button.DataContext);
    });

    [Fact]
    public void ExtremeViewportExpansionAndFractionEndpointsRemainBoundedAndRoundTripExactly()
    {
        var nearWholeRange = new PrecisionTimelineViewport(DateTimeOffset.MinValue.AddTicks(1), DateTimeOffset.MaxValue.AddTicks(-1));
        var expandedLeft = nearWholeRange.ExpandToInclude(DateTimeOffset.MinValue);
        var whole = expandedLeft.ExpandToInclude(DateTimeOffset.MaxValue);
        Assert.Equal(DateTimeOffset.MinValue, whole.StartUtc);
        Assert.Equal(DateTimeOffset.MaxValue, whole.EndUtc);
        Assert.Same(whole, whole.ExpandToInclude(Start));
        Assert.Equal(DateTimeOffset.MinValue, whole.At(0));
        Assert.Equal(DateTimeOffset.MaxValue, whole.At(1));
        Assert.Equal(DateTimeOffset.MinValue, whole.At(-double.MaxValue));
        Assert.Equal(DateTimeOffset.MaxValue, whole.At(double.MaxValue));
        foreach (var fraction in new[] { double.Epsilon, .25, .5, .75, double.BitDecrement(1) })
        {
            var instant = whole.At(fraction);
            Assert.InRange(instant.UtcTicks, whole.StartUtc.UtcTicks, whole.EndUtc.UtcTicks);
            Assert.InRange(whole.Fraction(instant), 0, 1);
            Assert.Equal(TimeSpan.Zero, instant.Offset);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => whole.At(double.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() => whole.At(double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => whole.At(double.NegativeInfinity));

        var oneTick = new PrecisionTimelineViewport(Start, Start.AddTicks(1));
        var wider = oneTick.ExpandToInclude(Start.AddMinutes(-1));
        Assert.True(wider.StartUtc <= Start.AddMinutes(-1));
        Assert.True(wider.EndUtc >= Start.AddTicks(1));
        Assert.Same(wider, wider.ExpandToInclude(Start));
    }

    [Fact]
    public void CachedSegmentsArePlacedByTheirOwnTimestampsAndClippedInsteadOfStretchedToANewScope() => InSta(() =>
    {
        var range = Range();
        // Deliberately unsorted, unequal durations and crossing both edges.
        // Array-index-based stretching cannot produce the required geometry.
        var before = Segment(Start.AddHours(-3), Start.AddHours(-1));
        var middle = Segment(Start.AddHours(12), Start.AddHours(30));
        var left = Segment(Start.AddHours(-2), Start.AddHours(6));
        var right = Segment(Start.AddHours(44), Start.AddHours(50));
        var after = Segment(Start.AddHours(50), Start.AddHours(51));
        var source = new ObservableCollection<CoverageTimelineSegment> { before, middle, left, right, after };
        var timeline = new RangeTimeline { DataContext = range, SegmentsSource = source };
        Layout(timeline);
        var buttons = Buttons(timeline);
        var originalDomain = timeline.DetailDomain!;

        Assert.Equal(Visibility.Collapsed, buttons[0].Visibility);
        Assert.Equal(Visibility.Collapsed, buttons[4].Visibility);
        AssertPosition(buttons[1], RailWidth * .25, RailWidth * .375);
        AssertPosition(buttons[2], 0, RailWidth * .125);
        AssertPosition(buttons[3], RailWidth * 44 / 48, RailWidth * 4 / 48);

        timeline.BeginInteraction(fine: false, end: false);
        timeline.MoveInteraction(timeline.OverviewX(Start.AddHours(12).AddSeconds(30)));
        Layout(timeline);
        Assert.Same(originalDomain, timeline.DetailDomain);
        AssertPosition(buttons[1], RailWidth * .25, RailWidth * .375);
        AssertPosition(buttons[2], 0, RailWidth * .125);

        timeline.EndInteraction();
        Layout(timeline);
        Assert.Equal(Start.AddHours(12), timeline.DetailDomain!.StartUtc);
        AssertPosition(buttons[1], 0, RailWidth * .5);
        Assert.Equal(Visibility.Collapsed, buttons[2].Visibility);
        AssertPosition(buttons[3], RailWidth * 32 / 36, RailWidth * 4 / 36);
        Assert.Equal(Visibility.Collapsed, buttons[4].Visibility);
        Assert.All(Enumerable.Range(0, source.Count), index => Assert.Same(buttons[index], Buttons(timeline)[index]));

        CoverageTimelineSegment? selected = null;
        timeline.SegmentSelected += (_, args) => selected = args.Segment;
        buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Same(middle, selected);
        Assert.Equal(Start.AddHours(12), range.StartUtcInclusive);
        Assert.Equal(Start.AddDays(2), range.EndUtcExclusive);
    });

    [Fact]
    public void All144NativeButtonsAreReusedWithNarrowFilledParallelogramsAndAccessibleCurrentData() => InSta(() =>
    {
        var range = Range();
        var source = new ObservableCollection<CoverageTimelineSegment>(Enumerable.Range(0, 144)
            .Select(index => Segment(Start.AddMinutes(index * 20), Start.AddMinutes((index + 1) * 20))));
        var timeline = new RangeTimeline { DataContext = range, SegmentsSource = source };
        Layout(timeline);
        var original = Buttons(timeline);
        Assert.Equal(144, original.Length);
        Assert.Equal(132, timeline.ActualHeight);
        Assert.All(original, AssertFilledParallelogram);
        Assert.All(original, button => Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(button))));

        source[0] = source[0] with { State = CoverageTimelineState.Failed };
        source[71] = source[71] with { State = CoverageTimelineState.NeedsContinuation };
        Drain();
        Layout(timeline);
        var updated = Buttons(timeline);
        Assert.Equal(144, updated.Length);
        Assert.All(Enumerable.Range(0, 144), index =>
        {
            Assert.Same(original[index], updated[index]);
            Assert.Same(source[index], updated[index].DataContext);
        });
        Assert.Contains(source[0].Label, AutomationProperties.GetName(updated[0]), StringComparison.Ordinal);
        Assert.Contains(source[71].Label, AutomationProperties.GetName(updated[71]), StringComparison.Ordinal);
        AssertAllPathsFollowTheirButtonColors(updated);

        range.StartLocalInclusive = Start.AddHours(12);
        Layout(timeline);
        var moved = Buttons(timeline);
        Assert.Equal(144, moved.Length);
        Assert.All(Enumerable.Range(0, 144), index => Assert.Same(original[index], moved[index]));
        Assert.Equal(Visibility.Collapsed, moved[0].Visibility);
        AssertPosition(moved[36], 0, RailWidth / 108);
        AssertClose(RailWidth / 3, Canvas.GetLeft(moved[72]));
    });

    private static TimeRangeViewModel Range() => new(Start.AddDays(-40), Start.AddDays(40), Start,
        Start.AddDays(2), DisplayZone, new FixedTimeProvider(Start.AddDays(10)));
    private static CoverageTimelineSegment Segment(DateTimeOffset start, DateTimeOffset end) =>
        new(start, end, CoverageTimelineState.Archived, []);
    private static Button[] Buttons(DependencyObject timeline) => Descendants(timeline).OfType<Button>().ToArray();
    private static T Named<T>(DependencyObject timeline, string name) where T : FrameworkElement =>
        Assert.Single(Descendants(timeline).OfType<T>(), element => element.Name == name);
    private static void AssertLocator(RangeTimeline timeline, DateTimeOffset at, bool end)
    {
        var line = Named<Border>(timeline, "TimelineLocatorLine");
        var label = Named<Border>(timeline, "TimelineLocatorLabel");
        var text = Named<TextBlock>(timeline, "TimelineLocatorTime");
        Assert.Equal(Visibility.Visible, line.Visibility);
        Assert.Equal(Visibility.Visible, label.Visibility);
        Assert.False(line.IsHitTestVisible); Assert.False(label.IsHitTestVisible);
        var x = timeline.PreviewDetailX!.Value;
        AssertClose(x, line.Margin.Left + line.ActualWidth / 2);
        // Test an interior locator's real rendered width, not a DesiredSize
        // that might accidentally include a previous left margin.
        if (x > 150 && x < Width - 150) AssertClose(x, label.Margin.Left + label.ActualWidth / 2, .5);
        Assert.Equal((end ? "止 " : "起 ") + TimeZoneInfo.ConvertTime(at, DisplayZone).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) +
            (timeline.PreviewOutsideRange ? " · 范围外" : string.Empty), text.Text);
        Assert.Equal("下层对应时间 " + text.Text, AutomationProperties.GetName(text));
    }
    private static void AssertOriginAndPreview(RangeTimeline timeline, TimelineConnection[] origins, DateTimeOffset at, bool end)
    {
        Assert.Equal(3, timeline.ConnectionGeometry.Count);
        Assert.Equal(origins[0], timeline.ConnectionGeometry[0]);
        Assert.Equal(origins[1], timeline.ConnectionGeometry[1]);
        var preview = timeline.ConnectionGeometry[2];
        Assert.True(preview.IsPreview);
        AssertClose(timeline.OverviewX(at), preview.Overview.X);
        AssertClose(timeline.PreviewDetailX!.Value, preview.Detail.X);
        Assert.Equal(RangeTimeline.OverviewY + 12, preview.Overview.Y);
        Assert.Equal(RangeTimeline.DetailY - 13, preview.Detail.Y);
        Assert.Equal(end ? Start.AddDays(2) : Start, timeline.OriginLocatorTime);
        var upper = Named<Border>(timeline, "TimelineOriginOverview");
        var lower = Named<Border>(timeline, "TimelineOriginDetail");
        Assert.Equal(Visibility.Visible, upper.Visibility);
        Assert.Equal(Visibility.Visible, lower.Visibility);
        Assert.False(upper.IsHitTestVisible); Assert.False(lower.IsHitTestVisible);
        Assert.False(upper.Focusable); Assert.False(lower.Focusable);
        AssertClose(origins[end ? 1 : 0].Overview.X, upper.Margin.Left + upper.ActualWidth / 2);
        AssertClose(origins[end ? 1 : 0].Detail.X, lower.Margin.Left + lower.ActualWidth / 2);
        Assert.Equal(Color.FromRgb(236, 232, 237), Assert.IsType<SolidColorBrush>(upper.Background).Color);
        Assert.Equal(Color.FromRgb(236, 232, 237), Assert.IsType<SolidColorBrush>(lower.Background).Color);
        AssertLocator(timeline, at, end);
    }
    private static void AssertRefit(RangeTimeline timeline, TimeRangeViewModel range)
    {
        Assert.False(range.IsTimelineInteracting);
        Assert.Null(timeline.ActiveLocatorTime);
        Assert.Null(timeline.OriginLocatorTime);
        Assert.Null(timeline.PreviewDetailX);
        Assert.Equal(2, timeline.ConnectionGeometry.Count);
        Assert.Equal(range.StartUtcInclusive, timeline.DetailDomain!.StartUtc);
        Assert.Equal(range.EndUtcExclusive, timeline.DetailDomain.EndUtc);
        AssertClose(RangeTimeline.Gutter, timeline.DetailX(range.StartUtcInclusive));
        AssertClose(Width - RangeTimeline.Gutter, timeline.DetailX(range.EndUtcExclusive));
        Assert.Equal(Visibility.Collapsed, Named<Border>(timeline, "TimelineLocatorLine").Visibility);
        Assert.Equal(Visibility.Collapsed, Named<Border>(timeline, "TimelineLocatorLabel").Visibility);
        Assert.Equal(Visibility.Collapsed, Named<Border>(timeline, "TimelineOriginOverview").Visibility);
        Assert.Equal(Visibility.Collapsed, Named<Border>(timeline, "TimelineOriginDetail").Visibility);
    }
    private static void AssertPosition(Button button, double left, double width)
    {
        Assert.Equal(Visibility.Visible, button.Visibility);
        Assert.IsType<Canvas>(VisualTreeHelper.GetParent(button));
        AssertClose(left, Canvas.GetLeft(button));
        AssertClose(width, button.Width);
        AssertClose(16, button.Height);
    }
    private static void AssertFilledParallelogram(Button button)
    {
        button.ApplyTemplate();
        var path = Assert.Single(Descendants(button).OfType<ShapePath>());
        Assert.Equal(6.5, path.Width); Assert.Equal(16, path.Height);
        Assert.Null(path.Stroke);
        Assert.IsType<SolidColorBrush>(path.Fill);
        Assert.Equal(new Rect(0, 0, 6.5, 16), path.Data.Bounds);
        var figure = Assert.Single(path.Data.GetFlattenedPathGeometry().Figures);
        Assert.True(figure.IsClosed); Assert.True(figure.IsFilled);
        Assert.Equal(new Point(3, 0), figure.StartPoint);
        Assert.DoesNotContain(Descendants(button), child => child is System.Windows.Shapes.Rectangle);
    }
    private static void AssertAllPathsFollowTheirButtonColors(IEnumerable<Button> buttons)
    {
        foreach (var button in buttons)
        {
            var path = Assert.Single(Descendants(button).OfType<ShapePath>());
            Assert.Equal(Assert.IsType<SolidColorBrush>(button.Background).Color, Assert.IsType<SolidColorBrush>(path.Fill).Color);
        }
    }
    private static void AssertClose(double expected, double actual, double tolerance = .01) =>
        Assert.InRange(actual, expected - tolerance, expected + tolerance);
    private static void AssertTimeClose(DateTimeOffset expected, DateTimeOffset actual) =>
        Assert.InRange(Math.Abs((actual - expected).TotalMilliseconds), 0, .01);
    private static void Layout(FrameworkElement element)
    { element.Measure(new Size(Width, 132)); element.Arrange(new Rect(0, 0, Width, 132)); element.UpdateLayout(); }
    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var descendant in Descendants(VisualTreeHelper.GetChild(root, index))) yield return descendant;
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The synthetic linked locator check timed out.");
        failure?.Throw();
    }
    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    { public override DateTimeOffset GetUtcNow() => now; }
}
