using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace QqAiAssistant.App.Tests.Presentation;

/// <summary>
/// The settings rail and the workspace sidebar swap through a sweep. Its end must arrive exactly once even when no
/// frame is rendered, or the settings rail stays beside the workspace.
/// </summary>
[Collection(WpfLayoutCollection.Name)]
public sealed class SidebarSweepTests
{
    private static readonly TimeSpan FullSweep = TimeSpan.FromMilliseconds(720);

    [Fact]
    public void A_sweep_without_rendered_frames_still_settles_once() => InSta(() =>
    {
        var outgoing = new Border();
        var incoming = new Border { Visibility = Visibility.Hidden };
        var sweep = new MainWindow.SidebarSweep(outgoing, incoming, 400);
        Assert.Equal(Visibility.Visible, incoming.Visibility);
        Assert.NotNull(outgoing.OpacityMask);

        var settled = 0;
        sweep.AnimateTo(incoming, () => settled++);
        Pump(FullSweep + MainWindow.SidebarSweep.SettleMargin + TimeSpan.FromSeconds(1));
        Assert.Equal(1, settled);

        sweep.Detach();
        Assert.Null(outgoing.OpacityMask);
        Assert.Null(incoming.OpacityMask);
        Pump(TimeSpan.FromMilliseconds(300));
        Assert.Equal(1, settled);
    });

    [Fact]
    public void A_reversed_sweep_settles_only_toward_the_latest_target() => InSta(() =>
    {
        var outgoing = new Border();
        var incoming = new Border();
        var sweep = new MainWindow.SidebarSweep(outgoing, incoming, 400);
        var towardIncoming = 0;
        var towardOutgoing = 0;
        sweep.AnimateTo(incoming, () => towardIncoming++);
        sweep.AnimateTo(outgoing, () => towardOutgoing++);
        Pump(FullSweep + MainWindow.SidebarSweep.SettleMargin + TimeSpan.FromSeconds(1));
        Assert.Equal(0, towardIncoming);
        Assert.Equal(1, towardOutgoing);
    });

    [Fact]
    public void A_detached_sweep_never_settles() => InSta(() =>
    {
        var outgoing = new Border();
        var incoming = new Border();
        var sweep = new MainWindow.SidebarSweep(outgoing, incoming, 400);
        var settled = 0;
        sweep.AnimateTo(incoming, () => settled++);
        sweep.Detach();
        Pump(FullSweep + MainWindow.SidebarSweep.SettleMargin + TimeSpan.FromSeconds(1));
        Assert.Equal(0, settled);
    });

    private const double Height = 400;
    private static readonly double[] Samples = [0, Height / 2, Height];

    [Fact]
    public void The_first_frame_of_a_sweep_already_hides_the_outgoing_surface() => InSta(() =>
    {
        var outgoing = new Border();
        var incoming = new Border();
        var sweep = new MainWindow.SidebarSweep(outgoing, incoming, Height);
        // The evaluator reads the real masks: before the sweep starts the outgoing surface is fully shown.
        Assert.Equal(1, MaskAlpha(outgoing, Height / 2), 9);
        Assert.Equal(0, MaskAlpha(incoming, Height / 2), 9);

        sweep.AnimateTo(incoming, () => { });
        // No frame has been rendered yet: the right side has already switched, so neither surface may show.
        Assert.Equal(MainWindow.SidebarSweep.Midpoint, sweep.Travel, 9);
        foreach (var y in Samples)
        {
            Assert.InRange(MaskAlpha(outgoing, y), 0, 1e-9);
            Assert.InRange(MaskAlpha(incoming, y), 0, 1e-9);
        }
        sweep.Detach();
    });

    [Fact]
    public void A_reversal_hides_the_incoming_surface_at_once_and_times_from_the_midpoint() => InSta(() =>
    {
        var outgoing = new Border();
        var incoming = new Border();
        var sweep = new MainWindow.SidebarSweep(outgoing, incoming, Height);
        sweep.AnimateTo(incoming, () => { });
        Pump(TimeSpan.FromMilliseconds(120));

        sweep.AnimateTo(outgoing, () => { });
        Assert.Equal(MainWindow.SidebarSweep.Midpoint, sweep.Travel, 9);
        Assert.Equal(360, sweep.PlannedDuration.TotalMilliseconds, 3);
        foreach (var y in Samples) Assert.InRange(MaskAlpha(incoming, y), 0, 1e-9);

        Pump(TimeSpan.FromMilliseconds(150));
        Assert.InRange(sweep.Travel, -1, MainWindow.SidebarSweep.Midpoint + 1e-9);
        foreach (var y in Samples) Assert.InRange(MaskAlpha(incoming, y), 0, 1e-9);
        sweep.Detach();
    });

    [Fact]
    public void A_fresh_sweep_plans_half_the_full_travel() => InSta(() =>
    {
        var incoming = new Border();
        var sweep = new MainWindow.SidebarSweep(new Border(), incoming, Height);
        sweep.AnimateTo(incoming, () => { });
        Assert.Equal(360, sweep.PlannedDuration.TotalMilliseconds, 3);
        sweep.Detach();
    });

    [Fact]
    public void Full_outgoing_and_incoming_sweep_starts_with_outgoing_visible_and_settles_once() => InSta(() =>
    {
        var outgoing = new Border();
        var incoming = new Border { Visibility = Visibility.Hidden };
        var sweep = new MainWindow.SidebarSweep(outgoing, incoming, Height, sweepOutgoing: true, fullDurationMs: 540);
        var settled = 0;
        sweep.AnimateTo(incoming, () => settled++);

        // Starts before Midpoint so the outgoing surface feathers out before the incoming surface feathers in.
        Assert.True(sweep.Travel < MainWindow.SidebarSweep.Midpoint);
        Assert.Equal(540, sweep.PlannedDuration.TotalMilliseconds, 3);
        Assert.Equal(1, MaskAlpha(outgoing, Height / 2), 9);
        Assert.Equal(0, MaskAlpha(incoming, Height / 2), 9);

        Pump(TimeSpan.FromMilliseconds(540) + MainWindow.SidebarSweep.SettleMargin + TimeSpan.FromMilliseconds(500));
        Assert.Equal(1, settled);
        sweep.Detach();
    });

    /// <summary>Alpha of <paramref name="surface"/>'s opacity mask at element height <paramref name="y"/>.</summary>
    private static double MaskAlpha(UIElement surface, double y)
    {
        var mask = Assert.IsType<LinearGradientBrush>(surface.OpacityMask);
        Assert.Equal(BrushMappingMode.Absolute, mask.MappingMode);
        Assert.Equal(GradientSpreadMethod.Pad, mask.SpreadMethod);
        Assert.Equal(2, mask.GradientStops.Count);
        Assert.Equal(0, mask.GradientStops[0].Offset);
        Assert.Equal(1, mask.GradientStops[1].Offset);
        var transform = mask.Transform;
        Assert.NotNull(transform);
        var matrix = transform.Value;
        matrix.Invert();
        var brushY = matrix.Transform(new Point(0, y)).Y;
        var t = Math.Clamp((brushY - mask.StartPoint.Y) / (mask.EndPoint.Y - mask.StartPoint.Y), 0, 1);
        var top = mask.GradientStops[0].Color.A;
        var bottom = mask.GradientStops[1].Color.A;
        return (top + (bottom - top) * t) / 255;
    }

    private static void Pump(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = duration };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void InSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "The synthetic sidebar sweep check timed out.");
        failure?.Throw();
    }
}
