using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicWheelPicker : UserControl
{
    private const double PopupSlideDistance = -6;
    private readonly TranslateTransform _popupOffset = new();
    private DateOnly? _selectedDate;
    private TimeOnly? _selectedTime;
    private bool _isDate;
    private bool _settingWheels;
    private bool _popupTargetOpen;
    private int _popupMotionVersion;

    public AcademicWheelPicker()
    {
        InitializeComponent();
        WheelPopupSurface.RenderTransform = _popupOffset;
        YearWheel.SelectionChanged += RangeChanged;
        MonthWheel.SelectionChanged += RangeChanged;
        HourWheel.SelectionChanged += RangeChanged;
        Loaded += (_, _) => RefreshLabel();
        Unloaded += (_, _) => ClosePopup(animate: false);
        IsVisibleChanged += (_, _) => { if (!IsVisible) ClosePopup(animate: false); };
        RefreshLabel();
    }

    public bool IsDate
    {
        get => _isDate;
        set { _isDate = value; RefreshLabel(); }
    }

    public bool AllowEndOfDay { get; set; }

    public DateOnly? SelectedDate
    {
        get => _selectedDate;
        set { _selectedDate = value; RefreshLabel(); }
    }

    public TimeOnly? SelectedTime
    {
        get => _selectedTime;
        set { _selectedTime = value; RefreshLabel(); }
    }

    private void RefreshLabel()
    {
        var text = IsDate ? SelectedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : AcademicClockTime.Format(SelectedTime);
        ValueLabel.Text = text ?? (IsDate ? "选择日期" : "选择时间");
        ValueLabel.Opacity = text is null ? 0.72 : 1;
        AutomationProperties.SetName(OpenButton, $"{AutomationProperties.GetName(this)} {ValueLabel.Text}".Trim());
    }

    private void Open_OnClick(object sender, RoutedEventArgs e)
    {
        if (_popupTargetOpen)
        {
            ClosePopup();
            return;
        }
        var (today, now) = AcademicScheduleClock.BeijingNow(DateTimeOffset.UtcNow);
        _settingWheels = true;
        try
        {
            YearColumn.Visibility = MonthColumn.Visibility = DayColumn.Visibility = IsDate ? Visibility.Visible : Visibility.Collapsed;
            MinuteColumn.Visibility = HourColumn.Visibility = IsDate ? Visibility.Collapsed : Visibility.Visible;
            if (IsDate)
            {
                var date = SelectedDate ?? today;
                YearWheel.SetRange(1, 9999, date.Year);
                MonthWheel.SetRange(1, 12, date.Month);
                DayWheel.SetRange(1, DateTime.DaysInMonth(date.Year, date.Month), date.Day);
            }
            else
            {
                var time = SelectedTime ?? now;
                var endOfDay = time == AcademicClockTime.EndOfDay && AllowEndOfDay;
                HourWheel.SetRange(0, AllowEndOfDay ? 24 : 23, endOfDay ? 24 : time.Hour);
                MinuteWheel.SetRange(0, endOfDay ? 0 : 59, endOfDay ? 0 : time.Minute);
            }
        }
        finally { _settingWheels = false; }
        OpenPopup();
    }

    private void OpenPopup()
    {
        _popupTargetOpen = true;
        var version = ++_popupMotionVersion;
        var wasOpen = WheelPopup.IsOpen;
        var animate = IsLoaded && IsVisible && SystemParameters.ClientAreaAnimation;
        var startY = wasOpen ? _popupOffset.Y : animate ? PopupSlideDistance : 0;
        var startOpacity = wasOpen ? WheelPopupSurface.Opacity : animate ? 0 : 1;
        StopPopupAnimations();
        _popupOffset.X = 0;
        _popupOffset.Y = startY;
        WheelPopupSurface.Opacity = startOpacity;
        WheelPopupSurface.IsHitTestVisible = true;
        if (!wasOpen) WheelPopup.IsOpen = true;
        if (!animate)
        {
            _popupOffset.Y = 0;
            WheelPopupSurface.Opacity = 1;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(165);
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(startOpacity, 1, duration) { EasingFunction = easing };
        fade.Completed += (_, _) =>
        {
            if (version != _popupMotionVersion) return;
            StopPopupAnimations();
            _popupOffset.Y = 0;
            WheelPopupSurface.Opacity = 1;
        };
        _popupOffset.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(startY, 0, duration) { EasingFunction = easing });
        WheelPopupSurface.BeginAnimation(OpacityProperty, fade);
    }

    private void ClosePopup(bool animate = true)
    {
        _popupTargetOpen = false;
        var version = ++_popupMotionVersion;
        if (!WheelPopup.IsOpen) return;
        var shouldAnimate = animate && IsLoaded && IsVisible && SystemParameters.ClientAreaAnimation;
        var startY = _popupOffset.Y;
        var startOpacity = WheelPopupSurface.Opacity;
        StopPopupAnimations();
        if (!shouldAnimate)
        {
            _popupOffset.Y = 0;
            WheelPopupSurface.Opacity = 1;
            WheelPopupSurface.IsHitTestVisible = true;
            WheelPopup.IsOpen = false;
            return;
        }

        WheelPopupSurface.IsHitTestVisible = false;
        _popupOffset.Y = startY;
        WheelPopupSurface.Opacity = startOpacity;
        var duration = TimeSpan.FromMilliseconds(125);
        var easing = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(startOpacity, 0, duration) { EasingFunction = easing };
        fade.Completed += (_, _) =>
        {
            if (version != _popupMotionVersion) return;
            StopPopupAnimations();
            WheelPopup.IsOpen = false;
            _popupOffset.Y = 0;
            WheelPopupSurface.Opacity = 1;
            WheelPopupSurface.IsHitTestVisible = true;
        };
        _popupOffset.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(startY, PopupSlideDistance, duration) { EasingFunction = easing });
        WheelPopupSurface.BeginAnimation(OpacityProperty, fade);
    }

    private void StopPopupAnimations()
    {
        _popupOffset.BeginAnimation(TranslateTransform.YProperty, null);
        WheelPopupSurface.BeginAnimation(OpacityProperty, null);
    }

    private void RangeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingWheels || !WheelPopup.IsOpen) return;
        if (IsDate)
            DayWheel.SetRange(1, DateTime.DaysInMonth(YearWheel.Value, MonthWheel.Value), DayWheel.Value);
        else
            MinuteWheel.SetRange(0, HourWheel.Value == 24 ? 0 : 59, MinuteWheel.Value);
    }

    private void Popup_OnOpened(object? sender, EventArgs e)
    {
        InputManager.Current.PreProcessInput += CloseOnOutsideInput;
        (IsDate ? YearWheel : HourWheel).Focus();
    }

    private void Popup_OnClosed(object? sender, EventArgs e)
    {
        _popupMotionVersion++;
        _popupTargetOpen = false;
        StopPopupAnimations();
        _popupOffset.Y = 0;
        WheelPopupSurface.Opacity = 1;
        WheelPopupSurface.IsHitTestVisible = true;
        InputManager.Current.PreProcessInput -= CloseOnOutsideInput;
        if (OpenButton.IsVisible && Keyboard.FocusedElement is null) OpenButton.Focus();
    }

    private void CloseOnOutsideInput(object sender, PreProcessInputEventArgs e)
    {
        if (WheelPopup.Child is not UIElement panel || !_popupTargetOpen) return;
        var input = e.StagingItem.Input;
        if (input is MouseButtonEventArgs mouse && mouse.RoutedEvent == Mouse.PreviewMouseDownEvent &&
            !panel.IsMouseOver && !OpenButton.IsMouseOver)
            ClosePopup();
        else if (input is TouchEventArgs touch && touch.RoutedEvent == PreviewTouchDownEvent &&
            !new Rect(panel.RenderSize).Contains(touch.GetTouchPoint(panel).Position) &&
            !new Rect(OpenButton.RenderSize).Contains(touch.GetTouchPoint(OpenButton).Position))
            ClosePopup();
    }

    private void Popup_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            ClosePopup();
            OpenButton.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && e.OriginalSource is not Button)
        {
            Apply();
            e.Handled = true;
        }
    }

    private void Apply_OnClick(object sender, RoutedEventArgs e) => Apply();

    private void Apply()
    {
        if (IsDate) SelectedDate = new(YearWheel.Value, MonthWheel.Value, DayWheel.Value);
        else SelectedTime = HourWheel.Value == 24 ? AcademicClockTime.EndOfDay : new TimeOnly(HourWheel.Value, MinuteWheel.Value);
        ClosePopup();
        OpenButton.Focus();
    }

    private void Clear_OnClick(object sender, RoutedEventArgs e)
    {
        if (IsDate) SelectedDate = null;
        else SelectedTime = null;
        ClosePopup();
        OpenButton.Focus();
    }
}
