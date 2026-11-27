using System.Collections.Specialized;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Presentation;

/// <summary>
/// Native WPF vector stacked-bar chart with an optional right-axis Prompt Cache hit-rate line overlay.
/// Renders zero-dependency DPI-sharp bars, axis labels, hover highlight bands, and interactive ToolTips.
/// </summary>
public sealed class ModelUsageTrendChart : FrameworkElement
{
    public static readonly DependencyProperty BucketsProperty = DependencyProperty.Register(
        nameof(Buckets), typeof(IReadOnlyList<ModelUsageChartBucket>), typeof(ModelUsageTrendChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnDataChanged));

    public static readonly DependencyProperty IsCallsModeProperty = DependencyProperty.Register(
        nameof(IsCallsMode), typeof(bool), typeof(ModelUsageTrendChart),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnDataChanged));

    private static readonly SolidColorBrush UncachedBrush = Freeze(Color.FromRgb(0x6A, 0x00, 0x5E));
    private static readonly SolidColorBrush CachedBrush = Freeze(Color.FromRgb(0x48, 0xA3, 0x7D));
    private static readonly SolidColorBrush OutputBrush = Freeze(Color.FromRgb(0xD8, 0x96, 0x3B));
    private static readonly SolidColorBrush FailedBrush = Freeze(Color.FromRgb(0xC4, 0x45, 0x4D));
    private static readonly SolidColorBrush CacheLineBrush = Freeze(Color.FromRgb(0xA8, 0x83, 0x4A));
    private static readonly SolidColorBrush GridLineBrush = Freeze(Color.FromRgb(0xE8, 0xE2, 0xEC));
    private static readonly SolidColorBrush AxisTextBrush = Freeze(Color.FromRgb(0x83, 0x79, 0x88));
    private static readonly SolidColorBrush LabelTextBrush = Freeze(Color.FromRgb(0x5E, 0x54, 0x64));
    private static readonly SolidColorBrush HoverBandBrush = Freeze(Color.FromArgb(0x14, 0x6A, 0x00, 0x5E));
    private static readonly Pen SolidGridPen = FreezePen(GridLineBrush, 1.0, dashed: false);
    private static readonly Pen DashedGridPen = FreezePen(GridLineBrush, 1.0, dashed: true);
    private static readonly Pen CacheLinePen = FreezePen(CacheLineBrush, 2.0, dashed: false);
    private static readonly Typeface UiTypeface = new(new FontFamily("Segoe UI, Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private readonly List<BarHitRegion> _hitRegions = [];
    private int _hoveredIndex = -1;

    private readonly record struct BarHitRegion(Rect Bounds, ModelUsageChartBucket Bucket);

    public IReadOnlyList<ModelUsageChartBucket>? Buckets
    {
        get => (IReadOnlyList<ModelUsageChartBucket>?)GetValue(BucketsProperty);
        set => SetValue(BucketsProperty, value);
    }

    public bool IsCallsMode
    {
        get => (bool)GetValue(IsCallsModeProperty);
        set => SetValue(IsCallsModeProperty, value);
    }

    public ModelUsageTrendChart()
    {
        ToolTipService.SetInitialShowDelay(this, 80);
        ToolTipService.SetShowDuration(this, 15000);
        ToolTipService.SetBetweenShowDelay(this, 0);
    }

    private static void OnDataChanged(DependencyObject owner, DependencyPropertyChangedEventArgs args)
    {
        var chart = (ModelUsageTrendChart)owner;
        if (args.Property == BucketsProperty)
        {
            if (args.OldValue is INotifyCollectionChanged oldCollection)
                oldCollection.CollectionChanged -= chart.OnBucketsCollectionChanged;
            if (args.NewValue is INotifyCollectionChanged newCollection)
                newCollection.CollectionChanged += chart.OnBucketsCollectionChanged;
        }
        chart._hoveredIndex = -1;
        chart.ToolTip = null;
        chart.InvalidateVisual();
    }

    private void OnBucketsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        _hoveredIndex = -1;
        ToolTip = null;
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var pos = e.GetPosition(this);
        var found = -1;
        for (var i = 0; i < _hitRegions.Count; i++)
        {
            if (_hitRegions[i].Bounds.Contains(pos))
            {
                found = i;
                break;
            }
        }
        if (found != _hoveredIndex)
        {
            _hoveredIndex = found;
            ToolTip = found >= 0 ? _hitRegions[found].Bucket.TooltipText : null;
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

    protected override void OnRender(DrawingContext dc)
    {
        _hitRegions.Clear();
        if (ActualWidth <= 40 || ActualHeight <= 40) return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        // Transparent hit-test surface so mouse hover works anywhere across the chart.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));

        var buckets = Buckets;
        if (buckets is null || buckets.Count == 0)
        {
            var emptyText = CreateText("当前时间范围内暂无调用记录", 12, AxisTextBrush, dpi);
            dc.DrawText(emptyText, new Point((ActualWidth - emptyText.Width) / 2, (ActualHeight - emptyText.Height) / 2));
            return;
        }

        var showCacheLine = !IsCallsMode && buckets.Any(b => b.CacheHitRatePercent.HasValue);
        const double padL = 52;
        var padR = showCacheLine ? 44d : 16d;
        const double padT = 16;
        const double padB = 26;
        var plotW = Math.Max(10, ActualWidth - padL - padR);
        var plotH = Math.Max(10, ActualHeight - padT - padB);

        var maxVal = 0d;
        foreach (var b in buckets)
        {
            var v = IsCallsMode ? b.Calls : (double)b.TotalTokens;
            if (v > maxVal) maxVal = v;
        }
        if (maxVal <= 0) maxVal = 1;
        maxVal *= 1.15;

        // Left Y-axis & gridlines (4 ticks)
        for (var i = 0; i <= 3; i++)
        {
            var frac = i / 3.0;
            var y = padT + plotH * (1 - frac);
            var pen = i == 0 ? SolidGridPen : DashedGridPen;
            dc.DrawLine(pen, new Point(padL, y), new Point(ActualWidth - padR, y));

            var tickVal = maxVal * frac;
            var label = IsCallsMode ? $"{Math.Round(tickVal):N0}次" : MainWindowViewModel.FormatCompactTokens((long)Math.Round(tickVal));
            var ft = CreateText(label, 10.5, AxisTextBrush, dpi);
            dc.DrawText(ft, new Point(padL - ft.Width - 8, y - ft.Height / 2));
        }

        // Right Y-axis (cache hit rate 0%..100% or scaled cleanly to max observed rate)
        var cacheMaxPct = 100d;
        if (showCacheLine)
        {
            var maxObservedRate = buckets.Where(b => b.CacheHitRatePercent.HasValue).Max(b => b.CacheHitRatePercent!.Value);
            cacheMaxPct = maxObservedRate <= 50 ? 50d : 100d;
            for (var i = 0; i <= 2; i++)
            {
                var pct = cacheMaxPct * i / 2.0;
                var y = padT + plotH * (1 - i / 2.0);
                var ft = CreateText($"{pct:0}%", 10, CacheLineBrush, dpi);
                dc.DrawText(ft, new Point(ActualWidth - padR + 8, y - ft.Height / 2));
            }
        }

        var count = buckets.Count;
        var step = plotW / count;
        var barW = Math.Clamp(step * 0.50, 6, 42);
        var labelStride = Math.Max(1, (int)Math.Ceiling(count / Math.Max(1, Math.Floor(plotW / 54))));

        var linePoints = new List<Point>();

        for (var i = 0; i < count; i++)
        {
            var b = buckets[i];
            var slotLeft = padL + step * i;
            var cx = slotLeft + step / 2;
            var barX = cx - barW / 2;

            var hitRect = new Rect(slotLeft + 2, padT, Math.Max(2, step - 4), plotH + padB);
            _hitRegions.Add(new BarHitRegion(hitRect, b));

            if (i == _hoveredIndex)
                dc.DrawRoundedRectangle(HoverBandBrush, null, new Rect(slotLeft + 2, padT, Math.Max(2, step - 4), plotH), 6, 6);

            if (IsCallsMode)
            {
                var failed = b.FailedCalls + b.CancelledCalls;
                var ok = Math.Max(0, b.Calls - failed);
                var okH = (ok / maxVal) * plotH;
                var failH = (failed / maxVal) * plotH;
                var yOk = padT + plotH - okH;
                if (okH > 0)
                    dc.DrawRoundedRectangle(UncachedBrush, null, new Rect(barX, yOk, barW, okH), 3, 3);
                if (failed > 0)
                {
                    var h = Math.Max(3, failH);
                    dc.DrawRoundedRectangle(FailedBrush, null, new Rect(barX, Math.Max(padT, yOk - h), barW, h), 2, 2);
                }
            }
            else if (b.TotalTokens > 0)
            {
                var hU = (b.UncachedInputTokens / maxVal) * plotH;
                var hC = (b.CachedInputTokens / maxVal) * plotH;
                var hO = (b.OutputTokens / maxVal) * plotH;
                var yU = padT + plotH - hU;
                var yC = yU - hC;
                var outH = b.OutputTokens > 0 ? Math.Max(2.5, hO) : 0;
                var yO = Math.Max(padT, yC - outH);

                if (hU > 0) dc.DrawRoundedRectangle(UncachedBrush, null, new Rect(barX, yU, barW, hU), 2.5, 2.5);
                if (hC > 0) dc.DrawRectangle(CachedBrush, null, new Rect(barX, yC, barW, hC));
                if (outH > 0) dc.DrawRoundedRectangle(OutputBrush, null, new Rect(barX, yO, barW, outH), 2, 2);
            }

            // Subtle incident dot at top of column when there were failures/cancellations
            if (b.FailedCalls > 0)
                dc.DrawEllipse(FailedBrush, null, new Point(cx, padT + 4), 2.8, 2.8);

            if (showCacheLine && b.CacheHitRatePercent is { } rate)
            {
                var clamped = Math.Clamp(rate, 0, cacheMaxPct);
                var ly = padT + plotH * (1 - clamped / cacheMaxPct);
                linePoints.Add(new Point(cx, ly));
            }

            if (i % labelStride == 0 || i == count - 1)
            {
                var xLabel = CreateText(b.Label, 10.5, LabelTextBrush, dpi);
                dc.DrawText(xLabel, new Point(cx - xLabel.Width / 2, padT + plotH + 7));
            }
        }

        // Overlay cache hit-rate polyline
        if (showCacheLine && linePoints.Count >= 1)
        {
            if (linePoints.Count >= 2)
            {
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    ctx.BeginFigure(linePoints[0], isFilled: false, isClosed: false);
                    ctx.PolyLineTo(linePoints.Skip(1).ToList(), isStroked: true, isSmoothJoin: true);
                }
                geo.Freeze();
                dc.DrawGeometry(null, CacheLinePen, geo);
            }
            foreach (var pt in linePoints)
                dc.DrawEllipse(Brushes.White, CacheLinePen, pt, 3.2, 3.2);
        }
    }

    private static FormattedText CreateText(string text, double size, Brush brush, double dpi) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, UiTypeface, size, brush, dpi);

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen FreezePen(Brush brush, double thickness, bool dashed)
    {
        var pen = new Pen(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        if (dashed) pen.DashStyle = new DashStyle([3, 3], 0);
        pen.Freeze();
        return pen;
    }
}
