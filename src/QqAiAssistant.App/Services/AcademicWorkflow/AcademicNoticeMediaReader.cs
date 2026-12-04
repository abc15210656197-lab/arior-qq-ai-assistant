using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>
/// Adds the local text and visual images of QQ images and files to a batch of notices, as linked material bound to
/// the message that carried them. Each notice reads what its rule group allows, bounded by size/character/byte budgets
/// rather than per-notice or per-batch item counts. A read that fails is kept as unread material so the model knows it
/// was not seen. The reader delegate does the local OCR or parsing; nothing here leaves the PC.
/// </summary>
internal sealed class AcademicNoticeMediaReader(
    Func<AcademicMediaReference, int, long, CancellationToken, Task<AcademicMediaText>> read)
{
    internal const int MaximumImageCharacters = 16_000;
    internal const int MaximumFileCharacters = AcademicNoticeExtractor.MaximumBatchCharacters;
    internal const int MaximumBatchCharacters = AcademicNoticeExtractor.MaximumBatchCharacters;
    internal const long MaximumBatchImageBytes = CodexCliAiClient.MaximumRequestImageBytes;

    internal AcademicNoticeMediaReader(Func<AcademicMediaReference, int, CancellationToken, Task<AcademicMediaText>> read)
        : this((media, maximum, _, token) => read(media, maximum, token)) { }

    internal async Task<List<AcademicNotice>> AttachAsync(IReadOnlyList<AcademicNotice> notices,
        Func<AcademicNotice, AcademicReadingOptions> options, CancellationToken token, AcademicLookupCounters? counters = null,
        Action<AcademicNotice>? deferAtBatchBoundary = null, bool promoteFileOnly = false)
    {
        ArgumentNullException.ThrowIfNull(notices);
        ArgumentNullException.ThrowIfNull(options);
        var result = notices.ToList();
        var characters = MaximumBatchCharacters;
        long batchImageBytes = 0;
        long batchAnchorCharacters = 0;
        for (var index = 0; index < result.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var notice = result[index];
            if (deferAtBatchBoundary is not null && index > 0 && batchAnchorCharacters + notice.Text.Length > MaximumBatchCharacters)
            {
                deferAtBatchBoundary(notice);
                result.RemoveRange(index, result.Count - index);
                break;
            }
            var option = options(notice);
            if (!promoteFileOnly && string.IsNullOrWhiteSpace(notice.Text) &&
                (!option.ReadImages || !notice.MediaReferences.Any(media => media.Kind == AcademicMediaKind.Image && media.Source == notice.Source)))
                continue;
            // Keep each notice's own visual images intact (bounded only by a single request's visual cap).
            // If a multi-notice batch's combined images exceed MaximumBatchImageBytes, the workflow controller
            // automatically splits the notices across sub-batches instead of silently discarding pictures.
            var noticeRemainingImageBytes = MaximumBatchImageBytes;
            // The notice's own media first, then that of messages bound to it (never background-only or other groups).
            var references = notice.MediaReferences
                .Concat((notice.Context ?? []).Where(item => !item.IsBackgroundOnlyContext && item.Source.GroupId == notice.Source.GroupId)
                    .SelectMany(item => item.MediaReferences))
                .Where(media => media.Source.GroupId == notice.Source.GroupId &&
                    (media.Kind == AcademicMediaKind.Image ? option.ReadImages : option.ReadFiles))
                .DistinctBy(media => (media.Source.MessageId, media.Position))
                .ToArray();
            var selected = references.Where(media => media.Kind == AcademicMediaKind.Image)
                .Concat(references.Where(media => media.Kind == AcademicMediaKind.File)).ToArray();
            if (selected.Length == 0)
            {
                batchAnchorCharacters += notice.Text.Length;
                continue;
            }
            if (deferAtBatchBoundary is not null && index > 0 && characters <= 0)
            {
                deferAtBatchBoundary(notice);
                result.RemoveRange(index, result.Count - index);
                break;
            }
            // With a boundary-aware caller, measure the whole notice's material against a fresh allowance.
            // A notice that would fit on its own belongs in the next batch with all of that material.
            var noticeBudget = deferAtBatchBoundary is null ? characters : MaximumBatchCharacters;
            var remainingNoticeCharacters = noticeBudget;
            var materials = new List<AcademicNotice>(selected.Length);
            var imageNumbers = new Dictionary<string, int>(StringComparer.Ordinal);
            var imagesRead = 0;
            var filesRead = 0;
            var mediaUnread = 0;
            foreach (var media in selected)
            {
                var number = 0;
                if (media.Kind == AcademicMediaKind.Image)
                    imageNumbers[media.Source.MessageId] = number = imageNumbers.GetValueOrDefault(media.Source.MessageId) + 1;
                AcademicMediaText text;
                if (remainingNoticeCharacters <= 0) text = AcademicMediaText.Failed("本批读取的附件总字数已达大小上限，未读取这一份。");
                else
                {
                    var limit = Math.Min(media.Kind == AcademicMediaKind.Image ? MaximumImageCharacters : MaximumFileCharacters,
                        remainingNoticeCharacters);
                    try { text = await read(media, limit, noticeRemainingImageBytes, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception) { text = AcademicMediaText.Failed("这份资料未能读取。"); }
                }
                if (ReferenceEquals(text, AcademicMediaText.Ignored)) continue;
                var readText = text.Text is { } value && !string.IsNullOrWhiteSpace(value)
                    ? value.Length <= MaximumFileCharacters ? value : value[..MaximumFileCharacters] : null;
                IReadOnlyList<QqAiAssistant.App.Services.Harness.HarnessImageAsset> attachedImages = [];
                if (text.Images is { Count: > 0 } candidates)
                {
                    var kept = new List<QqAiAssistant.App.Services.Harness.HarnessImageAsset>(candidates.Count);
                    foreach (var image in candidates)
                    {
                        var size = (long)image.EncodedByteCount;
                        if (size <= noticeRemainingImageBytes)
                        {
                            noticeRemainingImageBytes -= size;
                            kept.Add(image);
                        }
                        else
                        {
                            image.Dispose();
                        }
                    }
                    attachedImages = kept;
                }
                var isReadable = readText is not null || attachedImages.Count > 0;
                if (readText is not null) remainingNoticeCharacters -= readText.Length;
                if (isReadable)
                {
                    if (media.Kind == AcademicMediaKind.Image) imagesRead++;
                    else filesRead++;
                }
                else mediaUnread++;
                materials.Add(Material(media, notice, readText ?? (isReadable ? VisualOnlyStatus(media.Kind) :
                    text.Unread ?? "这份资料未能读取。"), !isReadable, number, attachedImages,
                    attachedImages.Count != 0 ? text.Proof : null));
            }
            // A message with no caption can be read through its own visual assets or local text.
            if (string.IsNullOrWhiteSpace(notice.Text))
            {
                var readable = materials.Where(item => item.Source == notice.Source && !item.LinkedMaterialUnread).ToArray();
                var own = readable.Where(item => item.LinkedMaterial!.IsImage).ToArray();
                // Only a saved item already associated with this message can make a standalone file its anchor.
                if (own.Length == 0 && promoteFileOnly) own = readable;
                if (own.Length > 0)
                {
                    var recognized = own.Select(item => AcademicMediaText.WithoutVisualOnlyStatus(item.Text)).OfType<string>();
                    var text = string.Join('\n', recognized);
                    var imageText = own[0].LinkedMaterial!.IsImage;
                    if (text.Length == 0) text = VisualOnlyStatus(imageText ? AcademicMediaKind.Image : AcademicMediaKind.File);
                    var cut = Math.Min(text.Length, MaximumBatchCharacters);
                    if (cut < text.Length && char.IsHighSurrogate(text[cut - 1])) cut--;
                    notice = notice with
                    {
                        Text = text[..cut],
                        IsImageText = imageText,
                        IsFileText = !imageText,
                        VisualImages = own.SelectMany(item => item.VisualImages).ToArray(),
                        MediaProofs = own.SelectMany(item => item.MediaProofs).ToArray()
                    };
                    materials.RemoveAll(item => Array.IndexOf(own, item) >= 0);
                }
            }
            var prepared = notice with { AttachedMaterials = notice.AttachedMaterials.Concat(materials).ToArray() };
            var imageBytes = VisualImageBytes(prepared);
            var materialCharacters = noticeBudget - remainingNoticeCharacters;
            if (deferAtBatchBoundary is not null && index > 0 &&
                (materialCharacters > characters || batchImageBytes + imageBytes > MaximumBatchImageBytes ||
                    batchAnchorCharacters + prepared.Text.Length > MaximumBatchCharacters))
            {
                deferAtBatchBoundary(result[index]);
                foreach (var image in prepared.VisualImages.Concat(prepared.AttachedMaterials.SelectMany(material => material.VisualImages)))
                    image.Dispose();
                result.RemoveRange(index, result.Count - index);
                break;
            }
            characters -= materialCharacters;
            batchImageBytes += imageBytes;
            batchAnchorCharacters += prepared.Text.Length;
            result[index] = prepared;
            if (counters is not null)
            {
                counters.ImagesRead += imagesRead;
                counters.FilesRead += filesRead;
                counters.MediaUnread += mediaUnread;
            }
        }
        return result;
    }

    internal static long VisualImageBytes(AcademicNotice notice)
    {
        long total = 0;
        foreach (var image in notice.VisualImages) total += image.EncodedBytes.Length;
        foreach (var material in notice.AttachedMaterials)
            foreach (var image in material.VisualImages) total += image.EncodedBytes.Length;
        return total;
    }

    internal static IReadOnlyList<List<AcademicNotice>> SplitByImageBudget(IReadOnlyList<AcademicNotice> notices,
        long maxBatchImageBytes = MaximumBatchImageBytes)
    {
        if (notices.Count <= 1) return [notices.ToList()];
        var batches = new List<List<AcademicNotice>>();
        var current = new List<AcademicNotice>();
        long currentBytes = 0;
        foreach (var notice in notices)
        {
            var bytes = VisualImageBytes(notice);
            if (current.Count > 0 && currentBytes + bytes > maxBatchImageBytes)
            {
                batches.Add(current);
                current = [];
                currentBytes = 0;
            }
            current.Add(notice);
            currentBytes += bytes;
        }
        if (current.Count > 0) batches.Add(current);
        return batches;
    }

    private static AcademicNotice Material(AcademicMediaReference media, AcademicNotice anchor, string text, bool unread, int number,
        IReadOnlyList<QqAiAssistant.App.Services.Harness.HarnessImageAsset> visualImages, AcademicMediaProof? proof)
    {
        var image = media.Kind == AcademicMediaKind.Image;
        var title = image ? number > 1 ? $"群聊图片 {number}" : "群聊图片" :
            AcademicMaterialTitle(media.FileName) ?? "群文件";
        return new(media.Source, text)
        {
            LinkedMaterial = new(AcademicLinkedScheduleMaterial.QqMediaKey(media.Source, media.Position), title, image)
            {
                Origin = image ? AcademicMaterialOrigin.QqImage : AcademicMaterialOrigin.QqFile
            },
            LinkedMaterialAnchorId = anchor.Source.MessageId,
            LinkedMaterialUnread = unread,
            VisualImages = visualImages,
            MediaProofs = proof is null ? [] : [proof]
        };
    }

    private static string? AcademicMaterialTitle(string? fileName) =>
        AcademicExtractionWire.CleanName(fileName, 240);

    private static string VisualOnlyStatus(AcademicMediaKind kind) => kind == AcademicMediaKind.Image
        ? AcademicMediaText.VisualOnlyStatus : AcademicMediaText.PdfVisualOnlyStatus;
}
