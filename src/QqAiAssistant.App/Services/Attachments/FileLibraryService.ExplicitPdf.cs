using QqAiAssistant.App.Services.Harness;

namespace QqAiAssistant.App.Services.Attachments;

public sealed partial class FileLibraryService
{
    /// <summary>Opens one PDF from the captured composer selection using that chat's attachment authority.</summary>
    internal Task<HarnessFileReadLease> OpenSelectedPdfVisualAsync(AttachmentWorkspace authorizedWorkspace,
        AttachmentDocumentInfo selected, FullReadPreparedVisualCache visualCache, Action verifySession, CancellationToken token) =>
        Task.Run(() =>
        {
            verifySession();
            var account = Account;
            if (selected.Format != "pdf" || !selected.DisplayName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                throw new AttachmentReadException("pdf_format_unsupported", "此附件不支持逐页视觉读取。");

            VerifySelection(token);
            var original = OpenOriginal(selected.Id, token, out var fingerprint);
            HarnessFileReadLease? lease = null;
            try
            {
                VerifyOriginal(token);
                var descriptor = new HarnessFileMaterialDescriptor(selected.Id, $"attachment_{selected.Id}_1",
                    selected.DisplayName, "本题手动选择的 PDF", DateTimeOffset.UtcNow, 0)
                { IsExplicitAttachment = true };
                lease = LocalAttachmentParser.OpenFullReadDocument(original, descriptor, VerifyOriginal,
                    ReadPageAsync, token, preferPdfPageImages: true);
                if (lease.PdfPageCount is not int count || count < 1 || count > AttachmentPdfPageReader.MaximumPages)
                    throw new AttachmentReadException("pdf_page_limit", "PDF 页数超出本机视觉读取范围。");
                VerifyOriginal(token);
                return lease;
            }
            catch
            {
                if (lease is null) original.Dispose();
                else lease.Dispose();
                throw;
            }

            void VerifySelection(CancellationToken readToken)
            {
                readToken.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                verifySession();
                if (archive.BoundAccountId != account)
                    throw new AttachmentReadException("outside_scope", "当前归档账号已切换。");
                var current = authorizedWorkspace.RequireInfo(selected.Id);
                // OCR can refresh the text manifest while the immutable original stays selected.
                if (current.Id != selected.Id || current.Format != selected.Format ||
                    current.DisplayName != selected.DisplayName || current.SourceMessageId != selected.SourceMessageId)
                    throw new AttachmentReadException("source_changed", "所选 PDF 的来源已改变，请重新选择附件。");
            }

            void VerifyOriginal(CancellationToken readToken)
            {
                VerifySelection(readToken);
                if (archive.ReadLibraryAsset(account, selected.Id)?.BlobId != fingerprint)
                    throw new AttachmentReadException("source_changed", "所选 PDF 的原件已改变，请重新选择附件。");
            }

            async Task<HarnessImageAsset> ReadPageAsync(AttachmentPdfPageReader.RenderSession renderer, int page,
                CancellationToken readToken)
            {
                ObjectDisposedException.ThrowIf(!renderer.Original.CanRead, renderer);
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, readToken);
                var pageToken = cancellation.Token;
                VerifyOriginal(pageToken);
                var key = new FullReadPreparedVisualCache.Key(account, fingerprint, page);
                HarnessImageAsset? image = null;
                try
                {
                    image = await visualCache.TryReadAsync(key, pageToken,
                        AttachmentPdfPageReader.ImageId(selected.Id, page)).ConfigureAwait(false);
                    if (image is null)
                    {
                        image = (await renderer.PrepareAsync(selected, page, pageToken).ConfigureAwait(false)).Image;
                        VerifyOriginal(pageToken);
                        await visualCache.TryRememberAsync(key, image, pageToken).ConfigureAwait(false);
                    }
                    VerifyOriginal(pageToken);
                    image.VerifySource = VerifyOriginal;
                    return image;
                }
                catch { image?.Dispose(); throw; }
            }
        }, token);
}
