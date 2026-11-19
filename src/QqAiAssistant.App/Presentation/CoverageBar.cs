using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

/// <summary>A drawn coverage bar: one block per run, a tooltip per block, and a click that hands the block to <see cref="Command"/>.</summary>
public sealed class CoverageBar : FrameworkElement
{
    private static readonly Pen FocusPen = CreateFocusPen();
    private int _focused = -1;
    private int _hovered = -1;
    private bool _hasLoading;
    private readonly ToolTip _toolTip = new() { Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse };

    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.Register(nameof(Segments),
        typeof(IReadOnlyList<CoverageBarSegment>), typeof(CoverageBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, (owner, _) => ((CoverageBar)owner).OnSegmentsChanged()));
    public static readonly DependencyProperty CommandProperty = DependencyProperty.Register(nameof(Command), typeof(ICommand), typeof(CoverageBar));

    public CoverageBar()
    {
        Height = 14;
        Focusable = true;
        Cursor = Cursors.Hand;
        ToolTip = _toolTip;
        ToolTipService.SetInitialShowDelay(this, 250);
        _toolTip.Opened += (_, _) => _toolTip.Content = Describe(_hovered);
        // The shared loading shimmer runs only while a loading block is actually on screen: a bar on a hidden page,
        // or one removed from the tree, stops counting.
        IsVisibleChanged += (_, _) => ReportLoading();
        Unloaded += (_, _) => ReportLoading();
    }

    /// <summary>True while this bar has a loading block and is visible.</summary>
    internal bool ShowsLoading => _hasLoading && IsVisible;

    private void ReportLoading() => CoverageTimelinePalette.SetLoadingShown(this, ShowsLoading);

    public IReadOnlyList<CoverageBarSegment>? Segments
    {
        get => (IReadOnlyList<CoverageBarSegment>?)GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public ICommand? Command { get => (ICommand?)GetValue(CommandProperty); set => SetValue(CommandProperty, value); }

    internal Rect BlockBounds(int index)
    {
        if (Segments is not { Count: > 0 } segments || index < 0 || index >= segments.Count || ActualWidth <= 0) return Rect.Empty;
        var start = segments[0].StartUtc.UtcTicks;
        var span = Math.Max(1, segments[^1].EndUtc.UtcTicks - start);
        var left = ActualWidth * (segments[index].StartUtc.UtcTicks - start) / span;
        var right = ActualWidth * (segments[index].EndUtc.UtcTicks - start) / span;
        // A one-pixel seam separates neighbouring runs; a sliver stays at least one pixel wide.
        if (index > 0) left += .5;
        if (index < segments.Count - 1) right -= .5;
        return new Rect(left, 0, Math.Max(1, right - left), ActualHeight);
    }

    internal int HitIndex(Point point)
    {
        if (Segments is not { Count: > 0 } segments) return -1;
        for (var index = 0; index < segments.Count; index++)
        {
            var bounds = BlockBounds(index);
            if (point.X >= bounds.Left - .5 && point.X <= bounds.Right + .5) return index;
        }
        return -1;
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (Segments is not { Count: > 0 } segments) return;
        for (var index = 0; index < segments.Count; index++)
        {
            var bounds = BlockBounds(index);
            drawing.DrawRoundedRectangle(CoverageTimelinePalette.For(segments[index].State), null, bounds, 2, 2);
        }
        if (IsKeyboardFocused && _focused >= 0 && _focused < segments.Count)
        {
            var bounds = BlockBounds(_focused);
            bounds.Inflate(1, 1);
            drawing.DrawRoundedRectangle(null, FocusPen, bounds, 3, 3);
        }
    }

    protected override void OnMouseMove(MouseEventArgs args)
    {
        base.OnMouseMove(args);
        var index = HitIndex(args.GetPosition(this));
        if (index == _hovered) return;
        _hovered = index;
        _toolTip.Content = Describe(index);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs args)
    {
        base.OnMouseLeftButtonUp(args);
        var index = HitIndex(args.GetPosition(this));
        if (index < 0) return;
        _focused = index;
        Invoke(index);
        args.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs args)
    {
        base.OnKeyDown(args);
        if (Segments is not { Count: > 0 } segments) return;
        switch (args.Key)
        {
            case Key.Left: _focused = Math.Max(0, (_focused < 0 ? 0 : _focused) - 1); break;
            case Key.Right: _focused = Math.Min(segments.Count - 1, _focused + 1); break;
            case Key.Enter or Key.Space: if (_focused >= 0) Invoke(_focused); break;
            default: return;
        }
        args.Handled = true;
        AutomationProperties.SetName(this, Describe(Math.Max(0, _focused)));
        InvalidateVisual();
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs args)
    {
        base.OnGotKeyboardFocus(args);
        if (_focused < 0 && Segments is { Count: > 0 }) _focused = 0;
        InvalidateVisual();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs args)
    {
        base.OnLostKeyboardFocus(args);
        InvalidateVisual();
    }

    private void OnSegmentsChanged()
    {
        var count = Segments?.Count ?? 0;
        if (_focused >= count) _focused = count - 1;
        _hovered = -1;
        AutomationProperties.SetName(this, count == 0 ? "收录状态" :
            string.Join("；", Segments!.Select(item => $"{Local(item.StartUtc)} 至 {Local(item.EndUtc)} {item.Label}")));
        if (_toolTip.IsOpen) _toolTip.Content = Describe(_hovered);
        _hasLoading = Segments?.Any(item => item.State == CoverageTimelineState.Loading) == true;
        ReportLoading();
    }

    private void Invoke(int index)
    {
        if (Segments is not { } segments || index < 0 || index >= segments.Count) return;
        var segment = segments[index];
        if (Command?.CanExecute(segment) == true) Command.Execute(segment);
    }

    private string Describe(int index)
    {
        if (Segments is not { } segments || index < 0 || index >= segments.Count) return "点击色块查看这段的详情";
        var segment = segments[index];
        return $"{Local(segment.StartUtc)} — {Local(segment.EndUtc)} · {segment.Label}\n{segment.Detail}";
    }

    private static string Local(DateTimeOffset at) =>
        TimeZoneInfo.ConvertTime(at, TimeZoneInfo.Local).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static Pen CreateFocusPen()
    {
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(0x6A, 0x00, 0x5E)), 1.5);
        pen.Freeze();
        return pen;
    }
}
