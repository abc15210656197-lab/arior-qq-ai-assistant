using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicWheelPicker : UserControl
{
    private DateOnly? _selectedDate;
    private TimeOnly? _selectedTime;
    private bool _isDate;
    private bool _settingWheels;

    public AcademicWheelPicker()
    {
        InitializeComponent();
        YearWheel.SelectionChanged += RangeChanged;
        MonthWheel.SelectionChanged += RangeChanged;
        HourWheel.SelectionChanged += RangeChanged;
        Loaded += (_, _) => RefreshLabel();
        Unloaded += (_, _) => WheelPopup.IsOpen = false;
        IsVisibleChanged += (_, _) => { if (!IsVisible) WheelPopup.IsOpen = false; };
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
        if (WheelPopup.IsOpen)
        {
            WheelPopup.IsOpen = false;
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
        WheelPopup.IsOpen = true;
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
        InputManager.Current.PreProcessInput -= CloseOnOutsideInput;
        if (OpenButton.IsVisible && Keyboard.FocusedElement is null) OpenButton.Focus();
    }

    private void CloseOnOutsideInput(object sender, PreProcessInputEventArgs e)
    {
        if (WheelPopup.Child is not UIElement panel) return;
        var input = e.StagingItem.Input;
        if (input is MouseButtonEventArgs mouse && mouse.RoutedEvent == Mouse.PreviewMouseDownEvent &&
            !panel.IsMouseOver && !OpenButton.IsMouseOver)
            WheelPopup.IsOpen = false;
        else if (input is TouchEventArgs touch && touch.RoutedEvent == PreviewTouchDownEvent &&
            !new Rect(panel.RenderSize).Contains(touch.GetTouchPoint(panel).Position) &&
            !new Rect(OpenButton.RenderSize).Contains(touch.GetTouchPoint(OpenButton).Position))
            WheelPopup.IsOpen = false;
    }

    private void Popup_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            WheelPopup.IsOpen = false;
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
        WheelPopup.IsOpen = false;
        OpenButton.Focus();
    }

    private void Clear_OnClick(object sender, RoutedEventArgs e)
    {
        if (IsDate) SelectedDate = null;
        else SelectedTime = null;
        WheelPopup.IsOpen = false;
        OpenButton.Focus();
    }
}
