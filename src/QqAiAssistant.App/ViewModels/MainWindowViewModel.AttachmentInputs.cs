using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private Func<AttachmentDocumentInfo, CancellationToken, Task<HarnessFileReadLease>>? _openSelectedPdfVisual;

    internal void ConfigureSelectedPdfVisualOpen(Func<AttachmentDocumentInfo, CancellationToken, Task<HarnessFileReadLease>> open) =>
        _openSelectedPdfVisual = open ?? throw new ArgumentNullException(nameof(open));

    private bool CanSendSelectedVisuals(ILocalAiClient client, string model) => client switch
    {
        CodexCliAiClient => true,
        HarnessLocalAiClient harness => harness.SupportsImages(model),
        QwenAiClient when _qwenClient is HarnessLocalAiClient harness => harness.SupportsImages(model),
        IHarnessQuestionLifecycle => true,
        _ => false
    };

    private sealed record SelectedAttachmentInputs(IReadOnlyList<AiEvidence> Evidence,
        IReadOnlyList<HarnessImageAsset> Images, IReadOnlyList<AttachmentDocumentInfo> StreamedFiles,
        IReadOnlySet<string> PdfPageImageIds, IReadOnlyList<string> Notices, int PreparedLocally);

    private AttachmentAiReadingOptions CaptureAttachmentReadingOptions() =>
        AnswerAttachmentSession?.CaptureAttachmentAiReadingOptions() ?? new();

    private async Task<SelectedAttachmentInputs> PrepareSelectedAttachmentInputsAsync(
        IReadOnlyList<AttachmentDocumentInfo> documents, IAttachmentWorkspace? workspace,
        ILocalAiClient client, string model, bool streamPdfPages, CancellationToken token, bool fullRead = false)
    {
        var supportsImages = CanSendSelectedVisuals(client, model);
        var readingOptions = CaptureAttachmentReadingOptions();
        var allowed = documents.Where(document => readingOptions.ReadGif || !AttachmentReadBudget.IsGif(document.Format)).ToArray();
        var snapshot = await ReadCapturedAttachmentEvidenceAsync(allowed, workspace, token);
        var evidence = new List<AiEvidence>();
        var images = new List<HarnessImageAsset>();
        var streamedFiles = new List<AttachmentDocumentInfo>();
        var pdfImages = new HashSet<string>(StringComparer.Ordinal);
        var notices = new List<string>();
        if (allowed.Length != documents.Count) notices.Add($"已按设置跳过 {documents.Count - allowed.Length} 个 GIF。");
        long imageBytes = 0;
        long imageTokens = 0;
        var preparedLocally = 0;
        var maximumInlineImages = client is CodexCliAiClient ? int.MaxValue : 64;
        var maximumInlineBytes = client is CodexCliAiClient ? CodexCliAiClient.MaximumRequestImageBytes : HarnessQuestionImageMaterials.MaximumBytes;
        var maximumInlineImageTokens = long.MaxValue;
        if (supportsImages && !streamPdfPages && documents.Any(document => document.Format == "pdf") &&
            client is CodexCliAiClient codex)
        {
            var probe = new AiRequest(model, "请阅读本题所附材料。", snapshot);
            maximumInlineImageTokens = Math.Max(0, codex.GetInputTokenLimit(probe) - codex.GetInputTokenUpperBound(probe));
        }
        try
        {
            foreach (var document in allowed)
            {
                token.ThrowIfCancellationRequested();
                var entries = snapshot.Where(item => BelongsToAttachment(item, document)).ToArray();
                var hasImage = AttachmentWorkspace.IsImageFormat(document.Format);
                var needsPdfPages = document.Format == "pdf" && NeedsPdfPages(document, entries, supportsImages);
                if (document.IsStreamingText || needsPdfPages && streamPdfPages)
                {
                    streamedFiles.Add(document);
                    // The streaming reader places the replacement where the captured original belongs.
                    evidence.Add(entries.FirstOrDefault() ?? AttachmentMarker(document, "正在准备所选文件。"));
                    continue;
                }

                var fileBudget = new AttachmentReadBudget(readingOptions.FileTokenLimit);
                AttachmentReadException? visualFailure = null;
                var visualsCapped = false;
                var visualPages = new HashSet<int>();
                var pageEvidence = new List<AiEvidence>();
                var physicalPages = document.PdfPageCount;
                if (supportsImages && hasImage)
                {
                    try
                    {
                        var asset = await PrepareSelectedImageAsync(document.Id, token);
                        if (TryKeepImage(asset, fileBudget, allowSeparateBatches: fullRead))
                        {
                            var source = entries.FirstOrDefault(item => item.MessageId == asset.SourceEvidenceId);
                            var provided = source is not null && HasAttachmentText(source, document)
                                ? fileBudget.TakeText(source.Text, token) : string.Empty;
                            evidence.Add(provided.Length > 0 ? source! with { Text = provided } :
                                AttachmentMarker(document, "用户附加的图片画面。", asset.SourceEvidenceId, source));
                            evidence.AddRange(LimitText(entries.Where(item => item.MessageId != asset.SourceEvidenceId), document, fileBudget));
                            NoteFileLimit(document, fileBudget);
                            preparedLocally++;
                            continue;
                        }
                        visualsCapped = true;
                    }
                    catch (AttachmentReadException error) when (error.Code == "gif_ignored")
                    {
                        notices.Add($"已按设置跳过 GIF「{document.DisplayName}」。");
                        continue;
                    }
                    catch (AttachmentReadException error) when (error.Code is "image_unavailable" or "image_dimensions")
                    {
                        visualFailure = error;
                    }
                }
                else if (supportsImages && needsPdfPages && _openSelectedPdfVisual is { } open)
                {
                    try
                    {
                        using var lease = await open(document, token);
                        physicalPages = lease.PdfPageCount;
                        if (physicalPages is not > 0)
                            throw new AttachmentReadException("pdf_page_unavailable", "无法确定 PDF 的原始页数。");
                        var textPages = AttachmentTextPages(document, entries, nativeOnly: true);
                        foreach (var page in Enumerable.Range(1, physicalPages.Value).Where(page => !textPages.Contains(page)))
                        {
                            var image = await lease.ReadPageImageAsync(page, token);
                            if (!TryKeepImage(image, fileBudget)) { visualsCapped = true; break; }
                            visualPages.Add(page);
                            pdfImages.Add(image.SourceEvidenceId);
                            pageEvidence.Add(AttachmentMarker(document, $"用户附加 PDF 的第 {page} / {physicalPages} 页画面。",
                                image.SourceEvidenceId, entries.FirstOrDefault()) with { LocalAttachmentPage = page });
                        }
                    }
                    catch (AttachmentReadException error) when (error.Code is "pdf_page_unavailable" or "pdf_page_timeout" or "image_dimensions")
                    {
                        visualFailure = error;
                    }
                }

                if (!fileBudget.WasLimited && ((hasImage && !entries.Any(item => HasAttachmentText(item, document))) ||
                    needsPdfPages && (!supportsImages || _openSelectedPdfVisual is null || visualFailure is not null || visualsCapped)))
                {
                    entries = (await ReadCapturedAttachmentEvidenceAsync([document], workspace, token, waitForOcr: true)).ToArray();
                }
                var genuine = LimitText(entries, document, fileBudget).ToArray();
                NoteFileLimit(document, fileBudget);
                if (genuine.Length == 0 && visualPages.Count == 0)
                {
                    if (fileBudget.WasLimited) continue;
                    if (visualFailure is not null) throw visualFailure;
                    if (visualsCapped)
                        throw new LocalAiException("input_too_large", "当前请求容量不足以发送附加画面，本机亦未提取到可用文字。请减少附件或使用全量总结逐批读取。");
                    if (hasImage && !supportsImages)
                        throw new LocalAiException("image_reader_unavailable", "当前模型无法读取附加图片画面，本机也未能提取可用文字。本次问题未发送。");
                    throw new LocalAiException("attachment_unavailable", $"附件「{document.DisplayName}」未能提供可用的画面或正文，本次问题未发送。");
                }

                string? notice = null;
                if (hasImage)
                    notice = $"附件「{document.DisplayName}」仅提供本机识别出的文字，画面未发送。";
                else if (needsPdfPages && physicalPages is > 0)
                {
                    var covered = AttachmentTextPages(document, genuine);
                    covered.UnionWith(visualPages);
                    if (covered.Count < physicalPages.Value)
                        notice = $"附件「{document.DisplayName}」仅提供 {covered.Count} / {physicalPages} 页的文字或画面，其余页面没有可用材料。";
                    else if (visualsCapped || visualFailure is not null)
                        notice = $"附件「{document.DisplayName}」提供了 {visualPages.Count} 页画面，其余页面通过提取的文字提供。";
                }
                else if (needsPdfPages && visualPages.Count == 0)
                    notice = $"附件「{document.DisplayName}」仅提供已提取的文字，PDF 页面画面未发送。";
                if (notice is not null)
                {
                    notices.Add(notice);
                    if (genuine.Length > 0) genuine[0] = genuine[0] with { Text = genuine[0].Text + "\n[" + notice + "]" };
                    else if (pageEvidence.Count > 0) pageEvidence[0] = pageEvidence[0] with { Text = pageEvidence[0].Text + "\n[" + notice + "]" };
                }
                evidence.AddRange(genuine.Concat(pageEvidence).OrderBy(item => item.LocalAttachmentPage ?? int.MaxValue));
                if (genuine.Length > 0 || pageEvidence.Count > 0) preparedLocally++;
            }
            token.ThrowIfCancellationRequested();
            return new(evidence, images, streamedFiles, pdfImages, notices, preparedLocally);
        }
        catch
        {
            foreach (var image in images) image.Dispose();
            throw;
        }

        IEnumerable<AiEvidence> LimitText(IEnumerable<AiEvidence> entries, AttachmentDocumentInfo document, AttachmentReadBudget budget)
        {
            foreach (var item in entries.Where(item => HasAttachmentText(item, document)))
            {
                var text = budget.TakeText(item.Text, token);
                if (text.Length > 0) yield return item with { Text = text, LocalAttachmentHasText = true };
                if (budget.Remaining == 0 && budget.WasLimited) yield break;
            }
        }

        void NoteFileLimit(AttachmentDocumentInfo document, AttachmentReadBudget budget)
        {
            if (budget.WasLimited)
                notices.Add($"附件「{document.DisplayName}」{AttachmentReadBudget.LimitNotice(readingOptions.FileTokenLimit)}");
        }

        bool TryKeepImage(HarnessImageAsset asset, AttachmentReadBudget fileBudget, bool allowSeparateBatches = false)
        {
            var estimatedTokens = client is CodexCliAiClient ? VisualInputTokenEstimator.ForCodex(asset, model) : asset.InputTokenUpperBound;
            if (allowSeparateBatches ? asset.EncodedByteCount > maximumInlineBytes :
                images.Count >= maximumInlineImages || asset.EncodedByteCount > maximumInlineBytes - imageBytes ||
                estimatedTokens > maximumInlineImageTokens - imageTokens)
            {
                asset.Dispose();
                return false;
            }
            if (!fileBudget.TryTakeImage(AttachmentReadBudget.EstimateImage(asset, model)))
            {
                asset.Dispose();
                return false;
            }
            images.Add(asset);
            imageBytes += asset.EncodedByteCount;
            imageTokens += estimatedTokens;
            return true;
        }
    }

    private async Task<HarnessImageAsset> PrepareSelectedImageAsync(string id, CancellationToken token)
    {
        if (_prepareHarnessImages is null)
            throw new AttachmentReadException("image_unavailable", "附加图片读取器尚未就绪。");
        var images = await _prepareHarnessImages([id], token);
        if (images.Count == 1 && images[0].Id == id) return images[0];
        foreach (var image in images) image.Dispose();
        throw new AttachmentReadException("image_unavailable", "未能读取这张附加图片的画面。");
    }

    private static bool BelongsToAttachment(AiEvidence item, AttachmentDocumentInfo document)
    {
        if (item.LocalAttachment is { } source) return source.DocumentId == document.Id;
        var prefix = $"attachment_{document.Id}_";
        return item.MessageId.StartsWith(prefix, StringComparison.Ordinal) &&
            int.TryParse(item.MessageId.AsSpan(prefix.Length), out _);
    }

    private static bool HasAttachmentText(AiEvidence item, AttachmentDocumentInfo document) =>
        item.LocalAttachmentHasText ?? (!document.IsStatusOnly && !string.IsNullOrWhiteSpace(item.Text));

    private static bool IsAttachedDocumentText(AiEvidence item) =>
        item.LocalAttachment is { IsImage: false } && item.LocalAttachmentHasText == true;

    private void AppendSelectedAttachmentNotices(SelectedAttachmentInputs inputs)
    {
        AppendHarnessImageNotices(inputs.Images.Where(image => !inputs.PdfPageImageIds.Contains(image.SourceEvidenceId)).ToArray());
        foreach (var notice in inputs.Notices)
            AiEvidenceNotice += (AiEvidenceNotice.Length == 0 ? string.Empty : "\n") + notice;
    }

    private static HashSet<int> AttachmentTextPages(AttachmentDocumentInfo document, IEnumerable<AiEvidence> entries,
        bool nativeOnly = false) => entries.Where(item => HasAttachmentText(item, document) && (!nativeOnly || !item.LocalAttachmentIsOcr))
            .Select(item => item.LocalAttachmentPage).OfType<int>().ToHashSet();

    private static bool NeedsPdfPages(AttachmentDocumentInfo document, IReadOnlyList<AiEvidence> entries, bool nativeOnly) =>
        document.PdfPageCount is > 0
            ? AttachmentTextPages(document, entries, nativeOnly).Count != document.PdfPageCount.Value
            : document.HasUnreadVisuals || document.IsStatusOnly;

    private static AiEvidence AttachmentMarker(AttachmentDocumentInfo document, string text, string? id = null,
        AiEvidence? source = null) => new(id ?? $"attachment_{document.Id}_1", text, document.DisplayName, source?.Metadata)
        {
            LocalAttachment = new(document.Id, document.DisplayName, AttachmentWorkspace.IsImageFormat(document.Format)),
            LocalAttachmentHasText = false,
            FullReadAnchorMessageId = source?.FullReadAnchorMessageId
        };

}
