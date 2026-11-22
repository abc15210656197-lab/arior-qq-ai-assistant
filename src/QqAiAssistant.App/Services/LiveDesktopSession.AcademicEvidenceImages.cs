using System.IO;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Contracts.Messages;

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

public sealed partial class LiveDesktopSession
{
    internal const int MaximumAcademicEvidenceImages = 4;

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
        var images = source.Elements.Where(element => element.Kind == MessageElementKind.Image).Take(MaximumAcademicEvidenceImages).ToArray();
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
}
