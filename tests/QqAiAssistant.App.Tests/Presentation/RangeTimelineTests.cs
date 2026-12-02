using System.Collections.ObjectModel;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class RangeTimelineTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-20T00:00:00Z");

    [Fact]
    public void Viewport_is_linear_bounded_and_retains_minute_precision()
    {
        var viewport = new PrecisionTimelineViewport(Start, Start.AddHours(1));
        Assert.Equal(0.5, viewport.Fraction(Start.AddMinutes(30)));
        Assert.Equal(Start.AddMinutes(1), viewport.At(1d / 60));
        Assert.Equal(Start, viewport.At(-1));
        Assert.Equal(Start.AddHours(1), viewport.At(2));
        Assert.Equal(Start.AddMinutes(12), PrecisionTimelineViewport.WholeMinute(Start.AddMinutes(12).AddSeconds(42)));
        Assert.Throws<ArgumentException>(() => new PrecisionTimelineViewport(Start, Start));
        Assert.Throws<ArgumentOutOfRangeException>(() => viewport.At(double.NaN));
    }

    [Fact]
    public void Fine_drag_freezes_the_domain_then_expands_the_new_selection() => InSta(() =>
    {
        var range = Range();
        var timeline = new RangeTimeline { DataContext = range };
        Layout(timeline);
        timeline.BeginInteraction(true, false);
        var domain = timeline.DetailDomain!;
        Assert.True(range.IsTimelineInteracting);
        timeline.MoveInteraction(14 + (900 - 28) * .25);
        Assert.Equal(Start.AddHours(12), range.StartUtcInclusive);
        Assert.Same(domain, timeline.DetailDomain);
        Assert.Equal(.25, domain.Fraction(range.StartUtcInclusive));
        Assert.InRange(timeline.DetailX(range.StartUtcInclusive), 231.9, 232.1);
        timeline.EndInteraction();
        Assert.False(range.IsTimelineInteracting);
        Assert.Equal(range.StartUtcInclusive, timeline.DetailDomain!.StartUtc);
        Assert.Equal(14, timeline.DetailX(range.StartUtcInclusive));
        Assert.Equal(886, timeline.DetailX(range.EndUtcExclusive));
    });

    [Fact]
    public void Fine_keyboard_steps_one_minute_and_large_steps_fifteen() => InSta(() =>
    {
        var range = Range();
        var timeline = new RangeTimeline { DataContext = range };
        Layout(timeline);
        timeline.Nudge(true, false, 1, false);
        Assert.Equal(Start.AddMinutes(1), range.StartUtcInclusive);
        timeline.Nudge(true, false, 1, true);
        Assert.Equal(Start.AddMinutes(16), range.StartUtcInclusive);
        timeline.Nudge(false, true, -1, false);
        Assert.Equal(Start.AddDays(2).AddMinutes(-15), range.EndUtcExclusive);
        Assert.False(range.IsTimelineInteracting);
    });

    [Fact]
    public void Following_now_stays_at_the_right_edge_after_redraw_and_resize_without_changing_the_captured_range() => InSta(() =>
    {
        var clock = new Clock(Start.AddDays(2).AddSeconds(23));
        var range = new TimeRangeViewModel(Start.AddDays(-30), Start.AddDays(30), Start,
            clock.Now, TimeZoneInfo.Utc, clock, allowSampleFallback: false) { FollowNow = true };
        var timeline = new RangeTimeline { DataContext = range };
        Layout(timeline);
        AssertEndPinned(timeline, range);
        var capturedEnd = range.EndUtcExclusive;
        var changes = 0;
        range.RangeChanged += (_, _) => changes++;

        clock.Now = clock.Now.AddHours(12);
        timeline.SegmentsSource = new[] { new CoverageTimelineSegment(Start, capturedEnd, CoverageTimelineState.Archived, []) };
        Layout(timeline, 1200);
        AssertEndPinned(timeline, range);
        Assert.Equal(capturedEnd, range.EndUtcExclusive);
        Assert.Equal(0, changes);

        range.RefreshFollowingNow();
        Layout(timeline, 1200);
        Assert.Equal(clock.Now, range.EndUtcExclusive);
        Assert.Equal(1, changes);
        AssertEndPinned(timeline, range);
    });

    [Fact]
    public void A_manual_historical_end_keeps_its_time_position_instead_of_being_pinned() => InSta(() =>
    {
        var clock = new Clock(Start.AddDays(2));
        var range = new TimeRangeViewModel(Start.AddDays(-30), Start.AddDays(30), Start,
            clock.Now, TimeZoneInfo.Utc, clock, allowSampleFallback: false) { FollowNow = true };
        range.EndLocalExclusive = Start.AddDays(1);
        var timeline = new RangeTimeline { DataContext = range };
        Layout(timeline);
        var previousPosition = timeline.OverviewX(range.EndUtcExclusive);
        Assert.False(range.FollowNow);
        Assert.True(previousPosition < timeline.ActualWidth - RangeTimeline.Gutter);

        clock.Now = clock.Now.AddHours(12);
        timeline.SegmentsSource = Array.Empty<CoverageTimelineSegment>();
        Layout(timeline);
        Assert.Equal(Start.AddDays(1), range.EndUtcExclusive);
        Assert.True(timeline.OverviewX(range.EndUtcExclusive) < previousPosition);
        var endHandle = Descendants(timeline).OfType<Thumb>().Single(handle =>
            AutomationProperties.GetAutomationId(handle) == "OverviewEnd");
        Assert.Equal(timeline.OverviewX(range.EndUtcExclusive), endHandle.Margin.Left + endHandle.Width / 2, 6);
    });

    [Fact]
    public void Dragging_the_start_preserves_the_pinned_now_end_but_dragging_the_end_left_selects_history() => InSta(() =>
    {
        var clock = new Clock(Start.AddDays(2));
        var range = new TimeRangeViewModel(Start.AddDays(-30), Start.AddDays(30), Start,
            clock.Now, TimeZoneInfo.Utc, clock, allowSampleFallback: false) { FollowNow = true };
        var capturedEnd = range.EndUtcExclusive;
        var timeline = new RangeTimeline { DataContext = range };
        Layout(timeline);
        clock.Now = clock.Now.AddHours(2);

        timeline.BeginInteraction(false, false);
        timeline.MoveInteraction(RangeTimeline.Gutter + (900 - RangeTimeline.Gutter * 2) * .8);
        Assert.True(range.FollowNow);
        AssertEndPinned(timeline, range);
        timeline.EndInteraction();
        Assert.True(range.StartUtcInclusive > Start);
        Assert.True(range.FollowNow);
        Assert.Equal(capturedEnd, range.EndUtcExclusive);
        AssertEndPinned(timeline, range);

        timeline.BeginInteraction(false, true);
        timeline.MoveInteraction(RangeTimeline.Gutter + (900 - RangeTimeline.Gutter * 2) * .9);
        timeline.EndInteraction();
        Assert.False(range.FollowNow);
        Assert.True(range.EndUtcExclusive < capturedEnd);
        Assert.True(timeline.OverviewX(range.EndUtcExclusive) < timeline.ActualWidth - RangeTimeline.Gutter);
    });

    [Fact]
    public void Native_handles_and_segment_buttons_preserve_accessible_clicks_and_fixed_height() => InSta(() =>
    {
        var range = Range();
        var segment = new CoverageTimelineSegment(Start, Start.AddDays(2), CoverageTimelineState.Archived, []);
        var segments = new ObservableCollection<CoverageTimelineSegment> { segment };
        var timeline = new RangeTimeline { DataContext = range, SegmentsSource = segments };
        Layout(timeline);
        Assert.Equal(132, timeline.ActualHeight);
        Assert.Equal(4, Descendants(timeline).OfType<Thumb>().Count());
        CoverageTimelineSegment? selected = null;
        timeline.SegmentSelected += (_, args) => selected = args.Segment;
        var button = Assert.Single(Descendants(timeline).OfType<Button>());
        Assert.Contains("有归档", AutomationProperties.GetName(button));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Same(segment, selected);
        Assert.Equal(Start, range.StartUtcInclusive);
        segments.Clear();
        Drain();
        Layout(timeline);
        Assert.Equal(132, timeline.ActualHeight);
        Assert.Empty(Descendants(timeline).OfType<Button>());
        timeline.BeginInteraction(true, true);
        timeline.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        Assert.False(range.IsTimelineInteracting);
    });

    [Fact]
    public void FineCoverageUsesDenseSlashButtonsAndReusesTheirNativeElements() => InSta(() =>
    {
        var segments = new ObservableCollection<CoverageTimelineSegment>(Enumerable.Range(0, CoverageTimelinePlanner.DisplayBucketCount)
            .Select(index => new CoverageTimelineSegment(Start.AddMinutes(index), Start.AddMinutes(index + 1), CoverageTimelineState.Archived, [])));
        var timeline = new RangeTimeline { DataContext = Range(), SegmentsSource = segments };
        Layout(timeline);
        var buttons = Descendants(timeline).OfType<Button>().ToArray();
        Assert.Equal(144, buttons.Length);
        Assert.Equal(144, Descendants(timeline).OfType<System.Windows.Shapes.Path>().Count());
        var changed = new CoverageTimelineSegment(Start, Start.AddMinutes(1), CoverageTimelineState.Failed, []);
        segments[0] = changed;
        Drain();
        Layout(timeline);
        Assert.Same(buttons[0], Descendants(timeline).OfType<Button>().First());
        Assert.Same(changed, buttons[0].DataContext);
    });

    [Fact]
    public void Stop_button_only_appears_during_an_active_request_and_duplicate_color_track_is_removed()
    {
        XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        var stop = layout.Descendants(ns + "Button").Single(element =>
            (string?)element.Attribute(xaml + "Name") == "ComposerStopButton");
        Assert.Equal("{Binding CancelAiCommand}", (string?)stop.Attribute("Command"));
        var style = stop.Element(ns + "Button.Style")!.Element(ns + "Style")!;
        Assert.Contains(style.Elements(ns + "Setter"), setter =>
            (string?)setter.Attribute("Property") == "Visibility" && (string?)setter.Attribute("Value") == "Collapsed");
        Assert.Contains(style.Descendants(ns + "DataTrigger"), trigger =>
            (string?)trigger.Attribute("Binding") == "{Binding IsAiBusy}" && (string?)trigger.Attribute("Value") == "True" &&
            trigger.Elements(ns + "Setter").Any(setter => (string?)setter.Attribute("Property") == "Visibility" &&
                (string?)setter.Attribute("Value") == "Visible"));
        Assert.DoesNotContain(layout.Descendants(ns + "ItemsControl"), element =>
            (string?)element.Attribute("ItemsSource") == "{Binding CoverageTimelineSegments}");
    }

    private static TimeRangeViewModel Range() => new(Start.AddDays(-30), Start.AddDays(30), Start, Start.AddDays(2), TimeZoneInfo.Utc);
    private static void Layout(FrameworkElement element, double width = 900)
    { element.Measure(new Size(width, 132)); element.Arrange(new Rect(0, 0, width, 132)); element.UpdateLayout(); }
    private static void AssertEndPinned(RangeTimeline timeline, TimeRangeViewModel range)
    {
        var rightEdge = timeline.ActualWidth - RangeTimeline.Gutter;
        var endHandle = Descendants(timeline).OfType<Thumb>().Single(handle =>
            AutomationProperties.GetAutomationId(handle) == "OverviewEnd");
        Assert.Equal(rightEdge, endHandle.Margin.Left + endHandle.Width / 2, 6);
        Assert.Equal(rightEdge, timeline.OverviewX(range.EndUtcExclusive), 6);
        Assert.Equal(rightEdge, timeline.ConnectionGeometry[1].Overview.X, 6);
        Assert.Equal(rightEdge, timeline.ConnectionGeometry[1].Detail.X, 6);
    }
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The synthetic linked timeline check timed out.");
        failure?.Throw();
    }
}
