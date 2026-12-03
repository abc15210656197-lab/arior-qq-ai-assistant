using System.IO;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

/// <summary>The text and visual assets of one QQ image or file, or a closed status saying why it was not read.</summary>
internal sealed record AcademicMediaText(string? Text, string? Unread, IReadOnlyList<HarnessImageAsset>? Images = null)
{
    internal const string VisualOnlyStatus = "[此群聊原图已完整提交给模型查看。]";

    internal static AcademicMediaText Failed(string status) => new(null, status);

    // Older cards can contain the status on its own or alongside recognizable text.
    internal static string? WithoutVisualOnlyStatus(string? text)
    {
        var content = text?.Replace(VisualOnlyStatus, "", StringComparison.Ordinal).Trim();
        return string.IsNullOrWhiteSpace(content) ? null : content;
    }
}

public sealed partial class LiveDesktopSession
{
    private const long AcademicMaximumFileBytes = 20L * 1024 * 1024;
    private const int AcademicLookupPageSize = 32;
    private static readonly TimeSpan AcademicImageReadTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AcademicFileReadTimeout = TimeSpan.FromSeconds(90);
    private static readonly string[] AcademicReadableFileTypes = [".pdf", ".docx", ".pptx", ".xlsx", ".txt", ".md", ".csv"];
    // Shared by every session: at most two local OCR or parsing jobs for summarizing at once.
    private static readonly SemaphoreSlim AcademicMediaReads = new(2, 2);

    /// <summary>
    /// Reads one image (local Windows OCR) or file (local parser) of an archived group message for summarizing. The
    /// message is re-read at its exact time in its own group; a copy already kept on this PC is used first, otherwise
    /// the existing QQ download path fetches it. Nothing is uploaded and nothing new is stored. The caller has checked
    /// that the message's group is authorized and inside the authorized reading period.
    /// </summary>
    internal async Task<AcademicMediaText> ReadAcademicMediaTextAsync(string accountId, AcademicMediaReference media,
        int maximumCharacters, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(media);
        token.ThrowIfCancellationRequested();
        if (maximumCharacters <= 0) return AcademicMediaText.Failed("本批已没有余量读取这份资料。");
        var source = ReadAcademicSource(accountId, media.Source);
        if (source is null || source.GroupId.StartsWith("qqdm:", StringComparison.Ordinal) ||
            source.Conversation is { } conversation && (conversation.Kind != ConversationKind.Group || conversation.AccountId != accountId))
            return AcademicMediaText.Failed("原消息已不在本机归档中。");
        var element = source.Elements.FirstOrDefault(item => item.Position == media.Position);
        var expected = media.Kind == AcademicMediaKind.Image ? MessageElementKind.Image : MessageElementKind.File;
        if (element is null || element.Kind != expected) return AcademicMediaText.Failed("原消息中的这份资料已变化。");
        var name = media.Kind == AcademicMediaKind.File ? FileDisplayName(element) : "QQ图片";
        if (media.Kind == AcademicMediaKind.File)
        {
            if (!AcademicReadableFileTypes.Contains(Path.GetExtension(name).ToLowerInvariant(), StringComparer.Ordinal))
                return AcademicMediaText.Failed("暂不读取这种格式的群文件。");
            if (media.Size is > AcademicMaximumFileBytes) return AcademicMediaText.Failed("群文件过大，本次未读取。");
        }

        CancellationTokenSource? deadline = null;
        var read = token;
        await AcademicMediaReads.WaitAsync(token).ConfigureAwait(false);
        try
        {
            deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
            deadline.CancelAfter(media.Kind == AcademicMediaKind.Image ? AcademicImageReadTimeout : AcademicFileReadTimeout);
            read = deadline.Token;
            var exact = new QueryScope([source.GroupId], source.ServerTimestampUtc, source.ServerTimestampUtc.AddTicks(1));
            Stream? original = TryOpenAutomaticallyRetainedQqAttachment(source, element, read);
            if (original is null)
            {
                if (media.Kind == AcademicMediaKind.File && media.Size is null)
                    return AcademicMediaText.Failed("群文件大小未知，且本机没有已保存的副本，本次未读取。");
                original = media.Kind == AcademicMediaKind.Image
                    ? (await ReadQqImageSnapshotAsync(source, element,
                        () => QqImageDownload.VerifySameSource(source, element, CheckedScope()), read).ConfigureAwait(false)).Bytes
                    : await ReadQqFileSnapshotAsync(() => { _ = CheckedScope(); return exact; }, source, element, read).ConfigureAwait(false);
            }
            using (original)
            {
                if (original.CanSeek && original.Length > AcademicMaximumFileBytes)
                    return AcademicMediaText.Failed(media.Kind == AcademicMediaKind.Image ? "图片过大，本次未读取。" : "群文件过大，本次未读取。");
                using var buffer = new MemoryStream();
                await original.CopyToAsync(buffer, read).ConfigureAwait(false);
                if (buffer.Length > AcademicMaximumFileBytes)
                    return AcademicMediaText.Failed(media.Kind == AcademicMediaKind.Image ? "图片过大，本次未读取。" : "群文件过大，本次未读取。");
                var bytes = buffer.ToArray();
                var docId = Convert.ToHexString(SHA256.HashData(bytes));
                string? text;
                var visualImages = new List<HarnessImageAsset>();
                if (media.Kind == AcademicMediaKind.Image)
                {
                    try
                    {
                        var info = new AttachmentDocumentInfo(docId, name, "jpg", 1, 0, true, string.Empty);
                        visualImages.Add(await AttachmentImageReader.PrepareAsync(info, bytes, read).ConfigureAwait(false));
                    }
                    catch (Exception error) when (error is not OperationCanceledException) { }
                    try
                    {
                        text = await new WindowsAttachmentOcr().ReadImageTextAsync(new MemoryStream(bytes, writable: false), read, preserveLines: true).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is not OperationCanceledException) { text = null; }
                }
                else
                {
                    var parsed = await new LocalAttachmentParser().ParseAsync(new MemoryStream(bytes, writable: false), name, read).ConfigureAwait(false);
                    text = string.Join('\n', parsed.Units.Where(unit => !unit.IsStatusOnly && !string.IsNullOrWhiteSpace(unit.Text))
                        .Select(unit => unit.Text.Trim()));
                    if (name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) && (string.IsNullOrWhiteSpace(text) || parsed.HasUnreadVisuals))
                    {
                        var pdfInfo = new AttachmentDocumentInfo(docId, name, "pdf", Math.Max(1, parsed.Units.Count), text?.Length ?? 0, true, string.Empty);
                        long renderedBytes = 0;
                        for (var page = 1; page <= AttachmentPdfPageReader.MaximumPages; page++)
                        {
                            try
                            {
                                var pageId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{docId}:page:{page}")));
                                var visual = await AttachmentPdfPageReader.PrepareAsync(pdfInfo with { Id = pageId }, bytes, page, read).ConfigureAwait(false);
                                var nextBytes = renderedBytes + visual.Image.EncodedBytes.Length;
                                if (nextBytes > AcademicNoticeMediaReader.MaximumBatchImageBytes && visualImages.Count > 0)
                                {
                                    visual.Image.Dispose();
                                    break;
                                }
                                renderedBytes = nextBytes;
                                visualImages.Add(visual.Image);
                                if (page >= visual.PageCount) break;
                            }
                            catch (Exception error) when (error is not OperationCanceledException) { break; }
                        }
                        if (string.IsNullOrWhiteSpace(text) && visualImages.Count > 0)
                            text = $"[此 PDF 群文件（{name}）共提交 {visualImages.Count} 页页面画面给模型查看。]";
                    }
                }
                _ = CheckedScope();
                if (string.IsNullOrWhiteSpace(text) && visualImages.Count == 0)
                    return AcademicMediaText.Failed(media.Kind == AcademicMediaKind.Image ? "未能从这张图片识别文字。" : "群文件中没有可读的文字。");
                return new(string.IsNullOrWhiteSpace(text) ? null : Bound(text.Trim(), maximumCharacters), null, visualImages);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        {
            return AcademicMediaText.Failed(media.Kind == AcademicMediaKind.Image ? "图片读取超时，本次未读取。" : "群文件读取超时，本次未读取。");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // A closed status only: the failure text of a download or parser is never passed on.
            return AcademicMediaText.Failed(media.Kind == AcademicMediaKind.Image ? "这张图片未能读取。" : "这个群文件未能读取。");
        }
        finally
        {
            deadline?.Dispose();
            AcademicMediaReads.Release();
        }

        CanonicalMessage CheckedScope()
        {
            read.ThrowIfCancellationRequested();
            if (!string.Equals(_archive.BoundAccountId, accountId, StringComparison.Ordinal))
                throw QqAttachmentFailures.Create("outside_scope");
            return ReadAcademicSource(accountId, media.Source) ?? throw QqAttachmentFailures.Create("outside_scope");
        }

        static string Bound(string text, int maximum)
        {
            if (text.Length <= maximum) return text;
            var cut = char.IsHighSurrogate(text[maximum - 1]) ? maximum - 1 : maximum;
            return text[..cut].TrimEnd();
        }
    }

    /// <summary>
    /// Archived messages of the anchor's group on one side of it, nearest first: before it back to
    /// <paramref name="startUtc"/>, or after it up to <paramref name="endUtc"/>. Both bounds are the caller's
    /// authorized interval already narrowed to the rule group's lookup limit; at most <paramref name="maximum"/> rows.
    /// </summary>
    internal IReadOnlyList<CanonicalMessage> ReadAcademicLookupWindow(string accountId, CanonicalMessage anchor,
        DateTimeOffset startUtc, DateTimeOffset endUtc, bool later, int maximum, CancellationToken token,
        CanonicalMessage? resumeAfter = null, IReadOnlySet<string>? excludedMessageIds = null)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        token.ThrowIfCancellationRequested();
        if (maximum <= 0 || !string.Equals(_archive.BoundAccountId, accountId, StringComparison.Ordinal) ||
            anchor.GroupId.StartsWith("qqdm:", StringComparison.Ordinal) ||
            anchor.Conversation is { } conversation && (conversation.Kind != ConversationKind.Group || conversation.AccountId != accountId) ||
            (later ? endUtc <= anchor.ServerTimestampUtc : startUtc > anchor.ServerTimestampUtc)) return [];
        var scope = later
            ? new QueryScope([anchor.GroupId], anchor.ServerTimestampUtc, endUtc, allowContext: true)
            : new QueryScope([anchor.GroupId], startUtc, anchor.ServerTimestampUtc.AddTicks(1), allowContext: true);
        var result = new List<CanonicalMessage>();
        var cursor = resumeAfter ?? anchor;
        if (resumeAfter is not null &&
            (!scope.Contains(cursor.GroupId, cursor.ServerTimestampUtc) || cursor.GroupId != anchor.GroupId ||
             cursor.Conversation is { } cursorConversation &&
                (cursorConversation.AccountId != accountId || cursorConversation.Kind != ConversationKind.Group) ||
             !(later ? Follows(cursor, anchor) : Follows(anchor, cursor)))) return [];
        while (result.Count < maximum)
        {
            token.ThrowIfCancellationRequested();
            var current = cursor;
            var rows = _archive.ReadAcademicNeighbors(accountId, scope, current, AcademicLookupPageSize, token)
                .Where(message => later ? Follows(message, current) : Follows(current, message))
                .OrderBy(message => message.ServerTimestampUtc).ThenBy(message => message.MessageId, StringComparer.Ordinal).ToArray();
            if (rows.Length == 0) break;
            foreach (var message in later ? rows : Enumerable.Reverse(rows))
            {
                if (excludedMessageIds?.Contains(message.MessageId) == true ||
                    string.IsNullOrWhiteSpace(AcademicNoticeContextSelector.PlainText(message))) continue;
                result.Add(message);
                if (result.Count == maximum) break;
            }
            cursor = later ? rows[^1] : rows[0];
            if (rows.Length < AcademicLookupPageSize) break;
        }
        token.ThrowIfCancellationRequested();
        if (!string.Equals(_archive.BoundAccountId, accountId, StringComparison.Ordinal)) return [];
        return result.Where(message => message.GroupId == anchor.GroupId && scope.Contains(message.GroupId, message.ServerTimestampUtc) &&
            (message.Conversation is null || message.Conversation.Kind == ConversationKind.Group && message.Conversation.AccountId == accountId))
            .ToArray();

        // Archive order: by send time, then by message ID for equal times.
        static bool Follows(CanonicalMessage message, CanonicalMessage reference) =>
            message.ServerTimestampUtc > reference.ServerTimestampUtc || message.ServerTimestampUtc == reference.ServerTimestampUtc &&
            StringComparer.Ordinal.Compare(message.MessageId, reference.MessageId) > 0;
    }
}
