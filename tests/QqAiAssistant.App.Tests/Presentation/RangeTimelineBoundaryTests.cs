using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class RangeTimelineBoundaryTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 10, 8, 0, 0, TimeSpan.Zero);
    private const double Width = 900;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PickingUpAndReleasingAHandleWithoutMovingPreservesExactCapturedSeconds(bool fine, bool end) => InSta(() =>
    {
        var range = Range(Start.AddSeconds(17), Start.AddHours(2).AddSeconds(47));
        var timeline = Timeline(range);
        var before = (range.StartUtcInclusive, range.EndUtcExclusive, range.FollowNow);
        var changes = 0;
        range.RangeChanged += (_, _) => changes++;

        timeline.BeginInteraction(fine, end);
        timeline.EndInteraction();
        timeline.Nudge(fine, end, 0, false);

        Assert.Equal(before, (range.StartUtcInclusive, range.EndUtcExclusive, range.FollowNow));
        Assert.Equal(0, changes);
        Assert.False(range.IsTimelineInteracting);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CrossingOrApproachingTheOtherEndpointKeepsAtLeastOneMinute(bool end) => InSta(() =>
    {
        var range = Range(Start.AddSeconds(17), Start.AddHours(2).AddSeconds(47));
        var timeline = Timeline(range);
        var opposite = end ? range.StartUtcInclusive : range.EndUtcExclusive;
        var target = opposite.AddSeconds(end ? 20 : -20);
        timeline.BeginInteraction(true, end);
        timeline.MoveInteraction(timeline.DetailX(target));
        Assert.Equal(TimeSpan.FromMinutes(1), range.EndUtcExclusive - range.StartUtcInclusive);
        Assert.Equal(opposite, end ? range.StartUtcInclusive : range.EndUtcExclusive);

        timeline.MoveInteraction(end ? -1000 : Width + 1000);
        Assert.Equal(TimeSpan.FromMinutes(1), range.EndUtcExclusive - range.StartUtcInclusive);
        timeline.EndInteraction();
        Assert.True(range.IsValid);
        Assert.True(range.EndUtcExclusive - range.StartUtcInclusive >= TimeSpan.FromMinutes(1));
        Assert.Equal(opposite, end ? range.StartUtcInclusive : range.EndUtcExclusive);
    });

    [Fact]
    public void ASourceWindowShorterThanOneMinuteRemainsPositiveAndCannotEscapeItsBounds() => InSta(() =>
    {
        var end = Start.AddSeconds(30);
        var range = new TimeRangeViewModel(Start, end, TimeZoneInfo.Utc, new Clock(end), allowSampleFallback: false);
        var timeline = Timeline(range);
        for (var index = 0; index < 8; index++)
        {
            timeline.Nudge(true, index % 2 == 0, index % 3 == 0 ? -1 : 1, true);
            timeline.BeginInteraction(true, index % 2 == 0);
            timeline.MoveInteraction(index % 2 == 0 ? -1000 : Width + 1000);
            timeline.EndInteraction();
            Assert.True(range.IsValid);
            Assert.Equal(Start, range.StartUtcInclusive);
            Assert.Equal(end, range.EndUtcExclusive);
        }
    });

    [Fact]
    public void DeterministicMixedPointerAndKeyboardOperationsPreserveAValidBoundedInterval() => InSta(() =>
    {
        var lower = Start.AddHours(-12);
        var upper = Start.AddHours(12);
        var range = new TimeRangeViewModel(lower, upper, Start, Start.AddHours(2), TimeZoneInfo.Utc,
            new Clock(upper), allowSampleFallback: false);
        var timeline = Timeline(range);
        var random = new Random(27617);
        for (var index = 0; index < 200; index++)
        {
            var fine = random.Next(2) == 0;
            var end = random.Next(2) == 0;
            if (index % 3 == 0) timeline.Nudge(fine, end, random.Next(2) == 0 ? -1 : 1, random.Next(2) == 0);
            else
            {
                timeline.BeginInteraction(fine, end);
                timeline.MoveInteraction(-Width + random.NextDouble() * Width * 3);
                Assert.True(range.IsValid);
                timeline.EndInteraction();
            }
            Assert.InRange(range.StartUtcInclusive, lower, upper);
            Assert.InRange(range.EndUtcExclusive, lower, upper);
            Assert.True(range.EndUtcExclusive - range.StartUtcInclusive >= TimeSpan.FromMinutes(1));
            Assert.False(range.IsTimelineInteracting);
            Assert.Equal(range.StartUtcInclusive, timeline.DetailDomain!.StartUtc);
            Assert.Equal(range.EndUtcExclusive, timeline.DetailDomain.EndUtc);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NudgesAndCoarseDragsSaturateAtRepresentableDateBoundaries(bool latest) => InSta(() =>
    {
        var lower = latest ? DateTimeOffset.MaxValue.AddMinutes(-3) : DateTimeOffset.MinValue;
        var upper = latest ? DateTimeOffset.MaxValue : DateTimeOffset.MinValue.AddMinutes(3);
        var range = new TimeRangeViewModel(lower, upper, TimeZoneInfo.Utc, new Clock(upper), allowSampleFallback: false);
        var timeline = Timeline(range);

        timeline.Nudge(true, false, -1, true);
        timeline.Nudge(true, true, 1, true);
        timeline.BeginInteraction(false, false);
        timeline.MoveInteraction(-1000);
        timeline.EndInteraction();

        Assert.True(range.IsValid);
        Assert.Equal(lower, range.StartUtcInclusive);
        Assert.Equal(upper, range.EndUtcExclusive);
    });

    [Fact]
    public void StatusButtonArrowKeysDoNotChangeDatesButTimelineAndHandleKeysStillWork() => InSta(() =>
    {
        var range = Range();
        var timeline = Timeline(range, [Segment(Start, Start.AddHours(2))]);
        var button = Assert.Single(Buttons(timeline));
        var start = range.StartUtcInclusive;
        var end = range.EndUtcExclusive;
        var key = KeyArgs(Key.Right, Keyboard.KeyDownEvent);
        button.RaiseEvent(key);
        Assert.False(key.Handled);
        Assert.Equal(start, range.StartUtcInclusive);
        Assert.Equal(end, range.EndUtcExclusive);
        Assert.False(range.IsTimelineInteracting);

        timeline.RaiseEvent(KeyArgs(Key.Right, Keyboard.KeyDownEvent));
        Assert.Equal(start.AddMinutes(15), range.StartUtcInclusive);
        var fineStart = Handles(timeline).Single(handle => AutomationProperties.GetAutomationId(handle) == "DetailStart");
        var handleKey = KeyArgs(Key.Left, Keyboard.PreviewKeyDownEvent);
        fineStart.RaiseEvent(handleKey);
        Assert.True(handleKey.Handled);
        Assert.True(range.StartUtcInclusive < start.AddMinutes(15));
        Assert.Equal(end, range.EndUtcExclusive);
    });

    [Fact]
    public void AKeyboardNudgeCannotReplaceOrEndAnActivePointerGesture() => InSta(() =>
    {
        var range = Range();
        var timeline = Timeline(range);
        timeline.BeginInteraction(true, false);
        timeline.MoveInteraction(timeline.DetailX(Start.AddMinutes(30)));
        var captured = (range.StartUtcInclusive, range.EndUtcExclusive, timeline.DetailDomain);
        timeline.Nudge(true, true, -1, true);
        Assert.True(range.IsTimelineInteracting);
        Assert.Equal(captured, (range.StartUtcInclusive, range.EndUtcExclusive, timeline.DetailDomain));
        timeline.EndInteraction();
        Assert.False(range.IsTimelineInteracting);
    });

    [Theory]
    [InlineData("invalid")]
    [InlineData("detached")]
    [InlineData("disabled")]
    public void InvalidDetachedOrDisabledTimelinesExposeNoEditableHandlesOrStaleStatusActions(string mode) => InSta(() =>
    {
        var range = Range();
        var timeline = Timeline(range, [Segment(Start, Start.AddHours(2), CoverageTimelineState.Failed)]);
        var handles = Handles(timeline);
        var button = Assert.Single(Buttons(timeline));
        var selected = 0;
        timeline.SegmentSelected += (_, _) => selected++;
        var before = (range.StartUtcInclusive, range.EndUtcExclusive);
        if (mode == "invalid") range.EndLocalText = string.Empty;
        else if (mode == "detached") timeline.DataContext = null;
        else timeline.IsEnabled = false;
        Layout(timeline);

        Assert.All(handles, handle =>
        {
            Assert.Equal(Visibility.Collapsed, handle.Visibility);
            Assert.False(handle.IsEnabled);
            Assert.False(new ThumbAutomationPeer(handle).IsEnabled());
        });
        Assert.False(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        timeline.BeginInteraction(true, false);
        timeline.Nudge(true, true, 1, false);
        Assert.Equal(0, selected);
        Assert.Equal(before, (range.StartUtcInclusive, range.EndUtcExclusive));
        Assert.False(range.IsTimelineInteracting);

        if (mode == "invalid") range.EndLocalText = "2026-11-10 10:00";
        else if (mode == "detached") timeline.DataContext = range;
        else timeline.IsEnabled = true;
        Layout(timeline);
        Assert.Equal(handles, Handles(timeline));
        Assert.All(handles, handle =>
        {
            Assert.Equal(Visibility.Visible, handle.Visibility);
            Assert.True(handle.IsEnabled);
            Assert.True(new ThumbAutomationPeer(handle).IsEnabled());
            Assert.NotEmpty(AutomationProperties.GetName(handle));
        });
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, selected);
    });

    [Fact]
    public void StatusActionsAreUnavailableDuringDraggingWithoutChangingTheirColorOrIdentity() => InSta(() =>
    {
        var range = Range();
        var segment = Segment(Start, Start.AddHours(2), CoverageTimelineState.Failed);
        var timeline = Timeline(range, [segment]);
        var button = Assert.Single(Buttons(timeline));
        var color = button.Background;
        var selections = 0;
        timeline.SegmentSelected += (_, _) => selections++;
        timeline.BeginInteraction(true, false);
        Assert.False(button.IsEnabled);
        Assert.Same(color, button.Background);
        Assert.Same(segment, button.DataContext);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(0, selections);
        timeline.EndInteraction();
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(1, selections);
    });

    [Fact]
    public void InvalidatingTheRangeDuringADragEndsTheGestureAndHidesItsAccessibleHandles() => InSta(() =>
    {
        var range = Range();
        var timeline = Timeline(range);
        timeline.BeginInteraction(true, false);
        range.StartLocalText = "invalid date";
        Assert.False(range.IsTimelineInteracting);
        Assert.Null(timeline.ActiveLocatorTime);
        Assert.All(Handles(timeline), handle => Assert.False(handle.IsEnabled));
    });

    [Fact]
    public void HalfOpenSegmentsDoNotExposeStatesTouchingOnlyAnExcludedBoundary() => InSta(() =>
    {
        var range = Range();
        var segments = new[]
        {
            Segment(Start.AddHours(-1), Start, CoverageTimelineState.Failed),
            Segment(Start, Start.AddHours(2), CoverageTimelineState.RequestFinished),
            Segment(Start.AddHours(2), Start.AddHours(3), CoverageTimelineState.Failed)
        };
        var timeline = Timeline(range, segments);
        var buttons = Buttons(timeline);
        Assert.Equal(Visibility.Collapsed, buttons[0].Visibility);
        Assert.Equal(Visibility.Visible, buttons[1].Visibility);
        Assert.Equal(Visibility.Collapsed, buttons[2].Visibility);
        Assert.Equal(0, Canvas.GetLeft(buttons[1]), 8);
        Assert.Equal(Width - RangeTimeline.Gutter * 2, buttons[1].Width, 8);
        var selections = new List<CoverageTimelineSegment>();
        timeline.SegmentSelected += (_, args) => selections.Add(args.Segment);
        foreach (var button in buttons) button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Same(segments[1], Assert.Single(selections));
    });

    [Fact]
    public void DenseAdjacentSegmentsHaveNoGapsOrOverlapsAndKeepFailedBucketAccessible() => InSta(() =>
    {
        var end = Start.AddMinutes(CoverageTimelinePlanner.DisplayBucketCount);
        var range = Range(Start, end);
        var segments = Enumerable.Range(0, CoverageTimelinePlanner.DisplayBucketCount).Select(index =>
            Segment(Start.AddMinutes(index), Start.AddMinutes(index + 1),
                index == 71 ? CoverageTimelineState.Failed : CoverageTimelineState.RequestFinished)).ToArray();
        var timeline = Timeline(range, segments);
        var buttons = Buttons(timeline);
        Assert.Equal(144, buttons.Length);
        Assert.All(buttons, button => Assert.Equal(Visibility.Visible, button.Visibility));
        Assert.Equal(0, Canvas.GetLeft(buttons[0]), 8);
        for (var index = 1; index < buttons.Length; index++)
            Assert.Equal(Canvas.GetLeft(buttons[index - 1]) + buttons[index - 1].Width, Canvas.GetLeft(buttons[index]), 8);
        Assert.Equal(Width - RangeTimeline.Gutter * 2, Canvas.GetLeft(buttons[^1]) + buttons[^1].Width, 8);
        Assert.Contains("请求失败", AutomationProperties.GetName(buttons[71]));
        Assert.Contains("请求失败", Assert.IsType<string>(buttons[71].ToolTip));
        CoverageTimelineSegment? selected = null;
        timeline.SegmentSelected += (_, args) => selected = args.Segment;
        buttons[71].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Same(segments[71], selected);
    });

    [Fact]
    public void PickingUpTheNowHandleDoesNotAdvanceItsCaptureButAnExplicitEdgeMoveDoes() => InSta(() =>
    {
        var clock = new Clock(Start.AddHours(2).AddSeconds(23));
        var range = new TimeRangeViewModel(Start.AddDays(-1), Start.AddDays(2), Start, clock.Now,
            TimeZoneInfo.Utc, clock, allowSampleFallback: false) { FollowNow = true };
        var timeline = Timeline(range);
        var captured = range.EndUtcExclusive;
        clock.Now = clock.Now.AddMinutes(12);
        timeline.BeginInteraction(false, true);
        timeline.EndInteraction();
        Assert.Equal(captured, range.EndUtcExclusive);
        timeline.BeginInteraction(false, true);
        timeline.MoveInteraction(Width + 100);
        timeline.EndInteraction();
        Assert.True(range.FollowNow);
        Assert.Equal(clock.Now, range.EndUtcExclusive);
        Assert.Equal("现在", timeline.OverviewMarkers[^1].Label);
    });

    [Fact]
    public void AManualFutureEndpointIsNotLabeledNowOrCollapsedByDraggingItsRightEdge() => InSta(() =>
    {
        var clock = new Clock(Start);
        var range = new TimeRangeViewModel(Start.AddDays(-1), Start.AddDays(2), Start.AddHours(1), Start.AddHours(2),
            TimeZoneInfo.Utc, clock, allowSampleFallback: false);
        var timeline = Timeline(range);
        Assert.Equal("结束", timeline.OverviewMarkers[^1].Label);
        timeline.BeginInteraction(false, true);
        timeline.MoveInteraction(Width + 100);
        timeline.EndInteraction();
        Assert.True(range.IsValid);
        Assert.False(range.FollowNow);
        Assert.Equal(Start.AddHours(1), range.StartUtcInclusive);
        Assert.Equal(Start.AddHours(2), range.EndUtcExclusive);
    });

    [Fact]
    public void AClockRollbackDuringAnEdgeDragCannotMoveTheEndBeforeTheStart() => InSta(() =>
    {
        var clock = new Clock(Start.AddHours(2));
        var range = new TimeRangeViewModel(Start.AddDays(-1), Start.AddDays(2), Start, clock.Now,
            TimeZoneInfo.Utc, clock, allowSampleFallback: false) { FollowNow = true };
        var timeline = Timeline(range);
        timeline.BeginInteraction(false, true);
        clock.Now = Start.AddMinutes(-1);
        timeline.MoveInteraction(Width + 100);
        timeline.EndInteraction();
        Assert.True(range.IsValid);
        Assert.False(range.FollowNow);
        Assert.Equal(Start, range.StartUtcInclusive);
        Assert.Equal(Start.AddMinutes(1), range.EndUtcExclusive);
    });

    private static TimeRangeViewModel Range(DateTimeOffset? start = null, DateTimeOffset? end = null) =>
        new(Start.AddDays(-2), Start.AddDays(2), start ?? Start, end ?? Start.AddHours(2),
            TimeZoneInfo.Utc, new Clock(Start.AddHours(12)), allowSampleFallback: false);
    private static RangeTimeline Timeline(TimeRangeViewModel range, IEnumerable<CoverageTimelineSegment>? segments = null)
    {
        var timeline = new RangeTimeline { DataContext = range, SegmentsSource = segments };
        Layout(timeline);
        return timeline;
    }
    private static CoverageTimelineSegment Segment(DateTimeOffset start, DateTimeOffset end,
        CoverageTimelineState state = CoverageTimelineState.Archived) => new(start, end, state, []);
    private static Thumb[] Handles(RangeTimeline timeline) => Descendants(timeline).OfType<Thumb>().ToArray();
    private static Button[] Buttons(RangeTimeline timeline) => Descendants(timeline).OfType<Button>().ToArray();
    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
    private static KeyEventArgs KeyArgs(Key key, RoutedEvent routedEvent) =>
        new(Keyboard.PrimaryDevice, new SyntheticPresentationSource(), 0, key) { RoutedEvent = routedEvent };
    private sealed class SyntheticPresentationSource : PresentationSource
    {
        public override Visual RootVisual { get; set; } = new DrawingVisual();
        public override bool IsDisposed => false;
        protected override CompositionTarget GetCompositionTargetCore() => null!;
    }
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private static void Layout(FrameworkElement element)
    {
        element.Measure(new Size(Width, 132));
        element.Arrange(new Rect(0, 0, Width, 132));
        element.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
        element.UpdateLayout();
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The synthetic timeline boundary check timed out.");
        failure?.Throw();
    }
}
