using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Mcp;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public interface IDesktopQqAttachmentSession
{
    Task<AttachmentDocumentInfo> PrepareQqAttachmentAsync(Guid generation, string messageId, int elementPosition,
        CancellationToken cancellationToken = default);
}

public sealed partial class LiveDesktopSession : IDesktopQqAttachmentSession, IMcpAttachmentPageStore
{
    private readonly Lock _attachmentStores = new();
    private readonly BackgroundAttachmentOcr _backgroundAttachmentOcr = new();
    private AttachmentWorkspace? _attachments;
    private ProtectedArtifactStore? _attachmentOriginals;
    private FileLibraryService? _fileLibrary;
    private ProtectedArtifactStore OriginalStore
    {
        get { lock (_attachmentStores) return _attachmentOriginals ??= new(_runtime, ProtectedArtifactArea.OriginalAttachments); }
    }
    public IAttachmentWorkspace AttachmentWorkspace
    {
        get { lock (_attachmentStores) return _attachments ??= new(_archive, ScopeManager, new LocalAttachmentParser(), OriginalStore, _attachmentImports, _backgroundAttachmentOcr); }
    }
    public IFileLibraryService FileLibrary
    {
        get
        {
            lock (_attachmentStores)
            {
                _ = AttachmentWorkspace;
                return _fileLibrary ??= new(_archive, _attachments!, OriginalStore,
                    new ProtectedArtifactStore(_runtime, ProtectedArtifactArea.HarnessCheckpoints),
                    new OpenedAttachmentStore(_runtime)) { GrantWorkspaceSelection = false };
            }
        }
    }

    public Task<AttachmentDocumentInfo> PrepareQqAttachmentAsync(Guid generation, string messageId,
        int elementPosition, CancellationToken cancellationToken = default) =>
        PrepareQqAttachmentAsync(generation, messageId, elementPosition, allowDeferredDocument: true, cancellationToken);

    private Task<AttachmentDocumentInfo> PrepareQqBoundedAttachmentAsync(Guid generation, string messageId,
        int elementPosition, CancellationToken cancellationToken, bool readGif) =>
        PrepareQqAttachmentAsync(generation, messageId, elementPosition, allowDeferredDocument: false, cancellationToken, readGif);

    private async Task<AttachmentDocumentInfo> PrepareQqAttachmentAsync(Guid generation, string messageId,
        int elementPosition, bool allowDeferredDocument, CancellationToken cancellationToken, bool readGif = true)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        linked.CancelAfter(TimeSpan.FromMinutes(3));
        var token = linked.Token;
        return await Task.Run(async () =>
        {
            try
            {
            var active = GetActiveChatScope(generation);
            var source = _archive.ReadScopedMessage(active.Scope, messageId) ?? throw QqAttachmentFailures.Create("outside_scope");
            var element = source.Elements.SingleOrDefault(item => item.Position == elementPosition &&
                item.Kind is MessageElementKind.File or MessageElementKind.Image) ?? throw AttachmentError("这个位置没有可读取附件。");
            if (!readGif && AttachmentReadBudget.IsGif(element.Kind == MessageElementKind.File
                ? FileDisplayName(element) : element.Attributes.GetValueOrDefault("file")))
                throw new HarnessMaterialReadException("attachment_gif_disabled");
            var workspace = GetActiveChatAttachmentWorkspace(generation);
            if (await workspace.TryReadPreparedQqAsync(messageId, elementPosition, generation, token,
                allowDeferredDocument).ConfigureAwait(false) is { } prepared)
                return CheckReadMode(prepared);
            if (element.Kind != MessageElementKind.Image)
            {
                using var fileBytes = await ReadQqFileSnapshotAsync(generation, source, element, token).ConfigureAwait(false);
                try
                {
                    if (!readGif && AttachmentImageReader.IsGifOriginal(fileBytes))
                        throw new HarnessMaterialReadException("attachment_gif_disabled");
                    var fileName = element.Text.StartsWith("[文件 ", StringComparison.Ordinal) && element.Text.EndsWith(']') ? element.Text[4..^1] : "QQ附件";
                    var info = await workspace.ImportQqSnapshotAsync(fileBytes, fileName, messageId, generation, token,
                        elementPosition, allowDeferredDocument).ConfigureAwait(false);
                    return CheckReadMode(info);
                }
                finally { if (fileBytes is MemoryStream memory && memory.TryGetBuffer(out var raw)) System.Security.Cryptography.CryptographicOperations.ZeroMemory(raw.AsSpan()); }
            }
            var imageAccount = _archive.BoundAccountId ?? throw QqAttachmentFailures.Create("outside_scope");
            GetActiveChatScope(generation);
            var image = await ReadQqImageSnapshotAsync(source, element, () =>
            {
                token.ThrowIfCancellationRequested(); var currentScope = GetActiveChatScope(generation);
                if (_archive.BoundAccountId != imageAccount) throw QqAttachmentFailures.Create("outside_scope");
                QqImageDownload.VerifySameSource(source, element, _archive.ReadScopedMessage(currentScope.Scope, messageId));
            }, token, readGif).ConfigureAwait(false);
            using var bytes = image.Bytes;
            GetActiveChatScope(generation);
            return await workspace.ImportQqSnapshotAsync(bytes, image.Name, messageId, generation, token, elementPosition).ConfigureAwait(false);
            }
            catch (OneBotGatewayException exception) { throw QqAttachmentFailures.Source(exception); }
            catch (HttpRequestException) { throw QqAttachmentFailures.Create("qq_download_transport"); }
            // The three-minute deadline cancels the linked token too; only the caller or shutdown means "stopped".
            // Otherwise a slow file ended a whole question as cancelled instead of failing this one file.
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_lifetime.IsCancellationRequested)
            { throw QqAttachmentFailures.Create("qq_download_timeout"); }
        }, token).ConfigureAwait(false);

        AttachmentDocumentInfo CheckReadMode(AttachmentDocumentInfo info)
        {
            if (!readGif && AttachmentReadBudget.IsGif(info.Format))
                throw new HarnessMaterialReadException("attachment_gif_disabled");
            if (!allowDeferredDocument && info.IsStreamingText && LocalAttachmentParser.SupportsFullReadDocument(info.DisplayName))
                throw new AttachmentReadException("attachment_resource_limit", "此附件正文需要在全量阅读时逐段读取。");
            return info;
        }
    }

    private static readonly HttpClient QqMediaHttp = CreateQqMediaHttpClient();

    private static HttpClient CreateQqMediaHttpClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(15),
        MaxConnectionsPerServer = 8
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private async Task<(Stream Bytes, string Name)> ReadQqImageSnapshotAsync(CanonicalMessage source,
        MessageElement element, Action verifySource, CancellationToken token, bool readGif = true)
    {
        using var downloadTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        downloadTimeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var response = await QqImageDownload.ReadAsync(QqMediaHttp,
            cancellation => ResolveQqImageSourceAsync(source, element, cancellation), element, verifySource,
            downloadTimeout.Token, cancellation => ReadQqNativeImageAsync(source, element, cancellation)).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentEncoding.Count != 0 ||
            response.Content.Headers.ContentType?.MediaType is "text/html" or "application/json")
            throw QqAttachmentFailures.Create("qq_download_rejected");
        if (!readGif && AttachmentReadBudget.IsGif(response.Content.Headers.ContentType?.MediaType))
            throw new HarnessMaterialReadException("attachment_gif_disabled");
        using var network = await response.Content.ReadAsStreamAsync(downloadTimeout.Token).ConfigureAwait(false);
        var bytes = await OriginalStore.SnapshotAsync(network, downloadTimeout.Token).ConfigureAwait(false);
        try
        {
            if (bytes.Length == 0) throw QqAttachmentFailures.Create("file_size");
            verifySource();
            if (!readGif && AttachmentImageReader.IsGifOriginal(bytes)) throw new HarnessMaterialReadException("attachment_gif_disabled");
            return (bytes, "QQ图片" + ImageExtension(response.Content.Headers.ContentType?.MediaType, bytes));
        }
        catch { bytes.Dispose(); throw; }
    }

    internal static Uri ValidateQqDownload(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.IsLoopback ||
            uri.Scheme is not ("https" or "http") || !uri.IsDefaultPort || uri.HostNameType != UriHostNameType.Dns ||
            !(uri.IdnHost.Equals("multimedia.nt.qq.com.cn", StringComparison.OrdinalIgnoreCase) ||
              new[] { "qq.com", "qpic.cn", "gtimg.com", "myqcloud.com" }.Any(domain =>
                uri.IdnHost.Equals(domain, StringComparison.OrdinalIgnoreCase) || uri.IdnHost.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))))
            throw QqAttachmentFailures.Create("qq_download_address_rejected");
        return uri.Scheme == "https" ? uri : new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri;
    }

    /// <summary>
    /// QQ's file servers hand out plain-http IPv4 addresses (measured 2026-11-01: SnowLuma
    /// get_private_file_url returned http://223.109.208.36/...). Only an address returned by a
    /// file-URL API may use this rule, never a saved message URL: a public unicast IPv4 on the
    /// default port, no user info or fragment, kept on its own scheme. Because such a download has
    /// no TLS, the caller must match the downloaded length to the message's declared size.
    /// </summary>
    internal static Uri ValidateQqFileServerDownload(string? value)
    {
        try { return ValidateQqDownload(value); }
        catch (AttachmentReadException) when (Uri.TryCreate(value, UriKind.Absolute, out var uri) && IsPublicFileServer(uri)) { return uri; }
    }

    internal static bool RequiresDeclaredSizeMatch(Uri download) => download.HostNameType != UriHostNameType.Dns;

    private static bool IsPublicFileServer(Uri uri)
    {
        if (uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Scheme is not ("http" or "https") || !uri.IsDefaultPort ||
            uri.HostNameType != UriHostNameType.IPv4 || !IPAddress.TryParse(uri.Host, out var address)) return false;
        var b = address.GetAddressBytes();
        return b.Length == 4 && !(b[0] is 0 or 10 or 127 || b[0] >= 224 || b[0] == 100 && b[1] is >= 64 and <= 127 ||
            b[0] == 169 && b[1] == 254 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 ||
            b[0] == 192 && b[1] == 0 && b[2] is 0 or 2 || b[0] == 198 && b[1] is 18 or 19 ||
            b[0] == 198 && b[1] == 51 && b[2] == 100 || b[0] == 203 && b[1] == 0 && b[2] == 113);
    }

    private static string ImageExtension(string? mediaType, Stream bytes)
    {
        if (AttachmentImageReader.IsGifOriginal(bytes)) return ".gif";
        Span<byte> data = stackalloc byte[8];
        bytes.ReadExactly(data[..(int)Math.Min(bytes.Length, data.Length)]);
        bytes.Position = 0;
        if (bytes.Length >= 8 && data[0] == 137 && data[1] == 80 && data[2] == 78 && data[3] == 71) return ".png";
        if (bytes.Length >= 3 && data[0] == 255 && data[1] == 216 && data[2] == 255) return ".jpg";
        return mediaType switch { "image/png" => ".png", "image/jpeg" => ".jpg", "image/webp" => ".webp",
            "image/gif" => ".gif", "image/bmp" => ".bmp", "image/tiff" => ".tiff", _ => ".png" };
    }


    IReadOnlyList<McpAttachment> IMcpAttachmentPageStore.ListAttachments(QueryScope scope, string? messageId, int maximumResults, int offset)
    {
        var account = _archive.BoundAccountId;
        if (account is null) return [];
        return _archive.ListScopedAttachments(account, scope, messageId, maximumResults, offset).Select(row =>
        {
            var info = JsonSerializer.Deserialize<AttachmentDocumentInfo>(row.Manifest) ?? throw new InvalidDataException();
            return new McpAttachment(row.Id, row.SourceMessageId!, info.DisplayName, null);
        }).ToArray();
    }

    McpAttachmentTextPage IMcpAttachmentPageStore.ReadAttachmentText(QueryScope scope, string attachmentId,
        int offset, int maximumCharacters)
    {
        var account = _archive.BoundAccountId ?? throw new McpToolExecutionException("object_unavailable", "Attachment unavailable.");
        var info = _archive.ReadAttachmentInfo(account, attachmentId);
        if (info?.SourceMessageId is null || _archive.ReadScopedMessage(scope, info.SourceMessageId) is null)
            throw new McpToolExecutionException("object_unavailable", "Attachment unavailable.");
        var row = _archive.ReadAttachmentAtOffset(account, attachmentId, offset) ??
            throw new McpToolExecutionException("invalid_arguments", "Invalid attachment offset.");
        var unit = JsonSerializer.Deserialize<AttachmentTextUnit>(row.Payload) ?? throw new InvalidDataException();
        var within = offset - row.StartOffset;
        if (within < unit.Text.Length && char.IsLowSurrogate(unit.Text[within]))
            throw new McpToolExecutionException("invalid_arguments", "Offset splits a Unicode character.");
        var count = Math.Min(maximumCharacters, unit.Text.Length - within);
        if (count > 0 && within + count < unit.Text.Length && char.IsHighSurrogate(unit.Text[within + count - 1]))
        {
            if (count == 1) throw new McpToolExecutionException("invalid_arguments", "Read length is too small for this Unicode character.");
            count--;
        }
        var manifest = JsonSerializer.Deserialize<AttachmentDocumentInfo>(info.Manifest) ?? throw new InvalidDataException();
        var next = offset + count;
        return new(attachmentId, info.SourceMessageId, offset, unit.Text.Substring(within, count),
            next < manifest.TextCharacters ? next : null, unit.Locator +
            (manifest.HasUnreadVisuals ? "（仅文字提取，视觉内容未完整审阅）" : ""));
    }

    private static AttachmentReadException AttachmentError(string message) => new("qq_attachment_unavailable", message);
}
