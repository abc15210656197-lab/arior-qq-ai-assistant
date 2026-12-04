using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.Harness;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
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
        _ = ValidateRequest(info, original, page, token, sourceMessageId, fullRead);
        return Task.Run(async () =>
        {
            using var session = new RenderSession(original, fullRead);
            return await session.PrepareAsync(info, page, token, sourceMessageId).ConfigureAwait(false);
        }, token);
    }

    /// <summary>Sequential page reads over one authorized original. Only the current decoded page is retained.</summary>
    internal sealed class RenderSession(Stream original, bool fullRead = false) : IDisposable
    {
        private IRandomAccessStream? _input;
        private PdfDocument? _document;
        private long _inputPosition;
        private int _currentPage;
        private SoftwareBitmap? _bitmap;
        private IDisposable? _reservation;
        private bool _disposed;

        internal Stream Original => original;
        internal int DocumentOpenCount { get; private set; }
        internal int PageRenderCount { get; private set; }

        internal async Task<AttachmentPdfPageVisual> PrepareAsync(AttachmentDocumentInfo info, int page,
            CancellationToken token, string? sourceMessageId = null, bool retainBitmap = false)
        {
            var source = ValidateRequest(info, original, page, token, sourceMessageId, fullRead);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var cancellation = deadline.Token;
            try
            {
                var bitmap = await GetBitmapAsync(page, cancellation).ConfigureAwait(false);
                var pageCount = checked((int)_document!.PageCount);
                var notice = $"本次仅提供 PDF 第 {page} / {pageCount} 页画面；不代表其他页面已读取。";
                var image = await AttachmentImageReader.EncodeBitmapAsync(ImageId(info.Id, page), bitmap, notice, cancellation)
                    .ConfigureAwait(false);
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    return new AttachmentPdfPageVisual(image, page, pageCount, source);
                }
                catch { image.Dispose(); throw; }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (OperationCanceledException)
            { throw new AttachmentReadException("pdf_page_timeout", "PDF 页面生成超时，未发送未完成的画面。"); }
            catch (AttachmentReadException) { throw; }
            catch
            { throw new AttachmentReadException("pdf_page_unavailable", "无法读取这个 PDF 页面，未用文字提取代替看页；原件仍保留。"); }
            finally { if (!retainBitmap) ReleasePage(); }
        }

        internal async Task<SoftwareBitmap> GetBitmapAsync(int page, CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            if (page < 1 || !fullRead && page > MaximumPages)
                throw new AttachmentReadException("invalid_file_page", "PDF 页码范围无效。");
            if (page == _currentPage && _bitmap is { } existing) return existing;
            ReleasePage();
            using var rendered = new InMemoryRandomAccessStream();
            var originalPosition = original.Position;
            try
            {
                // PdfPig and WinRT share the protected original, each with its own saved cursor.
                original.Position = _inputPosition;
                var document = await GetDocumentAsync(token).ConfigureAwait(false);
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
                // Keep the same document and page dimensions as the established visual-cache conversion.
                await pdfPage.RenderToStreamAsync(rendered, new PdfPageRenderOptions
                {
                    DestinationWidth = width,
                    DestinationHeight = height
                }).AsTask(token).ConfigureAwait(false);
                PageRenderCount++;
                token.ThrowIfCancellationRequested();
            }
            finally
            {
                _inputPosition = original.Position;
                original.Position = originalPosition;
            }
            if (rendered.Size == 0)
                throw new AttachmentReadException("pdf_page_unavailable", "未能生成 PDF 页面画面，原件仍保留。");
            rendered.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(rendered).AsTask(token).ConfigureAwait(false);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0)
                throw new AttachmentReadException("pdf_page_unavailable", "PDF 页面尺寸无效，未生成视觉输入。");
            _reservation = await AttachmentImageReader.ReserveDecodeAsync(decoder, token).ConfigureAwait(false);
            try
            {
                // Windows can produce a raster larger than the requested render size.
                _bitmap = await AttachmentImageReader.DecodeBoundedBitmapAsync(decoder, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                _currentPage = page;
                return _bitmap;
            }
            catch
            {
                ReleasePage();
                throw;
            }
        }

        private async Task<PdfDocument> GetDocumentAsync(CancellationToken token)
        {
            if (_document is { } loaded) return loaded;
            _input = new AttachmentReadStream(original).AsRandomAccessStream();
            try
            {
                _input.Seek(0);
                var document = await PdfDocument.LoadFromStreamAsync(_input).AsTask(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                DocumentOpenCount++;
                return _document = document;
            }
            catch
            {
                _input.Dispose();
                _input = null;
                throw;
            }
        }

        internal void ReleasePage()
        {
            _currentPage = 0;
            try { _bitmap?.Dispose(); }
            finally
            {
                _bitmap = null;
                _reservation?.Dispose();
                _reservation = null;
            }
        }

        public void Dispose()
        {
            _disposed = true;
            try { ReleasePage(); }
            finally
            {
                _document = null;
                _input?.Dispose();
                _input = null;
            }
        }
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
