using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;

namespace QqAiAssistant.App.Presentation;

internal static class BrandEntranceFrames
{
    internal const int FramesPerSecond = 60;
    internal const int FrameCount = 48;
    internal const int CanvasSize = 720;

    internal static ImageSource[] Load()
    {
        using var resource = typeof(BrandEntranceFrames).Assembly.GetManifestResourceStream("brand.EntranceVector.json.gz")
            ?? throw new InvalidDataException("The embedded Arior opening animation is missing.");
        using var gzip = new GZipStream(resource, CompressionMode.Decompress);
        using var document = JsonDocument.Parse(gzip);
        var asset = document.RootElement;
        var frameData = asset.GetProperty("frames");
        if (asset.GetProperty("version").GetInt32() != 1 || asset.GetProperty("size").GetInt32() != CanvasSize ||
            asset.GetProperty("fps").GetInt32() != FramesPerSecond || frameData.GetArrayLength() != FrameCount)
            throw new InvalidDataException("The embedded Arior opening animation has an invalid format.");

        var paths = asset.GetProperty("paths").EnumerateArray().Select(ParsePath).ToArray();
        var canvas = new RectangleGeometry(new Rect(0, 0, CanvasSize, CanvasSize));
        canvas.Freeze();
        // The transparent square keeps ImageSource dimensions constant as the paths move and disappear.
        var backdrop = new GeometryDrawing(Brushes.Transparent, null, canvas);
        backdrop.Freeze();
        var brushes = new Dictionary<double, SolidColorBrush>();
        var frames = new ImageSource[FrameCount];
        var index = 0;
        var visibleFrameCount = 0;

        foreach (var frame in frameData.EnumerateArray())
        {
            var scale = frame.GetProperty("scale").GetDouble();
            var x = frame.GetProperty("x").GetDouble();
            var y = frame.GetProperty("y").GetDouble();
            if (!double.IsFinite(scale) || scale <= 0 || !double.IsFinite(x) || !double.IsFinite(y))
                throw new InvalidDataException("The Arior opening animation has an invalid transform.");

            var drawing = new DrawingGroup { ClipGeometry = canvas };
            drawing.Children.Add(backdrop);
            var shape = new DrawingGroup { Transform = new MatrixTransform(scale, 0, 0, scale, x, y) };
            foreach (var layer in frame.GetProperty("layers").EnumerateArray())
            {
                var path = layer[0].GetInt32();
                var opacity = layer[1].GetDouble();
                if ((uint)path >= (uint)paths.Length || !double.IsFinite(opacity) || opacity is < 0 or > 1)
                    throw new InvalidDataException("The Arior opening animation has an invalid path or opacity.");
                if (opacity == 0) continue;

                if (!brushes.TryGetValue(opacity, out var brush))
                {
                    brush = new SolidColorBrush(Color.FromRgb(227, 194, 140)) { Opacity = opacity };
                    brush.Freeze();
                    brushes.Add(opacity, brush);
                }
                shape.Children.Add(new GeometryDrawing(brush, null, paths[path]));
            }
            if (shape.Children.Count > 0)
            {
                drawing.Children.Add(shape);
                visibleFrameCount = index + 1;
            }

            var image = new DrawingImage(drawing);
            image.Freeze();
            frames[index++] = image;
        }

        // The waiting scene takes over the vector's visible tail. Do not replay
        // the asset's fully transparent export padding as a blank screen.
        if (visibleFrameCount == 0) throw new InvalidDataException("The Arior opening animation is empty.");
        return frames[..visibleFrameCount];
    }

    private static Geometry ParsePath(JsonElement path)
    {
        var data = path.GetString();
        if (data is null || !data.StartsWith("F0 ", StringComparison.Ordinal))
            throw new InvalidDataException("The Arior opening animation has a non-even-odd path.");

        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }
}
