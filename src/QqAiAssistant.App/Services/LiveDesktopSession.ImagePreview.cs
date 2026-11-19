using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.App.Services.Attachments;
using System.Net.Http;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession : IDesktopQqImageSession
{
    private readonly Lock _imagePreviewLock = new();
    private QqImagePreviewService? _imagePreviews;
    private QqImagePreviewService ImagePreviews
    {
        get
        {
            lock (_imagePreviewLock)
                return _imagePreviews ??= new QqImagePreviewService(_archive.ReadScopedMessage,
                    ResolveQqImageSourceAsync, _lifetime.Token, readNative: ReadQqNativeImageAsync, snapshot: OriginalStore.SnapshotAsync,
                    openRetained: TryOpenAutomaticallyRetainedQqAttachment);
        }
    }

    public Task<QqImagePreview> ReadQqImagePreviewAsync(string conversationId, string messageId, int elementPosition,
        CancellationToken cancellationToken = default) => _disposed
        ? Task.FromResult(new QqImagePreview([], QqImagePreviewState.OutsideView, "收件页面已关闭。"))
        : ImagePreviews.ReadAsync(conversationId, messageId, elementPosition, cancellationToken);

    public void ClearQqImagePreviews()
    { lock (_imagePreviewLock) _imagePreviews?.Clear(); }

    public void PauseQqImagePreviews()
    { lock (_imagePreviewLock) _imagePreviews?.Pause(); }

    private Task<Uri> ResolveQqImageSourceAsync(CanonicalMessage source, MessageElement element, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var exact = new QueryScope([source.GroupId], source.ServerTimestampUtc, source.ServerTimestampUtc.AddTicks(1));
        var native = _archive.ReadScopedNativeMessageReference(exact, source.MessageId, snowLuma: _kernel == QqKernel.SnowLuma);
        return ResolveQqMessageImageUrlAsync(source, element, native, _archive.BoundAccountId,
            _client is { } client ? client.GetMessageImageUrlAsync : null, token);
    }

    internal static async Task<Uri> ResolveQqMessageImageUrlAsync(CanonicalMessage source, MessageElement element,
        string? nativeMessageId, string? verifiedAccountId,
        Func<CanonicalMessage, string, int, CancellationToken, Task<Uri>>? refreshMessage, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (element.Kind != MessageElementKind.Image || element.Position < 0 || element.Position >= source.Elements.Count ||
            !ReferenceEquals(source.Elements[element.Position], element))
            throw new AttachmentReadException("qq_attachment_unavailable", "图片位置已失效，请刷新收件页后重试。");
        if (verifiedAccountId is not null && source.Conversation is not null && source.Conversation.AccountId != verifiedAccountId)
            throw new AttachmentReadException("outside_scope", "图片不属于当前登录账号。");
        AttachmentReadException? refreshFailure = null;
        if (refreshMessage is not null && nativeMessageId is not null && verifiedAccountId is not null)
        {
            var conversation = source.Conversation;
            var expected = conversation is not null ? source : new CanonicalMessage(source.Identity,
                source.GroupId, source.GroupDisplayName, source.SenderId, source.SenderDisplayName,
                source.ServerTimestampUtc, source.FirstObservedAtUtc, source.LastObservedAtUtc, source.Elements,
                new ConversationRef(verifiedAccountId, ConversationKind.Group, source.GroupId));
            try
            {
                var fresh = await refreshMessage(expected, nativeMessageId, element.Position, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (fresh is not { IsAbsoluteUri: true })
                    throw QqAttachmentFailures.Create("qq_source_invalid_reference");
                return await ResolveQqImagePreviewUrlAsync(new MessageElement(element.Position, MessageElementKind.Image,
                    element.Text, new Dictionary<string, string> { ["url"] = fresh.AbsoluteUri }), null, token).ConfigureAwait(false);
            }
            catch (OneBotGatewayException exception) when (exception.Failure == OneBotGatewayFailure.IdentityMismatch)
            { throw new AttachmentReadException("source_changed", "QQ 返回的图片与已保存消息不一致，未读取另一张图片。"); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { refreshFailure = QqAttachmentFailures.Create("qq_source_timeout"); }
            catch (OneBotGatewayException exception) { refreshFailure = QqAttachmentFailures.Source(exception); }
            catch (HttpRequestException) { refreshFailure = QqAttachmentFailures.Create("qq_source_transport"); }
            catch (AttachmentReadException exception) { refreshFailure = exception; }
        }
        token.ThrowIfCancellationRequested();
        // get_image may download to a local path. Exact get_msg metadata above is
        // the refresh route; no arbitrary local path becomes a file capability.
        try { return await ResolveQqImagePreviewUrlAsync(element, null, token).ConfigureAwait(false); }
        catch (AttachmentReadException) when (refreshFailure is not null) { throw refreshFailure; }
    }

    internal static async Task<Uri> ResolveQqImagePreviewUrlAsync(MessageElement element,
        Func<string, CancellationToken, Task<Uri>>? refreshImage, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string? link = element.Attributes.GetValueOrDefault("url");
        if (refreshImage is not null && element.Attributes.TryGetValue("file", out var reference) &&
            LoopbackOneBotClient.IsNativeImageReference(reference))
        {
            try
            {
                var refreshed = await refreshImage(reference, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                // Fixed NapCat get_image can return a local path in its url field.
                // It is never a file-read capability: retain the independently
                // validated source URL when native refresh has no usable web URL.
                if (refreshed is { IsAbsoluteUri: true }) return ValidateImageUrl(refreshed.AbsoluteUri);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (Exception exception) when (exception is OneBotGatewayException or HttpRequestException or AttachmentReadException) { }
        }
        token.ThrowIfCancellationRequested();
        var fallback = ValidateImageUrl(link);
        token.ThrowIfCancellationRequested();
        return fallback;

        static Uri ValidateImageUrl(string? value)
        {
            var uri = ValidateQqDownload(value);
            if (uri.Fragment.Length != 0)
                throw new AttachmentReadException("qq_attachment_unavailable", "这个图片地址不是可验证的 QQ 下载地址。");
            return uri;
        }
    }
}
