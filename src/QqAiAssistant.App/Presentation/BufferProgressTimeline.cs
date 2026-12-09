using System.Windows;
using System.Windows.Media;

namespace QqAiAssistant.App.Presentation;

/// <summary>
/// Renders the thin buffer window timeline: full bar = First -> Latest, shaded segment = Cooldown,
/// vertical tick = Now, and circular dot with card-surface halo = Expected pack time.
/// </summary>
internal sealed class BufferProgressTimeline : FrameworkElement
{
    public static readonly DependencyProperty CooldownFractionProperty = DependencyProperty.Register(
        nameof(CooldownFraction), typeof(double), typeof(BufferProgressTimeline),
        new FrameworkPropertyMetadata(0.5, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty NowFractionProperty = DependencyProperty.Register(
        nameof(NowFraction), typeof(double), typeof(BufferProgressTimeline),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ExpectedFractionProperty = DependencyProperty.Register(
        nameof(ExpectedFraction), typeof(double), typeof(BufferProgressTimeline),
        new FrameworkPropertyMetadata(0.5, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush), typeof(Brush), typeof(BufferProgressTimeline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CooldownBrushProperty = DependencyProperty.Register(
        nameof(CooldownBrush), typeof(Brush), typeof(BufferProgressTimeline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty NowBrushProperty = DependencyProperty.Register(
        nameof(NowBrush), typeof(Brush), typeof(BufferProgressTimeline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ExpectedBrushProperty = DependencyProperty.Register(
        nameof(ExpectedBrush), typeof(Brush), typeof(BufferProgressTimeline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CardSurfaceBrushProperty = DependencyProperty.Register(
        nameof(CardSurfaceBrush), typeof(Brush), typeof(BufferProgressTimeline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BackdropBrushProperty = DependencyProperty.Register(
        nameof(BackdropBrush), typeof(Brush), typeof(BufferProgressTimeline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public double CooldownFraction
    {
        get => (double)GetValue(CooldownFractionProperty);
        set => SetValue(CooldownFractionProperty, value);
    }

    public double NowFraction
    {
        get => (double)GetValue(NowFractionProperty);
        set => SetValue(NowFractionProperty, value);
    }

    public double ExpectedFraction
    {
        get => (double)GetValue(ExpectedFractionProperty);
        set => SetValue(ExpectedFractionProperty, value);
    }

    public Brush? TrackBrush
    {
        get => (Brush?)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public Brush? CooldownBrush
    {
        get => (Brush?)GetValue(CooldownBrushProperty);
        set => SetValue(CooldownBrushProperty, value);
    }

    public Brush? NowBrush
    {
        get => (Brush?)GetValue(NowBrushProperty);
        set => SetValue(NowBrushProperty, value);
    }

    public Brush? ExpectedBrush
    {
        get => (Brush?)GetValue(ExpectedBrushProperty);
        set => SetValue(ExpectedBrushProperty, value);
    }

    public Brush? CardSurfaceBrush
    {
        get => (Brush?)GetValue(CardSurfaceBrushProperty);
        set => SetValue(CardSurfaceBrushProperty, value);
    }

    public Brush? BackdropBrush
    {
        get => (Brush?)GetValue(BackdropBrushProperty);
        set => SetValue(BackdropBrushProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 0.0 : availableSize.Width;
        var height = double.IsInfinity(availableSize.Height) ? 14.0 : Math.Max(14.0, availableSize.Height);
        return new Size(width, height);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = RenderSize.Width;
        var height = RenderSize.Height;
        if (width < 2 || height < 2) return;

        const double trackHeight = 6.0;
        const double trackRadius = 3.0;
        var trackY = Math.Round((height - trackHeight) / 2.0);
        var centerY = trackY + trackHeight / 2.0;

        var trackRect = new Rect(0, trackY, width, trackHeight);
        var trackGeometry = new RectangleGeometry(trackRect, trackRadius, trackRadius);
        dc.DrawGeometry(TrackBrush, null, trackGeometry);

        var coolWidth = Clamp01(CooldownFraction) * width;
        if (coolWidth > 0.5 && CooldownBrush is { } cooldownBrush)
        {
            dc.PushClip(trackGeometry);
            dc.DrawRectangle(cooldownBrush, null, new Rect(0, trackY, coolWidth, trackHeight));
            dc.Pop();
        }

        const double nowWidth = 2.0;
        const double nowHeight = 12.0;
        var nowX = Math.Clamp(Clamp01(NowFraction) * width, 1.0, Math.Max(1.0, width - 1.0));
        if (NowBrush is { } nowBrush)
        {
            dc.DrawRoundedRectangle(nowBrush, null,
                new Rect(nowX - nowWidth / 2.0, centerY - nowHeight / 2.0, nowWidth, nowHeight), 1.0, 1.0);
        }

        const double dotRadius = 5.0;
        const double haloThickness = 1.5;
        var edgeInset = dotRadius + haloThickness / 2.0;
        var dotX = Math.Clamp(Clamp01(ExpectedFraction) * width, edgeInset, Math.Max(edgeInset, width - edgeInset));
        if (ExpectedBrush is { } expectedBrush)
        {
            var haloPen = CreateHaloPen(haloThickness);
            dc.DrawEllipse(expectedBrush, haloPen, new Point(dotX, centerY), dotRadius, dotRadius);
        }
    }

    private Pen? CreateHaloPen(double thickness)
    {
        if (CardSurfaceBrush is not SolidColorBrush cardSolid) return null;
        if (cardSolid.Color.A == 255)
        {
            var opaque = new Pen(cardSolid, thickness);
            opaque.Freeze();
            return opaque;
        }
        var backdrop = (BackdropBrush as SolidColorBrush)?.Color ?? Color.FromRgb(0x6A, 0x00, 0x5E);
        var alpha = cardSolid.Color.A / 255.0;
        var r = (byte)Math.Round(cardSolid.Color.R * alpha + backdrop.R * (1.0 - alpha));
        var g = (byte)Math.Round(cardSolid.Color.G * alpha + backdrop.G * (1.0 - alpha));
        var b = (byte)Math.Round(cardSolid.Color.B * alpha + backdrop.B * (1.0 - alpha));
        var haloBrush = new SolidColorBrush(Color.FromRgb(r, g, b));
        haloBrush.Freeze();
        var pen = new Pen(haloBrush, thickness);
        pen.Freeze();
        return pen;
    }

    private static double Clamp01(double value) =>
        double.IsNaN(value) || double.IsInfinity(value) ? 0.0 : Math.Clamp(value, 0.0, 1.0);
}
