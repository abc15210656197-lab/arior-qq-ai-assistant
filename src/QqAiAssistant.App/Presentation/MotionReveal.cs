using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace QqAiAssistant.App.Presentation;

/// <summary>
/// Reduced-motion-safe entrance reveal and disclosure chevron rotation helpers for workspace pages,
/// tabs, and inline disclosure panels. Never overwrites a foreign RenderTransform and always sets
/// resting values before FillBehavior.Stop animations so interrupted transitions cannot leave elements stuck.
/// </summary>
public static class MotionReveal
{
    public static readonly DependencyProperty RevealOnVisibleProperty = DependencyProperty.RegisterAttached(
        "RevealOnVisible", typeof(bool), typeof(MotionReveal), new PropertyMetadata(false, OnRevealOnVisibleChanged));

    public static readonly DependencyProperty IsRotatedProperty = DependencyProperty.RegisterAttached(
        "IsRotated", typeof(bool), typeof(MotionReveal), new PropertyMetadata(false, OnIsRotatedChanged));

    public static bool GetRevealOnVisible(DependencyObject target) => (bool)target.GetValue(RevealOnVisibleProperty);
    public static void SetRevealOnVisible(DependencyObject target, bool value) => target.SetValue(RevealOnVisibleProperty, value);

    public static bool GetIsRotated(DependencyObject target) => (bool)target.GetValue(IsRotatedProperty);
    public static void SetIsRotated(DependencyObject target, bool value) => target.SetValue(IsRotatedProperty, value);

    internal static void Play(FrameworkElement? element, double offsetY = 6, double offsetX = 0, int durationMs = 190,
        Func<bool>? animationsEnabled = null)
    {
        if (element is null || element.Visibility != Visibility.Visible) return;
        var enabled = animationsEnabled?.Invoke() ?? SystemParameters.ClientAreaAnimation;
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 1;

        var translate = element.RenderTransform as TranslateTransform;
        if (translate is not null && !translate.IsFrozen)
        {
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.X = 0;
            translate.Y = 0;
        }

        if (!enabled) return;

        var duration = TimeSpan.FromMilliseconds(durationMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        }, HandoffBehavior.SnapshotAndReplace);

        if (Math.Abs(offsetX) < 0.01 && Math.Abs(offsetY) < 0.01) return;

        if (translate is null || translate.IsFrozen)
        {
            // Never overwrite a non-identity RenderTransform owned by another feature; fall back to fade only.
            if (element.RenderTransform is not (null or MatrixTransform { Matrix.IsIdentity: true })) return;
            translate = new TranslateTransform();
            element.RenderTransform = translate;
        }

        if (Math.Abs(offsetX) >= 0.01)
        {
            translate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(offsetX, 0, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            }, HandoffBehavior.SnapshotAndReplace);
        }

        if (Math.Abs(offsetY) >= 0.01)
        {
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(offsetY, 0, duration)
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            }, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private static void OnRevealOnVisibleChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not FrameworkElement element) return;
        element.IsVisibleChanged -= RevealTarget_OnIsVisibleChanged;
        if (args.NewValue is true) element.IsVisibleChanged += RevealTarget_OnIsVisibleChanged;
    }

    private static void RevealTarget_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is FrameworkElement element && args.NewValue is true && element.IsLoaded)
            Play(element, offsetY: -5, durationMs: 175);
    }

    private static void OnIsRotatedChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not FrameworkElement element) return;
        var rotated = args.NewValue is true;
        var targetAngle = rotated ? 90d : 0d;

        var currentAngle = args.OldValue is true ? 90d : 0d;
        var rotate = element.RenderTransform as RotateTransform;
        if (rotate is null || rotate.IsFrozen)
        {
            if (element.RenderTransform is not (null or MatrixTransform { Matrix.IsIdentity: true })) return;
            element.RenderTransformOrigin = new Point(0.5, 0.5);
            rotate = new RotateTransform(targetAngle);
            element.RenderTransform = rotate;
        }
        else
        {
            currentAngle = rotate.Angle;
            rotate.BeginAnimation(RotateTransform.AngleProperty, null);
            rotate.Angle = targetAngle;
        }
        if (!element.IsLoaded || !SystemParameters.ClientAreaAnimation || Math.Abs(currentAngle - targetAngle) < 0.01)
            return;

        rotate.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(currentAngle, targetAngle,
            TimeSpan.FromMilliseconds(165))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        }, HandoffBehavior.SnapshotAndReplace);
    }
}
