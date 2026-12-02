using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace QqAiAssistant.App;

public partial class MainWindow
{
    private bool _academicSidebarOpen;
    private FrameworkElement? _academicSidebarSurface;
    private SidebarSweep? _academicSidebarSweep;

    private void ConfigureAcademicSidebar(FrameworkElement content)
    {
        AcademicSidebarHost.Content = content;
        SetAcademicSidebarOpen(_academicDrawerOpen, animate: false);
    }

    private void SetAcademicSidebarOpen(bool open, bool animate = true)
    {
        if (animate && _academicSidebarOpen == open) return;
        _academicSidebarOpen = open;
        if (open) CloseSidebarSearch();
        var target = open ? AcademicSidebarSurface : SidebarConversationSurface;
        var shown = _academicSidebarSurface ?? SidebarConversationSurface;

        if (!animate || !SystemParameters.ClientAreaAnimation || !SidebarMiddle.IsVisible || SidebarMiddle.ActualHeight < 1)
        {
            SettleAcademicSidebar(target);
            return;
        }

        if (_academicSidebarSweep is null)
        {
            if (ReferenceEquals(shown, target)) return;
            if (shown.IsKeyboardFocusWithin) Keyboard.ClearFocus();
            SetAcademicSidebarInteraction(SidebarConversationSurface, false);
            SetAcademicSidebarInteraction(AcademicSidebarSurface, false);
            _academicSidebarSweep = new SidebarSweep(shown, target, SidebarMiddle.ActualHeight);
        }

        var sweep = _academicSidebarSweep;
        sweep.AnimateTo(target, () => SettleAcademicSidebar(target));
    }

    private void SidebarMiddle_OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.HeightChanged) _academicSidebarSweep?.SetHeight(args.NewSize.Height);
    }

    private void SettleAcademicSidebar(FrameworkElement target)
    {
        SetAcademicSidebarSurface(SidebarConversationSurface, ReferenceEquals(SidebarConversationSurface, target));
        SetAcademicSidebarSurface(AcademicSidebarSurface, ReferenceEquals(AcademicSidebarSurface, target));
        _academicSidebarSweep?.Detach();
        _academicSidebarSweep = null;
        _academicSidebarSurface = target;
    }

    private static void SetAcademicSidebarSurface(FrameworkElement surface, bool show)
    {
        surface.Visibility = show ? Visibility.Visible : Visibility.Hidden;
        SetAcademicSidebarInteraction(surface, show);
    }

    private static void SetAcademicSidebarInteraction(FrameworkElement surface, bool enabled)
    {
        surface.IsHitTestVisible = enabled;
        if (enabled) surface.ClearValue(KeyboardNavigation.TabNavigationProperty);
        else KeyboardNavigation.SetTabNavigation(surface, KeyboardNavigationMode.None);
    }

    internal sealed class SidebarSweep
    {
        private const double Feather = 0.38;
        private const double Start = -Feather;
        private const double End = 2 + Feather;
        // Both masks map brush y to element y as (y + travel) * height (Absolute mapping; the group translates first,
        // then scales). With u = y / height in [0, 1]:
        //   outgoing alpha = clamp((u - travel) / Feather, 0, 1): opaque at Start, fully transparent once travel >= 1;
        //   incoming alpha = clamp((travel - 1 - u) / Feather, 0, 1): fully transparent while travel <= 1, opaque at End.
        // At Midpoint = (Start + End) / 2 = 1 neither surface shows; only the fixed rail behind them does.
        internal const double Midpoint = (Start + End) / 2;
        // Extra time after the planned duration before the sweep settles without its clock.
        internal static readonly TimeSpan SettleMargin = TimeSpan.FromMilliseconds(400);
        private readonly FrameworkElement _outgoing;
        private readonly FrameworkElement _incoming;
        private readonly bool _sweepOutgoing;
        private readonly double _fullDurationMs;
        private readonly TranslateTransform _travel = new(0, Start);
        private readonly ScaleTransform _height = new(1, 1);
        private DispatcherTimer? _settleTimer;
        private int _motion;

        internal static SidebarSweep ForWorkspacePage(FrameworkElement outgoing, FrameworkElement incoming, double height,
            FrameworkElement? backdrop = null) =>
            new(outgoing, incoming, height, sweepOutgoing: true, fullDurationMs: 540, backdrop: backdrop);

        internal SidebarSweep(FrameworkElement outgoing, FrameworkElement incoming, double height,
            bool sweepOutgoing = false, double fullDurationMs = 720, FrameworkElement? backdrop = null)
        {
            _outgoing = outgoing;
            _incoming = incoming;
            _sweepOutgoing = sweepOutgoing;
            _fullDurationMs = fullDurationMs;
            SetHeight(height);
            var transform = new TransformGroup { Children = { _travel, _height } };
            // A solid overlay over the original sidebar conceals it with the inverse of its content mask.
            // This lets the monitor sweep over whichever page is underneath without changing that page's controls.
            var outgoingIsBackdrop = ReferenceEquals(outgoing, backdrop);
            var incomingIsBackdrop = ReferenceEquals(incoming, backdrop);
            outgoing.OpacityMask = CreateMask(0, outgoingIsBackdrop ? Colors.Black : Colors.Transparent,
                outgoingIsBackdrop ? Colors.Transparent : Colors.Black, transform);
            incoming.OpacityMask = CreateMask(-1 - Feather, incomingIsBackdrop ? Colors.Transparent : Colors.Black,
                incomingIsBackdrop ? Colors.Black : Colors.Transparent, transform);
            // Keep both sides arranged for the whole sweep. The fixed purple rail shows through the masks.
            incoming.Visibility = Visibility.Visible;
        }

        internal void SetHeight(double height) => _height.ScaleY = Math.Max(1, height);

        /// <summary>The current travel, animated or not.</summary>
        internal double Travel => _travel.Y;

        /// <summary>Duration of the latest motion started by <see cref="AnimateTo"/>; zero when it finished at once.</summary>
        internal TimeSpan PlannedDuration { get; private set; }

        /// <summary>
        /// Moves the sweep toward <paramref name="target"/> and calls <paramref name="finish"/> exactly once when it
        /// arrives, unless a later call or <see cref="Detach"/> supersedes it.
        /// </summary>
        internal void AnimateTo(FrameworkElement target, Action finish)
        {
            var motion = ++_motion;
            StopSettleTimer();
            var towardIncoming = ReferenceEquals(target, _incoming);
            // By default the right side switches at once, so the surface that is not the target is hidden on the next
            // frame (starting at Midpoint). When sweepOutgoing is enabled (e.g., Week <-> Timeline toggle), animate
            // from the current travel so the outgoing surface feathers out before the incoming surface feathers in.
            var from = _sweepOutgoing
                ? _travel.Y
                : towardIncoming ? Math.Max(_travel.Y, Midpoint) : Math.Min(_travel.Y, Midpoint);
            var to = towardIncoming ? End : Start;
            var distance = Math.Abs(to - from) / (End - Start);
            _travel.BeginAnimation(TranslateTransform.YProperty, null);
            _travel.Y = from;
            if (distance < 0.001)
            {
                PlannedDuration = TimeSpan.Zero;
                _motion++;
                finish();
                return;
            }

            var duration = TimeSpan.FromMilliseconds(Math.Max(85, _fullDurationMs * distance));
            PlannedDuration = duration;
            var animation = new DoubleAnimation(from, to, duration)
            {
                AccelerationRatio = 0.18,
                DecelerationRatio = 0.18
            };
            void Complete()
            {
                if (motion != _motion) return;
                _motion++;
                StopSettleTimer();
                finish();
            }
            animation.Completed += (_, _) => Complete();
            // Animation clocks can stall while nothing is rendered (for example a locked or disconnected session).
            // Settle on time as well, so the old surface cannot stay on screen beside the new one.
            _settleTimer = new DispatcherTimer(duration + SettleMargin, DispatcherPriority.Normal,
                (_, _) => Complete(), _outgoing.Dispatcher);
            _travel.BeginAnimation(TranslateTransform.YProperty, animation);
        }

        internal void Detach()
        {
            _motion++;
            StopSettleTimer();
            _outgoing.OpacityMask = null;
            _incoming.OpacityMask = null;
            _travel.BeginAnimation(TranslateTransform.YProperty, null);
        }

        private void StopSettleTimer()
        {
            _settleTimer?.Stop();
            _settleTimer = null;
        }

        private static LinearGradientBrush CreateMask(double start, Color top, Color bottom, Transform transform) =>
            new(top, bottom, new Point(0, start), new Point(0, start + Feather))
            {
                MappingMode = BrushMappingMode.Absolute,
                SpreadMethod = GradientSpreadMethod.Pad,
                Transform = transform
            };
    }
}
