using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    private Task<MemoryStream> ReadQqFileSnapshotAsync(Guid generation, CanonicalMessage source, MessageElement element, CancellationToken token)
    {
        var account = _archive.BoundAccountId ?? throw QqAttachmentFailures.Create("outside_scope");
        Verify();
        var native = _archive.ReadScopedNativeMessageReference(ScopeManager.GetActive(generation).Scope, source.MessageId, snowLuma: _kernel == QqKernel.SnowLuma);
        Func<CancellationToken, Task<MemoryStream>>? nativeRead = _client is LoopbackOneBotClient client && native is not null
            ? async cancellation =>
            {
                try { return await client.ReadMessageFileStreamAsync(source, native, element.Position, cancellation).ConfigureAwait(false); }
                catch (OneBotGatewayException failure) { throw QqAttachmentFailures.Source(failure); }
            } : null;
        return QqFileSnapshotReader.ReadAsync(cancellation => ResolveQqFileSourceAsync(source, element, cancellation), Download,
            nativeRead, Verify, token);

        void Verify()
        {
            token.ThrowIfCancellationRequested(); var active = ScopeManager.GetActive(generation);
            if (_archive.BoundAccountId != account || source.Conversation is { } conversation && conversation.AccountId != account)
                throw QqAttachmentFailures.Create("outside_scope");
            var current = _archive.ReadScopedMessage(active.Scope, source.MessageId) ?? throw QqAttachmentFailures.Create("outside_scope");
            if (current.MessageId != source.MessageId || current.GroupId != source.GroupId || current.Conversation != source.Conversation ||
                current.SenderId != source.SenderId || current.ServerTimestampUtc != source.ServerTimestampUtc || current.Elements.Count != source.Elements.Count)
                throw QqAttachmentFailures.Create("source_changed");
            for (var index = 0; index < source.Elements.Count; index++)
            {
                var before = source.Elements[index]; var after = current.Elements[index];
                if (before.Position != after.Position || before.Kind != after.Kind || before.Text != after.Text ||
                    before.Attributes.Count != after.Attributes.Count || before.Attributes.Any(pair => !after.Attributes.TryGetValue(pair.Key, out var value) || value != pair.Value))
                    throw QqAttachmentFailures.Create("source_changed");
            }
        }
        async Task<MemoryStream> Download(Uri url, CancellationToken cancellation)
        {
            using var handler = new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(2) };
            MemoryStream? bytes = null;
            try
            {
                using var response = await http.GetAsync(ValidateQqDownload(url.AbsoluteUri), HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw QqAttachmentFailures.Create("qq_download_rejected");
                if (response.Content.Headers.ContentLength is > Attachments.AttachmentWorkspace.MaximumFileBytes) throw QqAttachmentFailures.Create("file_size");
                await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
                bytes = new MemoryStream();
                await Attachments.AttachmentWorkspace.CopyBoundedAsync(stream, bytes, cancellation).ConfigureAwait(false);
                var result = bytes; bytes = null; return result;
            }
            catch (HttpRequestException) { throw QqAttachmentFailures.Create("qq_download_transport"); }
            catch (IOException) { throw QqAttachmentFailures.Create("qq_download_transport"); }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw QqAttachmentFailures.Create("qq_download_timeout"); }
            finally { if (bytes is not null) { if (bytes.TryGetBuffer(out var raw)) CryptographicOperations.ZeroMemory(raw.AsSpan()); bytes.Dispose(); } }
        }
    }
}
