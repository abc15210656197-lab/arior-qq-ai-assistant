using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using QqAiAssistant.App.Services.Attachments;

namespace QqAiAssistant.App.Services;

internal static class QqImagePreviewEncoder
{
    internal const uint MaximumDimension = 1024;
    internal static async Task<QqImagePreview> EncodeAsync(byte[] original, CancellationToken token)
    {
        byte[]? pixels = null;
        try
        {
            token.ThrowIfCancellationRequested();
            using var input = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(input.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(original);
                await writer.StoreAsync().AsTask(token).ConfigureAwait(false);
                using var detached = writer.DetachStream();
            }
            input.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(input).AsTask(token).ConfigureAwait(false);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 ||
                (ulong)decoder.PixelWidth * decoder.PixelHeight > WindowsAttachmentOcr.MaximumSourcePixels)
                throw new InvalidDataException("Preview dimensions are unavailable.");
            var scale = Math.Min(1d, MaximumDimension / (double)Math.Max(decoder.PixelWidth, decoder.PixelHeight));
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)Math.Max(1, Math.Floor(decoder.PixelWidth * scale)),
                ScaledHeight = (uint)Math.Max(1, Math.Floor(decoder.PixelHeight * scale))
            };
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(token).ConfigureAwait(false);
            if (bitmap.PixelWidth is < 1 or > (int)MaximumDimension || bitmap.PixelHeight is < 1 or > (int)MaximumDimension)
                throw new InvalidDataException("Preview dimensions are unavailable.");
            pixels = new byte[checked(bitmap.PixelWidth * bitmap.PixelHeight * 4)];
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
            var quality = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(0.82f, PropertyType.Single) };
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, quality).AsTask(token).ConfigureAwait(false);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)bitmap.PixelWidth,
                (uint)bitmap.PixelHeight, 96, 96, pixels);
            await encoder.FlushAsync().AsTask(token).ConfigureAwait(false);
            if (output.Size is 0 or > QqImagePreviewService.MaximumPreviewBytes)
                throw new InvalidDataException("Preview exceeds the in-memory size limit.");
            output.Seek(0);
            using var reader = new DataReader(output.GetInputStreamAt(0));
            await reader.LoadAsync((uint)output.Size).AsTask(token).ConfigureAwait(false);
            var bytes = new byte[(int)output.Size]; reader.ReadBytes(bytes);
            return new(bytes, QqImagePreviewState.Ready,
                decoder.FrameCount > 1 ? "动态或多帧图片仅预览首帧。" : scale < 1 ? "预览已缩小；用于提问时单独读取原图。" : string.Empty);
        }
        finally { if (pixels is not null) CryptographicOperations.ZeroMemory(pixels); }
    }
}
