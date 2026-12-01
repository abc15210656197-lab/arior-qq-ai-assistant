using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private const int MonitorPageFadeMilliseconds = 185;
    private bool _monitorClosing;
    private int _monitorTransitionRevision;
    private RectangleGeometry? _monitorOutline;
    private MonitorDemoPageSwap? _monitorDemoPageSwap;
    private WeakReference<UIElement>? _monitorDestinationReturnFocus;

    private sealed record MonitorDemoPageSwap(FrameworkElement Outgoing, FrameworkElement Incoming,
        FrameworkElement Foreground, Visibility OutgoingRest, Action? AfterOutgoing,
        KeyboardNavigationMode OutgoingTabMode, KeyboardNavigationMode OutgoingControlTabMode);

    private double BeginModelMonitorEntrance()
    {
        var host = ModelMonitorHost;
        var opacity = _monitorClosing ? host.Opacity : 0;
        _monitorTransitionRevision++;
        _monitorClosing = false;
        SetMonitorPageOpacity(host, opacity);
        // A previously collapsed host needs a layout pass before its capsule can be transformed into page coordinates.
        if (host.Visibility != Visibility.Visible) host.Clip = Geometry.Empty;
        host.IsHitTestVisible = true;
        return opacity;
    }

    private void RevealModelMonitorHost(double fromOpacity, bool fromDestination)
    {
        var host = ModelMonitorHost;
        if (!host.IsVisible || !SystemParameters.ClientAreaAnimation)
        {
            ResetMonitorHostMotion(host);
            return;
        }

        var revision = _monitorTransitionRevision;
        void Finish()
        {
            if (revision == _monitorTransitionRevision) ResetMonitorHostMotion(host);
        }

        host.UpdateLayout();
        if (revision != _monitorTransitionRevision) return;
        if (!fromDestination && (fromOpacity < 0.001 || _monitorOutline is not null) &&
            TryGetMonitorMotionBounds(host, out var workspace, out var capsule))
        {
            AnimateMonitorOutline(host, workspace, capsule, opening: true, Finish);
            host.Opacity = 1;
            return;
        }

        ClearMonitorOutline(host);
        if (fromOpacity < 0.001)
            MotionReveal.Play(host, offsetY: 0, durationMs: MonitorPageFadeMilliseconds);
        else
            AnimateMonitorOpacity(host, fromOpacity, 1, Finish);
    }

    private void DismissModelMonitorHost(FrameworkElement host, bool animate)
    {
        FinishMonitorDemoPageSwap();
        if (!animate && host.IsKeyboardFocusWithin) RememberModelMonitorDestinationFocus();
        else if (animate)
        {
            _monitorDestinationReturnFocus = null;
            if (host.IsKeyboardFocusWithin && ModelMonitorCapsuleButton.IsVisible) ModelMonitorCapsuleButton.Focus();
        }
        var revision = ++_monitorTransitionRevision;
        void Finish()
        {
            if (revision != _monitorTransitionRevision) return;
            host.Visibility = Visibility.Collapsed;
            ResetMonitorHostMotion(host);
            _monitorClosing = false;
            ModelMonitorPanel?.ExitTestMode();
        }

        if (!animate || !host.IsVisible || !SystemParameters.ClientAreaAnimation)
        {
            Finish();
            return;
        }

        _monitorClosing = true;
        host.IsHitTestVisible = false;
        if ((_monitorOutline is not null || host.Opacity >= 0.999) &&
            TryGetMonitorMotionBounds(host, out var workspace, out var capsule))
        {
            AnimateMonitorOutline(host, workspace, capsule, opening: false, Finish);
        }
        else
        {
            ClearMonitorOutline(host);
            AnimateMonitorOpacity(host, host.Opacity, 0, Finish);
        }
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

    private bool TryGetMonitorMotionBounds(FrameworkElement host, out Rect workspace, out Rect capsule)
    {
        workspace = new Rect(host.RenderSize);
        capsule = Rect.Empty;
        var button = ModelMonitorCapsuleButton;
        if (!button.IsVisible || workspace.Width <= 1 || workspace.Height <= 1 ||
            button.ActualWidth <= 1 || button.ActualHeight <= 1 || PresentationSource.FromVisual(host) is null)
            return false;

        capsule = button.TransformToVisual(host).TransformBounds(new Rect(button.RenderSize));
        capsule.Intersect(workspace);
        return !capsule.IsEmpty && capsule.Width > 1 && capsule.Height > 1;
    }

    private void AnimateMonitorOutline(FrameworkElement host, Rect workspace, Rect capsule, bool opening, Action finish)
    {
        var capsuleRadius = capsule.Height / 2;
        var previous = _monitorOutline;
        var from = previous?.Rect ?? (opening ? capsule : workspace);
        var to = opening ? workspace : capsule;
        var fromRadius = previous?.RadiusX ?? (opening ? capsuleRadius : 0);
        var toRadius = opening ? 0 : capsuleRadius;
        var duration = opening ? AcademicDrawerOpenMilliseconds : AcademicDrawerCloseMilliseconds;
        // Animate only the visible outline of the already arranged page.
        var reveal = new RectangleGeometry(from, fromRadius, fromRadius);
        host.Clip = _monitorOutline = reveal;
        var corner = AcademicDrawerFade(fromRadius, toRadius, 0, duration);
        reveal.BeginAnimation(RectangleGeometry.RadiusXProperty, corner);
        reveal.BeginAnimation(RectangleGeometry.RadiusYProperty, corner);
        AnimationTimeline outline = previous is not null
            ? new RectAnimation(from, to, TimeSpan.FromMilliseconds(duration))
              { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut } }
            : opening ? AcademicDrawerPop(from, to) : AcademicDrawerContract(from, to);
        outline.Completed += (_, _) => finish();
        reveal.BeginAnimation(RectangleGeometry.RectProperty, outline);
    }

    private void ResetMonitorHostMotion(FrameworkElement host)
    {
        ClearMonitorOutline(host);
        SetMonitorPageOpacity(host, 1);
    }

    private void ClearMonitorOutline(FrameworkElement host)
    {
        if (ReferenceEquals(host.Clip, Geometry.Empty) ||
            (_monitorOutline is not null && ReferenceEquals(host.Clip, _monitorOutline)))
            host.ClearValue(ClipProperty);
        _monitorOutline = null;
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
