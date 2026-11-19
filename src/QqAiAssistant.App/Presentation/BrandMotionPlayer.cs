using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace QqAiAssistant.App.Presentation;

internal sealed class BrandMotionPlayer : IDisposable
{
    private const int LoadingFramesPerSecond = 30;
    private const double OpeningInitialSpeed = 0.30;
    private const double OpeningAccelerationSeconds = 0.50;
    private static readonly Lazy<BitmapSource> Still = new(() => LoadStill("Logo"));
    private static readonly Lazy<BitmapSource> LoadingStill = new(() => LoadStill("LoadingStill"));
    private static readonly Lazy<Task<ImageSource[]>> Entrance = new(() => Task.Run(BrandEntranceFrames.Load));
    private static readonly Lazy<Task<BitmapSource[]>> Loading = new(() => Task.Run(() => Load("Loading", 132, 192)));

    private readonly DispatcherTimer _timer;
    private readonly Action<ImageSource> _showFrame;
    private readonly Stopwatch _elapsed = new();
    private ImageSource[] _frames = [];
    private TaskCompletionSource? _playback;
    private Action<double>? _openingProgress;
    private TimeSpan? _openingRenderStart;
    private int _frameIndex;

    internal BrandMotionPlayer(Dispatcher dispatcher, Action<ImageSource> showFrame)
    {
        _showFrame = showFrame;
        _timer = new DispatcherTimer(DispatcherPriority.Render, dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += OnTick;
    }

    internal static BitmapSource Logo => Still.Value;
    internal static BitmapSource LoadingLogo => LoadingStill.Value;
    internal static Task<ImageSource[]> LoadEntranceAsync(CancellationToken cancellationToken = default) =>
        Entrance.Value.WaitAsync(cancellationToken);
    internal static Task<BitmapSource[]> LoadLoadingAsync() => Loading.Value;

    internal async Task PlayOnceAsync(ImageSource[] frames, Action<double> updateProgress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Stop();
        if (!SystemParameters.ClientAreaAnimation)
        {
            _showFrame(Logo);
            return;
        }
        var playback = _playback = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _openingProgress = updateProgress;
            updateProgress(0);
            ShowFirstFrame(frames);
            CompositionTarget.Rendering += OnTick;
            await playback.Task.WaitAsync(token);
        }
        finally { if (ReferenceEquals(_playback, playback)) Stop(); }
    }

    internal void StartLoop(BitmapSource[] frames)
    {
        Stop();
        if (!SystemParameters.ClientAreaAnimation)
        {
            _showFrame(Logo);
            return;
        }
        ShowFirstFrame(frames);
        _elapsed.Restart();
        _timer.Start();
    }

    private void ShowFirstFrame(ImageSource[] frames)
    {
        _frames = frames;
        _frameIndex = 0;
        _showFrame(frames[0]);
    }

    internal void Stop()
    {
        _timer.Stop();
        if (_playback is not null) CompositionTarget.Rendering -= OnTick;
        _elapsed.Reset();
        _frames = [];
        _openingProgress = null;
        _openingRenderStart = null;
        var playback = _playback;
        _playback = null;
        playback?.TrySetResult();
    }

    private void OnTick(object? sender, EventArgs args)
    {
        if (_frames.Length == 0) return;
        var seconds = _elapsed.Elapsed.TotalSeconds;
        var framesPerSecond = LoadingFramesPerSecond;
        if (args is RenderingEventArgs render)
        {
            _openingRenderStart ??= render.RenderingTime;
            seconds = OpeningPlaybackSeconds((render.RenderingTime - _openingRenderStart.Value).TotalSeconds);
            framesPerSecond = BrandEntranceFrames.FramesPerSecond;
        }
        var index = (long)(seconds * framesPerSecond);
        if (_playback is not null && index >= _frames.Length)
        {
            _showFrame(_frames[^1]);
            Stop();
            return;
        }
        _openingProgress?.Invoke(seconds);
        var next = (int)(index % _frames.Length);
        if (_frameIndex == next) return;
        _frameIndex = next;
        _showFrame(_frames[next]);
    }

    internal static double OpeningPlaybackSeconds(double elapsed)
    {
        if (elapsed <= 0) return 0;
        var speedGain = 1 - OpeningInitialSpeed;
        if (elapsed >= OpeningAccelerationSeconds)
            return elapsed - OpeningAccelerationSeconds * speedGain / 2;

        // Integrate the eased speed so the vector, expansion and crossfade stay on one clock.
        var fraction = elapsed / OpeningAccelerationSeconds;
        var acceleration = fraction * fraction * fraction * (1 - fraction / 2);
        return OpeningInitialSpeed * elapsed + speedGain * OpeningAccelerationSeconds * acceleration;
    }

    private static BitmapSource LoadStill(string name)
    {
        var image = BitmapFrame.Create(new Uri(
                $"pack://application:,,,/QqAiAssistant.App;component/Assets/Brand/FinalMotion/{name}.png"),
            BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        image.Freeze();
        return image;
    }

    private static BitmapSource[] Load(string name, int count, int pixels)
    {
        using var stream = typeof(BrandMotionPlayer).Assembly.GetManifestResourceStream($"brand.{name}.zip")
            ?? throw new InvalidDataException("The embedded Arior animation is missing.");
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        if (archive.Entries.Count != count) throw new InvalidDataException("The Arior animation frame count is invalid.");
        var frames = new BitmapSource[count];
        for (var index = 0; index < frames.Length; index++)
        {
            var entry = archive.GetEntry(index.ToString("000", CultureInfo.InvariantCulture) + ".png");
            if (entry is null || entry.Length is < 1 or > 1024 * 1024)
                throw new InvalidDataException("The Arior animation contains an invalid frame.");
            using var data = entry.Open();
            using var image = new MemoryStream((int)entry.Length);
            data.CopyTo(image);
            image.Position = 0;
            var bitmap = BitmapFrame.Create(image, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (bitmap.PixelWidth != pixels || bitmap.PixelHeight != pixels)
                throw new InvalidDataException("The Arior animation frame size is invalid.");
            bitmap.Freeze();
            frames[index] = bitmap;
        }
        return frames;
    }

    public void Dispose()
    {
        Stop();
        _timer.Tick -= OnTick;
    }
}
