using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QqAiAssistant.App.Presentation;

internal sealed class StartupLandmarkLoop : IAsyncDisposable
{
    private const int FramesPerSecond = 60;
    private const int FrameWidth = 2560;
    private const int FrameHeight = 840;
    private const int FrameSize = FrameWidth * FrameHeight;
    private const int BufferSize = 8;
    private const int LoopFrameCount = 960;
    // The incoming meteor has cleared the previous landmark and precedes 北大楼's first strokes.
    private const int ColdStartFrame = 834;
    private static readonly Int32Rect FrameBounds = new(0, 0, FrameWidth, FrameHeight);
    private static readonly Duration BitmapLockBudget = new(TimeSpan.FromMilliseconds(2));
    private readonly Channel<Frame> _frames = Channel.CreateBounded<Frame>(
        new BoundedChannelOptions(BufferSize) { SingleReader = true, SingleWriter = true });
    private readonly CancellationTokenSource _lifetime;
    private readonly Task _producer;
    private byte[] _rgba = [];
    private bool _handoffRequested;

    internal StartupLandmarkLoop(CancellationToken token)
    {
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        _producer = Task.Run(() => DecodeAsync(_lifetime.Token));
    }

    internal WriteableBitmap? TryPrepare() =>
        _frames.Reader.TryRead(out var first) ? CreateFirstBitmap(first) : null;

    internal async Task<WriteableBitmap> PrepareAsync(CancellationToken token) =>
        CreateFirstBitmap(await _frames.Reader.ReadAsync(token));

    private WriteableBitmap CreateFirstBitmap(Frame first)
    {
        try
        {
            var colors = new Color[256];
            for (var index = 0; index < colors.Length; index++)
            {
                var offset = index * 4;
                colors[index] = Color.FromArgb(_rgba[offset + 3], _rgba[offset], _rgba[offset + 1], _rgba[offset + 2]);
            }
            var bitmap = new WriteableBitmap(FrameWidth, FrameHeight, 96, 96, PixelFormats.Indexed8, new BitmapPalette(colors));
            bitmap.WritePixels(FrameBounds, first.Pixels, FrameWidth, 0);
            return bitmap;
        }
        finally { ArrayPool<byte>.Shared.Return(first.Pixels); }
    }

    internal void RequestHandoff() => _handoffRequested = true;

    internal async Task PlayAsync(WriteableBitmap bitmap, Action frameAdvanced, CancellationToken token)
    {
        var clock = new Stopwatch();
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TimeSpan? lastRenderingTime = null;
        long origin = 0;
        long current = 0;
        var drawnFrame = ColdStartFrame;
        CompositionTarget.Rendering += OnRendering;
        try
        {
            var completed = await Task.WhenAny(_frames.Reader.Completion, settled.Task).WaitAsync(token);
            await completed;
        }
        finally { CompositionTarget.Rendering -= OnRendering; }

        void OnRendering(object? sender, EventArgs args)
        {
            if (args is not RenderingEventArgs render || render.RenderingTime == lastRenderingTime) return;
            lastRenderingTime = render.RenderingTime;
            // The bitmap already held this fully drawn frame in the preceding
            // render pass. Leave it in place for the main window's frozen cover.
            if (_handoffRequested && IsFullyDrawn(drawnFrame))
            {
                settled.TrySetResult();
                return;
            }
            clock.Start();
            var next = origin + (long)(clock.Elapsed.TotalSeconds * FramesPerSecond);
            if (next - current > BufferSize)
            {
                next = origin = current + 1;
                clock.Restart();
            }
            if (current >= next || !_frames.Reader.TryPeek(out _) || !bitmap.TryLock(BitmapLockBudget)) return;
            byte[]? pixels = null;
            var changed = Rect.Empty;
            try
            {
                while (current < next && _frames.Reader.TryRead(out var frame))
                {
                    if (pixels is not null) ArrayPool<byte>.Shared.Return(pixels);
                    pixels = frame.Pixels;
                    changed.Union(frame.Changed);
                    current++;
                    drawnFrame = frame.Index;
                    if (_handoffRequested && IsFullyDrawn(drawnFrame)) break;
                }
                if (pixels is not null && !changed.IsEmpty)
                {
                    var rect = new Int32Rect((int)changed.X, (int)changed.Y, (int)changed.Width, (int)changed.Height);
                    bitmap.WritePixels(rect, pixels, FrameWidth, rect.X, rect.Y);
                }
                if (pixels is not null) frameAdvanced();
            }
            finally
            {
                bitmap.Unlock();
                if (pixels is not null) ArrayPool<byte>.Shared.Return(pixels);
            }
        }
    }

    // In the authored 960-frame loop these are the four intervals where the
    // complete line drawings are held. The first interval wraps at frame 959.
    private static bool IsFullyDrawn(int frame) => frame is
        >= 942 or <= 32 or >= 220 and <= 270 or >= 462 and <= 512 or >= 703 and <= 753;

    private async Task DecodeAsync(CancellationToken token)
    {
        try
        {
            using var resource = typeof(StartupLandmarkLoop).Assembly.GetManifestResourceStream("landmarks.StartupLoop.zip")
                ?? throw new InvalidDataException("The startup landmark loop is missing.");
            using var archive = new ZipArchive(resource, ZipArchiveMode.Read);
            using (var palette = OpenEntry(archive, "palette.rgba", 256 * 4))
            {
                _rgba = new byte[256 * 4];
                palette.ReadExactly(_rgba);
            }
            var frameCount = archive.Entries.Count - 2;
            if (frameCount != LoopFrameCount)
                throw new InvalidDataException("The startup landmark loop has an invalid frame count.");
            var changed = LoadChangedRects(archive, frameCount);
            // CreateFirstBitmap paints the rotated first frame in full. Subsequent
            // frames keep their original neighbors and dirty rectangles.
            var start = ColdStartFrame;
            while (true)
            {
                for (var index = start; index < frameCount; index++)
                {
                    token.ThrowIfCancellationRequested();
                    var name = index.ToString("000", CultureInfo.InvariantCulture) + ".raw";
                    byte[]? buffer = ArrayPool<byte>.Shared.Rent(FrameSize);
                    try
                    {
                        using (var stream = OpenEntry(archive, name, FrameSize))
                            stream.ReadExactly(buffer.AsSpan(0, FrameSize));
                        await _frames.Writer.WriteAsync(new Frame(index, buffer, changed[index]), token).ConfigureAwait(false);
                        buffer = null;
                    }
                    finally
                    {
                        if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer);
                    }
                }
                start = 0;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { _frames.Writer.TryComplete(); }
        catch (Exception exception) { _frames.Writer.TryComplete(exception); }
    }

    private static Stream OpenEntry(ZipArchive archive, string name, int length)
    {
        var entry = archive.GetEntry(name);
        if (entry is null || entry.Length != length)
            throw new InvalidDataException("A startup landmark asset is missing or has an invalid size.");
        return entry.Open();
    }

    private static Rect[] LoadChangedRects(ZipArchive archive, int count)
    {
        const int recordSize = 8;
        var data = new byte[count * recordSize];
        using (var stream = OpenEntry(archive, "dirty.rects", data.Length)) stream.ReadExactly(data);
        var rects = new Rect[count];
        for (var index = 0; index < rects.Length; index++)
        {
            var offset = index * recordSize;
            var x = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
            var y = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 2));
            var width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 4));
            var height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 6));
            if (x + width > FrameWidth || y + height > FrameHeight || (width == 0) != (height == 0))
                throw new InvalidDataException("A startup landmark frame has invalid changed bounds.");
            rects[index] = width == 0 ? Rect.Empty : new Rect(x, y, width, height);
        }
        return rects;
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        await _producer.ConfigureAwait(false);
        while (_frames.Reader.TryRead(out var frame)) ArrayPool<byte>.Shared.Return(frame.Pixels);
        _lifetime.Dispose();
    }

    private readonly record struct Frame(int Index, byte[] Pixels, Rect Changed);
}
