using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>
/// Adds the local text of QQ images and files to a batch of notices, as linked material bound to the message that
/// carried them. Each notice reads only what its rule group allows, within fixed counts per notice and per batch. A
/// read that fails is kept as unread material so the model knows it was not seen. The reader delegate does the local
/// OCR or parsing; nothing here leaves the PC.
/// </summary>
internal sealed class AcademicNoticeMediaReader(
    Func<AcademicMediaReference, int, CancellationToken, Task<AcademicMediaText>> read)
{
    internal const int MaximumImagesPerNotice = 4;
    internal const int MaximumFilesPerNotice = 2;
    internal const int MaximumReadsPerBatch = 12;
    internal const int MaximumImageCharacters = 16_000;
    internal const int MaximumFileCharacters = AcademicNoticeExtractor.MaximumBatchCharacters;
    internal const int MaximumBatchCharacters = AcademicNoticeExtractor.MaximumBatchCharacters;

    internal async Task<List<AcademicNotice>> AttachAsync(IReadOnlyList<AcademicNotice> notices,
        Func<AcademicNotice, AcademicReadingOptions> options, CancellationToken token, AcademicLookupCounters? counters = null)
    {
        ArgumentNullException.ThrowIfNull(notices);
        ArgumentNullException.ThrowIfNull(options);
        var result = notices.ToList();
        var reads = MaximumReadsPerBatch;
        var characters = MaximumBatchCharacters;
        for (var index = 0; index < result.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var notice = result[index];
            var option = options(notice);
            if (!option.ReadImages && !option.ReadFiles) continue;
            // The notice's own media first, then that of messages bound to it (never background-only or other groups).
            var references = notice.MediaReferences
                .Concat((notice.Context ?? []).Where(item => !item.IsBackgroundOnlyContext && item.Source.GroupId == notice.Source.GroupId)
                    .SelectMany(item => item.MediaReferences))
                .Where(media => media.Source.GroupId == notice.Source.GroupId &&
                    (media.Kind == AcademicMediaKind.Image ? option.ReadImages : option.ReadFiles))
                .DistinctBy(media => (media.Source.MessageId, media.Position))
                .ToArray();
            var selected = references.Where(media => media.Kind == AcademicMediaKind.Image).Take(MaximumImagesPerNotice)
                .Concat(references.Where(media => media.Kind == AcademicMediaKind.File).Take(MaximumFilesPerNotice)).ToArray();
            if (selected.Length == 0) continue;
            var materials = new List<AcademicNotice>(selected.Length);
            var imageNumbers = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var media in selected)
            {
                var number = 0;
                if (media.Kind == AcademicMediaKind.Image)
                    imageNumbers[media.Source.MessageId] = number = imageNumbers.GetValueOrDefault(media.Source.MessageId) + 1;
                AcademicMediaText text;
                if (reads == 0 || characters <= 0) text = AcademicMediaText.Failed("本批读取的图片和文件已达上限，未读取这一份。");
                else
                {
                    reads--;
                    var limit = Math.Min(media.Kind == AcademicMediaKind.Image ? MaximumImageCharacters : MaximumFileCharacters, characters);
                    try { text = await read(media, limit, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception) { text = AcademicMediaText.Failed("这份资料未能读取。"); }
                }
                var readText = text.Text is { } value && !string.IsNullOrWhiteSpace(value)
                    ? value.Length <= MaximumFileCharacters ? value : value[..MaximumFileCharacters] : null;
                if (readText is not null)
                {
                    characters -= readText.Length;
                    if (counters is not null)
                    {
                        if (media.Kind == AcademicMediaKind.Image) counters.ImagesRead++;
                        else counters.FilesRead++;
                    }
                }
                else if (counters is not null) counters.MediaUnread++;
                materials.Add(Material(media, notice, readText ?? text.Unread ?? "这份资料未能读取。", readText is null, number,
                    readText is null ? [] : text.Images ?? []));
            }
            // A message that is only an image becomes readable through its own recognized text and visual attachment.
            if (string.IsNullOrWhiteSpace(notice.Text))
            {
                var own = materials.Where(item => item.Source == notice.Source && item.LinkedMaterial!.IsImage &&
                    !item.LinkedMaterialUnread).ToArray();
                if (own.Length > 0)
                {
                    notice = notice with
                    {
                        Text = string.Join('\n', own.Select(item => item.Text)),
                        IsImageText = true,
                        VisualImages = own.SelectMany(item => item.VisualImages).ToArray()
                    };
                    materials.RemoveAll(item => Array.IndexOf(own, item) >= 0);
                }
            }
            result[index] = notice with { AttachedMaterials = notice.AttachedMaterials.Concat(materials).ToArray() };
        }
        return result;
    }

    private static AcademicNotice Material(AcademicMediaReference media, AcademicNotice anchor, string text, bool unread, int number,
        IReadOnlyList<QqAiAssistant.App.Services.Harness.HarnessImageAsset> visualImages)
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
            VisualImages = visualImages
        };
    }

    private static string? AcademicMaterialTitle(string? fileName) =>
        AcademicExtractionWire.CleanName(fileName, 240);
}
