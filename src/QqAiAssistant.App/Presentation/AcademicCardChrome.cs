using System.Collections;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace QqAiAssistant.App.Presentation;

internal enum AcademicCardTone
{
    Official,
    Community,
    Neutral,
    Archive,
    LedgerSuccess,
    LedgerAssisted,
    LedgerFailed,
    LedgerProcessing,
    HistoryGray
}

internal sealed class AcademicAttachmentClickEventArgs(RoutedEvent routedEvent, object source, AcademicCardAttachment attachment)
    : RoutedEventArgs(routedEvent, source)
{
    internal AcademicCardAttachment Attachment { get; } = attachment;
}

/// <summary>
/// Clips its child cleanly to a rounded rectangle matching CSS overflow:hidden + border-radius,
/// preventing inner vector fills from poking past the card's rounded corners.
/// </summary>
internal sealed class AcademicRoundedClipHost : Decorator
{
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.Register(
        nameof(Radius), typeof(double), typeof(AcademicRoundedClipHost),
        new FrameworkPropertyMetadata(11.0, (d, _) => ((AcademicRoundedClipHost)d).UpdateClip()));

    public AcademicRoundedClipHost()
    {
        SizeChanged += (_, _) => UpdateClip();
    }

    public double Radius
    {
        get => (double)GetValue(RadiusProperty);
        set => SetValue(RadiusProperty, value);
    }

    private void UpdateClip()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            Clip = null;
            return;
        }
        var clip = new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight), Radius, Radius);
        clip.Freeze();
        Clip = clip;
    }
}

/// <summary>
/// Card shell background implementing Scheme A's unified warm cream-beige (#F6ECDC) upper-left surface
/// with a chord-offset true-circle left halo differentiating Official (amber-gold) vs Community (toasted malt):
/// horizontal gradient span D = 110 px stays constant on every card, while the circle center shifts left
/// (x_c &lt;= 0) when H/2 &gt; L = 68 px so top/bottom boundary lightness stays constrained at any height.
/// </summary>
internal sealed class AcademicCardHaloSurface : Border
{
    internal const double DefaultHorizontalSpan = 110.0;
    internal const double DefaultVerticalBound = 68.0;

    private static readonly (Color Core, Color Mid1, Color Mid2, Color Outer) OfficialPalette = (
        Color.FromRgb(0xB7, 0x83, 0x3A),
        Color.FromRgb(0xD0, 0xA6, 0x66),
        Color.FromRgb(0xE7, 0xCE, 0xA1),
        Color.FromRgb(0xF6, 0xEC, 0xDC));

    private static readonly (Color Core, Color Mid1, Color Mid2, Color Outer) CommunityPalette = (
        Color.FromRgb(0xCF, 0xB1, 0x7B),
        Color.FromRgb(0xDF, 0xC8, 0x9C),
        Color.FromRgb(0xED, 0xE0, 0xC3),
        Color.FromRgb(0xF6, 0xEC, 0xDC));

    private static readonly (Color Core, Color Mid1, Color Mid2, Color Outer) NeutralPalette = (
        Color.FromRgb(0xD8, 0xCE, 0xBC),
        Color.FromRgb(0xE6, 0xDE, 0xD0),
        Color.FromRgb(0xEF, 0xEA, 0xE0),
        Color.FromRgb(0xF6, 0xF1, 0xE6));

    private static readonly (Color Core, Color Mid1, Color Mid2, Color Outer) ArchivePalette = (
        Color.FromRgb(0xDC, 0xD6, 0xCA),
        Color.FromRgb(0xE8, 0xE3, 0xD9),
        Color.FromRgb(0xF0, 0xEC, 0xE4),
        Color.FromRgb(0xF5, 0xF2, 0xEB));

    private static readonly (Color Core, Color Mid1, Color Mid2, Color Outer) HistoryGrayPalette = (
        Color.FromRgb(0xAB, 0xAB, 0xAA),
        Color.FromRgb(0xC6, 0xC6, 0xC4),
        Color.FromRgb(0xE0, 0xE0, 0xDC),
        Color.FromRgb(0xF6, 0xEC, 0xDC));

    private static readonly (Color Core, Color Mid1, Color Mid2, Color Outer) LedgerSuccessPalette = (
        Color.FromRgb(0x7B, 0xC0, 0x90),
        Color.FromRgb(0xA8, 0xD8, 0xB5),
        Color.FromRgb(0xD5, 0xEC, 0xDB),
        Color.FromRgb(0xFF, 0xFC, 0xF6));

    private static readonly (Color Core, Color Mid1, Color Mid2, Color Outer) LedgerAssistedPalette = (
        Color.FromRgb(0xE5, 0xA4, 0x54),
        Color.FromRgb(0xF0, 0xC2, 0x84),
        Color.FromRgb(0xF8, 0xDF, 0xBA),
        Color.FromRgb(0xFF, 0xFC, 0xF6));

    private static readonly (Color Core, Color Mid1, Color Mid2, Color Outer) LedgerFailedPalette = (
        Color.FromRgb(0xDF, 0x88, 0x82),
        Color.FromRgb(0xEC, 0xB0, 0xAB),
        Color.FromRgb(0xF7, 0xD7, 0xD3),
        Color.FromRgb(0xFF, 0xFC, 0xF6));

    private static readonly (Color Core, Color Mid1, Color Mid2, Color Outer) LedgerProcessingPalette = (
        Color.FromRgb(0x6B, 0xA3, 0xE6),
        Color.FromRgb(0x9B, 0xC2, 0xF0),
        Color.FromRgb(0xCF, 0xE3, 0xFA),
        Color.FromArgb(0x00, 0xFF, 0xFC, 0xF6));

    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone), typeof(AcademicCardTone), typeof(AcademicCardHaloSurface),
        new FrameworkPropertyMetadata(AcademicCardTone.Community, OnToneChanged));

    private double _renderedHeight = -1;
    private AcademicCardTone _renderedTone = (AcademicCardTone)(-1);
    private RadialGradientBrush? _breathingBrush;

    public AcademicCardHaloSurface()
    {
        SizeChanged += (_, _) => UpdateHaloBrush();
        Loaded += (_, _) =>
        {
            UpdateHaloBrush();
            UpdateBreathingState();
        };
        Unloaded += (_, _) => StopBreathing();
        IsVisibleChanged += (_, _) => UpdateBreathingState();
    }

    public AcademicCardTone Tone
    {
        get => (AcademicCardTone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    private static void OnToneChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AcademicCardHaloSurface surface) surface.UpdateHaloBrush(force: true);
    }

    internal static (double CenterX, double CenterY, double StartRadius, double EndRadius) ComputeHaloGeometry(
        double height, double horizontalSpan = DefaultHorizontalSpan, double verticalBound = DefaultVerticalBound)
    {
        var clampedHeight = Math.Max(height, 60.0);
        var halfH = clampedHeight * 0.5;
        var offsetLeft = halfH > verticalBound
            ? (halfH * halfH - verticalBound * verticalBound) / (2.0 * verticalBound)
            : 0.0;
        return (-offsetLeft, halfH, offsetLeft, offsetLeft + horizontalSpan);
    }

    private void UpdateHaloBrush(bool force = false)
    {
        var height = Math.Max(ActualHeight, 60.0);
        if (!force && _renderedTone == Tone && Math.Abs(height - _renderedHeight) < 1.0) return;
        _renderedHeight = height;
        _renderedTone = Tone;

        StopBreathing();

        var (core, mid1, mid2, outer) = Tone switch
        {
            AcademicCardTone.Official => OfficialPalette,
            AcademicCardTone.Neutral => NeutralPalette,
            AcademicCardTone.Archive => ArchivePalette,
            AcademicCardTone.HistoryGray => HistoryGrayPalette,
            AcademicCardTone.LedgerSuccess => LedgerSuccessPalette,
            AcademicCardTone.LedgerAssisted => LedgerAssistedPalette,
            AcademicCardTone.LedgerFailed => LedgerFailedPalette,
            AcademicCardTone.LedgerProcessing => LedgerProcessingPalette,
            _ => CommunityPalette
        };

        var (cx, cy, r0, rEnd) = ComputeHaloGeometry(height);
        var brush = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            Center = new Point(cx, cy),
            GradientOrigin = new Point(cx, cy),
            RadiusX = rEnd,
            RadiusY = rEnd,
            SpreadMethod = GradientSpreadMethod.Pad
        };
        brush.GradientStops.Add(new GradientStop(core, r0 / rEnd));
        brush.GradientStops.Add(new GradientStop(mid1, (r0 + DefaultHorizontalSpan * 0.38) / rEnd));
        brush.GradientStops.Add(new GradientStop(mid2, (r0 + DefaultHorizontalSpan * 0.72) / rEnd));
        brush.GradientStops.Add(new GradientStop(outer, 1.0));

        if (Tone == AcademicCardTone.LedgerProcessing)
        {
            _breathingBrush = brush;
            Background = brush;
            UpdateBreathingState();
        }
        else
        {
            _breathingBrush = null;
            brush.Freeze();
            Background = brush;
        }
    }

    private void UpdateBreathingState()
    {
        if (_breathingBrush is null) return;
        if (!IsLoaded || !IsVisible || !SystemParameters.ClientAreaAnimation)
        {
            _breathingBrush.BeginAnimation(Brush.OpacityProperty, null);
            _breathingBrush.Opacity = 1.0;
            return;
        }

        var animation = new DoubleAnimation(1.0, 0.34, new Duration(TimeSpan.FromMilliseconds(1800)))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        _breathingBrush.BeginAnimation(Brush.OpacityProperty, animation);
    }

    private void StopBreathing()
    {
        if (_breathingBrush is null) return;
        _breathingBrush.BeginAnimation(Brush.OpacityProperty, null);
        _breathingBrush.Opacity = 1.0;
        _breathingBrush = null;
    }
}

/// <summary>
/// Full-width lower card light surface rendered as ONE unbroken horizontal-tangent S-curve vector path.
/// Returns (0, 0) in MeasureOverride so it never influences or inflates the row height.
/// </summary>
internal sealed class AcademicCardLightBackdrop : FrameworkElement
{
    private static readonly SolidColorBrush LightFill = FrozenSolid(0xFF, 0xFC, 0xF6);
    private static readonly Pen OfficialSeamPen = FrozenPen(Color.FromArgb(0x4D, 0xA8, 0x83, 0x4A), 1.0);
    private static readonly Pen CommunitySeamPen = FrozenPen(Color.FromArgb(0x42, 0xA8, 0x83, 0x4A), 1.0);
    private static readonly Pen NeutralSeamPen = FrozenPen(Color.FromArgb(0x3D, 0x91, 0x82, 0x6C), 1.0);
    private static readonly Pen ArchiveSeamPen = FrozenPen(Color.FromArgb(0x38, 0x96, 0x8C, 0x7E), 1.0);

    public static readonly DependencyProperty ToneProperty = DependencyProperty.Register(
        nameof(Tone), typeof(AcademicCardTone), typeof(AcademicCardLightBackdrop),
        new FrameworkPropertyMetadata(AcademicCardTone.Community, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LeftColumnWidthProperty = DependencyProperty.Register(
        nameof(LeftColumnWidth), typeof(double), typeof(AcademicCardLightBackdrop),
        new FrameworkPropertyMetadata(116.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CurveSpanProperty = DependencyProperty.Register(
        nameof(CurveSpan), typeof(double), typeof(AcademicCardLightBackdrop),
        new FrameworkPropertyMetadata(60.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsGroupStrokeProperty = DependencyProperty.Register(
        nameof(IsGroupStroke), typeof(bool), typeof(AcademicCardLightBackdrop),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public AcademicCardLightBackdrop()
    {
        IsHitTestVisible = false;
    }

    public AcademicCardTone Tone
    {
        get => (AcademicCardTone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    public double LeftColumnWidth
    {
        get => (double)GetValue(LeftColumnWidthProperty);
        set => SetValue(LeftColumnWidthProperty, value);
    }

    public double CurveSpan
    {
        get => (double)GetValue(CurveSpanProperty);
        set => SetValue(CurveSpanProperty, value);
    }

    public bool IsGroupStroke
    {
        get => (bool)GetValue(IsGroupStrokeProperty);
        set => SetValue(IsGroupStrokeProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(0, 0);

    internal static (Point P0, Point P1, Point P2, Point P3) ComputeSCurve(
        double height, double leftColumnWidth, double baseSpan, bool isGroupStroke)
    {
        var h = Math.Max(height, 48.0);
        var x1 = leftColumnWidth + baseSpan;
        var minLeft = isGroupStroke ? 102.0 : (leftColumnWidth <= 100.0 ? 86.0 : 98.0);
        var desiredSpan = Math.Min(82.0, Math.Max(baseSpan, baseSpan + (h - 70.0) * 0.11));
        var x0 = Math.Max(minLeft, x1 - desiredSpan);
        var span = x1 - x0;
        const double a = 0.62;
        const double topY = 0.5;
        return (
            new Point(x0, h),
            new Point(x0 + a * span, h),
            new Point(x1 - a * span, topY),
            new Point(x1, topY));
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = RenderSize.Width;
        var h = RenderSize.Height;
        if (w <= 4 || h <= 4) return;

        var leftWidth = Math.Min(LeftColumnWidth, Math.Max(60.0, w * 0.30));
        var baseSpan = Math.Min(CurveSpan, Math.Max(34.0, w - leftWidth - 40.0));
        var (p0, p1, p2, p3) = ComputeSCurve(h, leftWidth, baseSpan, IsGroupStroke);

        var fillGeometry = new StreamGeometry();
        using (var ctx = fillGeometry.Open())
        {
            ctx.BeginFigure(new Point(w, 0), isFilled: true, isClosed: true);
            ctx.LineTo(new Point(w, h), isStroked: false, isSmoothJoin: false);
            ctx.LineTo(p0, isStroked: false, isSmoothJoin: false);
            ctx.BezierTo(p1, p2, p3, isStroked: false, isSmoothJoin: true);
            ctx.LineTo(new Point(w, 0), isStroked: false, isSmoothJoin: false);
        }
        fillGeometry.Freeze();
        dc.DrawGeometry(LightFill, null, fillGeometry);

        var seamPen = Tone switch
        {
            AcademicCardTone.Official => OfficialSeamPen,
            AcademicCardTone.Neutral => NeutralSeamPen,
            AcademicCardTone.Archive => ArchiveSeamPen,
            _ => CommunitySeamPen
        };
        if (seamPen is not null)
        {
            var strokeGeometry = new StreamGeometry();
            using (var ctx = strokeGeometry.Open())
            {
                ctx.BeginFigure(p0, isFilled: false, isClosed: false);
                ctx.BezierTo(p1, p2, p3, isStroked: true, isSmoothJoin: true);
                ctx.LineTo(new Point(w, p3.Y), isStroked: true, isSmoothJoin: true);
            }
            strokeGeometry.Freeze();
            dc.DrawGeometry(null, seamPen, strokeGeometry);
        }
    }

    private static SolidColorBrush FrozenSolid(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(Color color, double thickness)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, thickness);
        pen.Freeze();
        return pen;
    }
}

/// <summary>
/// Full-height slanted divider separating the left content/attachments area from the right metadata column.
/// Top and bottom endpoints are explicitly defined by horizontal insets and vertical top/bottom margins so the
/// line always spans cleanly across the entire container height.
/// </summary>
internal sealed class AcademicSlantedDivider : FrameworkElement
{
    private static readonly Pen DividerPen = CreatePen();

    public static readonly DependencyProperty TopInsetProperty = DependencyProperty.Register(
        nameof(TopInset), typeof(double), typeof(AcademicSlantedDivider),
        new FrameworkPropertyMetadata(4.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BottomInsetProperty = DependencyProperty.Register(
        nameof(BottomInset), typeof(double), typeof(AcademicSlantedDivider),
        new FrameworkPropertyMetadata(4.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TopXRatioProperty = DependencyProperty.Register(
        nameof(TopXRatio), typeof(double), typeof(AcademicSlantedDivider),
        new FrameworkPropertyMetadata(0.84, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BottomXRatioProperty = DependencyProperty.Register(
        nameof(BottomXRatio), typeof(double), typeof(AcademicSlantedDivider),
        new FrameworkPropertyMetadata(0.16, FrameworkPropertyMetadataOptions.AffectsRender));

    public AcademicSlantedDivider()
    {
        Width = 16;
        MinHeight = 36;
        VerticalAlignment = VerticalAlignment.Stretch;
        IsHitTestVisible = false;
    }

    public double TopInset
    {
        get => (double)GetValue(TopInsetProperty);
        set => SetValue(TopInsetProperty, value);
    }

    public double BottomInset
    {
        get => (double)GetValue(BottomInsetProperty);
        set => SetValue(BottomInsetProperty, value);
    }

    public double TopXRatio
    {
        get => (double)GetValue(TopXRatioProperty);
        set => SetValue(TopXRatioProperty, value);
    }

    public double BottomXRatio
    {
        get => (double)GetValue(BottomXRatioProperty);
        set => SetValue(BottomXRatioProperty, value);
    }

    internal (Point Top, Point Bottom) ComputeEndpoints(double width, double height)
    {
        var w = Math.Max(width, 8.0);
        var h = Math.Max(height, TopInset + BottomInset + 8.0);
        var topY = Math.Clamp(TopInset, 0.0, h * 0.4);
        var botY = Math.Clamp(h - BottomInset, h * 0.6, h);
        return (new Point(w * TopXRatio, topY), new Point(w * BottomXRatio, botY));
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = RenderSize.Width > 2 ? RenderSize.Width : Width;
        var h = RenderSize.Height > 8 ? RenderSize.Height : MinHeight;
        var (top, bottom) = ComputeEndpoints(w, h);
        dc.DrawLine(DividerPen, top, bottom);
    }

    private static Pen CreatePen()
    {
        var brush = new SolidColorBrush(Color.FromRgb(0xDF, 0xD0, 0xB6));
        brush.Freeze();
        var pen = new Pen(brush, 1.2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        return pen;
    }
}

/// <summary>
/// Draws the symmetric curved-edge parallelogram shape for an attachment tile at any width.
/// Left and right curved flanks mirror the card's S-curve slope so tiles nest in parallel channels.
/// </summary>
internal sealed class AcademicCurvedParallelogramSurface : FrameworkElement
{
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(AcademicCurvedParallelogramSurface),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(AcademicCurvedParallelogramSurface),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public AcademicCurvedParallelogramSurface()
    {
        IsHitTestVisible = false;
    }

    public Brush? Fill
    {
        get => (Brush?)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public Brush? Stroke
    {
        get => (Brush?)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    internal static StreamGeometry BuildGeometry(double width, double height)
    {
        var w = Math.Max(width, 48.0);
        var h = Math.Max(height, 24.0);
        var sy = h / 44.0;
        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(new Point(21.5, 0.8 * sy), isFilled: true, isClosed: true);
            ctx.LineTo(new Point(w - 7.5, 0.8 * sy), isStroked: true, isSmoothJoin: true);
            ctx.BezierTo(
                new Point(w - 1.5, 0.8 * sy),
                new Point(w - 0.6, 4.4 * sy),
                new Point(w - 2.6, 10.2 * sy), isStroked: true, isSmoothJoin: true);
            ctx.BezierTo(
                new Point(w - 5.8, 19.6 * sy),
                new Point(w - 9.8, 28.4 * sy),
                new Point(w - 13.4, 36.8 * sy), isStroked: true, isSmoothJoin: true);
            ctx.BezierTo(
                new Point(w - 15.4, 41.4 * sy),
                new Point(w - 17.8, 43.2 * sy),
                new Point(w - 22.0, 43.2 * sy), isStroked: true, isSmoothJoin: true);
            ctx.LineTo(new Point(7.5, 43.2 * sy), isStroked: true, isSmoothJoin: true);
            ctx.BezierTo(
                new Point(1.5, 43.2 * sy),
                new Point(0.6, 39.6 * sy),
                new Point(2.6, 33.8 * sy), isStroked: true, isSmoothJoin: true);
            ctx.BezierTo(
                new Point(5.8, 24.4 * sy),
                new Point(9.8, 15.6 * sy),
                new Point(13.4, 7.2 * sy), isStroked: true, isSmoothJoin: true);
            ctx.BezierTo(
                new Point(15.4, 2.6 * sy),
                new Point(17.8, 0.8 * sy),
                new Point(21.5, 0.8 * sy), isStroked: true, isSmoothJoin: true);
        }
        geom.Freeze();
        return geom;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (RenderSize.Width < 24 || RenderSize.Height < 16) return;
        var geom = BuildGeometry(RenderSize.Width, RenderSize.Height);
        Pen? pen = null;
        if (Stroke is not null)
        {
            pen = new Pen(Stroke, 1.15);
            if (Stroke.IsFrozen) pen.Freeze();
        }
        dc.DrawGeometry(Fill, pen, geom);
    }
}

/// <summary>
/// Single-row horizontal curved-parallelogram attachment ribbon with automatic overflow detection,
/// slanted left/right pagination buttons, and slanted soft fade-in/fade-out edges matching MainWindow's chat fade.
/// </summary>
internal sealed class AcademicAttachmentStrip : Grid
{
    public static readonly RoutedEvent AttachmentClickEvent = EventManager.RegisterRoutedEvent(
        nameof(AttachmentClick), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(AcademicAttachmentStrip));

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource), typeof(IEnumerable), typeof(AcademicAttachmentStrip),
        new PropertyMetadata(null, OnItemsSourceChanged));

    public static readonly DependencyProperty DefaultPullMarginProperty = DependencyProperty.Register(
        nameof(DefaultPullMargin), typeof(double), typeof(AcademicAttachmentStrip),
        new PropertyMetadata(-24.0, (d, _) => ((AcademicAttachmentStrip)d).SyncPullMargin()));

    public static readonly DependencyProperty OverflowPullMarginProperty = DependencyProperty.Register(
        nameof(OverflowPullMargin), typeof(double), typeof(AcademicAttachmentStrip),
        new PropertyMetadata(-16.0, (d, _) => ((AcademicAttachmentStrip)d).SyncPullMargin()));

    private static readonly SolidColorBrush TileBg = FrozenBrush(0xFB, 0xF5, 0xE9);
    private static readonly SolidColorBrush TileHoverBg = FrozenBrush(0xF5, 0xE9, 0xD3);
    private static readonly SolidColorBrush TileStroke = FrozenBrush(0xDE, 0xCB, 0xA8);
    private static readonly SolidColorBrush TileHoverStroke = FrozenBrush(0xA8, 0x83, 0x4A);
    private static readonly SolidColorBrush TileInk = FrozenBrush(0x20, 0x1A, 0x20);
    private static readonly SolidColorBrush TileMuted = FrozenBrush(0x6E, 0x66, 0x70);

    private static readonly SolidColorBrush PagerBg = FrozenBrush(0xFA, 0xF3, 0xE5);
    private static readonly SolidColorBrush PagerHoverBg = FrozenBrush(0xF1, 0xE1, 0xC2);
    private static readonly SolidColorBrush PagerBorder = FrozenBrush(0xDF, 0xCF, 0xAF);
    private static readonly SolidColorBrush PagerHoverBorder = FrozenBrush(0xA8, 0x83, 0x4A);
    private static readonly SolidColorBrush PagerInk = FrozenBrush(0x6E, 0x4F, 0x22);

    private static readonly LinearGradientBrush LeftFadeBrush = CreateFadeBrush(leftToRight: true);
    private static readonly LinearGradientBrush RightFadeBrush = CreateFadeBrush(leftToRight: false);

    private readonly Button _prevButton;
    private readonly Button _nextButton;
    private readonly Grid _viewport;
    private readonly StackPanel _track;
    private readonly TranslateTransform _trackOffset = new();
    private readonly Border _leftFade;
    private readonly Border _rightFade;

    private INotifyCollectionChanged? _observedCollection;
    private double _scrollOffset;
    private bool _hasOverflow;

    public AcademicAttachmentStrip()
    {
        Height = 46;
        VerticalAlignment = VerticalAlignment.Center;
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _prevButton = CreatePagerButton(isNext: false);
        _prevButton.Click += (_, _) => PageBy(-1);
        SetColumn(_prevButton, 0);

        _nextButton = CreatePagerButton(isNext: true);
        _nextButton.Click += (_, _) => PageBy(1);
        SetColumn(_nextButton, 2);

        _track = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = _trackOffset
        };
        _track.SizeChanged += (_, _) => UpdateOverflowState(animate: false);

        var trackHost = new Canvas
        {
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Canvas.SetTop(_track, 1);
        trackHost.Children.Add(_track);

        _leftFade = new Border
        {
            Width = 38,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = LeftFadeBrush,
            Margin = new Thickness(-12, 0, 0, 0),
            IsHitTestVisible = false,
            Opacity = 0,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new SkewTransform(-16, 0)
        };

        _rightFade = new Border
        {
            Width = 40,
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = RightFadeBrush,
            Margin = new Thickness(0, 0, -12, 0),
            IsHitTestVisible = false,
            Opacity = 0,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new SkewTransform(-16, 0)
        };

        _viewport = new Grid { ClipToBounds = true };
        _viewport.Children.Add(trackHost);
        _viewport.Children.Add(_leftFade);
        _viewport.Children.Add(_rightFade);
        _viewport.SizeChanged += (_, _) => UpdateOverflowState(animate: false);
        SetColumn(_viewport, 1);

        Children.Add(_prevButton);
        Children.Add(_viewport);
        Children.Add(_nextButton);

        Loaded += (_, _) => UpdateOverflowState(animate: false);
        SyncPullMargin();
    }

    public event RoutedEventHandler AttachmentClick
    {
        add => AddHandler(AttachmentClickEvent, value);
        remove => RemoveHandler(AttachmentClickEvent, value);
    }

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public double DefaultPullMargin
    {
        get => (double)GetValue(DefaultPullMarginProperty);
        set => SetValue(DefaultPullMarginProperty, value);
    }

    public double OverflowPullMargin
    {
        get => (double)GetValue(OverflowPullMarginProperty);
        set => SetValue(OverflowPullMarginProperty, value);
    }

    internal bool HasOverflowForTest => _hasOverflow;
    internal double ScrollOffsetForTest => _scrollOffset;
    internal double LeftFadeOpacityForTest => _leftFade.Opacity;
    internal double RightFadeOpacityForTest => _rightFade.Opacity;
    internal bool CanScrollLeftForTest => _prevButton.IsEnabled && _hasOverflow;
    internal bool CanScrollRightForTest => _nextButton.IsEnabled && _hasOverflow;

    internal void PageNextForTest() => PageBy(1);
    internal void PagePreviousForTest() => PageBy(-1);

    private static void OnItemsSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var strip = (AcademicAttachmentStrip)d;
        if (strip._observedCollection is not null)
        {
            strip._observedCollection.CollectionChanged -= strip.OnSourceCollectionChanged;
            strip._observedCollection = null;
        }
        if (e.NewValue is INotifyCollectionChanged observable)
        {
            strip._observedCollection = observable;
            observable.CollectionChanged += strip.OnSourceCollectionChanged;
        }
        strip.ResetScroll();
        strip.RebuildTiles();
    }

    private void OnSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildTiles();

    private void ResetScroll()
    {
        _scrollOffset = 0;
        _trackOffset.BeginAnimation(TranslateTransform.XProperty, null);
        _trackOffset.X = 0;
    }

    private void RebuildTiles()
    {
        _track.Children.Clear();
        if (ItemsSource is not null)
        {
            var index = 0;
            foreach (var entry in ItemsSource)
            {
                if (entry is not AcademicCardAttachment attachment) continue;
                var tile = CreateAttachmentTile(attachment, isFirst: index == 0);
                _track.Children.Add(tile);
                index++;
            }
        }
        UpdateOverflowState(animate: false);
    }

    private void SyncPullMargin()
    {
        Margin = new Thickness(_hasOverflow ? OverflowPullMargin : DefaultPullMargin, 0, 0, 0);
    }

    private void UpdateOverflowState(bool animate)
    {
        // Measure natural track width independently so widening the window dismisses pager buttons cleanly.
        _track.Measure(new Size(double.PositiveInfinity, 44));
        var trackWidth = _track.DesiredSize.Width;
        var totalAvailable = ActualWidth;
        if (totalAvailable <= 1) return;

        const double pagerBudget = 52.0; // Two 22px buttons + 4px margins
        var overflow = trackWidth > totalAvailable + 2.0 && _track.Children.Count > 1;
        if (overflow != _hasOverflow)
        {
            _hasOverflow = overflow;
            _prevButton.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
            _nextButton.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
            SyncPullMargin();
        }

        var viewportWidth = overflow
            ? Math.Max(40.0, _viewport.ActualWidth > 1 ? _viewport.ActualWidth : totalAvailable - pagerBudget)
            : Math.Max(40.0, _viewport.ActualWidth > 1 ? _viewport.ActualWidth : totalAvailable);
        var maxScroll = Math.Max(0.0, trackWidth - viewportWidth);
        _scrollOffset = overflow ? Math.Clamp(_scrollOffset, 0.0, maxScroll) : 0.0;

        ApplyTrackOffset(_scrollOffset, animate);
        var canLeft = overflow && _scrollOffset > 1.0;
        var canRight = overflow && _scrollOffset < maxScroll - 1.0;
        _prevButton.IsEnabled = canLeft;
        _nextButton.IsEnabled = canRight;
        _leftFade.Opacity = canLeft ? 1.0 : 0.0;
        _rightFade.Opacity = canRight ? 1.0 : 0.0;
    }

    private void PageBy(int direction)
    {
        _track.Measure(new Size(double.PositiveInfinity, 44));
        var trackWidth = _track.DesiredSize.Width;
        var viewportWidth = Math.Max(60.0, _viewport.ActualWidth);
        var maxScroll = Math.Max(0.0, trackWidth - viewportWidth);
        if (maxScroll <= 1.0) return;

        var step = Math.Max(148.0, viewportWidth - 42.0);
        _scrollOffset = Math.Clamp(_scrollOffset + direction * step, 0.0, maxScroll);
        ApplyTrackOffset(_scrollOffset, animate: true);

        var canLeft = _scrollOffset > 1.0;
        var canRight = _scrollOffset < maxScroll - 1.0;
        _prevButton.IsEnabled = canLeft;
        _nextButton.IsEnabled = canRight;
        _leftFade.Opacity = canLeft ? 1.0 : 0.0;
        _rightFade.Opacity = canRight ? 1.0 : 0.0;
    }

    private void ApplyTrackOffset(double offset, bool animate)
    {
        var targetX = -offset;
        if (!animate || !SystemParameters.ClientAreaAnimation)
        {
            _trackOffset.BeginAnimation(TranslateTransform.XProperty, null);
            _trackOffset.X = targetX;
            return;
        }
        var slide = new DoubleAnimation(targetX, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        _trackOffset.BeginAnimation(TranslateTransform.XProperty, slide);
    }

    private Button CreateAttachmentTile(AcademicCardAttachment attachment, bool isFirst)
    {
        var iconPalette = attachment.Kind switch
        {
            AcademicCardAttachmentKind.Pdf => (Bg: FrozenBrush(0xF7, 0xE2, 0xDD), Border: FrozenBrush(0xE9, 0xC6, 0xBE), Ink: FrozenBrush(0x9A, 0x33, 0x26)),
            AcademicCardAttachmentKind.Word => (Bg: FrozenBrush(0xE1, 0xEC, 0xF6), Border: FrozenBrush(0xC6, 0xD9, 0xEC), Ink: FrozenBrush(0x28, 0x56, 0x84)),
            AcademicCardAttachmentKind.Excel => (Bg: FrozenBrush(0xE1, 0xEF, 0xE6), Border: FrozenBrush(0xC1, 0xDF, 0xCC), Ink: FrozenBrush(0x23, 0x61, 0x3E)),
            AcademicCardAttachmentKind.PowerPoint => (Bg: FrozenBrush(0xF8, 0xE7, 0xD8), Border: FrozenBrush(0xE8, 0xC8, 0xAD), Ink: FrozenBrush(0x99, 0x4C, 0x18)),
            AcademicCardAttachmentKind.Image => (Bg: FrozenBrush(0xEC, 0xE2, 0xCF), Border: FrozenBrush(0xD3, 0xBE, 0x97), Ink: FrozenBrush(0x6D, 0x4E, 0x20)),
            AcademicCardAttachmentKind.Link => (Bg: FrozenBrush(0xF3, 0xE5, 0xC8), Border: FrozenBrush(0xDF, 0xC6, 0x99), Ink: FrozenBrush(0x7C, 0x58, 0x23)),
            _ => (Bg: FrozenBrush(0xF0, 0xE7, 0xD8), Border: FrozenBrush(0xD9, 0xC8, 0xAC), Ink: FrozenBrush(0x5E, 0x49, 0x2A))
        };

        var iconBadge = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(5),
            Background = iconPalette.Bg,
            BorderBrush = iconPalette.Border,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = BuildIconVisual(attachment, iconPalette.Ink)
        };

        var textStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(7, 0, 0, 0),
            MaxWidth = 148
        };
        textStack.Children.Add(new TextBlock
        {
            Text = attachment.Title,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = TileInk,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        textStack.Children.Add(new TextBlock
        {
            Text = attachment.Subtitle,
            FontSize = 10,
            Foreground = TileMuted,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 1, 0, 0)
        });

        var inner = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(20, 0, 22, 0)
        };
        inner.Children.Add(iconBadge);
        inner.Children.Add(textStack);

        var button = new Button
        {
            Height = 44,
            MinWidth = 132,
            MaxWidth = 226,
            Margin = new Thickness(isFirst ? 0 : -6, 0, 0, 0),
            Cursor = Cursors.Hand,
            FocusVisualStyle = null,
            ToolTip = attachment.ToolTip,
            Content = inner,
            Template = BuildCurvedTileTemplate()
        };
        AutomationProperties.SetName(button, $"打开附件：{attachment.Title}");
        button.Click += (_, _) => RaiseEvent(new AcademicAttachmentClickEventArgs(AttachmentClickEvent, button, attachment));
        return button;
    }

    private static UIElement BuildIconVisual(AcademicCardAttachment attachment, Brush ink)
    {
        if (attachment.Kind is AcademicCardAttachmentKind.Pdf or AcademicCardAttachmentKind.Word
            or AcademicCardAttachmentKind.Excel or AcademicCardAttachmentKind.PowerPoint)
        {
            return new TextBlock
            {
                Text = attachment.BadgeText,
                FontSize = 9,
                FontWeight = FontWeights.Bold,
                Foreground = ink,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        if (attachment.Kind == AcademicCardAttachmentKind.Link)
        {
            return new TextBlock
            {
                Text = "↗",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = ink,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        var pathData = attachment.Kind == AcademicCardAttachmentKind.Image
            ? LinkText.ImageIconData
            : LinkText.FileIconData;
        return new Path
        {
            Data = Geometry.Parse(pathData),
            Width = 13,
            Height = 13,
            Stretch = Stretch.Uniform,
            Stroke = ink,
            StrokeThickness = 1.3,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static ControlTemplate BuildCurvedTileTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var root = new FrameworkElementFactory(typeof(Grid));
        root.SetValue(RenderTransformProperty, new TranslateTransform(0, 0));

        var surface = new FrameworkElementFactory(typeof(AcademicCurvedParallelogramSurface));
        surface.Name = "TileSurface";
        surface.SetValue(AcademicCurvedParallelogramSurface.FillProperty, TileBg);
        surface.SetValue(AcademicCurvedParallelogramSurface.StrokeProperty, TileStroke);
        root.AppendChild(surface);

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Left);
        root.AppendChild(presenter);

        template.VisualTree = root;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(AcademicCurvedParallelogramSurface.FillProperty, TileHoverBg, "TileSurface"));
        hover.Setters.Add(new Setter(AcademicCurvedParallelogramSurface.StrokeProperty, TileHoverStroke, "TileSurface"));
        template.Triggers.Add(hover);

        var pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.84));
        template.Triggers.Add(pressed);

        return template;
    }

    private static Button CreatePagerButton(bool isNext)
    {
        var chevron = new Path
        {
            Data = Geometry.Parse(isNext ? "M 1,1 L 5,5 L 1,9" : "M 5,1 L 1,5 L 5,9"),
            Width = 6,
            Height = 10,
            Stretch = Stretch.Uniform,
            Stroke = PagerInk,
            StrokeThickness = 1.65,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new SkewTransform(16, 0)
        };

        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "PagerSurface";
        border.SetValue(Border.BackgroundProperty, PagerBg);
        border.SetValue(Border.BorderBrushProperty, PagerBorder);
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(RenderTransformOriginProperty, new Point(0.5, 0.5));
        border.SetValue(RenderTransformProperty, new SkewTransform(-16, 0));

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        template.VisualTree = border;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, PagerHoverBg, "PagerSurface"));
        hover.Setters.Add(new Setter(Border.BorderBrushProperty, PagerHoverBorder, "PagerSurface"));
        template.Triggers.Add(hover);

        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.28));
        disabled.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Arrow));
        template.Triggers.Add(disabled);

        var button = new Button
        {
            Width = 22,
            Height = 38,
            Margin = isNext ? new Thickness(4, 0, 0, 0) : new Thickness(0, 0, 4, 0),
            Cursor = Cursors.Hand,
            FocusVisualStyle = null,
            Visibility = Visibility.Collapsed,
            ToolTip = isNext ? "下一页附件" : "上一页附件",
            Content = chevron,
            Template = template
        };
        AutomationProperties.SetName(button, isNext ? "下一页附件" : "上一页附件");
        return button;
    }

    private static LinearGradientBrush CreateFadeBrush(bool leftToRight)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = leftToRight ? new Point(0, 0.5) : new Point(1, 0.5),
            EndPoint = leftToRight ? new Point(1, 0.5) : new Point(0, 0.5)
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0xFF, 0xFC, 0xF6), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0xFF, 0xFC, 0xF6), 0.28));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0xD8, 0xFF, 0xFC, 0xF6), 0.56));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFC, 0xF6), 1.0));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
