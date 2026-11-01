using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    // The caller owns the current inbox view or question generation. This exact local
    // read constraint does not create an AI scope or grant any neighbouring message.
    private async Task<MemoryStream> ReadQqNativeImageAsync(CanonicalMessage source, MessageElement element, CancellationToken token)
    {
        var account = _archive.BoundAccountId ?? throw QqAttachmentFailures.Create("outside_scope");
        if (_client is not LoopbackOneBotClient client || source.ServerTimestampUtc == DateTimeOffset.MaxValue)
            throw QqAttachmentFailures.Create("qq_source_invalid_reference");
        var scope = new QueryScope([source.GroupId], source.ServerTimestampUtc, source.ServerTimestampUtc.AddTicks(1));
        Verify();
        var native = _archive.ReadScopedNativeMessageReference(scope, source.MessageId, snowLuma: _kernel == QqKernel.SnowLuma)
            ?? throw QqAttachmentFailures.Create("qq_source_invalid_reference");
        MemoryStream? bytes = null;
        try
        {
            try { bytes = await client.ReadMessageImageStreamAsync(source, native, element.Position, token).ConfigureAwait(false); }
            catch (OneBotGatewayException error) { throw QqAttachmentFailures.Source(error); }
            Verify(); var result = bytes; bytes = null; return result;
        }
        finally
        {
            if (bytes is not null)
            { if (bytes.TryGetBuffer(out var raw)) CryptographicOperations.ZeroMemory(raw.AsSpan()); bytes.Dispose(); }
        }
        void Verify()
        {
            token.ThrowIfCancellationRequested();
            if (_archive.BoundAccountId != account || source.Conversation is not { } conversation || conversation.AccountId != account)
                throw QqAttachmentFailures.Create("outside_scope");
            QqImageDownload.VerifySameSource(source, element, _archive.ReadScopedMessage(scope, source.MessageId));
        }
    }
}
