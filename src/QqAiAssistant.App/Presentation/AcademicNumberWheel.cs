using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace QqAiAssistant.App.Presentation;

internal sealed class AcademicNumberWheel : ListBox
{
    private const double RowHeight = 30;
    private int _minimum;
    private int _maximum = -1;
    private int _wheelDelta;
    private double _touchStart;
    private int _touchStartValue;
    private TouchDevice? _touch;

    internal int Value => SelectedItem is int value ? value : _minimum;

    public AcademicNumberWheel()
    {
        Loaded += (_, _) => CenterSelection();
    }

    internal void SetRange(int minimum, int maximum, int value)
    {
        if (_minimum != minimum || _maximum != maximum)
        {
            _minimum = minimum;
            _maximum = maximum;
            // Empty leading and trailing rows allow the first and last numbers to sit in the center.
            var values = new object[maximum - minimum + 3];
            values[0] = values[^1] = "";
            for (var n = minimum; n <= maximum; n++) values[n - minimum + 1] = n;
            ItemsSource = values;
        }
        SetValueInRange(value);
    }

    private void SetValueInRange(int value)
    {
        if (_maximum >= _minimum) SelectedItem = Math.Clamp(value, _minimum, _maximum);
    }

    protected override void OnSelectionChanged(SelectionChangedEventArgs e)
    {
        base.OnSelectionChanged(e);
        CenterSelection();
    }

    private void CenterSelection()
    {
        if (SelectedItem is int && GetTemplateChild("PART_ScrollViewer") is ScrollViewer scroll)
            scroll.ScrollToVerticalOffset(SelectedIndex - 1);
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        _wheelDelta += e.Delta;
        var steps = _wheelDelta / Mouse.MouseWheelDeltaForOneLine;
        _wheelDelta %= Mouse.MouseWheelDeltaForOneLine;
        SetValueInRange(Value - steps);
        e.Handled = true;
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        SelectAt(e.GetPosition(this));
        e.Handled = true;
    }

    private void SelectAt(Point point)
    {
        if (InputHitTest(point) is DependencyObject hit &&
            ContainerFromElement(this, hit) is ListBoxItem { Content: int value })
            SetValueInRange(value);
    }

    protected override void OnPreviewTouchDown(TouchEventArgs e)
    {
        if (_touch is not null) return;
        _touch = e.TouchDevice;
        _touchStart = e.GetTouchPoint(this).Position.Y;
        _touchStartValue = Value;
        CaptureTouch(_touch);
        e.Handled = true;
    }

    protected override void OnPreviewTouchMove(TouchEventArgs e)
    {
        if (_touch != e.TouchDevice) return;
        var distance = _touchStart - e.GetTouchPoint(this).Position.Y;
        SetValueInRange(_touchStartValue + (int)Math.Round(distance / RowHeight));
        e.Handled = true;
    }

    protected override void OnPreviewTouchUp(TouchEventArgs e)
    {
        if (_touch != e.TouchDevice) return;
        var point = e.GetTouchPoint(this).Position;
        if (Math.Abs(point.Y - _touchStart) < SystemParameters.MinimumVerticalDragDistance)
            SelectAt(point);
        ReleaseTouchCapture(e.TouchDevice);
        _touch = null;
        e.Handled = true;
    }

    protected override void OnLostTouchCapture(TouchEventArgs e)
    {
        base.OnLostTouchCapture(e);
        if (e.TouchDevice == _touch) _touch = null;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        var destination = e.Key switch
        {
            Key.Up => Value - 1,
            Key.Down => Value + 1,
            Key.PageUp => Value - 10,
            Key.PageDown => Value + 10,
            Key.Home => _minimum,
            Key.End => _maximum,
            _ => (int?)null
        };
        if (destination is null) { base.OnPreviewKeyDown(e); return; }
        SetValueInRange(destination.Value);
        e.Handled = true;
    }
}
