using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace QqAiAssistant.App.Presentation;

/// <summary>Owns floating-surface visibility so closing remains visible until it leaves through the right edge.</summary>
public static class RightSlideVisibility
{
    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.RegisterAttached("IsOpen", typeof(bool),
        typeof(RightSlideVisibility), new PropertyMetadata(false, OnIsOpenChanged));
    private static readonly DependencyProperty TransitionProperty = DependencyProperty.RegisterAttached("Transition",
        typeof(RightSlideTransition), typeof(RightSlideVisibility));

    public static bool GetIsOpen(DependencyObject target) => (bool)target.GetValue(IsOpenProperty);
    public static void SetIsOpen(DependencyObject target, bool value) => target.SetValue(IsOpenProperty, value);

    private static void OnIsOpenChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not FrameworkElement element) return;
        if (element.GetValue(TransitionProperty) is not RightSlideTransition transition)
        {
            transition = new RightSlideTransition(element);
            element.SetValue(TransitionProperty, transition);
        }
        transition.SetOpen((bool)args.NewValue);
    }

    internal static void Stop(FrameworkElement element)
    {
        if (element.GetValue(TransitionProperty) is RightSlideTransition transition) transition.Dispose();
        element.ClearValue(TransitionProperty);
    }
}

internal sealed class RightSlideTransition : IDisposable
{
    private readonly FrameworkElement _element;
    private readonly Func<bool> _animationsEnabled;
    private readonly TranslateTransform _offset = new();
    private bool _loaded;
    private bool _open;
    private bool _disposed;
    private long _version;
    private bool _inputBlocked;
    private object? _hitTestLocal;
    private BindingBase? _hitTestBinding;

    internal RightSlideTransition(FrameworkElement element, Func<bool>? animationsEnabled = null)
    {
        _element = element;
        _animationsEnabled = animationsEnabled ?? (() => SystemParameters.ClientAreaAnimation);
        _loaded = element.IsLoaded;
        var transforms = new TransformGroup();
        if (element.RenderTransform is { } original && !ReferenceEquals(original, Transform.Identity)) transforms.Children.Add(original);
        transforms.Children.Add(_offset);
        element.RenderTransform = transforms;
        element.Loaded += OnLoaded;
        element.Unloaded += OnUnloaded;
    }

    internal void SetOpen(bool open)
    {
        if (_disposed) return;
        _open = open;
        var version = ++_version;
        var fromOffset = _offset.X;
        var fromOpacity = _element.Opacity;
        var wasVisible = _element.Visibility == Visibility.Visible;
        StopAnimations();
        if (!_animationsEnabled()) { Finish(open, version); return; }
        if (!_loaded)
        {
            _element.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            _element.Opacity = open ? 0 : 1;
            _offset.X = open ? Distance() : 0;
            if (!open) RestoreInput();
            return;
        }
        if (!open && !wasVisible) { Finish(false, version); return; }

        _element.Visibility = Visibility.Visible;
        if (open) RestoreInput(); else BlockInput();
        var target = open ? 0 : Distance();
        if (open && !wasVisible) { fromOffset = Distance(); fromOpacity = 0; }
        _offset.X = fromOffset;
        _element.Opacity = fromOpacity;
        var duration = TimeSpan.FromMilliseconds(open ? 240 : 190);
        var easing = new CubicEase { EasingMode = open ? EasingMode.EaseOut : EasingMode.EaseIn };
        var movement = new DoubleAnimation(fromOffset, target, duration) { EasingFunction = easing };
        movement.Completed += (_, _) => Finish(open, version);
        _element.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(fromOpacity, open ? 1 : 0, duration) { EasingFunction = easing }, HandoffBehavior.SnapshotAndReplace);
        _offset.BeginAnimation(TranslateTransform.XProperty, movement, HandoffBehavior.SnapshotAndReplace);
    }

    private double Distance()
    {
        var width = _element.ActualWidth;
        if (width < 1) width = _element.DesiredSize.Width;
        if (width < 1 && double.IsFinite(_element.MaxWidth)) width = _element.MaxWidth;
        if (width < 1 && VisualTreeHelper.GetParent(_element) is FrameworkElement parent && parent.ActualWidth >= 1)
            width = parent.ActualWidth;
        if (!double.IsFinite(width) || width < 1) width = 360;
        return width + Math.Max(0, _element.Margin.Right) + 24;
    }

    private void Finish(bool open, long version)
    {
        if (_disposed || version != _version || open != _open) return;
        StopAnimations();
        _offset.X = 0;
        _element.Opacity = 1;
        _element.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        RestoreInput();
    }

    private void OnLoaded(object sender, RoutedEventArgs args) { _loaded = true; SetOpen(_open); }
    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        _loaded = false;
        Finish(_open, ++_version);
    }

    private void StopAnimations()
    {
        _offset.BeginAnimation(TranslateTransform.XProperty, null);
        _element.BeginAnimation(UIElement.OpacityProperty, null);
    }

    private void BlockInput()
    {
        if (_inputBlocked) return;
        _inputBlocked = true;
        _hitTestBinding = BindingOperations.GetBindingBase(_element, UIElement.IsHitTestVisibleProperty);
        _hitTestLocal = _element.ReadLocalValue(UIElement.IsHitTestVisibleProperty);
        _element.IsHitTestVisible = false;
    }

    private void RestoreInput()
    {
        if (!_inputBlocked) return;
        _inputBlocked = false;
        if (_hitTestBinding is not null) BindingOperations.SetBinding(_element, UIElement.IsHitTestVisibleProperty, _hitTestBinding);
        else if (_hitTestLocal == DependencyProperty.UnsetValue) _element.ClearValue(UIElement.IsHitTestVisibleProperty);
        else _element.SetValue(UIElement.IsHitTestVisibleProperty, _hitTestLocal!);
        _hitTestBinding = null;
        _hitTestLocal = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _version++;
        StopAnimations();
        RestoreInput();
        _offset.X = 0;
        _element.Opacity = 1;
        _element.Loaded -= OnLoaded;
        _element.Unloaded -= OnUnloaded;
    }
}
