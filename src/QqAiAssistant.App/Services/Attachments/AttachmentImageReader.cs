using System.IO;
using System.Security.Cryptography;
using System.Runtime.InteropServices.WindowsRuntime;
using QqAiAssistant.App.Services.Harness;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace QqAiAssistant.App.Services.Attachments;

/// <summary>Creates bounded visual model input in memory; the retained original is never resized or overwritten.</summary>
internal static class AttachmentImageReader
{
    internal const uint MaximumDimension = 2048;
    internal const long InputTokenUpperBound = 32768;
    private static readonly DecodeBudget Decodes = new(WindowsAttachmentOcr.AvailableDecodePixels);

    internal static bool IsGifOriginal(Stream bytes)
    {
        if (bytes.Length < 6) return false;
        Span<byte> header = stackalloc byte[6];
        var originalOffset = bytes.Position;
        try
        {
            bytes.Position = 0;
            bytes.ReadExactly(header);
            return header.SequenceEqual("GIF87a"u8) || header.SequenceEqual("GIF89a"u8);
        }
        finally { bytes.Position = originalOffset; }
    }

    internal static Task<HarnessImageAsset> PrepareAsync(AttachmentDocumentInfo info, byte[] original, CancellationToken token) =>
        PrepareAsync(info, new MemoryStream(original, writable: false), token);

    internal static Task<HarnessImageAsset> PrepareAsync(AttachmentDocumentInfo info, Stream original, CancellationToken token) =>
        Task.Run(async () =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                using var input = new AttachmentReadStream(original).AsRandomAccessStream();
                input.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(input).AsTask(token).ConfigureAwait(false);
                if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0)
                    throw new AttachmentReadException("image_dimensions", "这张图片的尺寸无效，无法解码，原件未改动。");
                using var reservation = await ReserveDecodeAsync(decoder, token).ConfigureAwait(false);
                using var bitmap = await DecodeBoundedBitmapAsync(decoder, token).ConfigureAwait(false);
                var notice = decoder.FrameCount > 1 ? "动态或多帧图片仅发送首帧；未将其余帧算作已读。" :
                    Math.Max(decoder.PixelWidth, decoder.PixelHeight) > MaximumDimension
                        ? "本次发送最长边 2048 像素的视觉副本，原件保持不变。" : string.Empty;
                return await EncodeBitmapAsync(info.Id, bitmap, notice, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (AttachmentReadException) { throw; }
            catch { throw new AttachmentReadException("image_unavailable", "无法生成这张图片的视觉输入，未用 OCR 冒充看图；原件仍保留。"); }
        }, token);

    internal static async ValueTask<IDisposable> ReserveDecodeAsync(BitmapDecoder decoder, CancellationToken token) =>
        await Decodes.ReserveAsync((ulong)decoder.PixelWidth * decoder.PixelHeight, token).ConfigureAwait(false) ??
        throw new AttachmentReadException("image_dimensions", "本机暂没有足够内存解码此图，原件未改动。");

    internal static Task<SoftwareBitmap> DecodeBoundedBitmapAsync(BitmapDecoder decoder, CancellationToken token)
    {
        var scale = Math.Min(1d, MaximumDimension / (double)Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)Math.Max(1, Math.Floor(decoder.PixelWidth * scale)),
            ScaledHeight = (uint)Math.Max(1, Math.Floor(decoder.PixelHeight * scale))
        };
        return decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(token);
    }

    internal static async Task<HarnessImageAsset> EncodeBitmapAsync(string imageId, SoftwareBitmap bitmap, string notice,
        CancellationToken token)
    {
        byte[]? encoded = null;
        var pixels = new byte[checked(bitmap.PixelWidth * bitmap.PixelHeight * 4)];
        try
        {
            token.ThrowIfCancellationRequested();
            // Composite transparency on white before JPEG encoding, preserving visible dark text and lines.
            bitmap.CopyToBuffer(pixels.AsBuffer());
            for (var offset = 0; offset < pixels.Length; offset += 4)
            {
                if ((offset & 65535) == 0) token.ThrowIfCancellationRequested();
                var white = 255 - pixels[offset + 3];
                pixels[offset] = (byte)Math.Min(255, pixels[offset] + white);
                pixels[offset + 1] = (byte)Math.Min(255, pixels[offset + 1] + white);
                pixels[offset + 2] = (byte)Math.Min(255, pixels[offset + 2] + white);
                pixels[offset + 3] = 255;
            }
            using var output = new InMemoryRandomAccessStream();
            var quality = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(0.9f, PropertyType.Single) };
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, quality).AsTask(token).ConfigureAwait(false);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)bitmap.PixelWidth,
                (uint)bitmap.PixelHeight, 96, 96, pixels);
            await encoder.FlushAsync().AsTask(token).ConfigureAwait(false);
            if (output.Size == 0)
                throw new AttachmentReadException("image_unavailable", "未能生成视觉副本，原件仍保留。");
            output.Seek(0);
            using var reader = new DataReader(output.GetInputStreamAt(0));
            await reader.LoadAsync((uint)output.Size).AsTask(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            encoded = new byte[(int)output.Size];
            reader.ReadBytes(encoded);
            return new HarnessImageAsset(imageId, "attachment_" + imageId + "_1", "image/jpeg", encoded,
                InputTokenUpperBound, notice) { PixelWidth = bitmap.PixelWidth, PixelHeight = bitmap.PixelHeight };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pixels);
            if (encoded is not null) CryptographicOperations.ZeroMemory(encoded);
        }
    }

    internal sealed class DecodeBudget(Func<ulong> availablePixels)
    {
        private readonly Lock _gate = new();
        private ulong _leasedPixels;
        private TaskCompletionSource? _released;

        internal async ValueTask<IDisposable?> ReserveAsync(ulong pixels, CancellationToken token)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Task released;
                lock (_gate)
                {
                    var available = availablePixels();
                    if (pixels <= available && _leasedPixels <= available - pixels)
                    {
                        _leasedPixels += pixels;
                        return new Reservation(this, pixels);
                    }
                    // Wait for concurrent conversions before applying the original single-image limit.
                    if (_leasedPixels == 0) return null;
                    _released ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                    released = _released.Task;
                }
                await released.WaitAsync(token).ConfigureAwait(false);
            }
        }

        private void Release(ulong pixels)
        {
            TaskCompletionSource? released;
            lock (_gate)
            {
                _leasedPixels -= pixels;
                released = _released;
                _released = null;
            }
            released?.TrySetResult();
        }

        private sealed class Reservation(DecodeBudget budget, ulong pixels) : IDisposable
        {
            private DecodeBudget? _budget = budget;

            public void Dispose() => Interlocked.Exchange(ref _budget, null)?.Release(pixels);
        }
    }
}
