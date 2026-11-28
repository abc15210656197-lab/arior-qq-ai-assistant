using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace QqAiAssistant.App.Presentation;

// Page and dialog transitions inside the drawer. They use the drawer's existing vocabulary: a short
// cubic ease, content settling in from just above, and no motion when Windows animations are off.
internal partial class AcademicDrawer
{
    private static readonly Duration RevealDuration = TimeSpan.FromMilliseconds(230);
    private const double RevealOffset = 8;
    private const double CenteredDialogStartScale = 0.94;
    private const int DialogEntranceMilliseconds = 330;
    private const int DialogExitMilliseconds = 240;

    private (DrawerPage Page, bool Week) _shownView;
    private bool _weekSidebarOpen;
    private FrameworkElement? _sidebarActiveSurface;
    private MainWindow.SidebarSweep? _sidebarSweep;
    private bool _weekDetailsOpen;
    private bool _weekDetailsClosing;
    private bool _weekDetailsCentered;
    private FrameworkElement? _weekDetailsSourceVisual;
    private bool _editorClosing;
    private WeakReference<Control>? _editorAnchor;
    private int _backdropSession;
    private bool _backdropRefreshQueued;
    // While a dialog moves, page refreshes and backdrop recaptures wait, so no layout pass or software
    // render lands inside the motion. They run once when the motion settles.
    private bool _dialogMoving;
    private int _dialogMotionSession;
    private bool _snapshotDeferred;
    private bool _backdropRefreshDeferred;
    private bool IsDrawerDialogOpen => _weekDetailsOpen || DrawerDialog.Visibility == Visibility.Visible;
    private bool HasDialogBackdrop => DialogBackdrop.Visibility == Visibility.Visible || DrawerContent.Effect is BlurEffect;

    private void OpenEditorDialog()
    {
        ResetEditorDialog();
        var animate = IsLoaded && SystemParameters.ClientAreaAnimation;
        if (animate)
        {
            DrawerEditorContent.Opacity = 0;
            DrawerEditorContent.IsHitTestVisible = false;
        }
        DrawerDialog.Visibility = Visibility.Visible;
        OpenDialogBackdrop(DrawerEditorScrim, animate);
        if (!animate) return;
        var scale = new ScaleTransform(1, 1);
        DrawerEditorCard.RenderTransform = scale;
        DrawerEditorCard.BeginAnimation(OpacityProperty, DialogAnimation(0, 1, DialogEntranceMilliseconds, EasingMode.EaseOut));
        var motion = BeginDialogMotion();
        AnimateEditorScale(scale, CenteredDialogStartScale, CenteredDialogStartScale, 1, DialogEntranceMilliseconds, EasingMode.EaseOut, () =>
        {
            if (_editorClosing || !ReferenceEquals(DrawerEditorCard.RenderTransform, scale)) return;
            DrawerEditorCard.RenderTransform = Transform.Identity;
            RevealDialogContent(DrawerEditorContent, () => EndDialogMotion(motion));
        });
    }

    private void CloseEditorDialog(Action? afterClosed = null)
    {
        if (_editorClosing || DrawerDialog.Visibility != Visibility.Visible) return;
        if (!IsLoaded || !SystemParameters.ClientAreaAnimation || !HasDialogBackdrop)
        {
            Finish();
            return;
        }

        _editorClosing = true;
        BeginDialogMotion();
        DrawerDialog.IsEnabled = false;
        FadeOutDialogContent(DrawerEditorContent);
        var current = DrawerEditorCard.RenderTransform.Value;
        var scale = new ScaleTransform(CenteredDialogStartScale, CenteredDialogStartScale);
        DrawerEditorCard.RenderTransform = scale;
        DrawerEditorCard.BeginAnimation(OpacityProperty, DialogAnimation(DrawerEditorCard.Opacity, 0, DialogExitMilliseconds, EasingMode.EaseIn));
        AnimateEditorScale(scale, current.M11, current.M22, CenteredDialogStartScale, DialogExitMilliseconds, EasingMode.EaseIn);
        CloseDialogBackdrop(DrawerEditorScrim, () =>
        {
            if (_editorClosing) Finish();
        });

        void Finish()
        {
            var anchor = _editorAnchor;
            HideDialog();
            if (afterClosed is not null) afterClosed();
            else if (anchor is not null && anchor.TryGetTarget(out var control) && control.IsVisible) control.Focus();
            else FocusCloseButton();
        }
    }

    private static void AnimateEditorScale(ScaleTransform scale, double x, double y, double end, int duration, EasingMode ease,
        Action? onSettled = null)
    {
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, DialogAnimation(x, end, duration, ease));
        var motion = DialogAnimation(y, end, duration, ease);
        if (onSettled is not null) motion.Completed += (_, _) => onSettled();
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, motion);
    }

    private void ResetEditorDialog()
    {
        if (DrawerDialog.Visibility != Visibility.Visible) return;
        _editorClosing = false;
        DrawerDialog.Visibility = Visibility.Collapsed;
        DrawerDialog.IsEnabled = true;
        DrawerEditorScrim.BeginAnimation(OpacityProperty, null);
        DrawerEditorCard.BeginAnimation(OpacityProperty, null);
        DrawerEditorCard.Opacity = 1;
        DrawerEditorContent.BeginAnimation(OpacityProperty, null);
        DrawerEditorContent.Opacity = 1;
        DrawerEditorContent.IsHitTestVisible = true;
        DrawerEditorCard.RenderTransform = Transform.Identity;
        ClearDialogBackdrop();
    }

    // The blurred backdrop is a still copy of the page that only fades. Animating a blur radius over the
    // live page re-rendered and re-blurred the whole week view on every frame of the popup motion.
    private void OpenDialogBackdrop(FrameworkElement scrim, bool animate)
    {
        ClearDialogBackdrop();
        if (FrozenBackdrop.Capture(DrawerContent) is { } copy)
        {
            ShowBackdropImage(copy.Image, copy.Margin);
            DialogBackdrop.Visibility = Visibility.Visible;
        }
        // Without a usable copy, a static live blur keeps the same look. Its radius never animates, and the
        // cache keeps the popup motion above it from re-blurring the page on every frame.
        else
        {
            DrawerContent.Effect = new BlurEffect { Radius = FrozenBackdrop.BlurRadius, KernelType = KernelType.Gaussian };
            DrawerContent.CacheMode = new BitmapCache();
        }
        if (!animate) return;
        if (DialogBackdrop.Visibility == Visibility.Visible)
            DialogBackdrop.BeginAnimation(OpacityProperty, DialogAnimation(0, 1, DialogEntranceMilliseconds));
        scrim.BeginAnimation(OpacityProperty, DialogAnimation(0, 1, DialogEntranceMilliseconds));
    }

    private void CloseDialogBackdrop(FrameworkElement scrim, Action onSettled)
    {
        var session = _backdropSession;
        if (DialogBackdrop.Visibility == Visibility.Visible)
            DialogBackdrop.BeginAnimation(OpacityProperty, DialogAnimation(DialogBackdrop.Opacity, 0, DialogExitMilliseconds, EasingMode.EaseIn));
        var fade = DialogAnimation(scrim.Opacity, 0, DialogExitMilliseconds, EasingMode.EaseIn);
        fade.Completed += (_, _) =>
        {
            if (session == _backdropSession) onSettled();
        };
        scrim.BeginAnimation(OpacityProperty, fade);
    }

    // The copy holds the page plus edge-extended padding. The negative margin pulls the padding out past the
    // clipping border, so the page area lies 1:1 over the live page (no scaling) and the blur's rim is clipped away.
    private void ShowBackdropImage(BitmapSource image, Thickness margin)
    {
        DialogBackdropImage.Margin = margin;
        DialogBackdropImage.Source = image;
    }

    private void ClearDialogBackdrop()
    {
        _backdropSession++;
        DialogBackdrop.BeginAnimation(OpacityProperty, null);
        DialogBackdrop.Visibility = Visibility.Collapsed;
        DialogBackdropImage.Source = null;
        DialogBackdropImage.Margin = new Thickness();
        DrawerContent.Effect = null;
        DrawerContent.CacheMode = null;
        _backdropRefreshDeferred = false;
    }

    private void DrawerContent_OnSizeChanged(object sender, SizeChangedEventArgs args) => QueueDialogBackdropRefresh();

    // Retakes the still copy after the page behind an open dialog changed or resized.
    private void QueueDialogBackdropRefresh()
    {
        if (_backdropRefreshQueued || DialogBackdrop.Visibility != Visibility.Visible) return;
        if (_dialogMoving)
        {
            _backdropRefreshDeferred = true;
            return;
        }
        _backdropRefreshQueued = true;
        var session = _backdropSession;
        _ = Dispatcher.InvokeAsync(() =>
        {
            _backdropRefreshQueued = false;
            if (session != _backdropSession || DialogBackdrop.Visibility != Visibility.Visible ||
                _editorClosing || _weekDetailsClosing) return;
            if (_dialogMoving)
            {
                _backdropRefreshDeferred = true;
                return;
            }
            if (FrozenBackdrop.Capture(DrawerContent) is { } copy) ShowBackdropImage(copy.Image, copy.Margin);
        }, DispatcherPriority.Background);
    }

    private int BeginDialogMotion()
    {
        _dialogMoving = true;
        return ++_dialogMotionSession;
    }

    private void EndDialogMotion(int session)
    {
        if (session == _dialogMotionSession) EndDialogMotion();
    }

    // Runs the work that waited for the motion: a fresh page snapshot and, if needed, a new backdrop copy.
    private void EndDialogMotion()
    {
        _dialogMotionSession++;
        var wasMoving = _dialogMoving;
        _dialogMoving = false;
        var refreshBackdrop = _backdropRefreshDeferred;
        _backdropRefreshDeferred = false;
        var refreshSnapshot = _snapshotDeferred;
        _snapshotDeferred = false;
        if (!wasMoving) return;
        if (refreshSnapshot && IsVisible) QueueSnapshotRefresh();
        else if (refreshBackdrop) QueueDialogBackdropRefresh();
    }

    // Blocks pointer and Tab input behind a dialog. IsEnabled is avoided: its disabled styles dimmed the sidebar
    // navigation and restyled the whole page at the moment the popup started to move.
    private static void SetBehindDialog(FrameworkElement element, bool behind)
    {
        if (behind)
        {
            element.IsHitTestVisible = false;
            KeyboardNavigation.SetTabNavigation(element, KeyboardNavigationMode.None);
        }
        else
        {
            element.ClearValue(IsHitTestVisibleProperty);
            element.ClearValue(KeyboardNavigation.TabNavigationProperty);
        }
    }

    private void SetWeekDetailsOpen(bool open)
    {
        if (!open)
        {
            ResetWeekDetails();
            return;
        }
        if (_weekDetailsOpen) return;
        ResetWeekDetails();
        _weekDetailsOpen = true;
        var animate = IsLoaded && SystemParameters.ClientAreaAnimation;
        if (animate)
        {
            WeekDetailsContent.Opacity = 0;
            WeekDetailsContent.IsHitTestVisible = false;
        }
        WeekDetailsDialog.Visibility = Visibility.Visible;
        _weekDetailsSourceVisual = _weekDetailsAnchor is { } anchor && anchor.TryGetTarget(out var control)
            ? FindWeekCardVisual(control) : null;
        if (animate) UpdateLayout();
        if (!_weekDetailsOpen) return;

        var fromHeldTray = _weekDetailsSourceVisual?.IsDescendantOf(HeldWeekTraySurface) == true;
        var origin = fromHeldTray ? null : VisibleWeekCardBounds(_weekDetailsSourceVisual);
        _weekDetailsCentered = origin is null;
        if (!fromHeldTray && WeekDetailsForm.DataContext is AcademicDrawerRow row)
            WeekDetailsSource.SetHiddenItem(WeekCalendar, row.Item.Id);

        OpenDialogBackdrop(WeekDetailsScrim, animate);
        if (!animate) return;
        if (TryGetBounds(WeekDetailsMotionFrame, WeekDetailsDialog) is not { } target)
        {
            RevealDialogContent(WeekDetailsContent);
            return;
        }
        var motion = BeginDialogMotion();
        if (_weekDetailsCentered)
            WeekDetailsMotionFrame.BeginAnimation(OpacityProperty, DialogAnimation(0, 1, DialogEntranceMilliseconds, EasingMode.EaseOut));
        TransformWeekDetails(WeekDetailsStartTransform(origin, target), (1, 1, 0, 0), DialogEntranceMilliseconds, onSettled: () =>
        {
            WeekDetailsMotionFrame.RenderTransform = Transform.Identity;
            RevealDialogContent(WeekDetailsContent, () => EndDialogMotion(motion));
        });
    }

    private static void RevealDialogContent(FrameworkElement content, Action? onShown = null)
    {
        content.IsHitTestVisible = true;
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            FillBehavior = FillBehavior.HoldEnd
        };
        if (onShown is not null) fade.Completed += (_, _) => onShown();
        content.BeginAnimation(OpacityProperty, fade);
    }

    private static void FadeOutDialogContent(FrameworkElement content)
    {
        content.IsHitTestVisible = false;
        var currentOpacity = content.Opacity;
        content.BeginAnimation(OpacityProperty, null);
        if (currentOpacity <= 0)
        {
            content.Opacity = 0;
            return;
        }
        var fade = new DoubleAnimation(currentOpacity, 0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };
        content.BeginAnimation(OpacityProperty, fade);
    }

    private void CloseWeekDetails()
    {
        if (!_weekDetailsOpen || _weekDetailsClosing) return;
        var origin = _weekDetailsCentered ? null : VisibleWeekCardBounds(_weekDetailsSourceVisual);
        if (!IsLoaded || !SystemParameters.ClientAreaAnimation || !HasDialogBackdrop ||
            TryGetBounds(WeekDetailsMotionFrame, WeekDetailsDialog) is not { } current)
        {
            FinishWeekDetailsClose();
            return;
        }
        var centeredExit = _weekDetailsCentered || origin is null;
        var matrix = WeekDetailsMotionFrame.RenderTransform.Value;
        var target = new Rect(current.Left - matrix.OffsetX, current.Top - matrix.OffsetY, WeekDetailsMotionFrame.ActualWidth, WeekDetailsMotionFrame.ActualHeight);

        _weekDetailsClosing = true;
        BeginDialogMotion();
        WeekDetailsDialog.IsEnabled = false;
        FadeOutDialogContent(WeekDetailsContent);
        if (centeredExit)
            WeekDetailsMotionFrame.BeginAnimation(OpacityProperty, DialogAnimation(WeekDetailsMotionFrame.Opacity, 0, DialogExitMilliseconds, EasingMode.EaseIn));
        TransformWeekDetails(WeekDetailsStartTransform(current, target), WeekDetailsStartTransform(centeredExit ? null : origin, target), DialogExitMilliseconds, closing: true);
        CloseDialogBackdrop(WeekDetailsScrim, () =>
        {
            if (_weekDetailsClosing) FinishWeekDetailsClose();
        });
    }

    private void FinishWeekDetailsClose()
    {
        var anchor = _weekDetailsAnchor;
        HideDialog();
        if (anchor is not null && anchor.TryGetTarget(out var control) && control.IsVisible) control.Focus();
        else FocusCloseButton();
    }

    private void ResetWeekDetails()
    {
        if (!_weekDetailsOpen) return;
        _weekDetailsOpen = false;
        _weekDetailsClosing = false;
        _weekDetailsCentered = false;
        WeekDetailsDialog.Visibility = Visibility.Collapsed;
        WeekDetailsDialog.IsEnabled = true;
        WeekDetailsScrim.BeginAnimation(OpacityProperty, null);
        WeekDetailsMotionFrame.BeginAnimation(OpacityProperty, null);
        WeekDetailsMotionFrame.Opacity = 1;
        WeekDetailsContent.BeginAnimation(OpacityProperty, null);
        WeekDetailsContent.Opacity = 1;
        WeekDetailsContent.IsHitTestVisible = true;
        WeekDetailsMotionFrame.RenderTransform = Transform.Identity;
        ClearDialogBackdrop();
        WeekDetailsSource.SetHiddenItem(WeekCalendar, null);
        WeekDetailsSource.SetHiddenItem(HeldWeekTray, null);
        _weekDetailsSourceVisual = null;
    }

    private FrameworkElement? FindWeekCardVisual(Control card)
    {
        if (card is ContentControl { Content: FrameworkElement { Name: "WeekUntimedCardVisual" } visual }) return visual;
        return VisualTreeHelper.GetParent(card) as FrameworkElement;
    }

    private Rect? VisibleWeekCardBounds(FrameworkElement? source)
    {
        if (source is null || !source.IsVisible || source.IsDescendantOf(HeldWeekTraySurface) ||
            TryGetBounds(source, WeekDetailsDialog) is not { } bounds) return null;
        var viewport = WeekCalendar.Template?.FindName("PART_ScrollContentPresenter", WeekCalendar) as FrameworkElement ?? WeekCalendar;
        if (TryGetBounds(viewport, WeekDetailsDialog) is not { } area) return null;
        bounds.Intersect(area);
        return bounds.IsEmpty || bounds.Width < 1 || bounds.Height < 1 ? null : bounds;
    }

    internal Rect? VisibleWeekDetailsOriginForTest(Control card) => VisibleWeekCardBounds(FindWeekCardVisual(card));

    private void TransformWeekDetails((double ScaleX, double ScaleY, double X, double Y) from,
        (double ScaleX, double ScaleY, double X, double Y) to, int duration, bool closing = false, Action? onSettled = null)
    {
        var scale = new ScaleTransform(to.ScaleX, to.ScaleY);
        var move = new TranslateTransform(to.X, to.Y);
        var transform = new TransformGroup { Children = { scale, move } };
        WeekDetailsMotionFrame.RenderTransform = transform;
        var ease = closing ? EasingMode.EaseIn : EasingMode.EaseOut;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, DialogAnimation(from.ScaleX, to.ScaleX, duration, ease));
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, DialogAnimation(from.ScaleY, to.ScaleY, duration, ease));
        move.BeginAnimation(TranslateTransform.XProperty, DialogAnimation(from.X, to.X, duration, ease));
        var lastMotion = DialogAnimation(from.Y, to.Y, duration, ease);
        if (onSettled is not null)
        {
            lastMotion.Completed += (_, _) =>
            {
                if (ReferenceEquals(WeekDetailsMotionFrame.RenderTransform, transform)) onSettled();
            };
        }
        move.BeginAnimation(TranslateTransform.YProperty, lastMotion);
    }

    internal static (double ScaleX, double ScaleY, double X, double Y) WeekDetailsStartTransform(Rect? origin, Rect target)
    {
        if (origin is not { } start) return (CenteredDialogStartScale, CenteredDialogStartScale, target.Width * 0.03, target.Height * 0.03);
        return (start.Width / target.Width, start.Height / target.Height, start.Left - target.Left, start.Top - target.Top);
    }

    private static Rect? TryGetBounds(FrameworkElement element, Visual relativeTo)
    {
        if (element.ActualWidth < 1 || element.ActualHeight < 1) return null;
        try { return element.TransformToVisual(relativeTo).TransformBounds(new Rect(element.RenderSize)); }
        catch (InvalidOperationException) { return null; }
    }

    private static DoubleAnimation DialogAnimation(double from, double to, int duration, EasingMode mode = EasingMode.EaseOut) =>
        new(from, to, TimeSpan.FromMilliseconds(duration))
        {
            EasingFunction = new CubicEase { EasingMode = mode },
            FillBehavior = FillBehavior.HoldEnd
        };

    // Called after a page selection has been applied. Only a real change of page or view moves;
    // the frequent snapshot refreshes of the same page stay still.
    private void RevealSelectedPage()
    {
        var view = (_page, _page == DrawerPage.Agenda && _showWeek);
        if (view == _shownView) return;
        _shownView = view;
        FrameworkElement? content = _page switch
        {
            DrawerPage.ActivityThread => ActivityThreadPage,
            DrawerPage.Profile => ProfilePage,
            DrawerPage.GroupBackgrounds => GroupBackgroundPage,
            DrawerPage.Ledger => LedgerPage,
            _ when view.Item2 => WeekCalendar,
            _ => ItemList.Visibility == Visibility.Visible ? ItemList : EmptyItems
        };
        if (content is not null) Reveal(content, RevealOffset);
    }

    internal static void Reveal(FrameworkElement element, double offset)
    {
        if (!SystemParameters.ClientAreaAnimation || element.Visibility != Visibility.Visible) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, RevealDuration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        });
        var shift = element.RenderTransform as TranslateTransform;
        if (shift is null || shift.IsFrozen)
        {
            // Never replace a transform another feature owns; then the content only fades.
            if (element.RenderTransform is not (null or MatrixTransform { Matrix.IsIdentity: true })) return;
            shift = new TranslateTransform();
            element.RenderTransform = shift;
        }
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-offset, 0, RevealDuration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        });
    }

    internal MainWindow.SidebarSweep? ActiveWeekSidebarSweepForTest => _sidebarSweep;

    private int _sidebarSweepLaunch;

    private void SetWeekSidebarOpen(bool open, bool animate = true)
    {
        if (animate && _weekSidebarOpen == open && _sidebarSweep is null) return;
        var changed = _weekSidebarOpen != open;
        _weekSidebarOpen = open;
        var target = open ? (FrameworkElement)HeldWeekTraySurface : AcademicSidebarNavScroll;
        var shown = _sidebarActiveSurface ?? AcademicSidebarNavScroll;
        if (changed && open) HeldWeekScroll.ScrollToTop();

        if (!animate || !SystemParameters.ClientAreaAnimation ||
            !AcademicSidebarStage.IsVisible || AcademicSidebarStage.ActualHeight < 1)
        {
            SettleWeekSidebar(target);
            return;
        }

        var fresh = _sidebarSweep is null;
        if (fresh)
        {
            if (ReferenceEquals(shown, target)) return;
            if (shown.IsKeyboardFocusWithin) Keyboard.ClearFocus();
            SetSidebarSurfaceInteraction(AcademicSidebarNavScroll, false);
            SetSidebarSurfaceInteraction(HeldWeekTraySurface, false);
            _sidebarSweep = new MainWindow.SidebarSweep(shown, target, AcademicSidebarStage.ActualHeight,
                sweepOutgoing: true, fullDurationMs: 540);
        }

        var sweep = _sidebarSweep!;
        var launch = ++_sidebarSweepLaunch;
        if (!fresh)
        {
            sweep.AnimateTo(target, () => SettleWeekSidebar(target));
            return;
        }
        // Start the sweep clock after WeekCalendar/ItemList finishes its synchronous Measure/Arrange pass
        // so the layout frame does not consume the fade-out/fade-in animation duration.
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_detached || launch != _sidebarSweepLaunch || !ReferenceEquals(_sidebarSweep, sweep)) return;
            sweep.SetHeight(AcademicSidebarStage.ActualHeight);
            sweep.AnimateTo(target, () => SettleWeekSidebar(target));
        }, DispatcherPriority.Loaded);
    }

    private void AcademicSidebarStage_OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.HeightChanged) _sidebarSweep?.SetHeight(args.NewSize.Height);
    }

    private void ResetWeekSidebarSweep()
    {
        var target = _weekSidebarOpen ? (FrameworkElement)HeldWeekTraySurface : AcademicSidebarNavScroll;
        SettleWeekSidebar(target);
    }

    private void SettleWeekSidebar(FrameworkElement target)
    {
        _sidebarSweepLaunch++;
        SetSidebarSurface(AcademicSidebarNavScroll, ReferenceEquals(AcademicSidebarNavScroll, target));
        SetSidebarSurface(HeldWeekTraySurface, ReferenceEquals(HeldWeekTraySurface, target));
        _sidebarSweep?.Detach();
        _sidebarSweep = null;
        _sidebarActiveSurface = target;
    }

    private static void SetSidebarSurface(FrameworkElement surface, bool show)
    {
        surface.Visibility = show ? Visibility.Visible : Visibility.Hidden;
        SetSidebarSurfaceInteraction(surface, show);
    }

    private static void SetSidebarSurfaceInteraction(FrameworkElement surface, bool enabled)
    {
        surface.IsHitTestVisible = enabled;
        if (enabled) surface.ClearValue(KeyboardNavigation.TabNavigationProperty);
        else KeyboardNavigation.SetTabNavigation(surface, KeyboardNavigationMode.None);
    }
}

/// <summary>Lets the clicked item keep its layout slot even when the week regenerates its cards.</summary>
public sealed class WeekDetailsSource : IMultiValueConverter
{
    public static readonly DependencyProperty HiddenItemProperty = DependencyProperty.RegisterAttached("HiddenItem",
        typeof(string), typeof(WeekDetailsSource), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

    public static string? GetHiddenItem(DependencyObject target) => (string?)target.GetValue(HiddenItemProperty);

    public static void SetHiddenItem(DependencyObject target, string? value) => target.SetValue(HiddenItemProperty, value);

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values[0] is string id && values[1] is string open && string.Equals(id, open, StringComparison.Ordinal) ? 0d : 1d;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
