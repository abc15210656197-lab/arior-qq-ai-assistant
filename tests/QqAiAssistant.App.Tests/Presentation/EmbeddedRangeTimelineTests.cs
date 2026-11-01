using System.Collections.ObjectModel;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Automation;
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
public sealed class EmbeddedRangeTimelineTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-20T00:00:00Z");
    private const double Width = 900;

    [Fact]
    public void StandaloneGeometryAndDefaultHeightRemainUnchanged() => InSta(() =>
    {
        var timeline = new RangeTimeline { DataContext = Range() };
        Layout(timeline, 132);
        Assert.False(timeline.IsEmbeddedComposerLayout);
        Assert.Equal(132, timeline.Height);
        Assert.Equal(132, timeline.MinHeight);
        Assert.Equal(27, RangeTimeline.OverviewY);
        Assert.Equal(88, RangeTimeline.DetailY);
        Assert.Equal(27, timeline.OverviewRailY);
        Assert.Equal(88, timeline.DetailRailY);
        Assert.NotNull(timeline.Background);
        Assert.Equal(2, timeline.VisibleConnections.Count);
    });

    [Theory]
    [InlineData(184)]
    [InlineData(224)]
    [InlineData(280)]
    public void EmbeddedRailsHandlesSegmentsAndLocatorFollowTheComposerEdges(double height) => InSta(() =>
    {
        var range = Range();
        var timeline = Embedded(range, [Segment(Start, Start.AddDays(2))]);
        timeline.Height = height;
        Layout(timeline, height);
        Assert.Equal(184, timeline.MinHeight);
        Assert.Equal(27, timeline.OverviewRailY);
        Assert.Equal(height - 26, timeline.DetailRailY);
        Assert.Null(timeline.Background);
        Assert.Equal(2, timeline.ConnectionGeometry.Count);
        Assert.Empty(timeline.VisibleConnections);
        foreach (var handle in Descendants(timeline).OfType<Thumb>())
        {
            var fine = AutomationProperties.GetAutomationId(handle).StartsWith("Detail", StringComparison.Ordinal);
            Assert.Equal((fine ? height - 26 : 27) - 12, handle.Margin.Top);
        }
        var segment = Assert.Single(Descendants(timeline).OfType<Button>());
        var band = Assert.IsType<Canvas>(VisualTreeHelper.GetParent(segment));
        Assert.Equal(height - 34, band.Margin.Top);
        Assert.Equal(16, segment.Height);
        Assert.All(timeline.ConnectionGeometry, connection =>
        {
            Assert.Equal(39, connection.Overview.Y);
            Assert.Equal(height - 39, connection.Detail.Y);
        });

        timeline.BeginInteraction(true, false);
        timeline.MoveInteraction(timeline.DetailX(Start.AddHours(12)));
        Layout(timeline, height);
        Assert.Equal(3, timeline.VisibleConnections.Count);
        var locator = Descendants(timeline).OfType<Border>().Single(item => item.Name == "TimelineLocatorLine");
        var label = Descendants(timeline).OfType<Border>().Single(item => item.Name == "TimelineLocatorLabel");
        Assert.Equal(height - 44, locator.Margin.Top);
        Assert.Equal(30, locator.Height);
        Assert.Equal(height - 68, label.Margin.Top);
        Assert.True(label.Margin.Top > timeline.OverviewRailY + 12);
        timeline.EndInteraction();
        Assert.Empty(timeline.VisibleConnections);
    });

    [Fact]
    public void OnlyRailBandsInterceptInputAndTheMiddlePassesThroughToTheEditor() => InSta(() =>
    {
        var editor = new TextBox { Text = "必须仍可编辑的草稿", Background = Brushes.White };
        var timeline = Embedded(Range());
        var root = new Grid { Width = Width, Height = 184 };
        root.Children.Add(editor);
        root.Children.Add(timeline);
        Panel.SetZIndex(timeline, 2);
        Layout(root, 184);

        foreach (var y in new[] { timeline.OverviewRailY - 13, timeline.OverviewRailY + 13,
                     timeline.DetailRailY - 13, timeline.DetailRailY + 13 })
        {
            var hit = VisualTreeHelper.HitTest(root, new Point(450, y))?.VisualHit;
            Assert.NotNull(hit);
            Assert.True(IsWithin(hit!, timeline), $"Rail hit at y={y} must reach the timeline.");
        }
        var middle = VisualTreeHelper.HitTest(root, new Point(450, 90))?.VisualHit;
        Assert.NotNull(middle);
        Assert.True(IsWithin(middle!, editor), "The overlay must not consume clicks in the composer middle.");
        Assert.False(IsWithin(middle!, timeline));
        Assert.Equal("必须仍可编辑的草稿", editor.Text);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void DragWithinOneOverviewSectionKeepsLinearDetailLinksGrayOriginsAndFrozenColorGeometry(bool fine, bool end) => InSta(() =>
    {
        var range = Range();
        var oldSegment = Segment(Start, Start.AddDays(2));
        var segments = new ObservableCollection<CoverageTimelineSegment> { oldSegment };
        var timeline = Embedded(range, segments);
        Layout(timeline, 184);
        var segmentButton = Assert.Single(Descendants(timeline).OfType<Button>());
        var originalSegmentBounds = (Canvas.GetLeft(segmentButton), segmentButton.Width, segmentButton.Height);
        var originalColor = segmentButton.Background;
        var originalConnections = timeline.ConnectionGeometry.ToArray();
        var originalDomain = timeline.DetailDomain;
        var positions = new List<double>();

        timeline.BeginInteraction(fine, end);
        // These instants stay in one overview section; crossing sections intentionally changes its scale.
        for (var index = 0; index < 5; index++)
        {
            var at = Start.AddHours(12 + index * 6).AddSeconds(30);
            timeline.MoveInteraction(fine ? timeline.DetailX(at) : timeline.OverviewX(at));
            Layout(timeline, 184);
            Assert.Same(originalDomain, timeline.DetailDomain);
            Assert.Equal(originalConnections[0], timeline.ConnectionGeometry[0]);
            Assert.Equal(originalConnections[1], timeline.ConnectionGeometry[1]);
            Assert.Equal(3, timeline.VisibleConnections.Count);
            Assert.True(timeline.VisibleConnections[2].IsPreview);
            Assert.Equal(39, timeline.VisibleConnections[2].Overview.Y);
            Assert.Equal(145, timeline.VisibleConnections[2].Detail.Y);
            Assert.InRange(Math.Abs((timeline.ActiveLocatorTime!.Value - at).TotalMilliseconds), 0, .01);
            positions.Add(timeline.PreviewDetailX!.Value);
            Assert.Equal(originalSegmentBounds, (Canvas.GetLeft(segmentButton), segmentButton.Width, segmentButton.Height));
            Assert.Same(originalColor, segmentButton.Background);
        }
        var step = positions[1] - positions[0];
        for (var index = 2; index < positions.Count; index++)
            Assert.InRange(Math.Abs(positions[index] - positions[index - 1] - step), 0, .001);
        var gray = Descendants(timeline).OfType<Border>().Where(item => item.Name.StartsWith("TimelineOrigin", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, gray.Length);
        Assert.All(gray, item => Assert.Equal(Visibility.Visible, item.Visibility));
        var replacement = Segment(Start, Start.AddDays(2), CoverageTimelineState.Failed);
        segments.Clear();
        segments.Add(replacement);
        Assert.Same(oldSegment, segmentButton.DataContext);

        timeline.EndInteraction();
        Layout(timeline, 184);
        Assert.False(range.IsTimelineInteracting);
        Assert.Empty(timeline.VisibleConnections);
        Assert.Equal(2, timeline.ConnectionGeometry.Count);
        Assert.Same(segmentButton, Assert.Single(Descendants(timeline).OfType<Button>()));
        Assert.Same(replacement, segmentButton.DataContext);
        Assert.All(gray, item => Assert.Equal(Visibility.Collapsed, item.Visibility));
        Assert.Equal(range.StartUtcInclusive, timeline.DetailDomain!.StartUtc);
        Assert.Equal(range.EndUtcExclusive, timeline.DetailDomain.EndUtc);
    });

    [Fact]
    public void KeyboardPrecisionDoesNotChangeInEmbeddedMode() => InSta(() =>
    {
        var range = Range();
        var timeline = Embedded(range);
        Layout(timeline, 184);
        timeline.Nudge(true, false, 1, false);
        Assert.Equal(Start.AddMinutes(1), range.StartUtcInclusive);
        timeline.Nudge(true, false, 1, true);
        Assert.Equal(Start.AddMinutes(16), range.StartUtcInclusive);
        timeline.Nudge(false, true, -1, false);
        Assert.Equal(Start.AddDays(2).AddMinutes(-15), range.EndUtcExclusive);
        Assert.False(range.IsTimelineInteracting);
        Assert.Empty(timeline.VisibleConnections);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LostCaptureOrUnloadEndsTheInteractionAndHidesThePreview(bool unload) => InSta(() =>
    {
        var range = Range();
        var timeline = Embedded(range);
        Layout(timeline, 184);
        timeline.BeginInteraction(true, false);
        timeline.MoveInteraction(timeline.DetailX(Start.AddHours(12).AddSeconds(30)));
        Assert.True(range.IsTimelineInteracting);
        if (unload) timeline.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        else timeline.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.LostMouseCaptureEvent });
        Assert.False(range.IsTimelineInteracting);
        Assert.Null(timeline.ActiveLocatorTime);
        Assert.Empty(timeline.VisibleConnections);
        Assert.Equal(Start.AddHours(12), range.StartUtcInclusive);
    });

    private static RangeTimeline Embedded(TimeRangeViewModel range, IEnumerable<CoverageTimelineSegment>? segments = null) =>
        new() { IsEmbeddedComposerLayout = true, DataContext = range, SegmentsSource = segments };

    private static TimeRangeViewModel Range() => new(Start.AddDays(-40), Start.AddDays(40), Start, Start.AddDays(2),
        TimeZoneInfo.Utc, new FixedTimeProvider(Start.AddDays(10)), allowSampleFallback: false);

    private static CoverageTimelineSegment Segment(DateTimeOffset start, DateTimeOffset end,
        CoverageTimelineState state = CoverageTimelineState.RequestFinished) => new(start, end, state, []);

    private static bool IsWithin(DependencyObject item, DependencyObject ancestor)
    {
        for (DependencyObject? current = item; current is not null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, ancestor)) return true;
        return false;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static void Layout(FrameworkElement element, double height)
    {
        element.Measure(new Size(Width, height));
        element.Arrange(new Rect(0, 0, Width, height));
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The synthetic embedded timeline check timed out.");
        failure?.Throw();
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    { public override DateTimeOffset GetUtcNow() => now; }
}
