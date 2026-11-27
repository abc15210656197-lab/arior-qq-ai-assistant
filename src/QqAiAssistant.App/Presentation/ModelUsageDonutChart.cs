using System.Collections.Specialized;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

/// <summary>
/// Native WPF vector donut chart displaying proportional model token consumption across feature categories,
/// with center headline readout and interactive slice hover tooltips.
/// </summary>
public sealed class ModelUsageDonutChart : FrameworkElement
{
    public static readonly DependencyProperty SlicesProperty = DependencyProperty.Register(
        nameof(Slices), typeof(IReadOnlyList<ModelUsageCategoryRow>), typeof(ModelUsageDonutChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSlicesChanged));

    private static readonly SolidColorBrush TrackBrush = Freeze(Color.FromRgb(0xEA, 0xE6, 0xEC));
    private static readonly SolidColorBrush InkBrush = Freeze(Color.FromRgb(0x20, 0x1A, 0x22));
    private static readonly SolidColorBrush MutedBrush = Freeze(Color.FromRgb(0x7A, 0x70, 0x7F));
    private static readonly Typeface SemiBoldTypeface = new(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface NormalTypeface = new(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private readonly List<SliceArc> _arcs = [];
    private int _hoveredIndex = -1;

    private readonly record struct SliceArc(double StartDeg, double EndDeg, ModelUsageCategoryRow Row);

    public IReadOnlyList<ModelUsageCategoryRow>? Slices
    {
        get => (IReadOnlyList<ModelUsageCategoryRow>?)GetValue(SlicesProperty);
        set => SetValue(SlicesProperty, value);
    }

    public ModelUsageDonutChart()
    {
        ToolTipService.SetInitialShowDelay(this, 80);
        ToolTipService.SetShowDuration(this, 12000);
        ToolTipService.SetBetweenShowDelay(this, 0);
    }

    private static void OnSlicesChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args)
    {
        var chart = (ModelUsageDonutChart)owner;
        if (args.OldValue is INotifyCollectionChanged oldCollection)
            oldCollection.CollectionChanged -= chart.OnSlicesCollectionChanged;
        if (args.NewValue is INotifyCollectionChanged newCollection)
            newCollection.CollectionChanged += chart.OnSlicesCollectionChanged;
        chart._hoveredIndex = -1;
        chart.ToolTip = null;
        chart.InvalidateVisual();
    }

    private void OnSlicesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        _hoveredIndex = -1;
        ToolTip = null;
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pos = e.GetPosition(this);
        var found = HitTestSlice(pos);
        if (found != _hoveredIndex)
        {
            _hoveredIndex = found;
            ToolTip = found >= 0 ? _arcs[found].Row.TooltipText : null;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoveredIndex >= 0)
        {
            _hoveredIndex = -1;
            ToolTip = null;
            InvalidateVisual();
        }
    }

    private int HitTestSlice(Point p)
    {
        if (_arcs.Count == 0 || ActualWidth <= 0 || ActualHeight <= 0) return -1;
        var cx = ActualWidth / 2;
        var cy = ActualHeight / 2;
        var radius = Math.Min(ActualWidth, ActualHeight) / 2 - 12;
        var dx = p.X - cx;
        var dy = p.Y - cy;
        var dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < radius - 16 || dist > radius + 14) return -1;

        // Angle in degrees clockwise from 12 o'clock (-90 deg)
        var deg = (Math.Atan2(dy, dx) * 180.0 / Math.PI) + 90.0;
        if (deg < 0) deg += 360.0;
        for (var i = 0; i < _arcs.Count; i++)
        {
            if (deg >= _arcs[i].StartDeg && deg <= _arcs[i].EndDeg)
                return i;
        }
        return -1;
    }

    protected override void OnRender(DrawingContext dc)
    {
        _arcs.Clear();
        if (ActualWidth <= 24 || ActualHeight <= 24) return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));

        var cx = ActualWidth / 2;
        var cy = ActualHeight / 2;
        var radius = Math.Max(16, Math.Min(ActualWidth, ActualHeight) / 2 - 12);
        const double strokeWidth = 17;

        var trackPen = new Pen(TrackBrush, strokeWidth);
        trackPen.Freeze();
        dc.DrawEllipse(null, trackPen, new Point(cx, cy), radius, radius);

        var slices = Slices;
        if (slices is null || slices.Count == 0 || slices.All(s => s.Tokens <= 0))
        {
            var dash = CreateText("—", 18, SemiBoldTypeface, MutedBrush, dpi);
            dc.DrawText(dash, new Point(cx - dash.Width / 2, cy - dash.Height / 2));
            return;
        }

        var total = slices.Sum(s => Math.Max(0, s.Tokens));
        if (total <= 0) return;

        var nonZeroCount = slices.Count(s => s.Tokens > 0);
        var gapDeg = nonZeroCount > 1 ? 1.8 : 0.0;
        var cursorDeg = 0.0;

        for (var i = 0; i < slices.Count; i++)
        {
            var slice = slices[i];
            if (slice.Tokens <= 0) continue;

            var sweep = slice.Tokens / (double)total * 360.0;
            var startDeg = cursorDeg;
            var endDeg = cursorDeg + sweep;
            cursorDeg = endDeg;

            var drawSweep = Math.Max(0.8, sweep - gapDeg);
            var arcIndex = _arcs.Count;
            _arcs.Add(new SliceArc(startDeg, endDeg, slice));

            var color = (Color)ColorConverter.ConvertFromString(slice.AccentColor);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            var thickness = arcIndex == _hoveredIndex ? strokeWidth + 3.0 : strokeWidth;
            var pen = new Pen(brush, thickness) { StartLineCap = PenLineCap.Flat, EndLineCap = PenLineCap.Flat };
            pen.Freeze();

            if (drawSweep >= 359.5)
            {
                dc.DrawEllipse(null, pen, new Point(cx, cy), radius, radius);
            }
            else
            {
                var geo = CreateArcGeometry(cx, cy, radius, startDeg, startDeg + drawSweep);
                dc.DrawGeometry(null, pen, geo);
            }
        }

        // Center readout: show hovered slice or top #1 slice
        var featured = _hoveredIndex >= 0 && _hoveredIndex < _arcs.Count ? _arcs[_hoveredIndex].Row : _arcs[0].Row;
        var headline = CreateText(featured.SharePercent.ToString("0.0", CultureInfo.InvariantCulture) + "%", 18, SemiBoldTypeface, InkBrush, dpi);
        var caption = CreateText(_hoveredIndex >= 0 ? ShortLabel(featured.Name) : "第一消耗项", 10.5, NormalTypeface, MutedBrush, dpi);
        dc.DrawText(headline, new Point(cx - headline.Width / 2, cy - headline.Height + 3));
        dc.DrawText(caption, new Point(cx - caption.Width / 2, cy + 4));
    }

    private static string ShortLabel(string name) => name.Length <= 6 ? name : name[..6] + "…";

    private static StreamGeometry CreateArcGeometry(double cx, double cy, double r, double startDeg, double endDeg)
    {
        var startRad = (startDeg - 90.0) * Math.PI / 180.0;
        var endRad = (endDeg - 90.0) * Math.PI / 180.0;
        var p0 = new Point(cx + r * Math.Cos(startRad), cy + r * Math.Sin(startRad));
        var p1 = new Point(cx + r * Math.Cos(endRad), cy + r * Math.Sin(endRad));
        var isLargeArc = (endDeg - startDeg) > 180.0;

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(p0, isFilled: false, isClosed: false);
            ctx.ArcTo(p1, new Size(r, r), 0, isLargeArc, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: false);
        }
        geo.Freeze();
        return geo;
    }

    private static FormattedText CreateText(string text, double size, Typeface typeface, Brush brush, double dpi) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, size, brush, dpi);

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
