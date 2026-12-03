using System.Globalization;
using System.IO;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    internal (CanonicalMessage Message, MessageElement Element) ResolveAnswerAttachment(Guid generation, PresentationAttachment attachment)
    {
        var active = GetActiveChatScope(generation);
        var source = _archive.ReadScopedMessage(active.Scope, attachment.MessageId) ?? throw OutsideAnswerAttachmentScope();
        var element = MatchAnswerAttachment(source, attachment) ??
            throw new AttachmentReadException("attachment_unavailable", "原消息中没有找到唯一对应的附件。可在收件查看原消息。");
        GetActiveChatScope(generation);
        return (source, element);
    }

    internal static MessageElement? MatchAnswerAttachment(CanonicalMessage source, PresentationAttachment attachment)
    {
        if (source.MessageId != attachment.MessageId) return null;
        var kind = attachment.IsImage ? "图片" : "群文件";
        var matches = AiSourceMetadataFactory.Create(source).Resources.Where(resource => resource.Kind == kind &&
            resource.Title == attachment.Title && (attachment.ElementPosition is null || resource.ElementPosition == attachment.ElementPosition))
            .Take(2).ToArray();
        return matches.Length == 1 ? source.Elements.Single(element => element.Position == matches[0].ElementPosition) : null;
    }

    internal Stream OpenPreparedAnswerAttachment(Guid generation, string documentId, CancellationToken token)
    {
        GetActiveChatAttachmentWorkspace(generation).RequireOriginalInfo(documentId, generation);
        _ = FileLibrary;
        var original = _fileLibrary!.OpenOriginal(documentId, token);
        try { GetActiveChatScope(generation); return original; }
        catch { original.Dispose(); throw; }
    }

    internal async Task<string> MaterializeAnswerAttachmentAsync(Guid generation, PresentationAttachment attachment,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = linked.Token;
        return await Task.Run(async () =>
        {
            var account = _archive.BoundAccountId ?? throw OutsideAnswerAttachmentScope();
            var store = new OpenedAttachmentStore(_runtime);
            if (attachment.DocumentId is { } documentId)
            {
                VerifyDocument();
                using var original = OpenPreparedAnswerAttachment(generation, documentId, token);
                return await store.MaterializeAsync(account + "\ndocument\n" + documentId, attachment.Title,
                    original, VerifyDocument, token).ConfigureAwait(false);

                void VerifyDocument()
                {
                    VerifyScope();
                    VerifyPreparedAnswerAttachment(generation, documentId, attachment);
                }
            }

            var (source, element) = ResolveAnswerAttachment(generation, attachment);
            VerifyQqSource();
            using var content = await ReadAnswerAttachmentCopyAsync(generation, attachment, token).ConfigureAwait(false);
            var identity = FormattableString.Invariant($"{account}\nqq\n{source.GroupId}\n{source.MessageId}\n{element.Position}");
            return await store.MaterializeAsync(identity, attachment.Title, content, VerifyQqSource, token).ConfigureAwait(false);

            void VerifyScope()
            {
                token.ThrowIfCancellationRequested();
                GetActiveChatScope(generation);
                if (_archive.BoundAccountId != account) throw OutsideAnswerAttachmentScope();
            }

            void VerifyQqSource()
            {
                VerifyScope();
                var (current, currentElement) = ResolveAnswerAttachment(generation, attachment);
                if (current.Conversation != source.Conversation || current.GroupId != source.GroupId ||
                    current.SenderId != source.SenderId || current.ServerTimestampUtc != source.ServerTimestampUtc ||
                    current.Conversation is { } conversation && conversation.AccountId != account ||
                    currentElement.Position != element.Position || currentElement.Kind != element.Kind ||
                    currentElement.Text != element.Text || currentElement.Attributes.Count != element.Attributes.Count ||
                    element.Attributes.Any(pair => currentElement.Attributes.GetValueOrDefault(pair.Key) != pair.Value))
                    throw QqAttachmentFailures.Create("source_changed");
            }
        }, token).ConfigureAwait(false);
    }

    private void VerifyPreparedAnswerAttachment(Guid generation, string documentId, PresentationAttachment attachment)
    {
        var workspace = GetActiveChatAttachmentWorkspace(generation);
        var info = workspace.RequireOriginalInfo(documentId, generation);
        if (!MatchesPreparedAnswerAttachment(info, attachment))
            throw new AttachmentReadException("attachment_unavailable", "没有找到这条引用对应的文件原件。");
        GetActiveChatScope(generation);
    }

    internal static bool MatchesPreparedAnswerAttachment(AttachmentDocumentInfo info, PresentationAttachment attachment)
    {
        if (attachment.DocumentId != info.Id || attachment.Title != info.DisplayName ||
            attachment.IsImage != Attachments.AttachmentWorkspace.IsImageFormat(info.Format)) return false;
        return Matches($"attachment_{info.Id}_", info.UnitCount) ||
            info.IsStreamingText && Matches($"attachment_{SelectedFullReadFileId(info)}_", int.MaxValue);

        bool Matches(string prefix, int maximum) => attachment.MessageId.StartsWith(prefix, StringComparison.Ordinal) &&
            int.TryParse(attachment.MessageId.AsSpan(prefix.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out var unit) && unit >= 1 && unit <= maximum;
    }

    internal async Task<Stream> ReadAnswerAttachmentCopyAsync(Guid generation, PresentationAttachment attachment, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        linked.CancelAfter(TimeSpan.FromMinutes(3));
        var token = linked.Token;
        if (attachment.DocumentId is { } documentId)
        {
            token.ThrowIfCancellationRequested();
            VerifyPreparedAnswerAttachment(generation, documentId, attachment);
            return OpenPreparedAnswerAttachment(generation, documentId, cancellationToken);
        }
        var (source, element) = ResolveAnswerAttachment(generation, attachment);
        try
        {
            if (TryOpenAutomaticallyRetainedQqAttachment(source, element, cancellationToken) is { } retained)
            {
                try { GetActiveChatScope(generation); return retained; }
                catch { retained.Dispose(); throw; }
            }
            var workspace = GetActiveChatAttachmentWorkspace(generation);
            if (await workspace.TryReadPreparedQqAsync(source.MessageId, element.Position, generation, token).ConfigureAwait(false) is { } prepared)
            {
                try { return OpenPreparedAnswerAttachment(generation, prepared.Id, cancellationToken); }
                catch (AttachmentReadException failure) when (failure.Code == "original_unavailable" && !attachment.IsImage) { }
            }
            if (!attachment.IsImage)
                return await ReadQqFileSnapshotAsync(generation, source, element, token).ConfigureAwait(false);

            var image = await PrepareQqAttachmentAsync(generation, source.MessageId, element.Position, token).ConfigureAwait(false);
            return OpenPreparedAnswerAttachment(generation, image.Id, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        {
            throw QqAttachmentFailures.Create("qq_download_timeout");
        }
    }

    internal static AttachmentReadException OutsideAnswerAttachmentScope() => new("outside_scope",
        "可在收件查看原消息。也可在左侧勾选来源会话、让时间轴覆盖消息时间后重试。");
}
