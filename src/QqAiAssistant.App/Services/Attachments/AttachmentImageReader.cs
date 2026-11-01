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
    internal static Task<HarnessImageAsset> PrepareAsync(AttachmentDocumentInfo info, byte[] original, CancellationToken token) =>
        Task.Run(async () =>
        {
            byte[]? pixels = null; byte[]? encoded = null;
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
                    throw new AttachmentReadException("image_dimensions", "图片像素过大，未发送给模型；请缩小图片后重新选择。");
                var scale = Math.Min(1d, MaximumDimension / (double)Math.Max(decoder.PixelWidth, decoder.PixelHeight));
                var transform = new BitmapTransform
                {
                    ScaledWidth = (uint)Math.Max(1, Math.Floor(decoder.PixelWidth * scale)),
                    ScaledHeight = (uint)Math.Max(1, Math.Floor(decoder.PixelHeight * scale))
                };
                using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(token).ConfigureAwait(false);
                // Composite transparency on white before JPEG encoding, preserving visible dark text/lines.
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
                var quality = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(0.9f, PropertyType.Single) };
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, quality).AsTask(token).ConfigureAwait(false);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)bitmap.PixelWidth,
                    (uint)bitmap.PixelHeight, 96, 96, pixels);
                await encoder.FlushAsync().AsTask(token).ConfigureAwait(false);
                if (output.Size is 0 or > 2 * 1024 * 1024)
                    throw new AttachmentReadException("image_size", "图片规范化后仍超过 2 MiB，请分辨率缩小后重新选择；原件已保留。");
                output.Seek(0);
                using var reader = new DataReader(output.GetInputStreamAt(0));
                await reader.LoadAsync((uint)output.Size).AsTask(token).ConfigureAwait(false);
                encoded = new byte[(int)output.Size]; reader.ReadBytes(encoded);
                var notice = decoder.FrameCount > 1 ? "动态或多帧图片仅发送首帧；未将其余帧算作已读。" :
                    scale < 1 ? "本次发送最长边 2048 像素的视觉副本，原件保持不变。" : string.Empty;
                return new HarnessImageAsset(info.Id, "attachment_" + info.Id + "_1", "image/jpeg", encoded,
                    InputTokenUpperBound, notice);
            }
            catch (OperationCanceledException) { throw; }
            catch (AttachmentReadException) { throw; }
            catch { throw new AttachmentReadException("image_unavailable", "无法生成这张图片的视觉输入，未用 OCR 冒充看图；原件仍保留。"); }
            finally
            {
                if (pixels is not null) CryptographicOperations.ZeroMemory(pixels);
                if (encoded is not null) CryptographicOperations.ZeroMemory(encoded);
            }
        }, token);
}
