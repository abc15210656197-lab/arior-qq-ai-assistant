using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    private const string HeldWeekDragFormat = "Arior.HeldAcademicItem";
    private const string WeekCardDragFormat = "Arior.WeekCalendarCard";
    private const int WeekTimeStepMinutes = 5;
    private const double WeekDragScrollMargin = 26;
    private const double WeekTrashDropZoneHeight = 100;

    private (FrameworkElement Element, Point Start)? _heldWeekDragStart;
    private string? _heldWeekDragItemId;
    private WeekCardDragStart? _weekCardDragStart;
    private ActiveWeekDrag? _activeWeekDrag;
    private Point _heldWeekPointer;
    private DispatcherTimer? _heldWeekScrollTimer;
    private AdornerLayer? _heldWeekPreviewLayer;
    private HeldWeekDropAdorner? _heldWeekPreview;
    private bool _weekTrashHot;
    private int _weekTrashGeneration;

    private sealed record WeekCardDragStart(
        Button Button,
        FrameworkElement Visual,
        Point PointerOrigin,
        double GrabOffsetY,
        double CardHeight,
        string ItemId,
        int? DurationMinutes,
        bool IsCutoff);

    private sealed record ActiveWeekDrag(
        string ItemId,
        double GrabOffsetY,
        double CardHeight,
        int? DurationMinutes,
        bool IsCutoff);

    private void HeldWeekItem_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs args)
    {
        _heldWeekDragStart = sender is FrameworkElement { DataContext: AcademicDrawerRow { CanPlaceInWeek: true } } element
            && !_busy ? (element, args.GetPosition(HeldWeekTray)) : null;
    }

    private void HeldWeekItem_OnPreviewMouseMove(object sender, MouseEventArgs args)
    {
        if (args.LeftButton != MouseButtonState.Pressed)
        {
            _heldWeekDragStart = null;
            return;
        }
        if (_busy || _heldWeekDragStart is not { } start || !ReferenceEquals(start.Element, sender) ||
            start.Element.DataContext is not AcademicDrawerRow { CanPlaceInWeek: true } row) return;
        var delta = args.GetPosition(HeldWeekTray) - start.Start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _heldWeekDragStart = null;
        _heldWeekDragItemId = row.Item.Id;
        args.Handled = true;
        start.Element.ReleaseMouseCapture();
        start.Element.Opacity = 0.38;
        try { DragDrop.DoDragDrop(start.Element, new DataObject(HeldWeekDragFormat, true), DragDropEffects.Move); }
        finally
        {
            start.Element.ClearValue(OpacityProperty);
            _heldWeekDragItemId = null;
            StopHeldWeekPreview();
        }
    }

    private void WeekCard_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs args)
    {
        if (_busy || _detached || sender is not Button { DataContext: AcademicDrawerRow { CanDragInWeek: true } row } button)
        {
            _weekCardDragStart = null;
            return;
        }

        var parent = VisualTreeHelper.GetParent(button) as FrameworkElement;
        var timedCard = parent?.DataContext as AcademicDrawerTimedCard;
        var visual = timedCard is not null && parent is not null ? parent : button;
        var cardHeight = Math.Max(30, visual.ActualHeight);
        var grabOffsetY = timedCard is not null
            ? Math.Clamp(args.GetPosition(visual).Y, 0, Math.Max(1, visual.ActualHeight))
            : 0;
        var value = row.Item.Value;
        int? durationMinutes = value.Time is { } s && value.EndTime is { } e && e > s
            ? (int)Math.Round((e - s).TotalMinutes)
            : null;

        _weekCardDragStart = new WeekCardDragStart(
            button,
            visual,
            args.GetPosition(this),
            grabOffsetY,
            cardHeight,
            row.PersistedItemId,
            durationMinutes,
            timedCard?.IsCutoff == true);
    }

    private void WeekCard_OnPreviewMouseMove(object sender, MouseEventArgs args)
    {
        if (args.LeftButton != MouseButtonState.Pressed)
        {
            _weekCardDragStart = null;
            return;
        }
        if (_busy || _detached || _weekCardDragStart is not { } start || !ReferenceEquals(start.Button, sender))
            return;
        var delta = args.GetPosition(this) - start.PointerOrigin;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _weekCardDragStart = null;
        _activeWeekDrag = new ActiveWeekDrag(start.ItemId, start.GrabOffsetY, start.CardHeight, start.DurationMinutes, start.IsCutoff);
        args.Handled = true;
        start.Button.ReleaseMouseCapture();
        start.Visual.Opacity = 0.38;
        if (WeekDragBottomSpacer is not null) WeekDragBottomSpacer.Height = 104;
        ShowWeekTrash();
        try { DragDrop.DoDragDrop(start.Button, new DataObject(WeekCardDragFormat, true), DragDropEffects.Move); }
        finally
        {
            start.Visual.ClearValue(OpacityProperty);
            if (WeekDragBottomSpacer is not null) WeekDragBottomSpacer.Height = 0;
            _activeWeekDrag = null;
            StopHeldWeekPreview();
            HideWeekTrash();
        }
    }

    private void HeldWeek_OnPreviewDragOver(object sender, DragEventArgs args)
    {
        if (!IsAnyWeekDrag(args)) return;
        args.Handled = true;
        SetWeekTrashHot(false);
        _heldWeekPointer = args.GetPosition(WeekCalendar);
        var target = ReadHeldWeekTarget(args.GetPosition(WeekCalendarBody));
        args.Effects = target is null ? DragDropEffects.None : DragDropEffects.Move;
        ShowHeldWeekPreview(target);
        if (HeldWeekScrollStep() == 0) _heldWeekScrollTimer?.Stop();
        else
        {
            _heldWeekScrollTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(45), DispatcherPriority.Input,
                (_, _) => ScrollHeldWeek(), Dispatcher);
            _heldWeekScrollTimer.Start();
        }
    }

    private void HeldWeek_OnPreviewDragLeave(object sender, DragEventArgs args)
    {
        if (!IsAnyWeekDrag(args)) return;
        if (!new Rect(WeekCalendar.RenderSize).Contains(args.GetPosition(WeekCalendar))) StopHeldWeekPreview();
    }

    private async void HeldWeek_OnPreviewDrop(object sender, DragEventArgs args)
    {
        try
        {
            if (_activeWeekDrag is { } weekDrag && IsLocalWeekCardDrag(args))
            {
                args.Handled = true;
                StopHeldWeekPreview();
                var target = ReadHeldWeekTarget(args.GetPosition(WeekCalendarBody));
                args.Effects = target is null ? DragDropEffects.None : DragDropEffects.Move;
                if (target is { } placement) await RescheduleWeekItemAsync(weekDrag.ItemId, placement.Date, placement.Time);
                return;
            }
            if (_heldWeekDragItemId is not { } itemId || !IsLocalHeldDrag(args)) return;
            args.Handled = true;
            StopHeldWeekPreview();
            var heldTarget = ReadHeldWeekTarget(args.GetPosition(WeekCalendarBody));
            args.Effects = heldTarget is null ? DragDropEffects.None : DragDropEffects.Move;
            if (heldTarget is { } heldPlacement) await PlaceHeldWeekItemAsync(itemId, heldPlacement.Date, heldPlacement.Time);
        }
        catch { /* Drop errors are surfaced by RunAsync and must not crash the UI dispatcher. */ }
    }

    private bool IsLocalHeldDrag(DragEventArgs args) => _heldWeekDragItemId is not null &&
        args.Data.GetDataPresent(HeldWeekDragFormat, autoConvert: false);

    private bool IsLocalWeekCardDrag(DragEventArgs args) => _activeWeekDrag is not null &&
        args.Data.GetDataPresent(WeekCardDragFormat, autoConvert: false);

    private bool IsAnyWeekDrag(DragEventArgs args) => IsLocalHeldDrag(args) || IsLocalWeekCardDrag(args);

    private HeldWeekTarget? ReadHeldWeekTarget(Point pointer)
    {
        if (_busy || _detached || _weekLayout is not { } week || WeekDays.ActualWidth <= 0) return null;
        var daysOrigin = WeekDays.TranslatePoint(new Point(), WeekCalendarBody);
        var dayWidth = WeekDays.ActualWidth / 7;
        var dayIndex = (int)Math.Floor((pointer.X - daysOrigin.X) / dayWidth);
        if (dayIndex < 0 || dayIndex >= week.Days.Count) return null;
        var date = week.Days[dayIndex].Date;
        var left = daysOrigin.X + dayIndex * dayWidth;
        var timeTop = WeekHourTicks.TranslatePoint(new Point(), WeekCalendarBody).Y;
        if (pointer.Y >= daysOrigin.Y && pointer.Y < timeTop)
            return new(date, null, new Rect(left, daysOrigin.Y, dayWidth, timeTop - daysOrigin.Y), BadgeText: "全天");
        if (WeekAllDayDays.IsVisible)
        {
            var allDayTop = WeekAllDayDays.TranslatePoint(new Point(), WeekCalendarBody).Y;
            if (pointer.Y >= allDayTop && pointer.Y < allDayTop + WeekAllDayDays.ActualHeight)
                return new(date, null, new Rect(left, allDayTop, dayWidth, WeekAllDayDays.ActualHeight), BadgeText: "全天");
        }
        if (pointer.Y < timeTop || pointer.Y > timeTop + week.HourMarks[^1].Top ||
            !TimeOnly.TryParseExact(week.HourMarks[0].Label, "HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var start)) return null;

        if (_activeWeekDrag is { IsCutoff: true } cutoffDrag)
        {
            var anchorY = pointer.Y - timeTop + Math.Max(0, cutoffDrag.CardHeight - cutoffDrag.GrabOffsetY);
            var snapped = SnapWeekCutoffTime(start, anchorY);
            var line = timeTop + (snapped - start).TotalMinutes * HourHeight / 60;
            var bandHeight = Math.Min(cutoffDrag.CardHeight, Math.Max(28, line - timeTop));
            return new(date, snapped, new Rect(left, line, dayWidth, 0), bandHeight, IsCutoff: true,
                BadgeText: "截止 " + snapped.ToString("HH:mm", CultureInfo.InvariantCulture));
        }

        var verticalOffset = pointer.Y - timeTop - (_activeWeekDrag?.GrabOffsetY ?? 0);
        var snappedStart = SnapHeldWeekTime(start, verticalOffset);
        if (_activeWeekDrag is { DurationMinutes: { } durationMinutes })
        {
            var (newStart, newEnd) = AcademicWorkflowStore.ComputeRescheduledRange(snappedStart, durationMinutes);
            var line = timeTop + (newStart - start).TotalMinutes * HourHeight / 60;
            var bandHeight = Math.Max(26, (newEnd - newStart).TotalMinutes * HourHeight / 60);
            var badge = $"{newStart.ToString("HH:mm", CultureInfo.InvariantCulture)}–{newEnd.ToString("HH:mm", CultureInfo.InvariantCulture)}";
            return new(date, newStart, new Rect(left, line, dayWidth, 0), bandHeight, BadgeText: badge);
        }

        var defaultLine = timeTop + (snappedStart - start).TotalMinutes * HourHeight / 60;
        return new(date, snappedStart, new Rect(left, defaultLine, dayWidth, 0), 30,
            BadgeText: snappedStart.ToString("HH:mm", CultureInfo.InvariantCulture));
    }

    internal static TimeOnly SnapHeldWeekTime(TimeOnly start, double verticalOffset)
    {
        var minutes = start.Hour * 60 + start.Minute + (int)Math.Round(verticalOffset * 60 / HourHeight /
            WeekTimeStepMinutes, MidpointRounding.AwayFromZero) * WeekTimeStepMinutes;
        return TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(Math.Clamp(minutes, 0, 24 * 60 - WeekTimeStepMinutes)));
    }

    internal static TimeOnly SnapWeekCutoffTime(TimeOnly start, double verticalOffset)
    {
        var rawMinutes = start.Hour * 60 + start.Minute + (int)Math.Round(verticalOffset * 60 / HourHeight /
            WeekTimeStepMinutes, MidpointRounding.AwayFromZero) * WeekTimeStepMinutes;
        var minutes = rawMinutes >= 24 * 60 - 3
            ? 24 * 60 - 1
            : Math.Clamp(rawMinutes, WeekTimeStepMinutes, 24 * 60 - WeekTimeStepMinutes);
        return TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(minutes));
    }

    private double HeldWeekScrollStep()
    {
        var bottomBoundary = _activeWeekDrag is not null
            ? Math.Max(WeekDragScrollMargin * 2, WeekCalendar.ActualHeight - WeekTrashDropZoneHeight)
            : WeekCalendar.ActualHeight;
        if (_heldWeekPointer.Y < WeekDragScrollMargin && WeekCalendar.VerticalOffset > 0) return -24;
        if (_heldWeekPointer.Y > bottomBoundary - WeekDragScrollMargin && _heldWeekPointer.Y < bottomBoundary &&
            WeekCalendar.VerticalOffset < WeekCalendar.ScrollableHeight) return 24;
        return 0;
    }

    private void ScrollHeldWeek()
    {
        var step = HeldWeekScrollStep();
        if ((_heldWeekDragItemId is null && _activeWeekDrag is null) || step == 0)
        {
            _heldWeekScrollTimer?.Stop();
            return;
        }
        WeekCalendar.ScrollToVerticalOffset(WeekCalendar.VerticalOffset + step);
        ShowHeldWeekPreview(ReadHeldWeekTarget(WeekCalendar.TranslatePoint(_heldWeekPointer, WeekCalendarBody)));
    }

    private void ShowHeldWeekPreview(HeldWeekTarget? target)
    {
        if (target is null && _heldWeekPreview is null) return;
        if (_heldWeekPreview is null)
        {
            _heldWeekPreviewLayer = AdornerLayer.GetAdornerLayer(WeekCalendarBody);
            if (_heldWeekPreviewLayer is null) return;
            var frame = TryFindResource("AcademicGoldFrame") as Brush ?? Brushes.DarkGoldenrod;
            _heldWeekPreview = new(WeekCalendarBody, frame);
            _heldWeekPreviewLayer.Add(_heldWeekPreview);
        }
        _heldWeekPreview.SetTarget(target);
    }

    private void StopHeldWeekPreview()
    {
        _heldWeekScrollTimer?.Stop();
        if (_heldWeekPreview is { } adornment) _heldWeekPreviewLayer?.Remove(adornment);
        _heldWeekPreview = null;
        _heldWeekPreviewLayer = null;
    }

    private void WeekTrash_OnDragOver(object sender, DragEventArgs args)
    {
        var allowed = IsLocalWeekCardDrag(args);
        args.Effects = allowed ? DragDropEffects.Move : DragDropEffects.None;
        StopHeldWeekPreview();
        SetWeekTrashHot(allowed);
        args.Handled = true;
    }

    private void WeekTrash_OnDragLeave(object sender, DragEventArgs args) => SetWeekTrashHot(false);

    private async void WeekTrash_OnDrop(object sender, DragEventArgs args)
    {
        try
        {
            SetWeekTrashHot(false);
            args.Handled = true;
            if (_activeWeekDrag is not { } weekDrag || !IsLocalWeekCardDrag(args))
            {
                args.Effects = DragDropEffects.None;
                return;
            }
            args.Effects = DragDropEffects.Move;
            await DeleteWeekItemAsync(weekDrag.ItemId);
        }
        catch { /* Errors are surfaced by DeleteWeekItemAsync and must not crash the UI dispatcher. */ }
    }

    private void ShowWeekTrash()
    {
        if (WeekTrashOverlay is null) return;
        _weekTrashGeneration++;
        SetWeekTrashHot(false, force: true);
        WeekTrashOverlay.Visibility = Visibility.Visible;
        AnimateWeekTrash(WeekTrashOverlay, OpacityProperty, 1, 150);
    }

    private void HideWeekTrash()
    {
        if (WeekTrashOverlay is null) return;
        var generation = ++_weekTrashGeneration;
        SetWeekTrashHot(false, force: true);
        AnimateWeekTrash(WeekTrashOverlay, OpacityProperty, 0, 150, () =>
        {
            if (generation != _weekTrashGeneration) return;
            WeekTrashOverlay.Visibility = Visibility.Collapsed;
        });
    }

    private void SetWeekTrashHot(bool hot, bool force = false)
    {
        if ((_weekTrashHot == hot && !force) || WeekTrashLabel is null) return;
        _weekTrashHot = hot;
        WeekTrashLabel.Text = hot ? "松开即删除" : "拖到这里，删除事项";
        AnimateWeekTrash(WeekTrashScale, ScaleTransform.ScaleXProperty, hot ? 1.15 : 1, 120);
        AnimateWeekTrash(WeekTrashScale, ScaleTransform.ScaleYProperty, hot ? 1.15 : 1, 120);
        AnimateWeekTrash(WeekTrashGlow, OpacityProperty, hot ? 1 : .7, 120);
        AnimateWeekTrash(WeekTrashBloom, OpacityProperty, hot ? .6 : .3, 120);
    }

    private static void AnimateWeekTrash<T>(T target, DependencyProperty property, double to, int milliseconds, Action? completed = null)
        where T : DependencyObject, IAnimatable
    {
        if (target is null)
        {
            completed?.Invoke();
            return;
        }
        if (!SystemParameters.ClientAreaAnimation)
        {
            target.BeginAnimation(property, null);
            target.SetValue(property, to);
            completed?.Invoke();
            return;
        }
        var animation = new DoubleAnimation(to, new Duration(TimeSpan.FromMilliseconds(milliseconds)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        if (completed is not null) animation.Completed += (_, _) => completed();
        target.BeginAnimation(property, animation);
    }

    private void HeldWeekItem_OnClick(object sender, RoutedEventArgs args)
    {
        if (_busy || _detached || _heldWeekDragItemId is not null ||
            sender is not Control { DataContext: AcademicDrawerRow row } control) return;
        OpenWeekDetails(row, control);
    }

    private async void PlaceHeldWeekFromDetails_OnClick(object sender, RoutedEventArgs args)
    {
        if (_busy || _detached || sender is not FrameworkElement { DataContext: AcademicDrawerRow { CanPlaceInWeek: true } row }) return;
        await ShowPlaceHeldWeekDialogAsync(row);
    }

    private async Task ShowPlaceHeldWeekDialogAsync(AcademicDrawerRow row)
    {
        var today = AcademicScheduleClock.BeijingNow(DateTimeOffset.UtcNow).Today;
        var suggested = row.Item.Value.Date ?? (_weekLayout is { } week && !week.Days.Any(column => column.Date == today)
            ? week.Days[0].Date : today);
        var day = new AcademicWheelPicker { IsDate = true, SelectedDate = suggested };
        var time = new AcademicWheelPicker { AllowEndOfDay = true, SelectedTime = row.Item.Value.Time };
        AutomationProperties.SetName(day, "排入周历的日期");
        AutomationProperties.SetName(time, "排入周历的时间");
        var error = new TextBlock { Foreground = Brushes.Maroon, TextWrapping = TextWrapping.Wrap };
        var save = new Button { Content = "加入周历", IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "取消", IsCancel = true };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        actions.Children.Add(save);
        actions.Children.Add(cancel);
        var content = new StackPanel { Margin = new Thickness(18) };
        content.Children.Add(new TextBlock { Text = row.Title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = "日期", Margin = new Thickness(0, 8, 0, 4) });
        content.Children.Add(day);
        content.Children.Add(new TextBlock { Text = "时间（留空为全天）", Margin = new Thickness(0, 8, 0, 4) });
        content.Children.Add(time);
        content.Children.Add(error);
        content.Children.Add(actions);
        var dialog = new Window { Title = "排入周历", Owner = Window.GetWindow(this), Content = content, Width = 370,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        var motion = OwnedWindowMotion.Attach(dialog);
        DateOnly chosenDate = default;
        TimeOnly? chosenTime = null;
        save.Click += (_, _) =>
        {
            if (day.SelectedDate is not { } selected) { error.Text = "请选择排入周历的日期。"; return; }
            chosenDate = selected;
            chosenTime = time.SelectedTime;
            motion.Dismiss(() => dialog.DialogResult = true);
        };
        if (dialog.ShowDialog() != true) return;
        if (_weekDetailsOpen) HideDialog();
        await PlaceHeldWeekItemAsync(row.Item.Id, chosenDate, chosenTime);
    }

    private async Task PlaceHeldWeekItemAsync(string itemId, DateOnly date, TimeOnly? time)
    {
        if (!await RunAsync(() => _source.PlaceHeldItemAsync(itemId, date, time), "事项未能排入周历，请重试。")) return;
        _weekStart = StartOfWeek(date);
        SelectPage(DrawerPage.Agenda, showWeek: true);
    }

    private Task RescheduleWeekItemAsync(string itemId, DateOnly date, TimeOnly? time) =>
        RunAsync(() => _source.RescheduleWeekItemAsync(itemId, date, time), "时间未能调整，请重试。");

    private Task DeleteWeekItemAsync(string itemId) =>
        RunAsync(() => _source.DeleteWeekItemAsync(itemId), "事项未能删除，请重试。");

    private readonly record struct HeldWeekTarget(
        DateOnly Date,
        TimeOnly? Time,
        Rect Bounds,
        double PreviewHeight = 30,
        bool IsCutoff = false,
        string? BadgeText = null);

    private sealed class HeldWeekDropAdorner(UIElement element, Brush frame) : Adorner(element)
    {
        private static readonly Brush SoftHighlight = CreateFrozenBrush(Color.FromArgb(0x28, 0xC8, 0x9B, 0x54));
        private static readonly Brush BadgeBackground = CreateFrozenBrush(Color.FromRgb(0x80, 0x5B, 0x24));
        private static readonly Brush BadgeForeground = CreateFrozenBrush(Color.FromRgb(0xFF, 0xF6, 0xE0));
        private readonly Pen _outline = new(frame, 2);
        private HeldWeekTarget? _target;

        private static SolidColorBrush CreateFrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        internal void SetTarget(HeldWeekTarget? target)
        {
            IsHitTestVisible = false;
            if (_target == target) return;
            _target = target;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawing)
        {
            if (_target is not { } target) return;
            var area = target.Bounds;
            if (target.Time is { } time)
            {
                var height = Math.Max(26, target.PreviewHeight);
                var bandTop = target.IsCutoff ? area.Top - height : area.Top;
                var band = new Rect(area.Left + 2, bandTop, Math.Max(0, area.Width - 4), height);
                drawing.DrawRoundedRectangle(SoftHighlight, null, band, 6, 6);
                drawing.DrawLine(_outline, new Point(area.Left + 2, area.Top), new Point(area.Right - 2, area.Top));
                drawing.DrawEllipse(_outline.Brush, null, new Point(area.Left + 4, area.Top), 3.5, 3.5);
                var labelText = target.BadgeText ?? time.ToString("HH:mm", CultureInfo.InvariantCulture);
                var label = new FormattedText(labelText,
                    CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11,
                    BadgeForeground, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                var badgeY = target.IsCutoff
                    ? Math.Max(bandTop + 3, area.Top - label.Height - 8)
                    : area.Top + 4;
                var badge = new Rect(new Point(area.Left + 6, badgeY), new Size(label.Width + 12, label.Height + 4));
                drawing.DrawRoundedRectangle(BadgeBackground, null, badge, 5, 5);
                drawing.DrawText(label, new Point(badge.Left + 6, badge.Top + 2));
            }
            else
            {
                drawing.DrawRoundedRectangle(SoftHighlight, _outline, area, 7, 7);
                if (!string.IsNullOrEmpty(target.BadgeText))
                {
                    var label = new FormattedText(target.BadgeText,
                        CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11,
                        BadgeForeground, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                    var badge = new Rect(new Point(area.Left + 6, area.Top + 4), new Size(label.Width + 12, label.Height + 4));
                    drawing.DrawRoundedRectangle(BadgeBackground, null, badge, 5, 5);
                    drawing.DrawText(label, new Point(badge.Left + 6, badge.Top + 2));
                }
            }
        }
    }
}
