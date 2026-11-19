using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QqAiAssistant.App.Presentation;

/// <summary>
/// A frozen, low-resolution copy of a large live area, shown blurred behind a popup card. Blurring a still copy
/// keeps popup motion from re-rendering and re-blurring the live tree on every frame.
/// </summary>
internal static class FrozenBackdrop
{
    internal const double BlurRadius = 10;
    // The blur removes detail finer than its radius, so half resolution looks the same and renders far faster.
    internal const double DetailScale = 0.5;
    internal const int MaxPixelSide = 1600;

    internal static (int Width, int Height, double Dpi)? PixelSize(Size size)
    {
        if (!(size.Width >= 1) || !(size.Height >= 1) || double.IsInfinity(size.Width) || double.IsInfinity(size.Height))
            return null;
        var scale = Math.Min(DetailScale, MaxPixelSide / Math.Max(size.Width, size.Height));
        return ((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale), 96 * scale);
    }

    /// <summary>
    /// How the copy is laid out: the page at Width x Height pixels, surrounded by Padding extra pixels on every side.
    /// Margin is the negative margin that places the padded image over the page at scale 1 (every page point sits
    /// under the same point of the copy), so the blur's transparent rim falls in the padding, outside the clip, and
    /// the copy is never enlarged.
    /// </summary>
    internal readonly record struct CopyLayout(int Width, int Height, int Padding, Thickness Margin);

    internal static CopyLayout? PlanCopy(Size size, double radius = BlurRadius)
    {
        if (PixelSize(size) is null) return null;
        // The scale comes from the padded extent, so the 1600 px cap holds for the padded copy too.
        if (PixelSize(new Size(size.Width + 2 * radius, size.Height + 2 * radius)) is not { } padded) return null;
        var scale = padded.Dpi / 96;
        var width = (int)Math.Ceiling(size.Width * scale);
        var height = (int)Math.Ceiling(size.Height * scale);
        // One pixel covers pageSize / pixels device-independent units. The padding must span at least the blur
        // radius on both axes.
        var unitsPerPixel = Math.Min(size.Width / width, size.Height / height);
        var padding = Math.Max(1, (int)Math.Ceiling(radius / unitsPerPixel - 1e-6));
        var marginX = padding * size.Width / width;
        var marginY = padding * size.Height / height;
        return new CopyLayout(width, height, padding, new Thickness(-marginX, -marginY, -marginX, -marginY));
    }

    /// <summary>
    /// Surrounds a width x height block of pixels with <paramref name="padding"/> pixels on every side, filled by
    /// repeating the nearest edge pixel (corners repeat the corner pixel).
    /// </summary>
    internal static int[] ExtendEdges(int[] pixels, int width, int height, int padding)
    {
        if (width < 1 || height < 1 || padding < 0 || pixels.Length != width * height)
            throw new ArgumentException("The pixel block does not match its size.", nameof(pixels));
        var paddedWidth = width + 2 * padding;
        var padded = new int[paddedWidth * (height + 2 * padding)];
        for (var y = 0; y < height + 2 * padding; y++)
        {
            var source = Math.Clamp(y - padding, 0, height - 1) * width;
            var row = y * paddedWidth;
            Array.Fill(padded, pixels[source], row, padding);
            Array.Copy(pixels, source, padded, row + padding, width);
            Array.Fill(padded, pixels[source + width - 1], row + padding + width, padding);
        }
        return padded;
    }

    /// <summary>
    /// Takes the copy: the page plus edge-extended padding, and the negative margin that lines it up 1:1 with the page.
    /// </summary>
    internal static (BitmapSource Image, Thickness Margin)? Capture(FrameworkElement source)
    {
        var size = source.RenderSize;
        if (PlanCopy(size) is not { } layout) return null;
        var visual = new DrawingVisual();
        using (var paint = visual.RenderOpen())
        {
            // A brush ignores the element's offset in its parent, so the copy always starts at its top-left corner.
            // One device-independent unit is one pixel here, so the page fills whole pixels with no partial edge.
            paint.DrawRectangle(new VisualBrush(source)
            {
                AutoLayoutContent = false,
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(size),
                Stretch = Stretch.Fill
            }, null, new Rect(0, 0, layout.Width, layout.Height));
        }
        try
        {
            var page = new RenderTargetBitmap(layout.Width, layout.Height, 96, 96, PixelFormats.Pbgra32);
            page.Render(visual);
            var pixels = new int[layout.Width * layout.Height];
            page.CopyPixels(pixels, layout.Width * 4, 0);
            var padded = ExtendEdges(pixels, layout.Width, layout.Height, layout.Padding);
            var paddedWidth = layout.Width + 2 * layout.Padding;
            var paddedHeight = layout.Height + 2 * layout.Padding;
            var bitmap = BitmapSource.Create(paddedWidth, paddedHeight, 96, 96, PixelFormats.Pbgra32, null, padded, paddedWidth * 4);
            if (!bitmap.IsFrozen) bitmap.Freeze();
            return (bitmap, layout.Margin);
        }
        catch (Exception exception) when (exception is InvalidOperationException or OutOfMemoryException)
        {
            return null;
        }
    }
}
