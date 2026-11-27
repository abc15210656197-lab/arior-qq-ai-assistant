using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace QqAiAssistant.App.Presentation;

/// <summary>Centered modal scale and fade motion for content in an Arior-owned preview or dialog.</summary>
internal sealed class OwnedWindowMotion
{
    private const double EnterScale = 0.96;
    private const double ExitScale = 0.97;
    private readonly Window _window;
    private readonly Border _surface;
    private readonly ScaleTransform _scale = new(1, 1);
    private bool _exiting;
    private bool _committingClose;
    private bool _closed;

    internal static OwnedWindowMotion Attach(Window window) => new(window);

    private OwnedWindowMotion(Window window)
    {
        _window = window;
        var content = (UIElement)window.Content;
        window.Content = null;
        _surface = new Border { Child = content, RenderTransform = _scale, RenderTransformOrigin = new Point(0.5, 0.5) };
        window.Content = new Border { Child = _surface, ClipToBounds = true };
        if (SystemParameters.ClientAreaAnimation)
        {
            _scale.ScaleX = EnterScale;
            _scale.ScaleY = EnterScale;
            _surface.Opacity = 0;
        }
        window.Loaded += Enter;
        window.Closing += OnClosing;
        window.PreviewKeyDown += OnPreviewKeyDown;
        window.Closed += OnClosed;
    }

    private void Enter(object sender, RoutedEventArgs args)
    {
        _window.Loaded -= Enter;
        if (_exiting || _closed) return;
        if (!SystemParameters.ClientAreaAnimation)
        {
            _scale.ScaleX = 1;
            _scale.ScaleY = 1;
            _surface.Opacity = 1;
            return;
        }
        Animate(1, 1, 200, EasingMode.EaseOut);
    }

    private void OnClosing(object? sender, CancelEventArgs args)
    {
        if (args.Cancel || _committingClose || !CanAnimateClose()) return;
        args.Cancel = true;
        Dismiss(_window.Close);
    }

    // Use this before assigning DialogResult. WPF can discard a result if its Close is cancelled.
    internal void Dismiss(Action complete)
    {
        if (_closed || _exiting || _committingClose) return;
        if (!CanAnimateClose())
        {
            Finish();
            return;
        }

        _exiting = true;
        _surface.IsHitTestVisible = false;
        Animate(ExitScale, 0, 145, EasingMode.EaseIn, Finish);

        void Finish()
        {
            if (_closed || _window.Dispatcher.HasShutdownStarted) return;
            _committingClose = true;
            try { complete(); }
            finally
            {
                // If a caller vetoes closing, return the contents to their resting state.
                if (!_closed)
                {
                    _committingClose = false;
                    _exiting = false;
                    _surface.IsHitTestVisible = true;
                    ClearAnimations();
                    _scale.ScaleX = 1;
                    _scale.ScaleY = 1;
                    _surface.Opacity = 1;
                }
            }
        }
    }

    private bool CanAnimateClose() => SystemParameters.ClientAreaAnimation && _window.IsVisible &&
        !_window.Dispatcher.HasShutdownStarted && _window.Owner is not { IsVisible: false };

    private void Animate(double scale, double opacity, int milliseconds, EasingMode easing, Action? completed = null)
    {
        var scaleX = _scale.ScaleX;
        var scaleY = _scale.ScaleY;
        var alpha = _surface.Opacity;
        _scale.ScaleX = scale;
        _scale.ScaleY = scale;
        _surface.Opacity = opacity;
        var fade = CreateAnimation(alpha, opacity);
        if (completed is not null) fade.Completed += (_, _) => completed();
        _surface.BeginAnimation(UIElement.OpacityProperty, fade);
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, CreateAnimation(scaleX, scale));
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, CreateAnimation(scaleY, scale));

        DoubleAnimation CreateAnimation(double from, double to) => new(from, to, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = new CubicEase { EasingMode = easing },
            FillBehavior = FillBehavior.Stop
        };
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (_exiting) args.Handled = true;
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        _closed = true;
        _window.Loaded -= Enter;
        _window.Closing -= OnClosing;
        _window.PreviewKeyDown -= OnPreviewKeyDown;
        _window.Closed -= OnClosed;
        ClearAnimations();
    }

    private void ClearAnimations()
    {
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _surface.BeginAnimation(UIElement.OpacityProperty, null);
    }
}
