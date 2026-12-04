using System.IO;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace QqAiAssistant.App.Services.Attachments;

/// <summary>Only recognized text, never a claim to understand an image's visual contents.</summary>
public sealed record AttachmentOcrPage(int Page, string? Text);

public interface IAttachmentOcr
{
    Task<string?> ReadImageTextAsync(byte[] image, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AttachmentOcrPage>> ReadPdfTextAsync(byte[] pdf, IReadOnlyList<int> pages,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// In-memory Windows OCR and PDF rendering. Missing language support or an unsupported
/// image returns no text so callers can retain an explicit unread-visual status.
/// No temporary files, cloud OCR, model requests or external processes are involved.
/// </summary>
public sealed class WindowsAttachmentOcr : IAttachmentOcr
{
    public const uint MaximumRenderDimension = 2048;
    private const int MaximumPdfPages = 10_000;
    private static readonly TimeSpan ImageOcrTimeout = TimeSpan.FromSeconds(5);
    private static OcrEngine? _idleEngine;

    public Task<string?> ReadImageTextAsync(byte[] image, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        return ReadImageTextAsync(new MemoryStream(image, writable: false), cancellationToken);
    }

    internal Task<string?> ReadImageLinesAsync(byte[] image, CancellationToken cancellationToken) =>
        ReadImageTextAsync(new MemoryStream(image, writable: false), cancellationToken, preserveLines: true);

    internal Task<string?> ReadImageTextAsync(Stream image, CancellationToken cancellationToken = default, bool preserveLines = false)
    {
        return Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(ImageOcrTimeout);
                return await WithEngineAsync(async engine =>
                {
                    using var input = new AttachmentReadStream(image).AsRandomAccessStream();
                    return await RecognizeImageAsync(input, engine, timeout.Token, preserveLines).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception) { return null; }
        }, cancellationToken);
    }

    public Task<IReadOnlyList<AttachmentOcrPage>> ReadPdfTextAsync(byte[] pdf, IReadOnlyList<int> pages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return ReadPdfTextAsync(new MemoryStream(pdf, writable: false), pages, cancellationToken);
    }

    internal Task<IReadOnlyList<AttachmentOcrPage>> ReadPdfTextAsync(Stream pdf, IReadOnlyList<int> pages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pages);
        if (pages.Count > MaximumPdfPages || pages.Any(page => page < 1) || pages.Distinct().Count() != pages.Count)
            throw new AttachmentReadException("invalid_attachment_pages", "附件页码范围无效。");
        var requested = pages.ToArray();
        return Task.Run<IReadOnlyList<AttachmentOcrPage>>(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var renderer = new AttachmentPdfPageReader.RenderSession(pdf, fullRead: true);
            var results = new List<AttachmentOcrPage>(requested.Length);
            foreach (var number in requested)
            {
                var text = await ReadPdfPageTextAsync(renderer, number, cancellationToken).ConfigureAwait(false);
                results.Add(new(number, text));
                renderer.ReleasePage();
            }
            return results.AsReadOnly();
        }, cancellationToken);
    }

    internal static async Task<string?> ReadPdfPageTextAsync(AttachmentPdfPageReader.RenderSession renderer, int page,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            return await WithEngineAsync(async engine =>
            {
                var bitmap = await renderer.GetBitmapAsync(page, token).ConfigureAwait(false);
                var maximum = OcrEngine.MaxImageDimension;
                if (maximum == 0) return null;
                var largest = Math.Max(bitmap.PixelWidth, bitmap.PixelHeight);
                if (largest <= maximum)
                    return await RecognizeBitmapAsync(bitmap, engine, token, preserveLines: false).ConfigureAwait(false);

                // On an engine with a smaller limit, scale the existing raster for OCR without rendering the PDF again.
                var scale = maximum / (double)largest;
                using var raster = new InMemoryRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, raster).AsTask(token).ConfigureAwait(false);
                encoder.SetSoftwareBitmap(bitmap);
                encoder.BitmapTransform.ScaledWidth = (uint)Math.Max(1, Math.Floor(bitmap.PixelWidth * scale));
                encoder.BitmapTransform.ScaledHeight = (uint)Math.Max(1, Math.Floor(bitmap.PixelHeight * scale));
                await encoder.FlushAsync().AsTask(token).ConfigureAwait(false);
                raster.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(raster).AsTask(token).ConfigureAwait(false);
                using var resized = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied)
                    .AsTask(token).ConfigureAwait(false);
                return await RecognizeBitmapAsync(resized, engine, token, preserveLines: false).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    private static async Task<string?> WithEngineAsync(Func<OcrEngine, Task<string?>> read)
    {
        // At most one idle engine is retained. Concurrent jobs each get exclusive use of their engine.
        var engine = Interlocked.Exchange(ref _idleEngine, null) ?? OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine is null) return null;
        var text = await read(engine).ConfigureAwait(false);
        // A failed or cancelled operation drops its rented engine so the next job can recreate it.
        Interlocked.CompareExchange(ref _idleEngine, engine, null);
        return text;
    }

    private static async Task<string?> RecognizeImageAsync(IRandomAccessStream stream, OcrEngine engine,
        CancellationToken cancellationToken, bool preserveLines = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken).ConfigureAwait(false);
        var width = decoder.PixelWidth;
        var height = decoder.PixelHeight;
        if (!CanDecode(width, height)) return null;
        var maximum = Math.Min(MaximumRenderDimension, OcrEngine.MaxImageDimension);
        if (maximum == 0) return null;
        var scale = Math.Min(1d, maximum / (double)Math.Max(width, height));
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)Math.Max(1, Math.Floor(width * scale)),
            ScaledHeight = (uint)Math.Max(1, Math.Floor(height * scale))
        };
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask(cancellationToken).ConfigureAwait(false);
        return await RecognizeBitmapAsync(bitmap, engine, cancellationToken, preserveLines).ConfigureAwait(false);
    }

    private static async Task<string?> RecognizeBitmapAsync(SoftwareBitmap bitmap, OcrEngine engine,
        CancellationToken cancellationToken, bool preserveLines)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await engine.RecognizeAsync(bitmap).AsTask(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return string.IsNullOrWhiteSpace(result.Text) ? null :
            preserveLines ? string.Join('\n', result.Lines.Select(line => line.Text)) : result.Text;
    }

    internal static bool CanDecode(uint width, uint height) =>
        width != 0 && height != 0 && (ulong)width * height <= AvailableDecodePixels();

    internal static ulong AvailableDecodePixels()
    {
        var memory = new NativeMemoryStatus { Length = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMemoryStatus>() };
        var budget = GlobalMemoryStatusEx(ref memory)
            ? Math.Min(memory.AvailablePhysical, memory.AvailableCommit) / 2
            : (ulong)Math.Max(0, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes) / 3;
        // WIC may decode the whole source before applying the scaled transform.
        return budget / 8;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeMemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalCommit, AvailableCommit, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref NativeMemoryStatus status);

}
