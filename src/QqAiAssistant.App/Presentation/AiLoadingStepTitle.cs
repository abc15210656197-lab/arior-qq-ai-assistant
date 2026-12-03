using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace QqAiAssistant.App.Presentation;

/// <summary>Paints a soft sweep across the title of a visible, active main-chat processing step.</summary>
public sealed class AiLoadingStepTitle : Run
{
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(AiLoadingStepTitle),
        new PropertyMetadata(false, (target, _) => ((AiLoadingStepTitle)target).UpdateSubscription()));

    private static readonly Color HighlightColor = Color.FromRgb(0x8E, 0x64, 0x32);
    private readonly Func<bool> _allowMotion;
    private TextBlock? _textBlock;
    private Window? _window;
    private LinearGradientBrush? _sweep;

    static AiLoadingStepTitle()
    {
        ForegroundProperty.OverrideMetadata(typeof(AiLoadingStepTitle), new FrameworkPropertyMetadata
        {
            CoerceValueCallback = (target, value) => ((AiLoadingStepTitle)target)._sweep ?? value
        });
    }

    public AiLoadingStepTitle()
        : this(() => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast)
    {
    }

    internal AiLoadingStepTitle(Func<bool> allowMotion)
    {
        _allowMotion = allowMotion;
        Loaded += (_, _) => UpdateSubscription();
        Unloaded += (_, _) => Detach();
    }

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    private void UpdateSubscription()
    {
        if (!IsActive || !IsLoaded || Parent is not TextBlock textBlock)
        {
            Detach();
            return;
        }

        if (_textBlock != textBlock)
        {
            Detach();
            _textBlock = textBlock;
            _window = Window.GetWindow(textBlock);
            _textBlock.IsVisibleChanged += OnVisibilityChanged;
            if (_window is not null) _window.StateChanged += OnWindowStateChanged;
            SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        }

        UpdateSweep();
    }

    private void Detach()
    {
        if (_textBlock is null) return;

        _textBlock.IsVisibleChanged -= OnVisibilityChanged;
        if (_window is not null) _window.StateChanged -= OnWindowStateChanged;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        _textBlock = null;
        _window = null;
        StopSweep();
    }

    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateSweep();

    private void OnWindowStateChanged(object? sender, EventArgs e) => UpdateSweep();

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.HighContrast))) return;

        if (Dispatcher.CheckAccess()) UpdateSweep();
        else _ = Dispatcher.InvokeAsync(UpdateSweep);
    }

    private void UpdateSweep()
    {
        if (_textBlock?.IsVisible != true || _window?.WindowState == WindowState.Minimized || !_allowMotion())
        {
            StopSweep();
            return;
        }

        if (_sweep is not null || Foreground is not SolidColorBrush ink) return;

        var shift = new TranslateTransform(-0.67, 0);
        _sweep = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0),
            RelativeTransform = shift,
            GradientStops =
            {
                new GradientStop(ink.Color, 0.34),
                new GradientStop(HighlightColor, 0.5),
                new GradientStop(ink.Color, 0.66)
            }
        };

        // Animate the brush transform so neither the title nor neighboring progress numbers need to be laid out per frame.
        var animation = new DoubleAnimation(-0.67, 0.67, TimeSpan.FromMilliseconds(1900))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Timeline.SetDesiredFrameRate(animation, 30);
        shift.BeginAnimation(TranslateTransform.XProperty, animation);
        CoerceValue(ForegroundProperty);
    }

    private void StopSweep()
    {
        if (_sweep?.RelativeTransform is not TranslateTransform shift) return;

        shift.BeginAnimation(TranslateTransform.XProperty, null);
        _sweep = null;
        CoerceValue(ForegroundProperty);
    }
}
