using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>Stages every authorized QQ image and file of this question for the direct CLI, which has no reading tools.</summary>
internal sealed partial class CodexCliScopedMedia : IDisposable
{
    private const int ReadPageBytes = 5000;
    private static readonly Regex Citation = new(@"\[message_id:([^\[\]\r\n]+)\]",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly List<HarnessImageAsset> _ownedImages = [];
    private readonly List<HarnessImageAsset> _images;
    private readonly List<AiEvidence> _evidence;
    private readonly HashSet<string> _ids;
    private readonly HashSet<string> _qqImages = new(StringComparer.Ordinal), _pdfPages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string MessageId, AiSourceMetadata Metadata)> _qqOrigins = new(StringComparer.Ordinal);
    private readonly bool _imageCatalogComplete;
    private readonly bool _fileCatalogComplete;
    private int _imageFailures;
    private int _fileFailures;
    private int _ignoredGifs;

    private CodexCliScopedMedia(HarnessImageMaterialSource? imageSource, HarnessFileMaterialSource? fileSource,
        IReadOnlyList<HarnessImageAsset> attachedImages, IReadOnlyList<AiEvidence> attachedEvidence)
    {
        _images = [.. attachedImages];
        _evidence = [.. attachedEvidence];
        _ids = attachedEvidence.Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal);
        CandidateImages = imageSource?.Items.Count ?? 0;
        CandidateFiles = fileSource?.Items.Count(item => !item.IsExplicitAttachment) ?? 0;
        _imageCatalogComplete = imageSource?.ListingIsComplete ?? true;
        _fileCatalogComplete = fileSource?.ListingIsComplete ?? true;
        _ignoredGifs = (imageSource?.IgnoredGifCount ?? 0) + (fileSource?.IgnoredGifCount ?? 0);
    }

    internal IReadOnlyList<AiEvidence> Evidence => _evidence;
    internal IReadOnlyList<HarnessImageAsset> Images => _images;
    internal int CandidateImages { get; }
    internal int CandidateFiles { get; }
    internal int FileUnits { get; private set; }
    internal int DeliveredImages(IReadOnlySet<string> delivered) => _qqImages.Count(delivered.Contains);
    internal int DeliveredPdfPages(IReadOnlySet<string> delivered) => _pdfPages.Count(delivered.Contains);

    internal static async Task<CodexCliScopedMedia> PrepareAsync(Guid generation, HarnessImageMaterialSource? scopedImages,
        HarnessFileMaterialSource? files, IReadOnlyList<HarnessImageAsset> attachedImages, IReadOnlyList<AiEvidence> attachedEvidence,
        CancellationToken token, string? question = null, CodexScopedMediaProgress? progress = null)
    {
        if (generation == Guid.Empty || scopedImages is not null && scopedImages.ScopeGeneration != generation ||
            files is not null && files.ScopeGeneration != generation)
            throw new HarnessMaterialReadException("material_scope_revoked");
        token.ThrowIfCancellationRequested();
        var result = new CodexCliScopedMedia(scopedImages, files, attachedImages, attachedEvidence);
        progress?.SetCatalog((scopedImages?.Items.Count ?? 0) + (files?.Items.Count ?? 0),
            result._imageCatalogComplete && result._fileCatalogComplete);
        try
        {
            if (files is not null)
                await result.PrepareFilesAsync(files, question, progress, token).ConfigureAwait(false);
            if (scopedImages is not null)
                await result.PrepareImagesAsync(scopedImages, progress, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    private sealed record PreparedImageResult(HarnessImageAsset? Asset, bool Failed);

    private Task PrepareImagesAsync(HarnessImageMaterialSource source, CodexScopedMediaProgress? progress, CancellationToken token)
    {
        // Every image of the scope (the user chose this on 11-15), not the newest few. Each travels with the batch
        // that holds its entry; a batch whose images exceed one request is split by the full read.
        var items = source.Items;
        return ReadInOrderAsync<PreparedImageResult>(items.Count, image: true, progress, token,
            async (index, itemToken) =>
            {
                var descriptor = items[index];
                try { return new(await source.ReadAsync(descriptor.Id, itemToken).ConfigureAwait(false), false); }
                catch (HarnessMaterialReadException error) when (error.Code == "attachment_gif_disabled") { return new(null, false); }
                catch (HarnessMaterialReadException error) when (error.Code != "material_scope_revoked") { return new(null, true); }
                catch (AttachmentReadException error) when (error.Code is not ("outside_scope" or "scope_required")) { return new(null, true); }
            },
            (index, prepared) =>
            {
                if (prepared.Failed)
                {
                    _imageFailures++;
                    return CodexMediaPreparationOutcome.Failed;
                }
                if (prepared.Asset is not { } asset) return CodexMediaPreparationOutcome.Skipped;
                var descriptor = items[index];
                var origin = QqOrigin(descriptor.SourceMessageId, descriptor.SourceLabel, descriptor.SentAtUtc, "QQ 图片",
                    "image", descriptor.ElementPosition);
                if (StageVisual(asset, descriptor.Id, "[此 QQ 图片以画面提供；请从附带图像读取内容。]",
                        CleanLabel(descriptor.SourceLabel), origin) is not { } id)
                    return CodexMediaPreparationOutcome.Skipped;
                _qqImages.Add(id);
                return CodexMediaPreparationOutcome.Ready;
            },
            prepared => prepared.Asset?.Dispose());
    }

    private sealed record PreparedFileResult(List<(HarnessFileMaterialPage Page, string Text)> TextUnits,
        List<(int PageNumber, HarnessImageAsset Asset)> PdfPages, bool Failed);

    private Task PrepareFilesAsync(HarnessFileMaterialSource source, string? question, CodexScopedMediaProgress? progress,
        CancellationToken token)
    {
        // Every file of the scope, each read to its end (files named in the question first).
        var candidates = source.Items.Where(file => !file.IsExplicitAttachment)
            .OrderByDescending(file => MentionsFile(question, file.DisplayName));
        var ordered = source.Items.Where(file => file.IsExplicitAttachment).Concat(candidates).ToArray();
        return ReadInOrderAsync<PreparedFileResult>(ordered.Length, image: false, progress, token,
            async (index, fileToken) =>
            {
                var file = ordered[index];
                var textUnits = new List<(HarnessFileMaterialPage Page, string Text)>();
                var pdfPages = new List<(int PageNumber, HarnessImageAsset Asset)>();
                async Task<HarnessFileMaterialPage> ReadPageAsync(int unit, int offset)
                {
                    var page = await source.ReadAsync(file.Id, unit, offset, ReadPageBytes, fileToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(page.Text)) progress?.RecordFileTextChunk();
                    return page;
                }
                try
                {
                    var page = await ReadPageAsync(1, 0).ConfigureAwait(false);
                    // A blank first unit (cover page, empty sheet) does not mean the file has no text: read every unit.
                    var anyText = !string.IsNullOrWhiteSpace(page.Text);
                    if (!file.IsExplicitAttachment)
                    {
                        var unit = page;
                        while (true)
                        {
                            // A unit longer than one read arrives in pieces; it stays one entry under its unit's citation id.
                            var text = new StringBuilder(unit.Text);
                            var last = unit;
                            while (last.NextOffset is { } offset)
                            {
                                fileToken.ThrowIfCancellationRequested();
                                last = await ReadPageAsync(unit.UnitNumber, offset).ConfigureAwait(false);
                                text.Append(last.Text);
                            }
                            var combined = text.ToString();
                            if (!string.IsNullOrWhiteSpace(combined)) { textUnits.Add((unit, combined)); anyText = true; }
                            if (last.NextUnitNumber is not { } next) break;
                            fileToken.ThrowIfCancellationRequested();
                            unit = await ReadPageAsync(next, 0).ConfigureAwait(false);
                        }
                    }
                    if (!anyText && source.SupportsPageImages &&
                        file.DisplayName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                    {
                        // A scanned PDF: every page as an image, not only the first.
                        for (var number = 1; number <= Math.Max(1, page.TotalUnits); number++)
                        {
                            fileToken.ThrowIfCancellationRequested();
                            HarnessImageAsset asset;
                            try { asset = await source.ReadPageImageAsync(file.Id, number, fileToken).ConfigureAwait(false); }
                            catch (HarnessMaterialReadException error) when (error.Code == "file_token_limit") { break; }
                            pdfPages.Add((number, asset));
                            progress?.RecordScannedPdfPage();
                        }
                    }
                    return new(textUnits, pdfPages, Failed: false);
                }
                catch (HarnessMaterialReadException error) when (error.Code != "material_scope_revoked")
                {
                    foreach (var (_, asset) in pdfPages) asset.Dispose();
                    return new([], [], Failed: true);
                }
                catch (AttachmentReadException error) when (error.Code is not ("outside_scope" or "scope_required"))
                {
                    foreach (var (_, asset) in pdfPages) asset.Dispose();
                    return new([], [], Failed: true);
                }
                catch
                {
                    foreach (var (_, asset) in pdfPages) asset.Dispose();
                    throw;
                }
            },
            (index, item) =>
            {
                var file = ordered[index];
                if (item.Failed)
                {
                    _fileFailures++;
                    return CodexMediaPreparationOutcome.Failed;
                }
                var originalEvidenceCount = _evidence.Count;
                foreach (var (unit, text) in item.TextUnits) AddFileText(file, unit, text);
                if (item.PdfPages.Count > 0)
                {
                    (string MessageId, AiSourceMetadata Metadata)? qqOrigin = file.IsExplicitAttachment ? null : QqOrigin(file.SourceMessageId, file.SourceLabel,
                        file.SentAtUtc, file.DisplayName, "file", file.ElementPosition);
                    var local = file.IsExplicitAttachment
                        ? _evidence.FirstOrDefault(entry => entry.MessageId == file.SourceMessageId)?.LocalAttachment : null;
                    foreach (var (number, asset) in item.PdfPages)
                    {
                        var pageText = number.ToString(CultureInfo.InvariantCulture);
                        var label = CleanLabel(file.SourceLabel + " · " + file.DisplayName + " · 第 " + pageText + " 页");
                        if (StageVisual(asset, number == 1 ? VisualId(file.Id) : VisualId(file.Id + ":page:" + pageText),
                                "[此 PDF 第 " + pageText + " 页以画面提供。]", label, qqOrigin, local) is { } id) _pdfPages.Add(id);
                    }
                }
                return _evidence.Count > originalEvidenceCount
                    ? CodexMediaPreparationOutcome.Ready : CodexMediaPreparationOutcome.Skipped;
            },
            item =>
            {
                foreach (var (_, asset) in item.PdfPages) asset.Dispose();
            });
    }

    private static async Task ReadInOrderAsync<T>(int count, bool image, CodexScopedMediaProgress? progress, CancellationToken token,
        Func<int, CancellationToken, Task<T>> read, Func<int, T, CodexMediaPreparationOutcome> stage, Action<T> dispose)
        where T : class
    {
        if (count == 0) return;
        var loaded = new T?[count];
        var gate = new Lock();
        var next = 0;
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, count),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, count), CancellationToken = token },
                async (index, itemToken) =>
                {
                    var item = await read(index, itemToken).ConfigureAwait(false);
                    lock (gate)
                    {
                        loaded[index] = item;
                        progress?.RecordRead();
                        // Publish finished items as the prefix becomes available. Preserve the original evidence order.
                        while (next < count && loaded[next] is { } ready)
                        {
                            itemToken.ThrowIfCancellationRequested();
                            var outcome = stage(next, ready);
                            dispose(ready);
                            loaded[next++] = null;
                            progress?.RecordStaged(image, outcome);
                        }
                    }
                }).ConfigureAwait(false);
        }
        finally
        {
            foreach (var item in loaded)
                if (item is not null) dispose(item);
        }
    }

    private void AddFileText(HarnessFileMaterialDescriptor file, HarnessFileMaterialPage page, string text)
    {
        var id = "attachment_" + file.Id + "_" + page.UnitNumber.ToString(CultureInfo.InvariantCulture);
        if (!_ids.Add(id)) return;
        var origin = QqOrigin(file.SourceMessageId, file.SourceLabel, file.SentAtUtc, file.DisplayName, "file", file.ElementPosition);
        var label = CleanLabel(file.SourceLabel + " · " + file.DisplayName + " · " + page.Locator);
        var detail = $"\n[本段来自 QQ 文件「{file.DisplayName}」第 {page.UnitNumber}/{page.TotalUnits} 段。]";
        _evidence.Add(new(id, text.Replace('\0', '�') + detail, label, origin.Metadata)
            { FullReadAnchorMessageId = origin.MessageId });
        _qqOrigins.Add(id, origin);
        FileUnits++;
    }

    private string? StageVisual(HarnessImageAsset captured, string imageId, string text, string label,
        (string MessageId, AiSourceMetadata Metadata)? origin, AiLocalAttachmentSource? local = null)
    {
        var id = "attachment_" + imageId + "_1";
        if (!_ids.Add(id) || _images.Any(image => image.SourceEvidenceId == id)) return null;
        var asset = new HarnessImageAsset(imageId, id, captured.MimeType, captured.EncodedBytes,
            captured.InputTokenUpperBound, captured.Notice)
        { QqSource = captured.QqSource, PixelWidth = captured.PixelWidth, PixelHeight = captured.PixelHeight };
        _ownedImages.Add(asset);
        _images.Add(asset);
        _evidence.Add(new(id, text, label, origin?.Metadata)
            { LocalAttachment = local, FullReadAnchorMessageId = origin?.MessageId });
        if (origin is { } value) _qqOrigins.Add(id, value);
        return id;
    }

    private static bool MentionsFile(string? question, string name)
    {
        if (question is null) return false;
        if (question.Contains(name, StringComparison.OrdinalIgnoreCase)) return true;
        var dot = name.LastIndexOf('.');
        return dot >= 3 && question.AsSpan().Contains(name.AsSpan(0, dot), StringComparison.OrdinalIgnoreCase);
    }

    private static string VisualId(string fileId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("direct-visual-page:" + fileId)));

    private static string CleanLabel(string text) => new(text.Where(character => !char.IsControl(character)).Take(1024).ToArray());

    private static (string MessageId, AiSourceMetadata Metadata) QqOrigin(string messageId, string label, DateTimeOffset sent,
        string name, string kind, int position)
    {
        var parts = label.Split(" · ", StringSplitOptions.None);
        var group = parts.Length >= 3 ? string.Join(" · ", parts[1..^1]) : "所选群聊";
        return (messageId, new(group, "QQ", sent, [new(name, null, kind, position)]));
    }

    internal string ImageNotice(IReadOnlySet<string> delivered)
    {
        var images = DeliveredImages(delivered);
        var pdfPages = DeliveredPdfPages(delivered);
        var notice = CandidateImages != 0 || !_imageCatalogComplete
            ? $"所选范围共 {CandidateImages} 张 QQ 图片，{images} 张的画面已发送给模型。" +
              (images < CandidateImages ? "其余未发送的画面模型没有看到。" : "") +
              (_imageCatalogComplete ? "" : "候选目录未完整列出。") +
              (_imageFailures == 0 ? "" : $"有 {_imageFailures} 张读取失败。") : string.Empty;
        if (_ignoredGifs > 0) notice += $"按当前设置跳过了 {_ignoredGifs} 个 GIF。";
        return pdfPages == 0 ? notice : $"{notice}另发送了 {pdfPages} 页扫描版 PDF 的页面画面。";
    }

    internal string FileNotice => (CandidateFiles == 0 && _fileCatalogComplete && _fileFailures == 0 ? string.Empty :
        $"所选范围共 {CandidateFiles} 个 QQ 文件，逐段读取后提供了 {FileUnits} 个文字分段。" +
        (_fileCatalogComplete ? "" : "文件目录未完整列出。") +
        (_fileFailures == 0 ? "" : $"有 {_fileFailures} 个文件读取未完成，缺失的内容未提供给模型。")) +
        (_streamFailedFileDescriptions.Count == 0 ? "" :
            "未完整读取的文件包括" + string.Join("、", _streamFailedFileDescriptions) + "。") +
        (_streamLimitedFileCount == 0 ? "" : $"有 {_streamLimitedFileCount} 个文件达到读取上限，包括" +
            string.Join("、", _streamLimitedFiles) + "。" + AttachmentReadBudget.LimitNotice(_streamFileSource!.FileTokenLimit)) +
        (_unmatchedCatalogItems == 0 ? "" : $"有 {_unmatchedCatalogItems} 项未与本轮归档原文对齐，已按目录记录单独检查。");

    internal AnswerSourceMap? CaptureAnswerSourceMap() => _qqOrigins.Count == 0 ? null : new(_qqOrigins);

    // Capture only the source lookup. Images, tools, and the rest of the question's media are disposed at completion.
    internal sealed class AnswerSourceMap(IReadOnlyDictionary<string, (string MessageId, AiSourceMetadata Metadata)> origins)
    {
        internal FullReadAiResult RestoreSourceIds(FullReadAiResult result)
        {
            var mapped = new Dictionary<string, AiEvidence>(StringComparer.Ordinal);
            foreach (var source in result.SourceEvidence)
            {
                var evidence = origins.TryGetValue(source.MessageId, out var origin)
                    ? source with { MessageId = origin.MessageId, Metadata = origin.Metadata, LocalAttachment = null }
                    : source;
                if (!mapped.TryGetValue(evidence.MessageId, out var existing))
                {
                    mapped.Add(evidence.MessageId, evidence);
                    continue;
                }
                var metadata = existing.Metadata ?? evidence.Metadata;
                if (metadata is null) continue;
                var resources = (existing.Metadata?.Resources ?? []).Concat(evidence.Metadata?.Resources ?? []).Distinct().ToArray();
                mapped[evidence.MessageId] = existing with
                {
                    Metadata = metadata with { Resources = resources },
                    Text = existing.Text == evidence.Text ? existing.Text : existing.Text + "\n\n" + evidence.Text
                };
            }
            var answer = Citation.Replace(result.Completion.Answer, match => origins.TryGetValue(match.Groups[1].Value, out var origin)
                ? "[message_id:" + origin.MessageId + "]" : match.Value);
            var draft = result.AnswerDraft;
            if (draft is not null)
            {
                var findings = draft.Findings.Select(finding =>
                    new FullReadFinding(finding.Id, finding.Text,
                        finding.Sources.Select(source => origins.TryGetValue(source.MessageId, out var origin)
                            ? source with { MessageId = origin.MessageId } : source).ToArray())
                    { HasUnverifiedQuotes = finding.HasUnverifiedQuotes }).ToArray();
                draft = new FullReadAnswerDraft(findings, draft.Sections, draft.Overview, draft.DuplicateGroups);
            }
            return result with { Completion = result.Completion with { Answer = answer }, SourceEvidence = mapped.Values.ToArray(), AnswerDraft = draft };
        }
    }

    public void Dispose()
    {
        _streamImages.Clear();
        foreach (var image in _ownedImages) image.Dispose();
        _ownedImages.Clear();
        _streamSpool?.Dispose();
    }
}
