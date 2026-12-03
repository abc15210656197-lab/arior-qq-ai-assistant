using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    private Task<Stream> ReadQqFileSnapshotAsync(Guid generation, CanonicalMessage source, MessageElement element, CancellationToken token,
        bool computeContentHash = false) =>
        ReadQqFileSnapshotAsync(() => GetActiveChatScope(generation).Scope, source, element, token, computeContentHash);

    private Task<Stream> ReadQqFileSnapshotAsync(Func<QueryScope> readScope, CanonicalMessage source, MessageElement element,
        CancellationToken token) => ReadQqFileSnapshotAsync(readScope, source, element, token, computeContentHash: false);

    private Task<Stream> ReadQqFileSnapshotAsync(Func<QueryScope> readScope, CanonicalMessage source, MessageElement element,
        CancellationToken token, bool computeContentHash)
    {
        var account = _archive.BoundAccountId ?? throw QqAttachmentFailures.Create("outside_scope");
        Verify();
        var native = _archive.ReadScopedNativeMessageReference(readScope(), source.MessageId, snowLuma: _kernel == QqKernel.SnowLuma);
        // SnowLuma has no second byte source for files (its stream action re-fetches the same URL),
        // so the URL download's own failure is reported instead of a misleading native-stream error.
        Func<CancellationToken, Task<Stream>>? nativeRead = _kernel != QqKernel.SnowLuma &&
            _client is LoopbackOneBotClient client && native is not null
            ? async cancellation =>
            {
                try
                {
                    return await OriginalStore.SnapshotFromChunksAsync((write, ct) =>
                        client.CopyMessageFileStreamAsync(source, native, element.Position, write, ct), cancellation, computeContentHash)
                        .ConfigureAwait(false);
                }
                catch (OneBotGatewayException failure) { throw QqAttachmentFailures.Source(failure); }
            } : null;
        return QqFileSnapshotReader.ReadAsync(cancellation => ResolveQqFileSourceAsync(source, element, cancellation), Download,
            nativeRead, Verify, token);

        void Verify()
        {
            token.ThrowIfCancellationRequested(); var scope = readScope();
            if (_archive.BoundAccountId != account || source.Conversation is { } conversation && conversation.AccountId != account)
                throw QqAttachmentFailures.Create("outside_scope");
            var current = _archive.ReadScopedMessage(scope, source.MessageId) ?? throw QqAttachmentFailures.Create("outside_scope");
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
        async Task<Stream> Download(Uri url, CancellationToken cancellation)
        {
            using var handler = new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(2) };
            Stream? bytes = null;
            try
            {
                // The resolver has already confined IP addresses to the file-URL API result.
                var target = ValidateQqFileServerDownload(url.AbsoluteUri);
                using var response = await http.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) throw QqAttachmentFailures.Create("qq_download_rejected");
                await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
                bytes = await OriginalStore.SnapshotAsync(stream, cancellation, computeContentHash).ConfigureAwait(false);
                // Without a verified QQ host name or TLS, the exact declared size is the integrity check.
                if (RequiresDeclaredSizeMatch(target) && !(element.Attributes.TryGetValue("size", out var declared) &&
                    long.TryParse(declared, NumberStyles.None, CultureInfo.InvariantCulture, out var size) && bytes.Length == size))
                    throw QqAttachmentFailures.Create("source_changed");
                var result = bytes; bytes = null; return result;
            }
            catch (HttpRequestException) { throw QqAttachmentFailures.Create("qq_download_transport"); }
            catch (IOException error) when (QqAttachmentFailures.IsLocalStorageFull(error)) { throw QqAttachmentFailures.Create("local_storage_full"); }
            catch (IOException) { throw QqAttachmentFailures.Create("qq_download_transport"); }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw QqAttachmentFailures.Create("qq_download_timeout"); }
            finally { bytes?.Dispose(); }
        }
    }
}
