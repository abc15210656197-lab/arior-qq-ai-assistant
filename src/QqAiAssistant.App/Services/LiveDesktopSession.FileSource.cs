using System.Net.Http;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    private Task<Uri> ResolveQqFileSourceAsync(CanonicalMessage source, MessageElement element, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var exact = new QueryScope([source.GroupId], source.ServerTimestampUtc, source.ServerTimestampUtc.AddTicks(1));
        var native = _archive.ReadScopedNativeMessageReference(exact, source.MessageId, snowLuma: _kernel == QqKernel.SnowLuma);
        var client = _client;
        // SnowLuma resolves a private file only with its hash and peer; NapCat needs the file ID alone.
        var peer = source.Conversation is { Kind: ConversationKind.Private } conversation ? conversation.PeerId : null;
        Func<string, string?, CancellationToken, Task<Uri>>? privateFileUrl = client is null ? null
            : _kernel == QqKernel.SnowLuma ? (fileId, hash, cancellation) => client.GetPrivateFileUrlAsync(fileId, hash, peer, cancellation)
            : (fileId, _, cancellation) => client.GetPrivateFileUrlAsync(fileId, cancellation);
        return ResolveQqMessageFileUrlAsync(source, element, native, _archive.BoundAccountId,
            client is null ? null : client.GetMessageFileReferenceAsync,
            client is null ? null : client.GetGroupFileUrlAsync,
            privateFileUrl, token);
    }

    internal static async Task<Uri> ResolveQqMessageFileUrlAsync(CanonicalMessage source, MessageElement element,
        string? nativeMessageId, string? verifiedAccountId,
        Func<CanonicalMessage, string, int, CancellationToken, Task<OneBotMessageFileReference>>? refreshMessage,
        Func<string, string, CancellationToken, Task<Uri>>? groupFileUrl,
        Func<string, string?, CancellationToken, Task<Uri>>? privateFileUrl, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (element.Kind != MessageElementKind.File || element.Position < 0 || element.Position >= source.Elements.Count ||
            !ReferenceEquals(source.Elements[element.Position], element))
            throw QqAttachmentFailures.Create("qq_source_invalid_reference");
        if (verifiedAccountId is null || source.Conversation is { } conversation && conversation.AccountId != verifiedAccountId)
            throw QqAttachmentFailures.Create("outside_scope");
        if (!element.Attributes.TryGetValue("file_id", out var fileId) || string.IsNullOrWhiteSpace(fileId))
            throw QqAttachmentFailures.Create("qq_source_invalid_reference");
        var isPrivate = source.Conversation?.Kind == ConversationKind.Private;
        if (isPrivate ? privateFileUrl is null : groupFileUrl is null)
            throw QqAttachmentFailures.Create("qq_not_connected");

        // NapCat stores file_uuid -> message/element metadata in memory. Reading the exact
        // retained message rebuilds that cache after a restart; the opaque file ID itself is unchanged.
        // SnowLuma's refreshed message also carries the file hash its private-file URL API requires.
        string? fileHash = null;
        if (refreshMessage is not null && nativeMessageId is not null)
        {
            var expected = source.Conversation is not null ? source : new CanonicalMessage(source.Identity,
                source.GroupId, source.GroupDisplayName, source.SenderId, source.SenderDisplayName,
                source.ServerTimestampUtc, source.FirstObservedAtUtc, source.LastObservedAtUtc, source.Elements,
                new ConversationRef(verifiedAccountId, ConversationKind.Group, source.GroupId));
            try
            {
                var fresh = await refreshMessage(expected, nativeMessageId, element.Position, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (fresh.FileId != fileId) throw QqAttachmentFailures.Create("source_changed");
                fileHash = fresh.FileHash;
                if (fresh.Url is { IsAbsoluteUri: true } url)
                {
                    try { return ValidateQqDownload(url.AbsoluteUri); }
                    catch (AttachmentReadException) { /* The verified file-ID route below remains available. */ }
                }
            }
            catch (OneBotGatewayException exception) when (exception.Failure == OneBotGatewayFailure.IdentityMismatch)
            { throw QqAttachmentFailures.Create("source_changed"); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (OneBotGatewayException) { }
            catch (HttpRequestException) { }
        }
        token.ThrowIfCancellationRequested();
        try
        {
            var url = isPrivate ? await privateFileUrl!(fileId, fileHash, token).ConfigureAwait(false)
                : await groupFileUrl!(source.GroupId, fileId, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // QQ file servers may answer with a public IPv4 address; only this API result may use it.
            return ValidateQqFileServerDownload(url.AbsoluteUri);
        }
        catch (OneBotGatewayException exception) when (exception.Failure == OneBotGatewayFailure.IdentityMismatch)
        { throw QqAttachmentFailures.Create("source_changed"); }
        catch (Exception exception) when (exception is OneBotGatewayException or HttpRequestException or AttachmentReadException ||
            exception is OperationCanceledException && !token.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            // A saved URL is only a fallback when it independently passes the same closed
            // download policy. It never authorizes a local path, another file, or an unknown host.
            try { return ValidateQqDownload(element.Attributes.GetValueOrDefault("url")); }
            catch (AttachmentReadException)
            {
                throw exception switch
                {
                    OneBotGatewayException sourceFailure => QqAttachmentFailures.Source(sourceFailure),
                    AttachmentReadException typed => typed,
                    OperationCanceledException => QqAttachmentFailures.Create("qq_source_timeout"),
                    _ => QqAttachmentFailures.Create("qq_source_transport")
                };
            }
        }
    }
}
