using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QqAiAssistant.App.Presentation;

internal sealed class StartupLandmarkView : FrameworkElement
{
    // The original loader places its 760-DIP SVG stage in the center of a 1280-DIP canvas.
    private const double SourceStageFraction = 760.0 / 1280;
    private BitmapSource? _frame;

    internal BitmapSource? Frame
    {
        get => _frame;
        set
        {
            _frame = value;
            InvalidateVisual();
        }
    }

    internal static double StageWidth(Size viewport) =>
        Math.Min(Math.Min(viewport.Width * 0.72, 760), Math.Max(0, viewport.Height - 12) * 2.2);

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        if (Frame is not { } frame || ActualWidth <= 0 || ActualHeight <= 0) return;
        var stageWidth = StageWidth(RenderSize);
        if (stageWidth <= 0) return;

        // Scale the building uniformly, then fit the two horizontal meteor runs to the edges.
        var nominalWidth = stageWidth / SourceStageFraction;
        var frameHeight = nominalWidth * frame.PixelHeight / frame.PixelWidth;
        var top = (ActualHeight - frameHeight) / 2;
        if (Math.Abs(nominalWidth - ActualWidth) < 0.1)
        {
            drawing.DrawImage(frame, new Rect(0, top, ActualWidth, frameHeight));
            return;
        }

        var sideWidth = (ActualWidth - stageWidth) / 2;
        const double sourceSideFraction = (1 - SourceStageFraction) / 2;
        DrawSlice(0, sideWidth, 0, sourceSideFraction);
        DrawSlice(sideWidth, stageWidth, sourceSideFraction, SourceStageFraction);
        DrawSlice(sideWidth + stageWidth, sideWidth, 1 - sourceSideFraction, sourceSideFraction);

        void DrawSlice(double left, double width, double sourceStart, double sourceWidth)
        {
            var fullWidth = width / sourceWidth;
            drawing.PushClip(new RectangleGeometry(new Rect(left, 0, width, ActualHeight)));
            drawing.DrawImage(frame, new Rect(left - sourceStart * fullWidth, top, fullWidth, frameHeight));
            drawing.Pop();
        }
    }
}
