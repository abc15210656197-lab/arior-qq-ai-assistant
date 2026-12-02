using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private const int MonitorPageFadeMilliseconds = 185;
    private bool _monitorClosing;
    private int _monitorTransitionRevision;
    private SidebarSweep? _monitorSidebarSweep;
    private MonitorDemoPageSwap? _monitorDemoPageSwap;
    private WeakReference<UIElement>? _monitorDestinationReturnFocus;

    private sealed record MonitorDemoPageSwap(FrameworkElement Outgoing, FrameworkElement Incoming,
        FrameworkElement Foreground, Visibility OutgoingRest, Action? AfterOutgoing,
        KeyboardNavigationMode OutgoingTabMode, KeyboardNavigationMode OutgoingControlTabMode);

    private void DismissModelMonitorHost(bool animate)
    {
        FinishMonitorDemoPageSwap();
        if (!animate && ModelMonitorHost.IsKeyboardFocusWithin) RememberModelMonitorDestinationFocus();
        else if (animate)
        {
            _monitorDestinationReturnFocus = null;
            if (ModelMonitorHost.IsKeyboardFocusWithin && ModelMonitorCapsuleButton.IsVisible) ModelMonitorCapsuleButton.Focus();
        }
        TransitionModelMonitorPage(open: false, animate);
    }

    private void TransitionModelMonitorPage(bool open, bool animate)
    {
        var host = ModelMonitorHost;
        var rail = ModelMonitorPanel.MonitorSidebarRail;
        var backdrop = ModelMonitorPanel.MonitorSidebarBackdrop;
        var content = ModelMonitorPanel.GalaxyClipHost;
        var revision = ++_monitorTransitionRevision;
        _monitorClosing = !open;
        host.IsHitTestVisible = open;

        void Settle()
        {
            if (revision != _monitorTransitionRevision) return;
            host.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            _monitorSidebarSweep?.Detach();
            _monitorSidebarSweep = null;
            SetMonitorPageOpacity(content, 1);
            _monitorClosing = false;
            if (!open) ModelMonitorPanel.ExitTestMode();
        }

        if (!animate || !SystemParameters.ClientAreaAnimation ||
            !WorkspaceEntranceViewport.IsVisible || WorkspaceEntranceViewport.ActualHeight < 1)
        {
            Settle();
            return;
        }

        var target = open ? (FrameworkElement)rail : backdrop;
        var fresh = _monitorSidebarSweep is null;
        var sweep = _monitorSidebarSweep ??= SidebarSweep.ForWorkspacePage(open ? backdrop : rail, target,
            WorkspaceEntranceViewport.ActualHeight, backdrop);

        // Stage both halves before making the overlay visible, then allow a full layout before starting the clocks.
        var from = fresh ? (open ? 0 : 1) : content.Opacity;
        SetMonitorPageOpacity(content, from);
        host.Visibility = Visibility.Visible;
        void Play()
        {
            if (_closed || revision != _monitorTransitionRevision) return;
            sweep.SetHeight(host.ActualHeight);
            sweep.AnimateTo(target, Settle);
            if (!ReferenceEquals(sweep, _monitorSidebarSweep)) return;
            var fade = CreateWorkspacePanelFade(from, open);
            // Keep the last painted opacity until the clock's first tick, including on a quick reversal.
            fade.FillBehavior = FillBehavior.HoldEnd;
            if (sweep.PlannedDuration < fade.Duration.TimeSpan) fade.Duration = sweep.PlannedDuration;
            content.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        }

        if (fresh) _ = Dispatcher.InvokeAsync(Play, DispatcherPriority.Loaded);
        else Play();
    }

    private void ModelMonitorHost_OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.HeightChanged) _monitorSidebarSweep?.SetHeight(args.NewSize.Height);
    }

    private void RememberModelMonitorDestinationFocus()
    {
        _monitorDestinationReturnFocus = ModelMonitorHost.IsKeyboardFocusWithin && Keyboard.FocusedElement is UIElement focused
            ? new(focused)
            : null;
    }

    private void FocusModelMonitorPage(bool fromDestination = false)
    {
        var previous = _monitorDestinationReturnFocus;
        _monitorDestinationReturnFocus = null;
        if (ModelMonitorPanel is not { } monitor) return;
        if (fromDestination && previous?.TryGetTarget(out var focused) == true &&
            focused is { IsVisible: true, IsEnabled: true, Focusable: true } && monitor.IsAncestorOf(focused) && focused.Focus())
            return;

        var tab = monitor.FindName("MonitorLedgerPageTab") is RadioButton { IsChecked: true } ledger
            ? ledger
            : monitor.FindName("MonitorLivePageTab") as RadioButton;
        tab?.Focus();
    }


    private void SwapModelMonitorDemoPage(FrameworkElement outgoing, FrameworkElement incoming,
        Visibility outgoingRest, Action? afterOutgoing = null)
    {
        var foreground = incoming;
        var from = 0d;
        if (_monitorDemoPageSwap is { } previous)
        {
            if (ReferenceEquals(previous.Outgoing, incoming) && ReferenceEquals(previous.Incoming, outgoing))
            {
                // The composite stays in the same visual order when a fast Back reverses the dissolve.
                foreground = previous.Foreground;
                from = foreground.Opacity;
                RestoreMonitorPageKeyboardNavigation(previous);
                _monitorDemoPageSwap = null;
            }
            else FinishMonitorDemoPageSwap();
        }

        var swap = _monitorDemoPageSwap = new MonitorDemoPageSwap(outgoing, incoming, foreground, outgoingRest,
            afterOutgoing, KeyboardNavigation.GetTabNavigation(outgoing), KeyboardNavigation.GetControlTabNavigation(outgoing));
        var background = ReferenceEquals(foreground, incoming) ? outgoing : incoming;
        Panel.SetZIndex(background, 0);
        Panel.SetZIndex(foreground, 1);
        SetMonitorPageOpacity(background, 1);
        SetMonitorPageOpacity(foreground, from);
        incoming.Visibility = Visibility.Visible;
        outgoing.IsHitTestVisible = false;
        incoming.IsHitTestVisible = true;
        KeyboardNavigation.SetTabNavigation(outgoing, KeyboardNavigationMode.None);
        KeyboardNavigation.SetControlTabNavigation(outgoing, KeyboardNavigationMode.None);

        if (!incoming.IsVisible || !SystemParameters.ClientAreaAnimation)
        {
            FinishMonitorDemoPageSwap();
            return;
        }

        // Realize the preview before starting the clock. The outgoing page still fills the host during that layout.
        incoming.UpdateLayout();
        if (!ReferenceEquals(_monitorDemoPageSwap, swap)) return;
        AnimateMonitorOpacity(foreground, from, ReferenceEquals(foreground, incoming) ? 1 : 0, () =>
        {
            if (ReferenceEquals(_monitorDemoPageSwap, swap)) FinishMonitorDemoPageSwap();
        });
    }

    private void FinishMonitorDemoPageSwap()
    {
        if (_monitorDemoPageSwap is not { } swap) return;
        _monitorDemoPageSwap = null;
        swap.Outgoing.Visibility = swap.OutgoingRest;
        Panel.SetZIndex(swap.Outgoing, 0);
        Panel.SetZIndex(swap.Incoming, 0);
        SetMonitorPageOpacity(swap.Outgoing, 1);
        SetMonitorPageOpacity(swap.Incoming, 1);
        RestoreMonitorPageKeyboardNavigation(swap);
        swap.AfterOutgoing?.Invoke();
    }

    private static void RestoreMonitorPageKeyboardNavigation(MonitorDemoPageSwap swap)
    {
        KeyboardNavigation.SetTabNavigation(swap.Outgoing, swap.OutgoingTabMode);
        KeyboardNavigation.SetControlTabNavigation(swap.Outgoing, swap.OutgoingControlTabMode);
    }

    private static void SetMonitorPageOpacity(FrameworkElement page, double opacity)
    {
        page.BeginAnimation(OpacityProperty, null);
        page.Opacity = opacity;
    }

    private static void AnimateMonitorOpacity(FrameworkElement page, double from, double to, Action finish)
    {
        SetMonitorPageOpacity(page, from);
        if (Math.Abs(from - to) < 0.001)
        {
            finish();
            return;
        }

        var animation = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(MonitorPageFadeMilliseconds))
        {
            EasingFunction = new CubicEase { EasingMode = to >= from ? EasingMode.EaseOut : EasingMode.EaseIn }
        };
        animation.Completed += (_, _) => finish();
        page.BeginAnimation(OpacityProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }
}
