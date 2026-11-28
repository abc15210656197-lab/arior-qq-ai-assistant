using System.IO;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services;

/// <summary>
/// Preview pictures of an evidence message for the academic drawer, so a reading taken from an image can be checked
/// against the image itself. <see cref="ImageOnly"/> says the message has no text of its own, so its saved quote is
/// text recognized on this PC.
/// </summary>
internal sealed record AcademicEvidenceImages(IReadOnlyList<byte[]> Jpegs, bool ImageOnly, string? Notice)
{
    internal static readonly AcademicEvidenceImages None = new([], false, null);
}

/// <summary>
/// Lightweight metadata for a QQ image or file element in an archived evidence message, used to display compact
/// attachment chips on collapsed cards without triggering network downloads or image decoding.
/// </summary>
internal sealed record AcademicEvidenceMediaItem(
    AcademicSource Source,
    int Position,
    AcademicMediaKind Kind,
    string? FileName,
    long? SizeBytes)
{
    internal bool ImageOnlyMessage { get; init; }
}

public sealed partial class LiveDesktopSession
{
    internal const int MaximumAcademicEvidenceImages = 16;

    /// <summary>
    /// The pictures of one archived group message, as local preview JPEGs. The message is re-read at its exact time in
    /// its own group; a copy already kept on this PC is used first, otherwise the existing QQ download path fetches it.
    /// Nothing is uploaded or newly stored. The caller has checked that the group is authorized for the drawer.
    /// </summary>
    internal async Task<AcademicEvidenceImages> ReadAcademicEvidenceImagesAsync(string accountId, AcademicSource academicSource,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = ReadAcademicSource(accountId, academicSource);
        if (source is null || source.GroupId.StartsWith("qqdm:", StringComparison.Ordinal) ||
            source.Conversation is { } conversation && (conversation.Kind != ConversationKind.Group || conversation.AccountId != accountId))
            return AcademicEvidenceImages.None;
        var images = source.Elements.Where(element => element.Kind == MessageElementKind.Image)
            .Take(MaximumAcademicEvidenceImages).ToArray();
        if (images.Length == 0) return AcademicEvidenceImages.None;
        var imageOnly = source.Elements.All(element => element.Kind == MessageElementKind.Image || string.IsNullOrWhiteSpace(element.Text));

        var previews = new List<byte[]>(images.Length);
        string? notice = null;
        foreach (var element in images)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
            deadline.CancelAfter(AcademicImageReadTimeout);
            var read = deadline.Token;
            try
            {
                Stream? original = TryOpenAutomaticallyRetainedQqAttachment(source, element, read);
                original ??= (await ReadQqImageSnapshotAsync(source, element,
                    () => QqImageDownload.VerifySameSource(source, element, CheckedScope(read)), read).ConfigureAwait(false)).Bytes;
                await using (original)
                {
                    var preview = await QqImagePreviewEncoder.EncodeAsync(original, read).ConfigureAwait(false);
                    if (preview.State == QqImagePreviewState.Ready && preview.JpegBytes.Length > 0) previews.Add(preview.JpegBytes);
                    else notice ??= preview.Notice;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                // A closed status only: the failure text of a download is never passed on.
                notice ??= "原图暂时无法读取，可打开 QQ 原消息查看。";
            }
        }
        return new(previews, imageOnly, previews.Count < images.Length ? notice : null);

        CanonicalMessage CheckedScope(CancellationToken read)
        {
            read.ThrowIfCancellationRequested();
            if (!string.Equals(_archive.BoundAccountId, accountId, StringComparison.Ordinal))
                throw QqAttachmentFailures.Create("outside_scope");
            return ReadAcademicSource(accountId, academicSource) ?? throw QqAttachmentFailures.Create("outside_scope");
        }
    }

    internal async Task OpenAcademicEvidenceImageAsync(string accountId, AcademicSource academicSource, int position,
        Action verifyAuthorization, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        deadline.CancelAfter(AcademicImageReadTimeout);
        var token = deadline.Token;
        token.ThrowIfCancellationRequested();
        verifyAuthorization();
        var source = ReadAcademicSource(accountId, academicSource);
        if (source is null || source.GroupId.StartsWith("qqdm:", StringComparison.Ordinal) ||
            source.Conversation is { } conversation && (conversation.Kind != ConversationKind.Group || conversation.AccountId != accountId) ||
            source.Elements.SingleOrDefault(element => element.Position == position && element.Kind == MessageElementKind.Image)
                is not { } image)
            throw QqAttachmentFailures.Create("qq_attachment_unavailable");

        VerifySource();
        using var original = TryOpenAutomaticallyRetainedQqAttachment(source, image, token) ??
            (await ReadQqImageSnapshotAsync(source, image, VerifySource, token).ConfigureAwait(false)).Bytes;
        var identity = FormattableString.Invariant(
            $"{accountId}\nqq-academic-image\n{source.GroupId}\n{source.MessageId}\n{source.ServerTimestampUtc:O}\n{position}");
        await new AcademicOriginalImage(new OpenedAttachmentStore(_runtime))
            .OpenAsync(identity, original, VerifySource, token).ConfigureAwait(false);

        void VerifySource()
        {
            token.ThrowIfCancellationRequested();
            verifyAuthorization();
            QqImageDownload.VerifySameSource(source, image, ReadAcademicSource(accountId, academicSource));
        }
    }

    /// <summary>
    /// Reads only lightweight local archive metadata (file name, size, image presence) for one authorized evidence
    /// message. Pure local lookup: never performs network requests, downloads, or model calls.
    /// </summary>
    internal IReadOnlyList<AcademicEvidenceMediaItem> ReadAcademicEvidenceAttachments(string accountId, AcademicSource academicSource)
    {
        var source = ReadAcademicSource(accountId, academicSource);
        if (source is null || source.GroupId.StartsWith("qqdm:", StringComparison.Ordinal) ||
            source.Conversation is { } conversation && (conversation.Kind != ConversationKind.Group || conversation.AccountId != accountId))
            return [];
        var media = AcademicNoticeContextSelector.MediaOf(source, academicSource);
        if (media.Count == 0) return [];
        var results = new List<AcademicEvidenceMediaItem>(media.Count);
        var imageOnly = source.Elements.Any(element => element.Kind == MessageElementKind.Image) &&
            source.Elements.All(element => element.Kind == MessageElementKind.Image || string.IsNullOrWhiteSpace(element.Text));
        foreach (var reference in media)
        {
            var fileName = reference.Kind == AcademicMediaKind.File
                ? reference.FileName ?? FileDisplayName(source.Elements.FirstOrDefault(element => element.Position == reference.Position)!)
                : null;
            results.Add(new AcademicEvidenceMediaItem(academicSource, reference.Position, reference.Kind, fileName, reference.Size)
                { ImageOnlyMessage = imageOnly });
        }
        return results;
    }
}
