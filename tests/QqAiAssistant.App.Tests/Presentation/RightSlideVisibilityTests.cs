using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class RightSlideVisibilityTests
{
    [Fact]
    public void SurfaceEntersFromRightAndStaysVisibleUntilItExitsRight() => InSta(() =>
    {
        var surface = Surface();
        using var host = AttachToHiddenRenderHost(surface);
        using var transition = new RightSlideTransition(surface, () => true);
        transition.SetOpen(true);
        Layout(surface);
        surface.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        Assert.Equal(Visibility.Visible, surface.Visibility);
        Assert.True(Offset(surface).X > 0);
        Assert.True(PumpUntil(() => Offset(surface).X == 0 && surface.Opacity == 1));
        var exitFrames = new List<(Visibility Visibility, double X)>();
        EventHandler sample = (_, _) => exitFrames.Add((surface.Visibility, Offset(surface).X));
        CompositionTarget.Rendering += sample;
        transition.SetOpen(false);
        Assert.Equal(Visibility.Visible, surface.Visibility);
        Assert.False(surface.IsHitTestVisible);
        Assert.True(PumpUntil(() => surface.Visibility == Visibility.Collapsed));
        CompositionTarget.Rendering -= sample;
        Assert.Equal(0, Offset(surface).X);
        // Every frame drawn before the surface collapses shows it still visible and never left of its place.
        var visibleFrames = exitFrames.TakeWhile(frame => frame.Visibility == Visibility.Visible).ToArray();
        Assert.All(visibleFrames, frame => Assert.True(frame.X >= 0));
        // The first frame only starts the clock. While other test projects load the CPU, frames can be so
        // sparse that the next one already ends the 190 ms exit; any frame between them must show movement.
        if (visibleFrames.Length >= 2) Assert.Contains(visibleFrames, frame => frame.X > 0);
    });

    [Fact]
    public void ReopeningDuringExitReversesFromCurrentPositionAndCannotBeHiddenByOldCompletion() => InSta(() =>
    {
        var surface = Surface();
        using var host = AttachToHiddenRenderHost(surface);
        using var transition = new RightSlideTransition(surface, () => true);
        transition.SetOpen(true); Layout(surface);
        surface.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        Assert.True(PumpUntil(() => Offset(surface).X == 0 && surface.Opacity == 1));
        // Reopen inside the first drawn frame that shows the exit under way. Under heavy load a whole exit can
        // fit between two frames; then repeat, and finally reopen before the exit's first frame instead.
        double? leavingPosition = null;
        for (var attempt = 0; attempt < 5 && leavingPosition is null; attempt++)
        {
            EventHandler reopen = (_, _) =>
            {
                if (leavingPosition is not null || surface.Visibility != Visibility.Visible || Offset(surface).X <= 0) return;
                leavingPosition = Offset(surface).X;
                transition.SetOpen(true);
                Assert.InRange(Math.Abs(Offset(surface).X - leavingPosition.Value), 0, 1);
            };
            CompositionTarget.Rendering += reopen;
            transition.SetOpen(false);
            Assert.True(PumpUntil(() => leavingPosition is not null || surface.Visibility == Visibility.Collapsed));
            CompositionTarget.Rendering -= reopen;
            if (leavingPosition is null) { transition.SetOpen(true); Assert.True(PumpUntil(() => Offset(surface).X == 0 && surface.Opacity == 1)); }
        }
        if (leavingPosition is null)
        {
            // No frame caught the exit under way: reverse before its first frame, which must still
            // start from where the surface is now rather than jumping to either end.
            transition.SetOpen(false);
            var current = Offset(surface).X;
            transition.SetOpen(true);
            Assert.InRange(Math.Abs(Offset(surface).X - current), 0, 1);
        }
        Assert.True(surface.IsHitTestVisible);
        Assert.True(PumpUntil(() => Offset(surface).X == 0 && surface.Opacity == 1));
        Pump(240); // past the old exit's end: its completion must not hide the reopened surface
        Assert.Equal(Visibility.Visible, surface.Visibility);
        Assert.Equal(0, Offset(surface).X); Assert.Equal(1, surface.Opacity);
    });

    [Fact]
    public void ReducedMotionIsImmediateAndExistingTransformAndInputBindingArePreserved() => InSta(() =>
    {
        var surface = Surface();
        var scale = new ScaleTransform(0.98, 0.98);
        surface.RenderTransform = scale;
        var binding = new Binding(nameof(InputOption.Allow)) { Source = new InputOption() };
        BindingOperations.SetBinding(surface, UIElement.IsHitTestVisibleProperty, binding);
        using var transition = new RightSlideTransition(surface, () => false);
        transition.SetOpen(true);
        Assert.Equal(Visibility.Visible, surface.Visibility); Assert.Equal(0, Offset(surface).X);
        Assert.Same(scale, ((TransformGroup)surface.RenderTransform).Children[0]);
        transition.SetOpen(false);
        Assert.Equal(Visibility.Collapsed, surface.Visibility); Assert.Equal(1, surface.Opacity);
        Assert.Same(binding, BindingOperations.GetBindingBase(surface, UIElement.IsHitTestVisibleProperty));
    });

    [Fact]
    public void AnimatedCloseRestoresInputBindingAndUnloadingCancelsPendingCompletion() => InSta(() =>
    {
        var surface = Surface();
        using var host = AttachToHiddenRenderHost(surface);
        var binding = new Binding(nameof(InputOption.Allow)) { Source = new InputOption() };
        BindingOperations.SetBinding(surface, UIElement.IsHitTestVisibleProperty, binding);
        using var transition = new RightSlideTransition(surface, () => true);
        transition.SetOpen(true); Layout(surface);
        surface.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent)); Pump(330);
        transition.SetOpen(false); Pump(60);
        surface.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        Assert.Equal(Visibility.Collapsed, surface.Visibility);
        Assert.Same(binding, BindingOperations.GetBindingBase(surface, UIElement.IsHitTestVisibleProperty));
        transition.SetOpen(true); Layout(surface);
        surface.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent)); Pump(330);
        Assert.Equal(Visibility.Visible, surface.Visibility);
    });

    [Fact]
    public void StartupNoticeDisplayKeepsItsTextAndCommandsWhileTheSourceDismissesIt() => InSta(() =>
    {
        var now = new DateTimeOffset(2026, 11, 14, 0, 0, 0, TimeSpan.Zero);
        var range = new TimeRangeViewModel(now.AddDays(-2), now, now.AddDays(-1), now,
            TimeZoneInfo.Utc, allowSampleFallback: false);
        using var viewModel = new MainWindowViewModel(new LocalMessageQueryService(new InMemoryMessageCatalog()), [], range);
        viewModel.ReportStartupSyncLimitations("合成群：启动补查未完成。");
        var display = WorkspaceNoticeDisplay.Capture(viewModel);
        display.DismissWorkspaceNoticeCommand.Execute(null);
        Assert.False(viewModel.HasWorkspaceNotice);
        Assert.Equal("合成群：启动补查未完成。", display.WorkspaceNoticeMessage);
        Assert.Same(viewModel.RetrySyncFromNoticeCommand, display.RetrySyncFromNoticeCommand);
        viewModel.ReportStartupSyncLimitations("新的合成通知。");
        var next = WorkspaceNoticeDisplay.Capture(viewModel);
        Assert.Equal("新的合成通知。", next.WorkspaceNoticeMessage);
        Assert.Equal("合成群：启动补查未完成。", display.WorkspaceNoticeMessage);
    });

    [Fact]
    public void FullWidthSurfaceUsesParentWidthOnFirstOpenBeforeMeasuring() => InSta(() =>
    {
        var hostGrid = new Grid { Width = 1000, Height = 600 };
        var overlay = new Grid { Visibility = Visibility.Collapsed };
        hostGrid.Children.Add(overlay);
        using var host = AttachToHiddenRenderHost(hostGrid);
        hostGrid.Measure(new Size(1000, 600));
        hostGrid.Arrange(new Rect(0, 0, 1000, 600));
        hostGrid.UpdateLayout();
        Assert.Equal(0, overlay.ActualWidth);
        Assert.True(double.IsPositiveInfinity(overlay.MaxWidth));

        using var transition = new RightSlideTransition(overlay, () => true);
        overlay.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        transition.SetOpen(true);

        // Full-width overlays must travel from the host's full width (+24px margin), not the narrow 360px fallback.
        Assert.True(Offset(overlay).X >= 1000, $"Expected first-open travel >= 1000px, got {Offset(overlay).X:F1}px.");
        Assert.True(PumpUntil(() => Offset(overlay).X == 0 && overlay.Opacity == 1));
    });

    private static Border Surface() => new()
    {
        Width = 240, Height = 90, MaxWidth = 240, Visibility = Visibility.Collapsed,
        Margin = new Thickness(0, 0, 20, 0), Child = new TextBlock { Text = "Synthetic floating notification" }
    };
    private static TranslateTransform Offset(FrameworkElement surface) =>
        (TranslateTransform)((TransformGroup)surface.RenderTransform).Children.Last();
    private static HwndSource AttachToHiddenRenderHost(FrameworkElement surface) =>
        new(new HwndSourceParameters("Arior floating-surface test")
        {
            Width = 400, Height = 200, WindowStyle = unchecked((int)0x80000000)
        }) { RootVisual = surface };
    private static void Layout(FrameworkElement surface)
    { surface.Measure(new Size(400, 200)); surface.Arrange(new Rect(0, 0, 240, 90)); surface.UpdateLayout(); }
    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start(); Dispatcher.PushFrame(frame);
    }
    private static bool PumpUntil(Func<bool> condition, int timeoutMilliseconds = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) return false;
            Pump(5);
        }
        return true;
    }
    public sealed class InputOption { public bool Allow => true; }
    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "Synthetic floating-surface animation timed out.");
        failure?.Throw();
    }
}
