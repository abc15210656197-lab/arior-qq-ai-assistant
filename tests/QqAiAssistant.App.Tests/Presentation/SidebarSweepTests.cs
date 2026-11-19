using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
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
