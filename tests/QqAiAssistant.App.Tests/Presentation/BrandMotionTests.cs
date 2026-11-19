using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class BrandMotionTests
{
    [Fact]
    public void Opening_accelerates_continuously_to_authored_speed()
    {
        var authored = BrandMotionPlayer.OpeningPlaybackSeconds;
        Assert.Equal(0, authored(0));
        Assert.InRange(authored(0.1), 0.03, 0.04);
        Assert.True(authored(0.3) - authored(0.2) > authored(0.1));
        Assert.Equal(0.325, authored(0.5), precision: 8);
        Assert.Equal(0.425, authored(0.6), precision: 8);
        Assert.InRange(authored(0.5) - authored(0.499), 0.000999, 0.001001);
    }

    [Theory]
    [InlineData("nandaxing")]
    [InlineData("beidalou")]
    [InlineData("duxia")]
    [InlineData("suzhou")]
    public async Task Workspace_landmark_vector_keeps_the_same_canvas_as_its_animated_frames(string landmark)
    {
        var frames = Assert.IsType<WorkspaceLandmarkFrames>(await Task.Run(() => WorkspaceLandmarkFrames.Load(landmark)));
        var still = Assert.IsType<DrawingImage>(frames.Still);
        Assert.True(still.IsFrozen);
        Assert.Equal(24, frames.Entrance.Length);
        Assert.Equal(12, frames.Exit.Length);
        Assert.Equal(frames.Entrance[^1].Width, still.Width);
        Assert.Equal(frames.Entrance[^1].Height, still.Height);
        Assert.Equal(frames.Exit[0].Width, still.Width);
        Assert.Equal(frames.Exit[0].Height, still.Height);
    }

    [Fact]
    public async Task Opening_uses_frozen_vectors_with_fixed_bounds_and_pivot()
    {
        var entrance = await BrandMotionPlayer.LoadEntranceAsync();
        Assert.InRange(entrance.Length, 2, BrandEntranceFrames.FrameCount - 1);
        var frames = entrance.Select(frame =>
        {
            var image = Assert.IsType<DrawingImage>(frame);
            Assert.True(image.IsFrozen);
            Assert.Equal(720, image.Width);
            Assert.Equal(720, image.Height);
            var drawing = Assert.IsType<DrawingGroup>(image.Drawing);
            Assert.Equal(new Rect(0, 0, 720, 720), drawing.ClipGeometry.Bounds);
            var backdrop = Assert.IsType<GeometryDrawing>(drawing.Children[0]);
            Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(backdrop.Brush).Color);
            return drawing;
        }).ToArray();

        var shapes = frames.Select(frame =>
        {
            Assert.Equal(2, frame.Children.Count);
            return Assert.IsType<DrawingGroup>(frame.Children[1]);
        }).ToArray();
        Assert.True(shapes.Select(shape => shape.Transform.Value.M11).Distinct().Count() > 1);
        Assert.All(shapes, shape =>
        {
            var center = shape.Transform.Transform(new Point(500.24, 643.88));
            Assert.InRange(center.X, 359.98, 360.02);
            Assert.InRange(center.Y, 359.98, 360.02);
            Assert.All(shape.Children, layer =>
            {
                var path = Assert.IsType<GeometryDrawing>(layer);
                Assert.Equal(FillRule.EvenOdd, Assert.IsType<StreamGeometry>(path.Geometry).FillRule);
                var brush = Assert.IsType<SolidColorBrush>(path.Brush);
                Assert.Equal(Color.FromRgb(227, 194, 140), brush.Color);
                Assert.InRange(brush.Opacity, double.Epsilon, 1);
            });
        });
    }

    [Fact]
    public async Task Waiting_sequence_keeps_the_transparent_gold_raster_loop()
    {
        var loading = await BrandMotionPlayer.LoadLoadingAsync();
        Assert.Equal(132, loading.Length);
        Assert.All(loading, frame => Assert.True(frame.IsFrozen && frame.PixelWidth == 192 && frame.PixelHeight == 192));

        var loadingStart = Pixels(loading[0]);
        var loadingLater = Pixels(loading[30]);
        Assert.Equal(0, loadingStart[3]);
        AssertGoldLine(loadingStart);
        var firstHighlight = BrightOutlinePixels(loadingStart);
        var nextHighlight = BrightOutlinePixels(loadingLater);
        Assert.NotEmpty(firstHighlight);
        Assert.NotEmpty(nextHighlight);
        Assert.False(firstHighlight.SequenceEqual(nextHighlight));
    }

    private static int[] BrightOutlinePixels(byte[] pixels) => Enumerable.Range(0, pixels.Length / 4)
        .Where(index =>
        {
            var offset = index * 4;
            return pixels[offset + 3] > 230 &&
                pixels[offset + 2] == 255 && pixels[offset + 1] == 232 && pixels[offset] == 176;
        })
        .ToArray();

    private static void AssertGoldLine(byte[] pixels)
    {
        Assert.Contains(Enumerable.Range(0, pixels.Length / 4), index =>
        {
            var offset = index * 4;
            return pixels[offset + 3] > 230 &&
                pixels[offset + 2] == 227 && pixels[offset + 1] == 194 && pixels[offset] == 140;
        });
    }

    private static byte[] Pixels(BitmapSource frame)
    {
        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        return pixels;
    }
}
