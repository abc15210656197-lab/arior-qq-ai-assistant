using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace QqAiAssistant.App.Presentation;

/// <summary>Right-side motion for content in an Arior-owned preview or dialog.</summary>
internal sealed class OwnedWindowMotion
{
    private const double Offset = 52;
    private readonly Window _window;
    private readonly Border _surface;
    private readonly TranslateTransform _travel = new();
    private bool _exiting;
    private bool _committingClose;
    private bool _closed;

    internal static OwnedWindowMotion Attach(Window window) => new(window);

    private OwnedWindowMotion(Window window)
    {
        _window = window;
        var content = (UIElement)window.Content;
        window.Content = null;
        _surface = new Border { Child = content, RenderTransform = _travel };
        window.Content = new Border { Child = _surface, ClipToBounds = true };
        if (SystemParameters.ClientAreaAnimation)
        {
            _travel.X = Offset;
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
            _travel.X = 0;
            _surface.Opacity = 1;
            return;
        }
        Animate(0, 1, 240, EasingMode.EaseOut);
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
        Animate(Offset, 0, 190, EasingMode.EaseIn, Finish);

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
                    _travel.X = 0;
                    _surface.Opacity = 1;
                }
            }
        }
    }

    private bool CanAnimateClose() => SystemParameters.ClientAreaAnimation && _window.IsVisible &&
        !_window.Dispatcher.HasShutdownStarted && _window.Owner is not { IsVisible: false };

    private void Animate(double x, double opacity, int milliseconds, EasingMode easing, Action? completed = null)
    {
        var offset = _travel.X;
        var alpha = _surface.Opacity;
        _travel.X = x;
        _surface.Opacity = opacity;
        var slide = CreateAnimation(offset, x);
        if (completed is not null) slide.Completed += (_, _) => completed();
        _surface.BeginAnimation(UIElement.OpacityProperty, CreateAnimation(alpha, opacity));
        _travel.BeginAnimation(TranslateTransform.XProperty, slide);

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
        _travel.BeginAnimation(TranslateTransform.XProperty, null);
        _surface.BeginAnimation(UIElement.OpacityProperty, null);
    }
}
