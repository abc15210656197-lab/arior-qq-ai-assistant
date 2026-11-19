using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace QqAiAssistant.App.Presentation;

/// <summary>A short-lived conversation page curled from its lower-left corner toward the upper right.</summary>
internal sealed class PageTurnDismissalView : Viewport3D, IDisposable
{
    private const int Columns = 42;
    private const int Rows = 30;
    private const double DurationSeconds = 0.96;
    private static readonly Lazy<BitmapSource> BackSticker = new(() =>
    {
        var image = new BitmapImage(new Uri("pack://application:,,,/QqAiAssistant.App;component/Assets/Brand/page-back-bird.png"));
        image.Freeze();
        return image;
    });
    private readonly MeshGeometry3D _mesh;
    private readonly Size _size;
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenRegistration _cancellation;
    private long _started;
    private bool _disposed;

    internal PageTurnDismissalView(BitmapSource snapshot, Size size)
    {
        _size = size;
        IsHitTestVisible = false;
        ClipToBounds = false;
        Camera = new OrthographicCamera(
            new Point3D(size.Width / 2, size.Height / 2, Math.Max(size.Width, size.Height) * 3),
            new Vector3D(0, 0, -1), new Vector3D(0, 1, 0), size.Width);
        _mesh = BuildMesh(size);
        var texture = new ImageBrush(snapshot) { ViewportUnits = BrushMappingMode.RelativeToBoundingBox, Stretch = Stretch.Fill };
        var material = new MaterialGroup();
        material.Children.Add(new DiffuseMaterial(texture));
        material.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromArgb(26, 255, 249, 240)), 30));
        var back = new MaterialGroup();
        back.Children.Add(new DiffuseMaterial(CreatePageBack(size)));
        back.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromArgb(35, 255, 255, 255)), 24));
        var surface = new GeometryModel3D(_mesh, material) { BackMaterial = back };
        var scene = new Model3DGroup();
        scene.Children.Add(new AmbientLight(Color.FromRgb(220, 220, 220)));
        scene.Children.Add(new DirectionalLight(Color.FromRgb(70, 67, 64), new Vector3D(-0.4, -0.4, -1)));
        scene.Children.Add(surface);
        Children.Add(new ModelVisual3D { Content = scene });
        Effect = new DropShadowEffect { BlurRadius = 20, ShadowDepth = 5, Opacity = 0.13, Color = Color.FromRgb(67, 41, 64) };
    }

    private static DrawingBrush CreatePageBack(Size size)
    {
        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
        {
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(249, 241, 230)), null,
                new Rect(0, 0, size.Width, size.Height));
            var sticker = BackSticker.Value;
            var height = Math.Min(160, size.Height * 0.34);
            var width = height * sticker.PixelWidth / sticker.PixelHeight;
            // The lower-left portion is the first part of the reverse to be exposed.
            var bounds = new Rect(size.Width * 0.035, size.Height * 0.98 - height, width, height);
            context.PushTransform(new ScaleTransform(-1, 1, bounds.X + width / 2, bounds.Y + height / 2));
            context.DrawImage(sticker, bounds);
            context.Pop();
        }
        var brush = new DrawingBrush(drawing) { Stretch = Stretch.Fill };
        brush.Freeze();
        return brush;
    }

    internal Task PlayAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _started = Stopwatch.GetTimestamp();
        _cancellation = token.Register(() =>
        {
            _finished.TrySetCanceled(token);
            _ = Dispatcher.InvokeAsync(Dispose);
        });
        CompositionTarget.Rendering += OnRendering;
        return _finished.Task;
    }

    private void OnRendering(object? sender, EventArgs args)
    {
        var progress = Math.Clamp(Stopwatch.GetElapsedTime(_started).TotalSeconds / DurationSeconds, 0, 1);
        if (progress >= 1)
        {
            Dispose();
            return;
        }
        _mesh.Positions = Deform(_size, progress);
        Opacity = progress < 0.82 ? 1 : Math.Pow((1 - progress) / 0.18, 0.65);
    }

    internal static Point3DCollection Deform(Size size, double progress)
    {
        var positions = new Point3DCollection((Columns + 1) * (Rows + 1));
        var diagonal = Math.Sqrt(size.Width * size.Width + size.Height * size.Height);
        var normalX = size.Width / diagonal;
        var normalY = size.Height / diagonal;
        var radius = Math.Min(size.Width, size.Height) * 0.11;
        var eased = progress * progress * (3 - 2 * progress);
        var crease = eased * (diagonal + Math.PI * radius);
        for (var row = 0; row <= Rows; row++)
        for (var column = 0; column <= Columns; column++)
        {
            var u = column / (double)Columns;
            var v = row / (double)Rows;
            var x = u * size.Width;
            var y = (1 - v) * size.Height;
            var along = x * normalX + y * normalY;
            var across = -x * normalY + y * normalX;
            var distance = crease - along;
            if (distance <= 0)
            {
                positions.Add(new Point3D(x, y, 0));
                continue;
            }
            // A cylindrical crease turns through 180 degrees. Past the crease the
            // lifted sheet is reflected, so its actual back face is visible.
            var angle = Math.Min(Math.PI, distance / radius);
            var folded = distance >= Math.PI * radius
                ? crease + distance - Math.PI * radius
                : crease - radius * Math.Sin(angle);
            var z = radius * (1 - Math.Cos(angle));
            positions.Add(new Point3D(folded * normalX - across * normalY,
                folded * normalY + across * normalX, z));
        }
        return positions;
    }

    private static MeshGeometry3D BuildMesh(Size size)
    {
        var texture = new PointCollection();
        var triangles = new Int32Collection();
        for (var row = 0; row <= Rows; row++)
        for (var column = 0; column <= Columns; column++)
            texture.Add(new Point(column / (double)Columns, row / (double)Rows));
        for (var row = 0; row < Rows; row++)
        for (var column = 0; column < Columns; column++)
        {
            var top = row * (Columns + 1) + column;
            var bottom = top + Columns + 1;
            triangles.Add(top); triangles.Add(bottom); triangles.Add(top + 1);
            triangles.Add(top + 1); triangles.Add(bottom); triangles.Add(bottom + 1);
        }
        return new MeshGeometry3D { Positions = Deform(size, 0), TextureCoordinates = texture, TriangleIndices = triangles };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CompositionTarget.Rendering -= OnRendering;
        _cancellation.Dispose();
        Children.Clear();
        Effect = null;
        _finished.TrySetResult();
    }
}
