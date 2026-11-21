using System.Collections.ObjectModel;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Tests.Presentation;

/// <summary>Synthetic brushes and bars only; no storage or network. Content is hosted in a hidden off-screen HwndSource.</summary>
[Collection(WpfLayoutCollection.Name)]
public sealed class CoverageLoadingBrushTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-20T00:00:00Z");
    private static readonly Color LoadingBase = Color.FromRgb(0xB9, 0xCC, 0xDF);

    [Fact]
    public void TheLoadingBrushIsARepeatingGradientThatRestsUntilSomethingLoadingIsShown() => InSta(() =>
    {
        var shimmer = CoverageTimelinePalette.CreateShimmer(animate: true);
        var brush = Assert.IsType<LinearGradientBrush>(shimmer.Brush);
        // An animated brush cannot be frozen; its clock updates the brush without any OnRender.
        Assert.False(brush.IsFrozen);
        Assert.Equal(GradientSpreadMethod.Repeat, brush.SpreadMethod);
        Assert.Equal(BrushMappingMode.RelativeToBoundingBox, brush.MappingMode);
        var shift = Assert.IsType<TranslateTransform>(brush.RelativeTransform);
        // No clock until a consumer reports a loading block on screen; at rest it is the plain loading colour.
        Assert.False(shimmer.IsRunning);
        Assert.False(shift.HasAnimatedProperties);
        Assert.All(brush.GradientStops, stop => Assert.Equal(LoadingBase, stop.Color));
    });

    [Fact]
    public void TheSweepRunsOnlyWhileAtLeastOneConsumerShowsLoadingAndRestartsWhenOneReturns() => InSta(() =>
    {
        var shimmer = CoverageTimelinePalette.CreateShimmer(animate: true);
        var brush = Assert.IsType<LinearGradientBrush>(shimmer.Brush);
        var shift = Assert.IsType<TranslateTransform>(brush.RelativeTransform);
        object first = new(), second = new();

        shimmer.SetShown(first, true);
        Assert.True(shimmer.IsRunning);
        Assert.True(shift.HasAnimatedProperties);
        Assert.Contains(brush.GradientStops, stop => stop.Color != LoadingBase);

        shimmer.SetShown(second, true);
        shimmer.SetShown(first, false);
        Assert.True(shimmer.IsRunning);
        Assert.Equal(1, shimmer.ShownCount);

        // The last consumer leaves: the clock is removed, not merely paused, and the brush rests as plain colour.
        shimmer.SetShown(second, false);
        Assert.False(shimmer.IsRunning);
        Assert.False(shift.HasAnimatedProperties);
        Assert.All(brush.GradientStops, stop => Assert.Equal(LoadingBase, stop.Color));
        // Reporting "not shown" twice changes nothing.
        shimmer.SetShown(second, false);
        Assert.Equal(0, shimmer.ShownCount);

        shimmer.SetShown(first, true);
        Assert.True(shimmer.IsRunning);
        Assert.True(shift.HasAnimatedProperties);
    });

    [Fact]
    public void WithAnimationsOffTheLoadingBrushIsAStaticFrozenSoftBlueThatNeverStartsAClock() => InSta(() =>
    {
        var shimmer = CoverageTimelinePalette.CreateShimmer(animate: false);
        var brush = Assert.IsType<SolidColorBrush>(shimmer.Brush);
        Assert.True(brush.IsFrozen);
        Assert.Equal(LoadingBase, brush.Color);
        shimmer.SetShown(new object(), true);
        Assert.False(shimmer.IsRunning);
        Assert.IsType<SolidColorBrush>(CoverageTimelinePalette.CreateLoading(animate: false));
    });

    [Fact]
    public void OneLoadingBrushIsSharedByTheLegendBarsAndTimelineOnAThread() => InSta(() =>
    {
        Assert.Same(CoverageTimelinePalette.For(CoverageTimelineState.Loading), CoverageTimelinePalette.For(CoverageTimelineState.Loading));
    });

    [Fact]
    public void ResultStatesStaySolidAndFrozen() => InSta(() =>
    {
        foreach (var state in Enum.GetValues<CoverageTimelineState>().Where(item => item != CoverageTimelineState.Loading))
        {
            var brush = Assert.IsType<SolidColorBrush>(CoverageTimelinePalette.For(state));
            Assert.True(brush.IsFrozen);
        }
    });

    [Fact]
    public void ALegendAloneDoesNotKeepTheSweepRunning() => InSta(() =>
    {
        CoverageTimelinePalette.UseLoadingShimmer(animate: true);
        using var host = new OffScreenHost(new CoverageLegend());
        Drain();
        Assert.True(host.Root.IsVisible);
        Assert.False(CoverageTimelinePalette.IsLoadingShimmerRunning);
    });

    [Fact]
    public void ABarCountsOnlyWhileItIsOnScreenWithALoadingBlock() => InSta(() =>
    {
        CoverageTimelinePalette.UseLoadingShimmer(animate: true);
        var bar = new CoverageBar { Width = 300, Segments = Bar(CoverageTimelineState.Loading) };
        // The settings host is hidden, not collapsed, when settings close: its bars stay in the tree.
        var page = new Grid { Children = { bar } };
        Assert.False(CoverageTimelinePalette.IsLoadingShimmerRunning);
        var host = new OffScreenHost(new StackPanel { Children = { page } });
        try
        {
            Drain();
            Assert.True(bar.ShowsLoading, $"Bar not reported as showing loading: IsVisible={bar.IsVisible} page={page.IsVisible} root={host.Root.IsVisible} segs={bar.Segments?.Count} state={bar.Segments?[0].State}");
            Assert.True(CoverageTimelinePalette.IsLoadingShimmerRunning);

            page.Visibility = Visibility.Hidden;
            Drain();
            Assert.False(bar.IsVisible);
            Assert.False(CoverageTimelinePalette.IsLoadingShimmerRunning);

            page.Visibility = Visibility.Visible;
            Drain();
            Assert.True(CoverageTimelinePalette.IsLoadingShimmerRunning);

            // The read arrives: nothing loading is left on screen.
            bar.Segments = Bar(CoverageTimelineState.Archived);
            Assert.False(CoverageTimelinePalette.IsLoadingShimmerRunning);
            bar.Segments = Bar(CoverageTimelineState.Loading);
            Assert.True(CoverageTimelinePalette.IsLoadingShimmerRunning);

            // Removed from the tree (a category rebuilt, a template recycled): it stops counting.
            page.Children.Remove(bar);
            Drain();
            Assert.False(CoverageTimelinePalette.IsLoadingShimmerRunning);
        }
        finally { host.Dispose(); }
        Assert.False(CoverageTimelinePalette.IsLoadingShimmerRunning);
    });

    [Fact]
    public void TheTimelineCountsOnlyWhileItsLoadingSegmentsAreOnScreen() => InSta(() =>
    {
        CoverageTimelinePalette.UseLoadingShimmer(animate: true);
        var segments = new ObservableCollection<CoverageTimelineSegment>(Enumerable.Range(0, 4)
            .Select(index => new CoverageTimelineSegment(Start.AddHours(index * 12), Start.AddHours(index * 12 + 12), CoverageTimelineState.Loading, [])));
        var timeline = new RangeTimeline
        {
            Width = 900, DataContext = new TimeRangeViewModel(Start.AddDays(-30), Start.AddDays(30), Start, Start.AddDays(2), TimeZoneInfo.Utc),
            SegmentsSource = segments
        };
        using var host = new OffScreenHost(timeline);
        Drain();
        Assert.True(timeline.ShowsLoading, $"Timeline not reported as showing loading: IsVisible={timeline.IsVisible} root={host.Root.IsVisible} actualWidth={timeline.ActualWidth:F0}");
        Assert.True(CoverageTimelinePalette.IsLoadingShimmerRunning);

        timeline.Visibility = Visibility.Hidden;
        Drain();
        Assert.False(CoverageTimelinePalette.IsLoadingShimmerRunning);
        timeline.Visibility = Visibility.Visible;
        Drain();
        Assert.True(CoverageTimelinePalette.IsLoadingShimmerRunning);

        for (var index = 0; index < segments.Count; index++)
            segments[index] = segments[index] with { State = CoverageTimelineState.Archived };
        Drain();
        Assert.False(timeline.ShowsLoading);
        Assert.False(CoverageTimelinePalette.IsLoadingShimmerRunning);
    });

    private static IReadOnlyList<CoverageBarSegment> Bar(CoverageTimelineState state) =>
        [new(Start, Start.AddHours(2), state, "合成会话", ["10001"], "合成")];

    // Layout, Loaded and visibility updates arrive in dispatcher passes: wait until idle.
    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

    /// <summary>
    /// Hosts content in a hidden HwndSource. The root of a presentation source is visible when its own Visibility is
    /// Visible and it is connected to the source, so these checks do not depend on the desktop actually showing a
    /// top-level window: in full-suite runs an off-screen Window sometimes never became visible at all.
    /// </summary>
    private sealed class OffScreenHost : IDisposable
    {
        private const int PopupStyle = unchecked((int)0x80000000); // WS_POPUP, without WS_VISIBLE
        private readonly HwndSource _source;

        internal OffScreenHost(UIElement content)
        {
            _source = new HwndSource(new HwndSourceParameters("CoverageLoadingBrushTests", 1000, 300)
            {
                PositionX = -10000, PositionY = -10000, WindowStyle = PopupStyle
            });
            Root = new Border { Width = 1000, Height = 300, Child = content };
            _source.RootVisual = Root;
        }

        internal FrameworkElement Root { get; }

        public void Dispose()
        {
            _source.RootVisual = null;
            _source.Dispose();
        }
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
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The synthetic brush check timed out.");
        failure?.Throw();
    }
}
