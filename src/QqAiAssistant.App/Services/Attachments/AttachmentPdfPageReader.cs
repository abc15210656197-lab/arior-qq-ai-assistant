using System.Globalization;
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
    internal const int MaximumInputBytes = 100 * 1024 * 1024;
    internal const int MaximumPages = 10_000;
    private const ulong MaximumRenderedBytes = 20 * 1024 * 1024;

    internal static Task<AttachmentPdfPageVisual> PrepareAsync(AttachmentDocumentInfo info, byte[] original,
        int page, CancellationToken token, string? sourceMessageId = null)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(original);
        token.ThrowIfCancellationRequested();
        if (info.Id.Length != 64 || !info.Id.All(char.IsAsciiHexDigit) || info.Format != "pdf")
            throw new AttachmentReadException("pdf_format_unsupported", "仅支持把已解析的 PDF 页面生成为视觉输入。");
        if (original.Length is < 1 or > MaximumInputBytes)
            throw new AttachmentReadException("file_size", "PDF 原件须大于 0 且不超过 100 MiB。");
        if (page is < 1 or > MaximumPages)
            throw new AttachmentReadException("invalid_file_page", "PDF 页码范围无效。");
        var source = sourceMessageId ?? "attachment_" + info.Id + "_" + page.ToString(CultureInfo.InvariantCulture);
        if (source.Length is < 1 or > 160 || source.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-')))
            throw new AttachmentReadException("outside_scope", "PDF 页面的来源引用无效。");
        return Task.Run(async () =>
        {
            byte[]? renderedBytes = null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var cancellation = deadline.Token;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                using var input = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(input.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(original);
                    await writer.StoreAsync().AsTask(cancellation).ConfigureAwait(false);
                    using var detached = writer.DetachStream();
                }
                input.Seek(0);
                var document = await PdfDocument.LoadFromStreamAsync(input).AsTask(cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                if (document.PageCount is < 1 or > MaximumPages)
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
                if (rendered.Size is 0 or > MaximumRenderedBytes)
                    throw new AttachmentReadException("image_size", "PDF 页面图像超出大小限制，未发送给模型。");
                rendered.Seek(0);
                using (var reader = new DataReader(rendered.GetInputStreamAt(0)))
                {
                    await reader.LoadAsync((uint)rendered.Size).AsTask(cancellation).ConfigureAwait(false);
                    renderedBytes = new byte[(int)rendered.Size];
                    reader.ReadBytes(renderedBytes);
                }
                var imageId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    info.Id + "\npdf-page:" + page.ToString(CultureInfo.InvariantCulture))));
                var imageInfo = info with { Id = imageId, DisplayName = "pdf-page.png", Format = "png", UnitCount = 1,
                    TextCharacters = 0, SourceMessageId = null, IsStatusOnly = false };
                using var normalized = await AttachmentImageReader.PrepareAsync(imageInfo, renderedBytes, cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                var notice = $"本次仅提供 PDF 第 {page} / {document.PageCount} 页画面；不代表其他页面已读取。";
                var image = new HarnessImageAsset(normalized.Id, normalized.SourceEvidenceId, normalized.MimeType,
                    normalized.EncodedBytes, normalized.InputTokenUpperBound, notice);
                return new AttachmentPdfPageVisual(image, page, checked((int)document.PageCount), source);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (OperationCanceledException)
            { throw new AttachmentReadException("pdf_page_timeout", "PDF 页面生成超时，未发送未完成的画面。"); }
            catch (AttachmentReadException) { throw; }
            catch
            { throw new AttachmentReadException("pdf_page_unavailable", "无法读取这个 PDF 页面，未用文字提取代替看页；原件仍保留。"); }
            finally
            {
                if (renderedBytes is not null) CryptographicOperations.ZeroMemory(renderedBytes);
            }
        }, token);
    }
}
