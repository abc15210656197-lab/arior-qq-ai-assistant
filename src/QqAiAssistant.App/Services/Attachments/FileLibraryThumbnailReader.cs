using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using NativeBitmapDecoder = Windows.Graphics.Imaging.BitmapDecoder;

namespace QqAiAssistant.App.Services.Attachments;

/// <summary>Small display-only previews. No temporary files, OCR, external relationships, models or Office processes.</summary>
internal static class FileLibraryThumbnailReader
{
    internal const uint MaximumDimension = 320;
    internal const long MaximumOriginalBytes = 64L * 1024 * 1024;
    internal const long MaximumJpegBytes = 256L * 1024 * 1024;
    private const ulong MaximumSourcePixels = 32_000_000;
    private const ulong MaximumJpegPixels = 160_000_000;
    private const int MaximumEmbeddedBytes = 2 * 1024 * 1024;
    private static readonly string[] EmbeddedNames =
        ["docProps/thumbnail.jpeg", "docProps/thumbnail.jpg", "docProps/thumbnail.png",
         "docProps/thumbnail.bmp", "docProps/thumbnail.gif", "docProps/thumbnail.tiff", "docProps/thumbnail.tif"];

    internal static bool Supports(string format) => AttachmentWorkspace.IsImageFormat(format) || format is "pdf" or "docx" or "pptx" or "xlsx";

    internal static Task<BitmapSource?> ReadAsync(Stream original, string format, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(original);
        token.ThrowIfCancellationRequested();
        var isJpeg = format is "jpg" or "jpeg";
        var maximumBytes = isJpeg ? MaximumJpegBytes : MaximumOriginalBytes;
        if (!Supports(format) || !original.CanRead || !original.CanSeek || original.Length < 1 || original.Length > maximumBytes)
            return Task.FromResult<BitmapSource?>(null);
        return Task.Run(async () =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            var cancellation = deadline.Token;
            try
            {
                using var input = new ThumbnailReadStream(original, maximumBytes * 4, cancellation);
                input.Position = 0;
                var image = format switch
                {
                    "pdf" => await ReadPdfAsync(input, cancellation).ConfigureAwait(false),
                    "docx" or "pptx" or "xlsx" => await ReadOfficeAsync(input, cancellation).ConfigureAwait(false),
                    _ => await ReadImageAsync(input, cancellation, preferCameraPreview: isJpeg).ConfigureAwait(false)
                };
                if (image is null && format == "xlsx")
                {
                    input.Position = 0;
                    image = FileLibrarySpreadsheetPreview.Read(input, cancellation);
                }
                cancellation.ThrowIfCancellationRequested();
                return image;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { return null; }
        }, token);
    }

    private static async Task<BitmapSource?> ReadImageAsync(Stream source, CancellationToken token, bool preferCameraPreview = false)
    {
        using var input = new AttachmentReadStream(source).AsRandomAccessStream();
        input.Seek(0);
        var decoder = await NativeBitmapDecoder.CreateAsync(input).AsTask(token).ConfigureAwait(false);
        var pixels = (ulong)decoder.PixelWidth * decoder.PixelHeight;
        var cameraJpeg = preferCameraPreview && decoder.DecoderInformation.CodecId == NativeBitmapDecoder.JpegDecoderId;
        if (cameraJpeg && (pixels > MaximumSourcePixels || source.Length > MaximumOriginalBytes))
        {
            var preview = await ReadEmbeddedCameraPreviewAsync(decoder, token).ConfigureAwait(false);
            if (preview is not null) return preview;
        }
        if (pixels > (cameraJpeg ? MaximumJpegPixels : MaximumSourcePixels) ||
            !WindowsAttachmentOcr.CanDecode(decoder.PixelWidth, decoder.PixelHeight)) return null;
        return await ReadScaledBitmapAsync(decoder, token).ConfigureAwait(false);
    }

    private static async Task<BitmapSource?> ReadEmbeddedCameraPreviewAsync(NativeBitmapDecoder decoder, CancellationToken token)
    {
        try
        {
            using var thumbnail = await decoder.GetThumbnailAsync().AsTask(token).ConfigureAwait(false);
            if (thumbnail.Size is 0 or > MaximumEmbeddedBytes) return null;
            var previewDecoder = await NativeBitmapDecoder.CreateAsync(thumbnail).AsTask(token).ConfigureAwait(false);
            var pixels = (ulong)previewDecoder.PixelWidth * previewDecoder.PixelHeight;
            if (pixels is 0 or > MaximumSourcePixels ||
                !WindowsAttachmentOcr.CanDecode(previewDecoder.PixelWidth, previewDecoder.PixelHeight)) return null;
            var image = await ReadScaledBitmapAsync(previewDecoder, token).ConfigureAwait(false);
            if (image is null) return null;

            // EXIF thumbnails can lack orientation metadata. Use them when their aspect
            // ratio agrees with the oriented original, otherwise decode the original.
            var ratio = (double)decoder.OrientedPixelWidth / decoder.OrientedPixelHeight;
            var previewRatio = (double)image.PixelWidth / image.PixelHeight;
            return Math.Abs(previewRatio / ratio - 1) <= 0.1 ? image : null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private static async Task<BitmapSource?> ReadScaledBitmapAsync(NativeBitmapDecoder decoder, CancellationToken token)
    {
        var scale = Math.Min(1d, MaximumDimension / (double)Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)Math.Max(1, Math.Floor(decoder.PixelWidth * scale)),
            ScaledHeight = (uint)Math.Max(1, Math.Floor(decoder.PixelHeight * scale))
        };
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (bitmap.PixelWidth is < 1 or > (int)MaximumDimension || bitmap.PixelHeight is < 1 or > (int)MaximumDimension) return null;
        var pixels = new byte[checked(bitmap.PixelWidth * bitmap.PixelHeight * 4)];
        try
        {
            bitmap.CopyToBuffer(pixels.AsBuffer());
            var image = BitmapSource.Create(bitmap.PixelWidth, bitmap.PixelHeight, 96, 96, PixelFormats.Pbgra32,
                null, pixels, checked(bitmap.PixelWidth * 4));
            image.Freeze();
            return image;
        }
        finally { CryptographicOperations.ZeroMemory(pixels); }
    }

    private static async Task<BitmapSource?> ReadPdfAsync(Stream source, CancellationToken token)
    {
        using var input = new AttachmentReadStream(source).AsRandomAccessStream();
        input.Seek(0);
        var document = await PdfDocument.LoadFromStreamAsync(input).AsTask(token).ConfigureAwait(false);
        if (document.PageCount is < 1 or > AttachmentPdfPageReader.MaximumPages) return null;
        using var page = document.GetPage(0);
        var size = page.Size;
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0) return null;
        var scale = MaximumDimension / Math.Max(size.Width, size.Height);
        using var rendered = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(rendered, new PdfPageRenderOptions
        {
            DestinationWidth = (uint)Math.Clamp(Math.Floor(size.Width * scale), 1, MaximumDimension),
            DestinationHeight = (uint)Math.Clamp(Math.Floor(size.Height * scale), 1, MaximumDimension)
        }).AsTask(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (rendered.Size is 0 or > MaximumEmbeddedBytes) return null;
        rendered.Seek(0);
        using var stream = rendered.AsStreamForRead();
        return await ReadImageAsync(stream, token).ConfigureAwait(false);
    }

    private static async Task<BitmapSource?> ReadOfficeAsync(Stream source, CancellationToken token)
    {
        using var package = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        if (package.Entries.Count > 10_000) return null;
        // Exact internal package parts only. Never follow relationships, linked images or macros.
        var candidates = package.Entries.Where(entry => EmbeddedNames.Contains(entry.FullName, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (candidates.Length == 0 || candidates.GroupBy(entry => entry.FullName, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() != 1)) return null;
        foreach (var entry in candidates.OrderBy(entry => Array.FindIndex(EmbeddedNames, name => name.Equals(entry.FullName, StringComparison.OrdinalIgnoreCase))))
        {
            token.ThrowIfCancellationRequested();
            if (entry.Length is < 1 or > MaximumEmbeddedBytes) continue;
            var bytes = new byte[checked((int)entry.Length)];
            try
            {
                using var compressed = entry.Open();
                await compressed.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                if (compressed.ReadByte() != -1) return null;
                using var image = new MemoryStream(bytes, writable: false);
                var result = await ReadImageAsync(image, token).ConfigureAwait(false);
                if (result is not null) return result;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        return null;
    }

    private sealed class ThumbnailReadStream(Stream source, long readBudget, CancellationToken token) : Stream
    {
        private long _remaining = readBudget;
        public override bool CanRead => source.CanRead;
        public override bool CanSeek => source.CanSeek;
        public override bool CanWrite => false;
        public override long Length => source.Length;
        public override long Position { get => source.Position; set { token.ThrowIfCancellationRequested(); source.Position = value; } }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            if (_remaining <= 0) throw new InvalidDataException("Thumbnail read limit reached.");
            var read = source.Read(buffer[..(int)Math.Min(buffer.Length, _remaining)]);
            _remaining -= read;
            return read;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); return ValueTask.FromResult(Read(buffer.Span)); }
        public override long Seek(long offset, SeekOrigin origin) { token.ThrowIfCancellationRequested(); return source.Seek(offset, origin); }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
