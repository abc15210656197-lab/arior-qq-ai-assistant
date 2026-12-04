using System.IO;
using System.Security.Cryptography;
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
    internal const string PdfVisualOnlyStatus = "[已向模型提供此 PDF 群文件的可用页面画面。]";

    internal static AcademicMediaText Failed(string status) => new(null, status);
    internal static readonly AcademicMediaText Ignored = new(null, null);
    internal AcademicMediaProof? Proof { get; init; }

    // Older cards can contain the status on its own or alongside recognizable text.
    internal static string? WithoutVisualOnlyStatus(string? text)
    {
        var content = text?.Replace(VisualOnlyStatus, "", StringComparison.Ordinal)
            .Replace(PdfVisualOnlyStatus, "", StringComparison.Ordinal).Trim();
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
    // Shared by every session: at most two foreground reads for summarizing at once.
    private static readonly SemaphoreSlim AcademicMediaReads = new(2, 2);
    private readonly AcademicMediaOcrCache _academicMediaOcr = new();

    /// <summary>
    /// Reads one image or file of an archived group message for summarizing. The
    /// message is re-read at its exact time in its own group; a copy already kept on this PC is used first, otherwise
    /// the existing QQ download path fetches it. Nothing is uploaded and nothing new is stored. The caller has checked
    /// that the message's group is authorized and inside the authorized reading period.
    /// </summary>
    internal async Task<AcademicMediaText> ReadAcademicMediaTextAsync(string accountId, AcademicMediaReference media,
        int maximumCharacters, long maximumImageBytes, CancellationToken token, string? expectedOriginal = null,
        IReadOnlyList<int>? proofPages = null, AttachmentAiReadingOptions? readingOptions = null)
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
        var attachmentOptions = readingOptions ?? CaptureAttachmentAiReadingOptions();
        var name = media.Kind == AcademicMediaKind.File ? FileDisplayName(element) : "QQ图片";
        var gif = AttachmentReadBudget.IsGif(name) || AttachmentReadBudget.IsGif(media.FileName) ||
            AttachmentReadBudget.IsGif(element.Attributes.GetValueOrDefault("file")) ||
            AttachmentReadBudget.IsGif(element.Attributes.GetValueOrDefault("format")) ||
            AttachmentReadBudget.IsGif(element.Attributes.GetValueOrDefault("mime_type"));
        if (gif && !attachmentOptions.ReadGif) return AcademicMediaText.Ignored;
        if (media.Kind == AcademicMediaKind.File)
        {
            if (!gif && !AcademicReadableFileTypes.Contains(Path.GetExtension(name).ToLowerInvariant(), StringComparer.Ordinal))
                return AcademicMediaText.Failed("暂不读取这种格式的群文件。");
            if (media.Size is > AcademicMaximumFileBytes) return AcademicMediaText.Failed("群文件过大，本次未读取。");
        }

        CancellationTokenSource? deadline = null;
        var read = token;
        var visualImages = new List<HarnessImageAsset>();
        var imagesTransferred = false;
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
                if (media.Kind == AcademicMediaKind.Image)
                {
                    var snapshot = await ReadQqImageSnapshotAsync(source, element,
                        () => QqImageDownload.VerifySameSource(source, element, CheckedScope()), read).ConfigureAwait(false);
                    if (!attachmentOptions.ReadGif && AttachmentReadBudget.IsGif(snapshot.Name))
                    {
                        snapshot.Bytes.Dispose();
                        return AcademicMediaText.Ignored;
                    }
                    original = snapshot.Bytes;
                }
                else original = await ReadQqFileSnapshotAsync(() => { _ = CheckedScope(); return exact; }, source, element, read)
                    .ConfigureAwait(false);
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
                var backgroundOwnsBytes = false;
                try
                {
                    gif |= bytes.AsSpan().StartsWith("GIF87a"u8) || bytes.AsSpan().StartsWith("GIF89a"u8);
                    if (gif && !attachmentOptions.ReadGif) return AcademicMediaText.Ignored;
                    var fileBudget = new AttachmentReadBudget(media.Kind == AcademicMediaKind.File ? attachmentOptions.FileTokenLimit : 0);
                    var docId = Convert.ToHexString(SHA256.HashData(bytes));
                    if (expectedOriginal is not null && !string.Equals(docId, expectedOriginal, StringComparison.Ordinal))
                        return AcademicMediaText.Failed("原附件已变化，无法用当前副本核对引用。");
                    var cacheKey = $"{accountId}:{docId}";
                    var ocr = new WindowsAttachmentOcr();
                    string? text;
                    Func<byte[], CancellationToken, Task>? optionalOcr = null;
                    Func<string?>? completedOcr = null;
                    IReadOnlyList<int>? selectedProofPages = null;
                    if (media.Kind == AcademicMediaKind.Image || gif)
                    {
                        await PrepareImageAsync(docId, bytes, fileBudget).ConfigureAwait(false);
                        text = _academicMediaOcr.TryRead(cacheKey, page: 0);
                        if (text is null && visualImages.Count > 0)
                        {
                            completedOcr = () => _academicMediaOcr.TryRead(cacheKey, 0);
                            optionalOcr = async (input, cancellation) => _academicMediaOcr.Remember(cacheKey, 0,
                                await ocr.ReadImageLinesAsync(input, cancellation).ConfigureAwait(false), cancellation);
                        }
                        else if (text is null)
                        {
                            text = await ocr.ReadImageLinesAsync(bytes, read).ConfigureAwait(false);
                            _academicMediaOcr.Remember(cacheKey, 0, text, read);
                        }
                    }
                    else if (proofPages is not null)
                    {
                        await RecognizePdfPagesAsync(bytes, cacheKey, proofPages, read).ConfigureAwait(false);
                        text = CompletedPdfText(cacheKey, proofPages);
                    }
                    else
                    {
                        var parser = new LocalAttachmentParser();
                        using var content = new MemoryStream(bytes, writable: false);
                        var isPdf = name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
                        AttachmentParseResult parsed;
                        if (isPdf)
                        {
                            var uncachedPages = new List<int>();
                            using var renderer = new AttachmentPdfPageReader.RenderSession(content);
                            parsed = await parser.ParseAcademicPdfAsync(renderer, new(docId, name, "pdf", 1, 0, true, string.Empty),
                                visualImages, maximumImageBytes, read, preferPreparedVisualToOcr: true,
                                readAvailablePageOcr: (page, visualAccepted) =>
                                {
                                    var recognized = _academicMediaOcr.TryRead(cacheKey, page);
                                    if (recognized is null && visualAccepted) uncachedPages.Add(page);
                                    return recognized;
                                }, rememberPageOcr: (page, recognized) => _academicMediaOcr.Remember(cacheKey, page, recognized, read),
                                acceptVisual: image => fileBudget.TryTakeImage(AttachmentReadBudget.EstimateImage(image)))
                                .ConfigureAwait(false);
                            if (uncachedPages.Count > 0)
                            {
                                selectedProofPages = uncachedPages;
                                completedOcr = () => CompletedPdfText(cacheKey, uncachedPages);
                                optionalOcr = (input, cancellation) => RecognizePdfPagesAsync(input, cacheKey, uncachedPages, cancellation);
                            }
                        }
                        else parsed = await parser.ParseAsync(content, name, read).ConfigureAwait(false);
                        text = string.Join('\n', parsed.Units.Where(unit => !unit.IsStatusOnly && !string.IsNullOrWhiteSpace(unit.Text))
                            .Select(unit => unit.Text.Trim()));
                    }
                    VerifyCurrentMediaSource(read);
                    if (!string.IsNullOrWhiteSpace(text))
                        text = fileBudget.TakeText(Bound(text.Trim(), maximumCharacters), read);
                    if (string.IsNullOrWhiteSpace(text) && visualImages.Count == 0)
                        return AcademicMediaText.Failed(fileBudget.WasLimited ? AttachmentReadBudget.LimitNotice(attachmentOptions.FileTokenLimit) :
                            media.Kind == AcademicMediaKind.Image ? "未能从这张图片识别文字。" : "群文件中没有可读的文字。");
                    Task? pending = null;
                    if (optionalOcr is not null)
                    {
                        pending = _academicMediaOcr.TryStart(cacheKey, bytes, token, _backgroundAttachmentOcr.TrySchedule,
                            (input, cancellation) =>
                            {
                                VerifyCurrentMediaSource(cancellation);
                                return optionalOcr(input, cancellation);
                            }, out backgroundOwnsBytes);
                    }
                    var result = new AcademicMediaText(string.IsNullOrWhiteSpace(text) ? null : text, null,
                        visualImages);
                    imagesTransferred = true;
                    var proofCharacters = maximumCharacters - (result.Text?.Length ?? 0);
                    var proofRemaining = fileBudget.Remaining;
                    return completedOcr is null ? result : result with
                    {
                        Proof = new(() => ReadProof(requireComplete: proofRemaining != long.MaxValue), pending, async cancellation =>
                        {
                            // This reference may have missed an admission slot before another reference queued its OCR.
                            if (_academicMediaOcr.FindPending(cacheKey) is { } shared)
                                await shared.WaitAsync(cancellation).ConfigureAwait(false);
                            VerifyCurrentMediaSource(cancellation);
                            var confirmed = ReadProof(requireComplete: true, cancellation: cancellation);
                            if (confirmed is { Length: > 0 } ||
                                selectedProofPages?.All(page => _academicMediaOcr.TryRead(cacheKey, page) is not null) == true)
                                return confirmed;
                            var fallback = await ReadAcademicMediaTextAsync(accountId, media, maximumCharacters, 0, cancellation,
                                docId, selectedProofPages, attachmentOptions).ConfigureAwait(false);
                            return BoundProof(fallback.Text, cancellation);
                        }, VerifyCurrentMediaSource)
                    };

                    string? ReadProof(bool requireComplete, CancellationToken cancellation = default) =>
                        requireComplete && selectedProofPages?.Any(page => _academicMediaOcr.TryRead(cacheKey, page) is null) == true
                            ? null : BoundProof(completedOcr?.Invoke(), cancellation);

                    string? BoundProof(string? value, CancellationToken cancellation)
                    {
                        if (proofRemaining == long.MaxValue || string.IsNullOrWhiteSpace(value)) return value;
                        if (proofCharacters <= (result.Text is null ? 0 : 1) || proofRemaining == 0) return null;
                        var joined = result.Text is null ? Bound(value, proofCharacters) : "\n" + Bound(value, proofCharacters - 1);
                        return new AttachmentReadBudget(checked((int)proofRemaining)).TakeText(joined, cancellation).TrimStart('\n');
                    }
                }
                finally
                {
                    if (!backgroundOwnsBytes) CryptographicOperations.ZeroMemory(bytes);
                }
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
            if (!imagesTransferred)
                foreach (var image in visualImages) image.Dispose();
            deadline?.Dispose();
            AcademicMediaReads.Release();
        }

        async Task PrepareImageAsync(string documentId, byte[] bytes, AttachmentReadBudget budget)
        {
            if (maximumImageBytes <= 0) return;
            try
            {
                var info = new AttachmentDocumentInfo(documentId, name, "jpg", 1, 0, true, string.Empty);
                var image = await AttachmentImageReader.PrepareAsync(info, bytes, read).ConfigureAwait(false);
                if (image.EncodedByteCount <= maximumImageBytes &&
                    budget.TryTakeImage(AttachmentReadBudget.EstimateImage(image))) visualImages.Add(image);
                else image.Dispose();
            }
            catch (Exception error) when (error is not OperationCanceledException) { }
        }

        async Task RecognizePdfPagesAsync(byte[] bytes, string cacheKey, IReadOnlyList<int> pages, CancellationToken cancellation)
        {
            using var input = new MemoryStream(bytes, writable: false);
            using var renderer = new AttachmentPdfPageReader.RenderSession(input);
            foreach (var page in pages)
            {
                cancellation.ThrowIfCancellationRequested();
                if (_academicMediaOcr.TryRead(cacheKey, page) is not null) continue;
                var recognized = await WindowsAttachmentOcr.ReadPdfPageTextAsync(renderer, page, cancellation).ConfigureAwait(false);
                renderer.ReleasePage();
                _academicMediaOcr.Remember(cacheKey, page, recognized, cancellation);
            }
        }

        string CompletedPdfText(string cacheKey, IReadOnlyList<int> pages) =>
            string.Join('\n', pages.Select(page => _academicMediaOcr.TryRead(cacheKey, page)).OfType<string>());

        CanonicalMessage CheckedScope()
        {
            read.ThrowIfCancellationRequested();
            if (!string.Equals(_archive.BoundAccountId, accountId, StringComparison.Ordinal))
                throw QqAttachmentFailures.Create("outside_scope");
            return ReadAcademicSource(accountId, media.Source) ?? throw QqAttachmentFailures.Create("outside_scope");
        }

        void VerifyCurrentMediaSource(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            _lifetime.Token.ThrowIfCancellationRequested();
            var current = ReadAcademicSource(accountId, media.Source) ?? throw QqAttachmentFailures.Create("outside_scope");
            if (media.Kind == AcademicMediaKind.Image) QqImageDownload.VerifySameSource(source, element, current);
            else if (current.Conversation != source.Conversation || current.SenderId != source.SenderId ||
                current.Elements.FirstOrDefault(item => item.Position == media.Position) is not { } currentFile ||
                currentFile.Kind != element.Kind || currentFile.Text != element.Text || currentFile.Attributes.Count != element.Attributes.Count ||
                element.Attributes.Any(pair => currentFile.Attributes.GetValueOrDefault(pair.Key) != pair.Value))
                throw QqAttachmentFailures.Create("source_changed");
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
