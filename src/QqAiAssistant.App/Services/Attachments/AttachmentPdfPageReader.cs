using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.Harness;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace QqAiAssistant.App.Services.Attachments;

internal sealed record AttachmentPdfPageVisual(HarnessImageAsset Image, int Page, int PageCount, string SourceMessageId);

/// <summary>Renders one already-authorized PDF page in memory. It opens no paths, links, or external programs.</summary>
internal static class AttachmentPdfPageReader
{
    internal const int MaximumPages = 10_000;

    internal static string ImageId(string documentId, int page) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        documentId + "\npdf-page:" + page.ToString(CultureInfo.InvariantCulture))));

    internal static Task<AttachmentPdfPageVisual> PrepareAsync(AttachmentDocumentInfo info, byte[] original,
        int page, CancellationToken token, string? sourceMessageId = null) =>
        PrepareAsync(info, new MemoryStream(original, writable: false), page, token, sourceMessageId);

    internal static Task<AttachmentPdfPageVisual> PrepareAsync(AttachmentDocumentInfo info, Stream original,
        int page, CancellationToken token, string? sourceMessageId = null, bool fullRead = false)
    {
        var source = ValidateRequest(info, original, page, token, sourceMessageId, fullRead);
        return Task.Run(async () =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var cancellation = deadline.Token;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                using var input = new AttachmentReadStream(original).AsRandomAccessStream();
                input.Seek(0);
                var document = await PdfDocument.LoadFromStreamAsync(input).AsTask(cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                if (document.PageCount < 1 || document.PageCount > int.MaxValue || !fullRead && document.PageCount > MaximumPages)
                    throw new AttachmentReadException("pdf_page_limit", "PDF 页数超出本机视觉读取范围。");
                if ((uint)page > document.PageCount)
                    throw new AttachmentReadException("invalid_file_page", "这个 PDF 页面不存在。");
                using var pdfPage = document.GetPage((uint)(page - 1));
                var size = pdfPage.Size;
                if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0)
                    throw new AttachmentReadException("pdf_page_unavailable", "PDF 页面尺寸无效，未生成视觉输入。");
                var scale = AttachmentImageReader.MaximumDimension / Math.Max(size.Width, size.Height);
                var width = (uint)Math.Clamp(Math.Floor(size.Width * scale), 1, AttachmentImageReader.MaximumDimension);
                var height = (uint)Math.Clamp(Math.Floor(size.Height * scale), 1, AttachmentImageReader.MaximumDimension);
                using var rendered = new InMemoryRandomAccessStream();
                await pdfPage.RenderToStreamAsync(rendered, new PdfPageRenderOptions
                {
                    DestinationWidth = width,
                    DestinationHeight = height
                }).AsTask(cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                if (rendered.Size == 0)
                    throw new AttachmentReadException("pdf_page_unavailable", "未能生成 PDF 页面画面，原件仍保留。");
                rendered.Seek(0);
                using var renderedStream = rendered.AsStreamForRead();
                var imageId = ImageId(info.Id, page);
                var imageInfo = info with { Id = imageId, DisplayName = "pdf-page.png", Format = "png", UnitCount = 1,
                    TextCharacters = 0, SourceMessageId = null, IsStatusOnly = false };
                using var normalized = await AttachmentImageReader.PrepareAsync(imageInfo, renderedStream, cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                var notice = $"本次仅提供 PDF 第 {page} / {document.PageCount} 页画面；不代表其他页面已读取。";
                var image = new HarnessImageAsset(normalized.Id, normalized.SourceEvidenceId, normalized.MimeType,
                    normalized.EncodedBytes, normalized.InputTokenUpperBound, notice)
                { PixelWidth = normalized.PixelWidth, PixelHeight = normalized.PixelHeight };
                return new AttachmentPdfPageVisual(image, page, checked((int)document.PageCount), source);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (OperationCanceledException)
            { throw new AttachmentReadException("pdf_page_timeout", "PDF 页面生成超时，未发送未完成的画面。"); }
            catch (AttachmentReadException) { throw; }
            catch
            { throw new AttachmentReadException("pdf_page_unavailable", "无法读取这个 PDF 页面，未用文字提取代替看页；原件仍保留。"); }
        }, token);
    }

    internal static string ValidateRequest(AttachmentDocumentInfo info, Stream original, int page, CancellationToken token,
        string? sourceMessageId, bool fullRead)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(original);
        token.ThrowIfCancellationRequested();
        if (info.Id.Length != 64 || !info.Id.All(char.IsAsciiHexDigit) || info.Format != "pdf")
            throw new AttachmentReadException("pdf_format_unsupported", "仅支持把已解析的 PDF 页面生成为视觉输入。");
        if (original.Length < 1)
            throw new AttachmentReadException("file_empty", "这个 PDF 是空的。");
        if (page < 1 || !fullRead && page > MaximumPages)
            throw new AttachmentReadException("invalid_file_page", "PDF 页码范围无效。");
        var source = sourceMessageId ?? "attachment_" + info.Id + "_" + page.ToString(CultureInfo.InvariantCulture);
        if (source.Length is < 1 or > 160 || source.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-')))
            throw new AttachmentReadException("outside_scope", "PDF 页面的来源引用无效。");
        return source;
    }
}
