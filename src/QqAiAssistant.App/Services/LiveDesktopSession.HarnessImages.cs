using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    internal const long MaximumQqImageDownloadBytes = 16 * 1024 * 1024;
    public Task<HarnessImageMaterialSource> CreateHarnessImageMaterialsAsync(Guid generation, CancellationToken token = default) =>
        Task.Run(() =>
        {
            token.ThrowIfCancellationRequested(); var active = ScopeManager.GetActive(generation);
            var account = _archive.BoundAccountId ?? throw QqAttachmentFailures.Create("outside_scope");
            var page = _archive.ReadScopedImageMessages(active.Scope, token: token);
            var items = page.Messages.SelectMany(message => message.Elements.Where(element => element.Kind == MessageElementKind.Image)
                .Select(element => new HarnessImageMaterialDescriptor(
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(message.MessageId + ":image:" + element.Position))),
                    message.MessageId, $"{message.ServerTimestampUtc:yyyy-MM-dd HH:mm:ss} UTC · {message.GroupDisplayName} · 图片 {element.Position + 1}",
                    message.ServerTimestampUtc, element.Position))).Take(513).ToArray();
            ScopeManager.GetActive(generation); token.ThrowIfCancellationRequested();
            if (_archive.BoundAccountId != account) throw QqAttachmentFailures.Create("outside_scope");
            return new HarnessImageMaterialSource(generation, items.Take(512).ToArray(), page.ListingIsComplete && items.Length <= 512,
                (item, cancellation) => ReadHarnessQqImageAsync(generation, account, item, cancellation));
        }, token);

    private async Task<HarnessImageAsset> ReadHarnessQqImageAsync(Guid generation, string account,
        HarnessImageMaterialDescriptor item, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(45)); var token = linked.Token;
        byte[]? original = null;
        try
        {
            var source = CheckSource();
            var element = source.Elements.SingleOrDefault(element => element.Position == item.ElementPosition && element.Kind == MessageElementKind.Image)
                ?? throw QqAttachmentFailures.Create("qq_source_invalid_reference");
            using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
                AutomaticDecompression = DecompressionMethods.None, ConnectTimeout = TimeSpan.FromSeconds(10) };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            using var response = await QqImageDownload.ReadAsync(client, cancellation => ResolveQqImageSourceAsync(source, element, cancellation), element,
                () => QqImageDownload.VerifySameSource(source, element, CheckSource()), token,
                cancellation => ReadQqNativeImageAsync(source, element, cancellation)).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw QqAttachmentFailures.Create("qq_download_rejected");
            if (response.Content.Headers.ContentLength is > MaximumQqImageDownloadBytes) throw QqAttachmentFailures.Create("file_size");
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var bytes = new MemoryStream(); var buffer = new byte[65536];
            try
            {
                while (true)
                {
                    var count = await stream.ReadAsync(buffer, token).ConfigureAwait(false); if (count == 0) break;
                    if (bytes.Length + count > MaximumQqImageDownloadBytes) throw QqAttachmentFailures.Create("file_size");
                    await bytes.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                }
                if (bytes.Length == 0) throw QqAttachmentFailures.Create("file_size");
                original = bytes.ToArray();
            }
            finally { CryptographicOperations.ZeroMemory(buffer); if (bytes.TryGetBuffer(out var segment)) CryptographicOperations.ZeroMemory(segment.AsSpan()); }
            _ = CheckSource();
            var id = Convert.ToHexString(SHA256.HashData(original));
            var info = new AttachmentDocumentInfo(id, "QQ授权图片", "image", 0, 0, true, "按本题授权范围读取", item.SourceMessageId);
            var prepared = await AttachmentImageReader.PrepareAsync(info, original, token).ConfigureAwait(false);
            try { _ = CheckSource(); token.ThrowIfCancellationRequested(); return prepared; }
            catch { prepared.Dispose(); throw; }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_lifetime.IsCancellationRequested)
        { throw QqAttachmentFailures.Create("qq_source_timeout"); }
        finally { if (original is not null) CryptographicOperations.ZeroMemory(original); }

        CanonicalMessage CheckSource()
        {
            token.ThrowIfCancellationRequested(); var active = ScopeManager.GetActive(generation);
            if (_archive.BoundAccountId != account) throw QqAttachmentFailures.Create("outside_scope");
            var source = _archive.ReadScopedMessage(active.Scope, item.SourceMessageId) ?? throw QqAttachmentFailures.Create("outside_scope");
            if (source.ServerTimestampUtc != item.SentAtUtc || source.Conversation is { } conversation && conversation.AccountId != account)
                throw QqAttachmentFailures.Create("source_changed");
            return source;
        }
    }
}
