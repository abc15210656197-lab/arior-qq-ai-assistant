using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Tests.Presentation;

[Collection(WpfLayoutCollection.Name)]
public sealed class MotionSymmetryTests
{
    [Fact]
    public void MotionReveal_preserves_foreign_transform_and_respects_reduced_motion() => InSta(() =>
    {
        var scale = new ScaleTransform(0.95, 0.95);
        var foreign = new Border { Visibility = Visibility.Visible, RenderTransform = scale };
        MotionReveal.Play(foreign, offsetY: 8, offsetX: 4, durationMs: 180, animationsEnabled: () => true);
        Assert.Same(scale, foreign.RenderTransform);

        var reduced = new Border { Visibility = Visibility.Visible, Opacity = 0.2 };
        MotionReveal.Play(reduced, offsetY: 8, offsetX: 0, durationMs: 180, animationsEnabled: () => false);
        Assert.Equal(1d, reduced.Opacity);
        Assert.True(reduced.RenderTransform is null or MatrixTransform { Matrix.IsIdentity: true });

        var plain = new Border { Visibility = Visibility.Visible };
        MotionReveal.Play(plain, offsetY: 6, offsetX: 0, durationMs: 160, animationsEnabled: () => true);
        Assert.IsType<TranslateTransform>(plain.RenderTransform);
    });

    [Fact]
    public void MotionReveal_is_rotated_tracks_angle_without_clobbering_foreign_transform() => InSta(() =>
    {
        var chevron = new TextBlock { Text = ">" };
        MotionReveal.SetIsRotated(chevron, true);
        var rotate = Assert.IsType<RotateTransform>(chevron.RenderTransform);
        Assert.Equal(90d, rotate.Angle);
        Assert.Equal(new Point(0.5, 0.5), chevron.RenderTransformOrigin);

        MotionReveal.SetIsRotated(chevron, false);
        Assert.Equal(0d, rotate.Angle);

        var foreign = new TranslateTransform(4, 0);
        var other = new Border { RenderTransform = foreign };
        MotionReveal.SetIsRotated(other, true);
        Assert.Same(foreign, other.RenderTransform);
    });

    [Fact]
    public void StorageConfirmationOverlay_reopen_during_close_stays_visible_and_settles_cleanly() => InSta(() =>
    {
        var overlay = new StorageConfirmationOverlay();
        var hostGrid = new Grid { Width = 640, Height = 480 };
        hostGrid.Children.Add(overlay);
        using var host = new HwndSource(new HwndSourceParameters("Arior confirmation motion test")
        {
            Width = 640, Height = 480, WindowStyle = unchecked((int)0x80000000)
        }) { RootVisual = hostGrid };
        hostGrid.Measure(new Size(640, 480));
        hostGrid.Arrange(new Rect(0, 0, 640, 480));
        hostGrid.UpdateLayout();
        overlay.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

        var first = new StorageConfirmation("清理缓存", "删除", true, "准备中…", _ => { }, _ => { });
        overlay.Confirmation = first;
        Assert.Equal(Visibility.Visible, overlay.Visibility);
        Assert.True(overlay.IsHitTestVisible);
        Assert.IsType<ScaleTransform>(overlay.Card.RenderTransform);
        Assert.Equal(new Point(0.5, 0.5), overlay.Card.RenderTransformOrigin);

        // Close and immediately reopen before the exit settles: stale completion must not collapse it.
        overlay.Confirmation = null;
        var second = new StorageConfirmation("再次确认", "删除", true, "准备中…", _ => { }, _ => { });
        overlay.Confirmation = second;
        Pump(240);
        Assert.Equal(Visibility.Visible, overlay.Visibility);
        Assert.True(overlay.IsHitTestVisible);
        Assert.Same(second, overlay.Card.DataContext);

        // Final close collapses cleanly and clears DataContext.
        overlay.Confirmation = null;
        Assert.True(PumpUntil(() => overlay.Visibility == Visibility.Collapsed));
        Assert.Null(overlay.Card.DataContext);
        Assert.Equal(1d, overlay.Opacity);
        var cardScale = Assert.IsType<ScaleTransform>(overlay.Card.RenderTransform);
        Assert.Equal(1d, cardScale.ScaleX);
        Assert.Equal(1d, cardScale.ScaleY);
    });

    [Fact]
    public void OwnedWindowMotion_uses_centered_scale_and_yields_to_prior_closing_veto() => InSta(() =>
    {
        var veto = true;
        var window = new Window { Content = new TextBlock { Text = "Dialog" } };
        window.Closing += (_, args) => { if (veto) args.Cancel = true; };
        _ = OwnedWindowMotion.Attach(window);

        var outer = Assert.IsType<Border>(window.Content);
        var surface = Assert.IsType<Border>(outer.Child);
        Assert.IsType<ScaleTransform>(surface.RenderTransform);
        Assert.Equal(new Point(0.5, 0.5), surface.RenderTransformOrigin);
        Assert.True(outer.ClipToBounds);

        // Invoking Closing while vetoed keeps the window open and interactive.
        var cancelArgs = new CancelEventArgs();
        var closingMethod = typeof(Window).GetMethod("OnClosing",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        closingMethod.Invoke(window, [cancelArgs]);
        Assert.True(cancelArgs.Cancel);
        Assert.True(surface.IsHitTestVisible);
    });

    [Fact]
    public void AcademicWheelPicker_uses_custom_motion_instead_of_system_popup_fade() => InSta(() =>
    {
        var picker = new AcademicWheelPicker { IsDate = true };
        var popup = Assert.IsType<Popup>(picker.FindName("WheelPopup"));
        Assert.Equal(PopupAnimation.None, popup.PopupAnimation);
        var surface = Assert.IsType<Border>(picker.FindName("WheelPopupSurface"));
        Assert.IsType<TranslateTransform>(surface.RenderTransform);
    });

    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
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

    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "Motion symmetry test timed out.");
        failure?.Throw();
    }
}
