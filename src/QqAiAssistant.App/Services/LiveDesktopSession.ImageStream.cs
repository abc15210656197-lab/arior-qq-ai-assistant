using System.IO;
using System.Net;
using System.Net.Http;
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
        if (_kernel == QqKernel.SnowLuma) return await ReadSnowLumaImageAsync(client, element, Verify, token).ConfigureAwait(false);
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

    /// <summary>
    /// SnowLuma's second image source: get_image re-signs this exact image (by its native file
    /// reference) from SnowLuma's media cache. The fresh URL passes the same closed download policy,
    /// no redirects, no cookies or proxy, and the native-stream size bound.
    /// </summary>
    private static async Task<MemoryStream> ReadSnowLumaImageAsync(LoopbackOneBotClient client, MessageElement element,
        Action verify, CancellationToken token)
    {
        if (!element.Attributes.TryGetValue("file", out var reference) || !LoopbackOneBotClient.IsNativeImageReference(reference))
            throw QqAttachmentFailures.Create("qq_source_invalid_reference");
        Uri url;
        try { url = ValidateQqDownload((await client.GetImageUrlAsync(reference, token).ConfigureAwait(false)).AbsoluteUri); }
        catch (OneBotGatewayException error) { throw QqAttachmentFailures.Source(error); }
        catch (HttpRequestException) { throw QqAttachmentFailures.Create("qq_source_transport"); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw QqAttachmentFailures.Create("qq_source_timeout"); }
        verify();
        using var handler = new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        MemoryStream? bytes = null;
        var buffer = new byte[65536];
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw QqAttachmentFailures.Create("qq_download_rejected");
            if (response.Content.Headers.ContentLength is > QqImagePreviewService.MaximumDownloadBytes) throw QqAttachmentFailures.Create("file_size");
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            bytes = new MemoryStream();
            while (await stream.ReadAsync(buffer, token).ConfigureAwait(false) is var count && count != 0)
            {
                if (bytes.Length + count > QqImagePreviewService.MaximumDownloadBytes) throw QqAttachmentFailures.Create("file_size");
                bytes.Write(buffer, 0, count);
            }
            if (bytes.Length < 1) throw QqAttachmentFailures.Create("file_size");
            verify();
            bytes.Position = 0;
            var result = bytes; bytes = null; return result;
        }
        catch (HttpRequestException) { throw QqAttachmentFailures.Create("qq_download_transport"); }
        catch (IOException) { throw QqAttachmentFailures.Create("qq_download_transport"); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw QqAttachmentFailures.Create("qq_download_timeout"); }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            if (bytes is not null)
            { if (bytes.TryGetBuffer(out var raw)) CryptographicOperations.ZeroMemory(raw.AsSpan()); bytes.Dispose(); }
        }
    }
}
