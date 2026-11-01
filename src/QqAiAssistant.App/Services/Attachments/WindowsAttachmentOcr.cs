using Windows.Data.Pdf;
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
    public const int MaximumInputBytes = 100 * 1024 * 1024;
    public const ulong MaximumSourcePixels = 40_000_000;
    public const uint MaximumRenderDimension = 2048;
    private const int MaximumPdfPages = 10_000;

    public Task<string?> ReadImageTextAsync(byte[] image, CancellationToken cancellationToken = default)
    {
        ValidateInput(image);
        return Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var engine = OcrEngine.TryCreateFromUserProfileLanguages();
                if (engine is null) return null;
                using var input = await OpenMemoryAsync(image, cancellationToken).ConfigureAwait(false);
                return await RecognizeAsync(input, engine, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception) { return null; }
        }, cancellationToken);
    }

    public Task<IReadOnlyList<AttachmentOcrPage>> ReadPdfTextAsync(byte[] pdf, IReadOnlyList<int> pages,
        CancellationToken cancellationToken = default)
    {
        ValidateInput(pdf);
        ArgumentNullException.ThrowIfNull(pages);
        if (pages.Count > MaximumPdfPages || pages.Any(page => page < 1) || pages.Distinct().Count() != pages.Count)
            throw new AttachmentReadException("invalid_attachment_pages", "附件页码范围无效。");
        var requested = pages.ToArray();
        return Task.Run<IReadOnlyList<AttachmentOcrPage>>(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (requested.Length == 0) return Array.Empty<AttachmentOcrPage>();
            try
            {
                var engine = OcrEngine.TryCreateFromUserProfileLanguages();
                if (engine is null) return UnreadPages(requested);
                using var input = await OpenMemoryAsync(pdf, cancellationToken).ConfigureAwait(false);
                var document = await PdfDocument.LoadFromStreamAsync(input).AsTask(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                var results = new List<AttachmentOcrPage>(requested.Length);
                foreach (var number in requested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (number > document.PageCount)
                    {
                        results.Add(new(number, null));
                        continue;
                    }
                    string? text = null;
                    try
                    {
                        using var page = document.GetPage((uint)(number - 1));
                        var size = page.Size;
                        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0)
                        {
                            results.Add(new(number, null));
                            continue;
                        }
                        var scale = MaximumRenderDimension / Math.Max(size.Width, size.Height);
                        var width = (uint)Math.Clamp(Math.Round(size.Width * scale), 1, MaximumRenderDimension);
                        var height = (uint)Math.Clamp(Math.Round(size.Height * scale), 1, MaximumRenderDimension);
                        using var rendered = new InMemoryRandomAccessStream();
                        await page.RenderToStreamAsync(rendered, new PdfPageRenderOptions
                        {
                            DestinationWidth = width,
                            DestinationHeight = height
                        }).AsTask(cancellationToken).ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        // Rendering has a fixed pixel ceiling; retain a separate encoded-byte ceiling as well.
                        if (rendered.Size <= MaximumInputBytes)
                        {
                            rendered.Seek(0);
                            text = await RecognizeAsync(rendered, engine, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception) { /* Keep this page explicitly without OCR text and continue other pages. */ }
                    results.Add(new(number, text));
                }
                return results.AsReadOnly();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception) { return UnreadPages(requested); }
        }, cancellationToken);
    }

    private static async Task<string?> RecognizeAsync(IRandomAccessStream stream, OcrEngine engine,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken).ConfigureAwait(false);
        var width = decoder.PixelWidth;
        var height = decoder.PixelHeight;
        if (width == 0 || height == 0 || (ulong)width * height > MaximumSourcePixels) return null;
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
        cancellationToken.ThrowIfCancellationRequested();
        var result = await engine.RecognizeAsync(bitmap).AsTask(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return string.IsNullOrWhiteSpace(result.Text) ? null : result.Text;
    }

    private static async Task<InMemoryRandomAccessStream> OpenMemoryAsync(byte[] bytes,
        CancellationToken cancellationToken)
    {
        var input = new InMemoryRandomAccessStream();
        try
        {
            using var writer = new DataWriter(input.GetOutputStreamAt(0));
            writer.WriteBytes(bytes);
            await writer.StoreAsync().AsTask(cancellationToken).ConfigureAwait(false);
            await writer.FlushAsync().AsTask(cancellationToken).ConfigureAwait(false);
            using var detached = writer.DetachStream();
            input.Seek(0);
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    private static IReadOnlyList<AttachmentOcrPage> UnreadPages(IEnumerable<int> pages) =>
        Array.AsReadOnly(pages.Select(page => new AttachmentOcrPage(page, null)).ToArray());

    private static void ValidateInput(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length > MaximumInputBytes)
            throw new AttachmentReadException("attachment_too_large", "附件超过本机解析大小限制。");
    }
}
