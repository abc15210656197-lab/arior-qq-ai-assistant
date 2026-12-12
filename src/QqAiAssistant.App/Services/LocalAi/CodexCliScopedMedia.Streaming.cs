using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.LocalAi;

internal sealed partial class CodexCliScopedMedia
{
    private readonly ConcurrentDictionary<string, HarnessImageAsset> _streamImages = new(StringComparer.Ordinal);
    private Dictionary<(string? GroupId, string MessageId), CatalogItem[]> _streamItemsByMessage = [];
    private HarnessImageMaterialSource? _streamImageSource;
    private HarnessFileMaterialSource? _streamFileSource;
    private IReadOnlyList<CatalogItem> _independentSelectedFiles = [];
    private Func<ProtectedReadMediaSpool>? _openStreamSpool;
    private ProtectedReadMediaSpool? _streamSpool;
    private bool _streamSupportsImages = true;
    private string? _streamModelId;
    private HashSet<(string? GroupId, string MessageId, int Position)> _cachedCatalogFilePositions = [];
    private readonly Dictionary<(string? GroupId, string MessageId, int Position), HarnessImageAsset> _selectedImagesByPosition = [];
    private int _unmatchedCatalogItems;
    private readonly List<string> _streamFailedFileDescriptions = [];
    private readonly List<string> _streamLimitedFiles = [];
    private int _streamLimitedFileCount;
    internal CodexScopedMediaProgress StreamProgress { get; } = new();

    private sealed record CatalogItem(string? GroupId, string MessageId, DateTimeOffset Timestamp, int Position, string Id,
        HarnessImageMaterialDescriptor? Image = null, HarnessFileMaterialDescriptor? File = null,
        AiEvidence? SelectedMarker = null, AiEvidence? CachedEvidence = null, bool SupplementPageImages = false);

    internal IReadOnlyList<AiEvidence> IndependentEvidence { get; private init; } = [];

    internal static CodexCliScopedMedia CreateStreaming(Guid generation, HarnessImageMaterialSource? images,
        HarnessFileMaterialSource? files, IReadOnlyList<HarnessImageAsset> attachedImages,
        IReadOnlyList<AiEvidence> attachedEvidence, CancellationToken token,
        bool supportsImages = true, IReadOnlySet<string>? cachedAttachmentIds = null, string? modelId = null)
    {
        if (generation == Guid.Empty || images is not null && images.ScopeGeneration != generation ||
            files is not null && files.ScopeGeneration != generation)
            throw new HarnessMaterialReadException("material_scope_revoked");
        token.ThrowIfCancellationRequested();

        // These descriptors represent status-only selected files. Keep their markers for
        // placement and local links, but submit only the material obtained by their readers.
        var fileCatalog = files?.Items ?? [];
        var deferredMarkerIds = fileCatalog.Where(file => file.IsExplicitAttachment)
            .Select(file => file.SourceMessageId).ToHashSet(StringComparer.Ordinal);
        var archivedFilePositions = fileCatalog.Where(file => !file.IsExplicitAttachment)
            .Select(file => (file.GroupId, file.SourceMessageId, file.ElementPosition)).ToHashSet();
        var autoMarkers = new Dictionary<(string? GroupId, string MessageId, int Position), AiEvidence>();
        if (cachedAttachmentIds is not null)
        {
            foreach (var item in attachedEvidence)
            {
                if (item.FullReadAnchorMessageId is not { } anchor || item.LocalAttachment is not { IsImage: false } local ||
                    cachedAttachmentIds.Contains(local.DocumentId) || item.Metadata is not { } metadata ||
                    metadata.Resources.FirstOrDefault(resource => resource.Kind is "file" or "文件")?.ElementPosition is not { } position)
                    continue;
                var key = (metadata.GroupId, anchor, position);
                if (!archivedFilePositions.Contains(key)) continue;
                deferredMarkerIds.Add(item.MessageId);
                autoMarkers.TryAdd(key, item);
            }
        }
        var readyEvidence = attachedEvidence.Where(item => !deferredMarkerIds.Contains(item.MessageId)).ToArray();
        var result = new CodexCliScopedMedia(images, files, supportsImages ? attachedImages : [], readyEvidence)
        {
            _streamImageSource = images,
            _streamFileSource = files,
            _openStreamSpool = images?.OpenMediaSpool ?? files?.OpenMediaSpool,
            _streamSupportsImages = supportsImages,
            _streamModelId = modelId,
            IndependentEvidence = readyEvidence.Where(item => item.FullReadAnchorMessageId is null).ToArray()
        };
        var selectedMarkers = attachedEvidence.Select((evidence, index) => (Evidence: evidence, Index: index))
            .ToDictionary(item => item.Evidence.MessageId, StringComparer.Ordinal);
        foreach (var image in readyEvidence)
        {
            if (image is { FullReadAnchorMessageId: { } anchor, LocalAttachment.IsImage: true, Metadata: { } metadata } &&
                result.FindImage(image.MessageId) is { } selectedImage &&
                metadata.Resources.FirstOrDefault(resource => resource.Kind is "image" or "图片")?.ElementPosition is { } position)
                result._selectedImagesByPosition.TryAdd((metadata.GroupId, anchor, position), selectedImage);
        }
        // Catalog order is shared with on-demand discovery. Independent selected files
        // follow the order captured from the question; QQ files later sort by original position.
        var selectedFiles = fileCatalog.Where(file => file.IsExplicitAttachment)
            .OrderBy(file => selectedMarkers.TryGetValue(file.SourceMessageId, out var selected) ? selected.Index : int.MaxValue)
            .Select(file =>
            {
                var marker = selectedMarkers.GetValueOrDefault(file.SourceMessageId).Evidence;
                var position = marker?.Metadata?.Resources.FirstOrDefault(item => item.Kind is "file" or "文件")?.ElementPosition;
                return new CatalogItem(marker?.Metadata?.GroupId, marker?.FullReadAnchorMessageId ?? file.SourceMessageId,
                    marker?.Metadata?.ServerTimestampUtc ?? file.SentAtUtc, position ?? int.MaxValue, file.Id,
                    File: file, SelectedMarker: marker);
            }).ToArray();
        var selectedGroupFiles = selectedFiles.Where(item => item.SelectedMarker?.FullReadAnchorMessageId is not null).ToArray();
        var selectedPositions = selectedGroupFiles.Where(item => item.Position != int.MaxValue)
            .Select(item => (item.GroupId, item.MessageId, item.Position)).ToHashSet();
        result._independentSelectedFiles = selectedFiles.Where(item => item.SelectedMarker?.FullReadAnchorMessageId is null).ToArray();
        var capturedItems = readyEvidence.Where(item => item.FullReadAnchorMessageId is not null).Select(item =>
            new CatalogItem(item.Metadata?.GroupId, item.FullReadAnchorMessageId!,
                item.Metadata?.ServerTimestampUtc ?? DateTimeOffset.MinValue,
                item.Metadata?.Resources.FirstOrDefault()?.ElementPosition ?? int.MaxValue,
                item.MessageId, CachedEvidence: item)).ToArray();
        // A complete prepared selection owns the text for this exact QQ file slot. A raw
        // catalog read can still contribute PDF page images that the text cache could not store.
        var cachedFilePositions = capturedItems.Where(item => item.Position != int.MaxValue &&
                item.CachedEvidence?.LocalAttachment is { IsImage: false } local && cachedAttachmentIds?.Contains(local.DocumentId) == true)
            .Select(item => (item.GroupId, item.MessageId, item.Position)).ToHashSet();
        result._cachedCatalogFilePositions = archivedFilePositions.Where(cachedFilePositions.Contains).ToHashSet();
        var imageItems = (images?.Items ?? []).Select(image => new CatalogItem(image.GroupId, image.SourceMessageId,
            image.SentAtUtc, image.ElementPosition, image.Id, Image: image));
        var fileItems = fileCatalog.Where(file => !file.IsExplicitAttachment &&
            !selectedPositions.Contains((file.GroupId, file.SourceMessageId, file.ElementPosition))).Select(file =>
            new CatalogItem(file.GroupId, file.SourceMessageId, file.SentAtUtc, file.ElementPosition, file.Id, File: file,
                SelectedMarker: autoMarkers.GetValueOrDefault((file.GroupId, file.SourceMessageId, file.ElementPosition)),
                SupplementPageImages: cachedFilePositions.Contains((file.GroupId, file.SourceMessageId, file.ElementPosition))))
            .Where(item => !item.SupplementPageImages || supportsImages && files!.SupportsPageImages &&
                item.File!.DisplayName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
        result._streamItemsByMessage = imageItems.Concat(fileItems).Concat(selectedGroupFiles).Concat(capturedItems)
            .GroupBy(item => (item.GroupId, item.MessageId))
            .ToDictionary(group => group.Key, group => OrderMessageMaterials(group).ToArray());
        result.StreamProgress.SetCatalog(
            result._streamItemsByMessage.Values.Sum(items => items.Count(item => item.CachedEvidence is null)) +
                result._independentSelectedFiles.Count,
            result._imageCatalogComplete && result._fileCatalogComplete);
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static IOrderedEnumerable<CatalogItem> OrderMessageMaterials(IEnumerable<CatalogItem> items) =>
        items.OrderBy(item => item.Position).ThenBy(item => item.CachedEvidence is null)
            .ThenBy(item => item.CachedEvidence is null ? item.Id : null, StringComparer.Ordinal);

    internal HarnessImageAsset? FindImage(string evidenceId) => _streamImages.TryGetValue(evidenceId, out var streamed)
        ? streamed : _images.FirstOrDefault(image => image.SourceEvidenceId == evidenceId);

    internal int PreparedImageCount => _images.Count + _streamImages.Count;

    internal async IAsyncEnumerable<AiEvidence> PrepareForMessageAsync(AiEvidence message,
        [EnumeratorCancellation] CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _prefetch?.BeginMessage(message);
        foreach (var item in GetMessageMaterials(message, remove: true))
        {
            await foreach (var evidence in PrepareCatalogItemAsync(item, message.Metadata, token).ConfigureAwait(false))
                yield return evidence;
            _prefetch?.Fill();
        }
    }

    private CatalogItem[] GetMessageMaterials(AiEvidence message, bool remove)
    {
        var groupId = message.Metadata?.GroupId;
        var key = (groupId, message.MessageId);
        var legacyKey = ((string?)null, message.MessageId);
        _streamItemsByMessage.TryGetValue(key, out var items);
        CatalogItem[]? legacy = null;
        if (groupId is not null) _streamItemsByMessage.TryGetValue(legacyKey, out legacy);
        if (remove)
        {
            _streamItemsByMessage.Remove(key);
            if (legacy is not null) _streamItemsByMessage.Remove(legacyKey);
        }
        if (legacy is null) return items ?? [];
        return items is null ? legacy : OrderMessageMaterials(items.Concat(legacy)).ToArray();
    }

    internal async IAsyncEnumerable<AiEvidence> PrepareTrailingAsync([EnumeratorCancellation] CancellationToken token)
    {
        // A catalog and the archive can briefly capture different snapshots. Retain any material whose parent
        // disappeared from the archive read, with its own recorded group and message identity.
        _unmatchedCatalogItems = _streamItemsByMessage.Values.Sum(items => items.Length);
        var unmatched = _streamItemsByMessage.Values.SelectMany(items => items)
            .OrderBy(item => item.GroupId, StringComparer.Ordinal).ThenBy(item => item.Timestamp)
            .ThenBy(item => item.MessageId, StringComparer.Ordinal)
            .GroupBy(item => (item.GroupId, item.MessageId));
        foreach (var item in unmatched.SelectMany(OrderMessageMaterials))
            await foreach (var evidence in PrepareCatalogItemAsync(item, null, token).ConfigureAwait(false))
                yield return evidence;
        _streamItemsByMessage.Clear();

        foreach (var item in _independentSelectedFiles)
            await foreach (var evidence in PrepareCatalogItemAsync(item, null, token).ConfigureAwait(false))
                yield return evidence;
        token.ThrowIfCancellationRequested();
        StreamProgress.MarkFinished();
    }

    private async IAsyncEnumerable<AiEvidence> PrepareCatalogItemAsync(CatalogItem item, AiSourceMetadata? parent,
        [EnumeratorCancellation] CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (item.CachedEvidence is { } cached)
        {
            if (cached.LocalAttachment is { IsImage: false } &&
                _cachedCatalogFilePositions.Contains((item.GroupId, item.MessageId, item.Position)))
                FileUnits++;
            yield return cached;
            yield break;
        }

        if (!NeedsCatalogRead(item))
        {
            if (item.Image is not null)
                StreamProgress.RecordOutcome(image: true, CodexMediaPreparationOutcome.Skipped);
            yield break;
        }

        using var prepared = await (_prefetch?.Take(item) ?? ReadCatalogMaterialAsync(item, token)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (item.Image is { } image)
        {
            if (prepared.FailureCode == "attachment_gif_disabled")
            {
                _ignoredGifs++;
                StreamProgress.RecordOutcome(image: true, CodexMediaPreparationOutcome.Skipped);
                yield break;
            }
            var evidence = await PrepareStreamingImageAsync(image, prepared.Image, parent, token).ConfigureAwait(false);
            if (evidence is not null) yield return evidence;
        }
        else if (item.File is { } file)
        {
            if (prepared.FailureCode == "attachment_gif_disabled")
            {
                _ignoredGifs++;
                StreamProgress.RecordOutcome(image: false, CodexMediaPreparationOutcome.Skipped);
                yield break;
            }
            if (prepared.File is not { } lease) { RecordStreamFileFailure(file, prepared.FailureCode, hasContent: false); yield break; }
            await foreach (var evidence in PrepareStreamingFileAsync(file, lease, parent, item.SelectedMarker,
                item.SupplementPageImages, token).ConfigureAwait(false))
                yield return evidence;
        }
    }

    private async Task<AiEvidence?> PrepareStreamingImageAsync(HarnessImageMaterialDescriptor image,
        HarnessImageAsset? captured, AiSourceMetadata? parent, CancellationToken token)
    {
        if (captured is { VerifySource: { } verify } original)
        {
            var rechecked = await TryReadMaterialAsync(() =>
            {
                verify(token);
                return Task.FromResult(original);
            }).ConfigureAwait(false);
            captured = rechecked.Value;
        }
        if (captured is null)
        {
            _imageFailures++;
            StreamProgress.RecordOutcome(image: true, CodexMediaPreparationOutcome.Failed);
            return null;
        }
        var origin = StreamingOrigin(image.GroupId, image.SourceMessageId, image.SourceLabel, image.SentAtUtc,
            "QQ 图片", "image", image.ElementPosition, parent);
        // Selected and catalog images use different evidence IDs. After source verification, credit
        // the selected ID for this exact QQ slot only when it already carries the same encoded bytes.
        var selected = _selectedImagesByPosition.GetValueOrDefault((origin.Metadata.GroupId, image.SourceMessageId, image.ElementPosition));
        if (selected is not null && selected.Sha256 == captured.Sha256)
        {
            _qqImages.Add(selected.SourceEvidenceId);
            StreamProgress.RecordOutcome(image: true, CodexMediaPreparationOutcome.Ready, countsAsNewAttachment: false);
            return null;
        }
        var evidence = await StageStreamingVisualAsync(captured, image.Id,
            "[此 QQ 图片以画面提供；请从附带图像读取内容。]", CleanLabel(image.SourceLabel), origin, null, token).ConfigureAwait(false);
        if (evidence is not null) _qqImages.Add(evidence.MessageId);
        StreamProgress.RecordOutcome(image: true, evidence is not null
            ? CodexMediaPreparationOutcome.Ready : CodexMediaPreparationOutcome.Skipped,
            countsAsNewAttachment: selected is null,
            sourceSlot: new(origin.Metadata.GroupId, image.SourceMessageId, image.ElementPosition, IsImage: true));
        return evidence;
    }

    private async IAsyncEnumerable<AiEvidence> PrepareStreamingFileAsync(HarnessFileMaterialDescriptor file,
        HarnessFileReadLease lease, AiSourceMetadata? parent, AiEvidence? selectedMarker, bool supplementPageImages,
        [EnumeratorCancellation] CancellationToken token)
    {
        var source = _streamFileSource!;
        var budget = new AttachmentReadBudget(source.FileTokenLimit);
        if (supplementPageImages)
        {
            foreach (var cached in _evidence.Where(item => item.FullReadAnchorMessageId == file.SourceMessageId &&
                item.Metadata is { } metadata && metadata.GroupId == file.GroupId &&
                metadata.Resources.FirstOrDefault()?.ElementPosition == file.ElementPosition))
                _ = budget.TakeText(cached.Text, token);
        }

        var local = selectedMarker?.LocalAttachment;
        var replacesStatus = file.IsExplicitAttachment || selectedMarker is not null;
        (string MessageId, AiSourceMetadata Metadata)? origin = file.IsExplicitAttachment
            ? selectedMarker is { FullReadAnchorMessageId: { } selectedOrigin, Metadata: { } selectedMetadata }
                ? (MessageId: selectedOrigin, Metadata: selectedMetadata) : null
            : StreamingOrigin(file.GroupId, file.SourceMessageId, file.SourceLabel, file.SentAtUtc,
                file.DisplayName, "file", file.ElementPosition, parent);
        // Cached text already covers this slot when the lease only supplements page images.
        var anyText = supplementPageImages;
        var stagedContent = false;
        var totalUnits = 0;
        string? pageFailureCode = null;
        var start = 1;
        while (!budget.WasLimited)
        {
            token.ThrowIfCancellationRequested();
            var initial = await TryReadMaterialAsync(() => lease.ReadAsync(start, 0, ReadPageBytes, token)).ConfigureAwait(false);
            if (initial.Value is not { } unit) { RecordStreamFileFailure(file, initial.FailureCode, stagedContent); yield break; }
            totalUnits = unit.TotalUnits;
            var text = new StringBuilder(TakeFileText(unit.Text));
            var last = unit;
            while (!budget.WasLimited && last.NextOffset is { } offset)
            {
                token.ThrowIfCancellationRequested();
                var continuation = await TryReadMaterialAsync(() => lease.ReadAsync(unit.UnitNumber, offset, ReadPageBytes, token)).ConfigureAwait(false);
                if (continuation.Value is not { } part) { RecordStreamFileFailure(file, continuation.FailureCode, stagedContent); yield break; }
                text.Append(TakeFileText(part.Text));
                last = part;
            }
            var combined = text.ToString();
            var hasText = !string.IsNullOrWhiteSpace(combined);
            var notice = unit.Notice.Trim();
            AiEvidence? pageImage = null;
            if (!budget.WasLimited && unit.VisualPageNumber is { } page)
            {
                if (_streamSupportsImages && source.SupportsPageImages)
                {
                    var visual = await PreparePdfPageAsync(page).ConfigureAwait(false);
                    pageImage = visual.Evidence;
                    if (!budget.WasLimited && pageImage is null && !hasText && !supplementPageImages &&
                        visual.FailureCode is not ("source_changed" or "file_source_changed") &&
                        lease.ReadPdfPageTextFallback is { } recognize)
                    {
                        var fallback = await TryReadMaterialAsync(async () =>
                            await recognize(page, token).ConfigureAwait(false) ?? "").ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(fallback.Value))
                        {
                            combined = TakeFileText(fallback.Value);
                            hasText = !string.IsNullOrWhiteSpace(combined);
                            notice = "本页画面未提供，以下为本机识别的文字。";
                        }
                    }
                    if (pageImage is null && !hasText) pageFailureCode ??= visual.FailureCode;
                }
                else if (!hasText)
                    pageFailureCode ??= "file_page_image_unsupported";
            }
            anyText |= hasText;
            if (budget.WasLimited)
                notice = AttachmentReadBudget.LimitNotice(source.FileTokenLimit);
            if (unit.HasUnreadVisuals && pageImage is null && notice.Length == 0)
                notice = "本段还有未提供的画面或嵌入内容。";
            if (!supplementPageImages && (hasText || !replacesStatus && notice.Length != 0 && pageImage is null))
            {
                var id = "attachment_" + file.Id + "_" + unit.UnitNumber.ToString(CultureInfo.InvariantCulture);
                if (_ids.Add(id))
                {
                    stagedContent |= hasText;
                    var label = CleanLabel(file.SourceLabel + " · " + file.DisplayName + " · " + unit.Locator);
                    var sequence = unit.TotalUnits > 0 ? $"{unit.UnitNumber}/{unit.TotalUnits}" : unit.UnitNumber.ToString(CultureInfo.InvariantCulture);
                    var fileKind = file.IsExplicitAttachment ? "所选文件" : "QQ 文件";
                    var detail = $"\n[本段来自 {fileKind}「{file.DisplayName}」第 {sequence} 段。]";
                    if (origin is { } qq) { _qqOrigins.Add(id, qq); if (hasText) FileUnits++; }
                    var status = notice.Length == 0 ? "" : "\n[附件读取说明：" + notice + "]";
                    yield return new AiEvidence(id, combined.Replace('\0', '�') + detail + status, label, origin?.Metadata)
                        { LocalAttachment = local, FullReadAnchorMessageId = origin?.MessageId };
                }
            }
            if (pageImage is not null) yield return pageImage;

            if (last.NextUnitNumber is not { } next) break;
            if (next <= unit.UnitNumber) { RecordStreamFileFailure(file, "invalid_file_page_result", stagedContent); yield break; }
            start = next;
        }

        // Older providers report logical units only. Native leases tag the exact original page while reading it.
        if (!budget.WasLimited && lease.PdfPageCount is null && !anyText && _streamSupportsImages && source.SupportsPageImages &&
            file.DisplayName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            for (var number = 1; number <= Math.Max(1, totalUnits); number++)
            {
                var visual = await PreparePdfPageAsync(number).ConfigureAwait(false);
                if (visual.Evidence is { } image)
                    yield return image;
                else pageFailureCode ??= visual.FailureCode;
                if (budget.WasLimited) break;
            }
        }
        if (budget.WasLimited)
        {
            _streamLimitedFileCount++;
            if (_streamLimitedFiles.Count < 8) _streamLimitedFiles.Add($"「{CleanLabel(file.DisplayName)}」");
        }
        if (pageFailureCode is not null) RecordStreamFileFailure(file, pageFailureCode, stagedContent);
        else if (replacesStatus && !stagedContent && !budget.WasLimited) RecordStreamFileFailure(file, "file_content_unavailable", hasContent: false);
        else StreamProgress.RecordOutcome(image: false, stagedContent
            ? CodexMediaPreparationOutcome.Ready : CodexMediaPreparationOutcome.Skipped,
            countsAsNewAttachment: !supplementPageImages,
            sourceSlot: origin is { } sourceOrigin && sourceOrigin.Metadata.Resources.FirstOrDefault()?.ElementPosition is { } position
                ? new(sourceOrigin.Metadata.GroupId, sourceOrigin.MessageId, position, IsImage: false) : null);

        string TakeFileText(string value)
        {
            if (supplementPageImages) return string.Empty;
            var accepted = budget.TakeText(value, token);
            if (!string.IsNullOrWhiteSpace(accepted)) StreamProgress.RecordFileTextChunk();
            return accepted;
        }

        async Task<(AiEvidence? Evidence, string? FailureCode)> PreparePdfPageAsync(int number)
        {
            token.ThrowIfCancellationRequested();
            var visual = await TryReadMaterialAsync(() => lease.ReadPageImageAsync(number, token)).ConfigureAwait(false);
            using var captured = visual.Value;
            if (captured is null) return (null, visual.FailureCode ?? "file_read_failed");
            if (!budget.TryTakeImage(AttachmentReadBudget.EstimateImage(captured, _streamModelId))) return (null, null);
            StreamProgress.RecordScannedPdfPage();
            var page = number.ToString(CultureInfo.InvariantCulture);
            var label = CleanLabel(file.SourceLabel + " · " + file.DisplayName + " · 第 " + page + " 页");
            var id = VisualId(number == 1 ? file.Id : file.Id + ":page:" + page);
            var evidence = await StageStreamingVisualAsync(captured, id, "[此 PDF 第 " + page + " 页以画面提供。]",
                label, origin, local, token).ConfigureAwait(false);
            if (evidence is not null)
            {
                _pdfPages.Add(evidence.MessageId);
                stagedContent = true;
            }
            return (evidence, null);
        }
    }

    private async Task<AiEvidence?> StageStreamingVisualAsync(HarnessImageAsset captured, string imageId, string text, string label,
        (string MessageId, AiSourceMetadata Metadata)? origin, AiLocalAttachmentSource? local, CancellationToken token)
    {
        var id = "attachment_" + imageId + "_1";
        if (FindImage(id) is not null || !_ids.Add(id)) return null;
        var bytes = captured.EncodedBytes;
        if (_openStreamSpool is { } open)
        {
            _streamSpool ??= open();
            var read = await _streamSpool.AppendAsync(bytes, token).ConfigureAwait(false);
            _streamImages[id] = HarnessImageAsset.WithEncodedReader(imageId, captured, read);
        }
        else
        {
            // The delegate-only catalog constructor, used by tests and without a managed runtime, has no disk capability.
            var image = new HarnessImageAsset(imageId, id, captured.MimeType, bytes, captured.InputTokenUpperBound, captured.Notice)
            { QqSource = captured.QqSource, PixelWidth = captured.PixelWidth, PixelHeight = captured.PixelHeight };
            _ownedImages.Add(image);
            _streamImages[id] = image;
        }
        if (origin is { } source) _qqOrigins.Add(id, source);
        return new AiEvidence(id, text, label, origin?.Metadata)
            { LocalAttachment = local, FullReadAnchorMessageId = origin?.MessageId };
    }

    private static (string MessageId, AiSourceMetadata Metadata) StreamingOrigin(string? groupId, string messageId, string label,
        DateTimeOffset sent, string name, string kind, int position, AiSourceMetadata? parent)
    {
        var origin = QqOrigin(messageId, label, sent, name, kind, position);
        return (messageId, origin.Metadata with
        {
            GroupId = parent?.GroupId ?? groupId,
            GroupDisplayName = parent?.GroupDisplayName ?? origin.Metadata.GroupDisplayName,
            SenderDisplayName = parent?.SenderDisplayName ?? origin.Metadata.SenderDisplayName,
            ServerTimestampUtc = parent?.ServerTimestampUtc ?? sent
        });
    }

    private void RecordStreamFileFailure(HarnessFileMaterialDescriptor file, string? code, bool hasContent)
    {
        _fileFailures++;
        StreamProgress.RecordOutcome(image: false, CodexMediaPreparationOutcome.Failed);
        var reason = code switch
        {
            "attachment_unsupported" or "file_format_unsupported" or "pdf_format_unsupported" => "文件格式暂不支持",
            "file_page_image_unsupported" => "所选模型未读取页面画面",
            "attachment_encoding" => "文字编码无法读取",
            "attachment_invalid_format" or "file_parse_failed" or "invalid_file_page_result" => "文件内容损坏或无法解析",
            "attachment_resource_limit" or "text_limit" or "unit_limit" or "file_size_limit" or "pdf_page_limit" => "超过文件或解析容量限制",
            "source_changed" or "file_source_changed" => "原件与归档记录不一致",
            "original_unavailable" or "file_content_unavailable" or "file_size" => "原件或其内容不可用",
            "local_storage_full" or "storage_quota" => "D 盘剩余空间不足",
            "qq_not_connected" or "file_qq_not_connected" => "QQ 未连接",
            "qq_source_timeout" or "qq_download_timeout" or "file_source_timeout" or "pdf_page_timeout" => "读取超时",
            "qq_source_rejected" or "qq_download_rejected" or "file_source_rejected" => "QQ 未提供可读取的附件",
            "qq_download_address_rejected" or "file_download_address_rejected" => "QQ 未提供可验证的下载地址",
            _ => "读取或解析未完成"
        };
        var description = $"「{CleanLabel(file.DisplayName)}」（{reason}）";
        if (file.IsExplicitAttachment && !hasContent && file.DisplayName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            throw new LocalAiException("attachment_unavailable", $"所选 PDF {description}未能提供可用的正文或页图。");
        if (_streamFailedFileDescriptions.Count < 8)
            _streamFailedFileDescriptions.Add(description);
    }

    private static async Task<(T? Value, string? FailureCode)> TryReadMaterialAsync<T>(Func<Task<T>> read) where T : class
    {
        try { return (await read().ConfigureAwait(false), null); }
        catch (HarnessMaterialReadException error) when (error.Code != "material_scope_revoked") { return (null, error.Code); }
        catch (AttachmentReadException error) when (error.Code is not ("outside_scope" or "scope_required")) { return (null, error.Code); }
        catch (FileNotFoundException) { return (null, "original_unavailable"); }
        catch (CryptographicException) { return (null, "attachment_invalid_format"); }
    }
}
