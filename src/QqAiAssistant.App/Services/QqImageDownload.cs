using System.Net;
using System.Net.Http;
using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.App.Services.Attachments;

namespace QqAiAssistant.App.Services;

/// <summary>One bounded retry for an already-verified QQ image. No redirects, paths or arbitrary fallback addresses are accepted.</summary>
internal static class QqImageDownload
{
    internal static async Task<HttpResponseMessage> ReadAsync(HttpClient client,
        Func<CancellationToken, Task<Uri>> resolve, MessageElement image, Action verifySource, CancellationToken token,
        Func<CancellationToken, Task<Stream>>? readNative = null)
    {
        token.ThrowIfCancellationRequested(); verifySource();
        Uri primary;
        try { primary = await resolve(token).ConfigureAwait(false); }
        catch (AttachmentReadException error) when (readNative is not null && image.Kind == MessageElementKind.Image &&
            TryFallback(image, out _) && error.Code is "qq_source_invalid_reference" or "qq_source_rejected" or
                "qq_source_transport" or "qq_source_timeout" or "qq_download_address_rejected")
        { return await NativeResponseAsync(image, verifySource, token, readNative).ConfigureAwait(false); }
        token.ThrowIfCancellationRequested(); verifySource();
        return await SendAsync(client, primary, image, verifySource, token, readNative).ConfigureAwait(false);
    }

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, Uri verifiedPrimary,
        MessageElement verifiedImage, Action verifyCurrentSource, CancellationToken token,
        Func<CancellationToken, Task<Stream>>? readNative = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(verifiedPrimary);
        ArgumentNullException.ThrowIfNull(verifiedImage);
        ArgumentNullException.ThrowIfNull(verifyCurrentSource);
        if (verifiedImage.Kind != MessageElementKind.Image) throw QqAttachmentFailures.Create("qq_source_invalid_reference");
        var primary = LiveDesktopSession.ValidateQqDownload(verifiedPrimary.AbsoluteUri);
        HttpResponseMessage? response = null;
        try
        {
            Check();
            using (var request = new HttpRequestMessage(HttpMethod.Get, primary))
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            Check();
            if (!ShouldRetry(response.StatusCode) || !TryFallback(verifiedImage, out var fallback))
                return TakeResponse();
            if (primary != fallback)
            {
                response.Dispose(); response = null;
                Check();
                using (var request = new HttpRequestMessage(HttpMethod.Get, fallback))
                    response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                Check();
            }
            if (readNative is not null && ShouldRetry(response.StatusCode))
            {
                response.Dispose(); response = null; Check();
                response = await NativeResponseAsync(verifiedImage, verifyCurrentSource, token, readNative).ConfigureAwait(false);
            }
            return TakeResponse();
        }
        finally { response?.Dispose(); }

        void Check() { token.ThrowIfCancellationRequested(); verifyCurrentSource(); token.ThrowIfCancellationRequested(); }
        HttpResponseMessage TakeResponse() { var retained = response!; response = null; return retained; }
    }

    private static async Task<HttpResponseMessage> NativeResponseAsync(MessageElement image, Action verifySource,
        CancellationToken token, Func<CancellationToken, Task<Stream>> readNative)
    {
        Stream? native = null; HttpResponseMessage? result = null;
        try
        {
            Check(); native = await readNative(token).ConfigureAwait(false); Check();
            if (native.Length < 1) throw QqAttachmentFailures.Create("file_size");
            native.Position = 0;
            result = new(HttpStatusCode.OK) { Content = new ZeroingStreamContent(native) }; native = null;
            var mediaType = Path.GetExtension(image.Attributes.GetValueOrDefault("file") ?? "").ToLowerInvariant() switch
            { ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".gif" => "image/gif", ".webp" => "image/webp",
                ".bmp" => "image/bmp", _ => "application/octet-stream" };
            result.Content.Headers.ContentType = new(mediaType); var ready = result; result = null; return ready;
        }
        finally { result?.Dispose(); if (native is not null) { Clear(native); native.Dispose(); } }
        void Check() { token.ThrowIfCancellationRequested(); verifySource(); token.ThrowIfCancellationRequested(); }
    }

    private static void Clear(Stream stream)
    { if (stream is MemoryStream memory && memory.TryGetBuffer(out var buffer)) CryptographicOperations.ZeroMemory(buffer.AsSpan()); }
    private sealed class ZeroingStreamContent : StreamContent
    {
        private readonly Stream _stream;
        internal ZeroingStreamContent(Stream stream) : base(stream) => _stream = stream;
        protected override void Dispose(bool disposing)
        { if (disposing) Clear(_stream); base.Dispose(disposing); }
    }

    private static bool ShouldRetry(HttpStatusCode status) => status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or
        HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
        HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static bool TryFallback(MessageElement image, out Uri? fallback)
    {
        fallback = null;
        if (!image.Attributes.TryGetValue("file", out var file) || !LoopbackOneBotClient.IsNativeImageReference(file)) return false;
        // This is the fixed source's getImageUrlFromMd5 template, using only this exact image's native MD5 reference.
        fallback = LiveDesktopSession.ValidateQqDownload("https://gchat.qpic.cn/gchatpic_new/0/0-0-" + file[..32].ToUpperInvariant() + "/0");
        return true;
    }

    internal static void VerifySameSource(CanonicalMessage expected, MessageElement image, CanonicalMessage? current)
    {
        if (current is null) throw QqAttachmentFailures.Create("outside_scope");
        if (expected.MessageId != current.MessageId || expected.GroupId != current.GroupId || expected.Conversation != current.Conversation ||
            expected.SenderId != current.SenderId || expected.ServerTimestampUtc != current.ServerTimestampUtc ||
            expected.Elements.Count != current.Elements.Count || image.Position < 0 || image.Position >= current.Elements.Count)
            throw QqAttachmentFailures.Create("source_changed");
        for (var index = 0; index < expected.Elements.Count; index++)
        {
            var before = expected.Elements[index]; var after = current.Elements[index];
            if (before.Position != after.Position || before.Kind != after.Kind || before.Text != after.Text ||
                before.Attributes.Count != after.Attributes.Count || before.Attributes.Any(pair =>
                    !after.Attributes.TryGetValue(pair.Key, out var value) || value != pair.Value))
                throw QqAttachmentFailures.Create("source_changed");
        }
        if (current.Elements[image.Position].Kind != MessageElementKind.Image)
            throw QqAttachmentFailures.Create("source_changed");
    }
}
