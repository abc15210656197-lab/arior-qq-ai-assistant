using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

public enum QqImagePreviewState { Ready, Unavailable, OutsideView }

/// <summary>A display-only in-memory copy. This does not grant attachment or AI access.</summary>
public sealed record QqImagePreview(byte[] JpegBytes, QqImagePreviewState State, string Notice);

public interface IDesktopQqImageSession
{
    Task<QqImagePreview> ReadQqImagePreviewAsync(string conversationId, string messageId, int elementPosition,
        CancellationToken cancellationToken = default);
    void ClearQqImagePreviews();
    void PauseQqImagePreviews() => ClearQqImagePreviews();
}

/// <summary>
/// Holds only IDs/timestamps from locally displayed inbox pages. QueryScope is an exact local
/// archive read constraint; it is never installed in ActiveQueryScopeManager or exposed to AI.
/// No original retention, OCR, file-library grant, disk cache, or proactive download occurs.
/// </summary>
internal sealed class QqImagePreviewService : IDisposable
{
    internal const int MaximumLoadedMessages = 2048;
    internal const int MaximumDownloadBytes = 12 * 1024 * 1024;
    internal const int MaximumPreviewBytes = 2 * 1024 * 1024;
    internal const int MaximumCachedBytes = 8 * 1024 * 1024;
    internal const int MaximumCacheEntries = 24;
    internal const int MaximumPending = 64;
    private readonly Func<QueryScope, string, CanonicalMessage?> _readMessage;
    private readonly Func<CanonicalMessage, MessageElement, CancellationToken, Task<Uri>> _resolveImage;
    private readonly Func<CanonicalMessage, MessageElement, CancellationToken, Task<MemoryStream>>? _readNative;
    private readonly Func<byte[], CancellationToken, Task<QqImagePreview>> _encode;
    private readonly HttpClient _http;
    private readonly Lock _sync = new();
    private readonly SemaphoreSlim _downloads = new(2, 2);
    private readonly Dictionary<string, ShownMessage> _loaded = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _loadedOrder = new();
    private readonly Dictionary<PreviewKey, Cached> _cache = new();
    private readonly LinkedList<PreviewKey> _lru = new();
    private readonly Dictionary<PreviewKey, Pending> _pending = new();
    private readonly CancellationToken _lifetime;
    private CancellationTokenRegistration _lifetimeRegistration;
    private CancellationTokenSource _view = new();
    private string? _conversation;
    private long _generation;
    private int _cachedBytes;
    private bool _disposed;

    internal QqImagePreviewService(Func<QueryScope, string, CanonicalMessage?> readMessage,
        Func<MessageElement, CancellationToken, Task<Uri>> resolveImage, CancellationToken lifetime = default,
        HttpMessageHandler? testTransport = null,
        Func<byte[], CancellationToken, Task<QqImagePreview>>? testEncoder = null)
        : this(readMessage, (_, element, token) => resolveImage(element, token), lifetime, testTransport, testEncoder)
    { ArgumentNullException.ThrowIfNull(resolveImage); }

    internal QqImagePreviewService(Func<QueryScope, string, CanonicalMessage?> readMessage,
        Func<CanonicalMessage, MessageElement, CancellationToken, Task<Uri>> resolveImage, CancellationToken lifetime = default,
        HttpMessageHandler? testTransport = null,
        Func<byte[], CancellationToken, Task<QqImagePreview>>? testEncoder = null,
        Func<CanonicalMessage, MessageElement, CancellationToken, Task<MemoryStream>>? readNative = null)
    {
        _readMessage = readMessage ?? throw new ArgumentNullException(nameof(readMessage));
        _resolveImage = resolveImage ?? throw new ArgumentNullException(nameof(resolveImage));
        _readNative = readNative;
        _encode = testEncoder ?? QqImagePreviewEncoder.EncodeAsync;
        _lifetime = lifetime;
        _http = new(testTransport ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None
        }) { Timeout = TimeSpan.FromSeconds(20) };
        _lifetimeRegistration = lifetime.Register(static state => ((QqImagePreviewService)state!).Dispose(), this);
    }

    internal long BeginPage(string conversationId)
    {
        // Validate with the same closed conversation-key rules as local archive reads.
        _ = new QueryScope([conversationId], DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddTicks(1));
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_conversation != conversationId) ResetViewLocked(conversationId);
            return _generation;
        }
    }

    internal void RegisterPage(string conversationId, long generation, IReadOnlyList<CanonicalMessage> messages)
    {
        lock (_sync)
        {
            if (_disposed || _generation != generation || _conversation != conversationId) return;
            foreach (var message in messages)
            {
                if (message.GroupId != conversationId || _loaded.ContainsKey(message.MessageId)) continue;
                _loaded.Add(message.MessageId, new(message.ServerTimestampUtc, message.Elements
                    .Where(element => element.Kind == MessageElementKind.Image).Select(element => element.Position).ToHashSet()));
                _loadedOrder.AddLast(message.MessageId);
                while (_loaded.Count > MaximumLoadedMessages)
                {
                    var old = _loadedOrder.First!.Value;
                    _loadedOrder.RemoveFirst(); _loaded.Remove(old);
                    foreach (var key in _cache.Keys.Where(key => key.Message == old).ToArray()) RemoveCachedLocked(key);
                }
            }
        }
    }

    // Window activation and scrolling re-request every visible preview; a failed image would be
    // fetched again each time. Remember only the key and the notice, never image bytes.
    internal static readonly TimeSpan FailureRetryDelay = TimeSpan.FromMinutes(10);
    private readonly Dictionary<PreviewKey, (DateTimeOffset RetryAfter, string Notice)> _failures = new();
    private const string OversizeNotice = "这张图片超过预览大小上限；可单独选择“用于提问”读取原件。";
    private static readonly HashSet<string> DeterministicFailureNotices = new(StringComparer.Ordinal)
    {
        QqAttachmentFailures.Explain("qq_download_rejected")!, QqAttachmentFailures.Explain("qq_image_invalid")!, OversizeNotice
    };

    internal async Task<QqImagePreview> ReadAsync(string conversationId, string messageId, int position,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(messageId) || messageId.Length > 256 || position is < 0 or > 4095) return Outside();
        Pending pending;
        var key = new PreviewKey(conversationId, messageId, position);
        lock (_sync)
        {
            if (!CurrentLocked(key)) return Outside();
            if (_failures.TryGetValue(key, out var failure))
            {
                if (failure.RetryAfter > DateTimeOffset.UtcNow) return new([], QqImagePreviewState.Unavailable, failure.Notice);
                _failures.Remove(key);
            }
            if (_cache.TryGetValue(key, out var cached))
            {
                _lru.Remove(cached.Node); _lru.AddLast(cached.Node);
                return new(cached.Bytes.ToArray(), QqImagePreviewState.Ready, cached.Notice);
            }
            if (_pending.TryGetValue(key, out var existing)) { pending = existing; pending.Waiters++; }
            else
            {
                if (_pending.Count >= MaximumPending) return Unavailable();
                pending = new(_generation, _loaded[messageId].Timestamp,
                    CancellationTokenSource.CreateLinkedTokenSource(_view.Token, _lifetime));
                pending.Cancellation.CancelAfter(TimeSpan.FromSeconds(25));
                _pending.Add(key, pending);
                // The archive read can wait for a backfill transaction. Always enter
                // the full load on a worker, even when the download gate is free.
                pending.Work = Task.Run(() => LoadAsync(key, pending));
            }
        }
        try
        {
            var preview = await pending.Work.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            lock (_sync)
            {
                // Only definite answers (rejected/expired address, invalid image, over the size limit) are
                // remembered; timeouts, transport errors and queue waits may succeed on the next request.
                if (preview.State == QqImagePreviewState.Unavailable && !_disposed && CurrentLocked(key, pending.Generation) &&
                    DeterministicFailureNotices.Contains(preview.Notice))
                {
                    if (_failures.Count >= 512) _failures.Clear();
                    _failures[key] = (DateTimeOffset.UtcNow + FailureRetryDelay, preview.Notice);
                }
                return CurrentLocked(key, pending.Generation)
                    ? preview with { JpegBytes = preview.JpegBytes.ToArray() } : Outside();
            }
        }
        finally
        {
            lock (_sync)
            {
                pending.Waiters--;
                if (pending.Waiters == 0 && !pending.Work.IsCompleted)
                    try { pending.Cancellation.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<QqImagePreview> LoadAsync(PreviewKey key, Pending pending)
    {
        var entered = false;
        byte[]? original = null;
        try
        {
            var token = pending.Cancellation.Token;
            await _downloads.WaitAsync(token).ConfigureAwait(false); entered = true;
            var current = ReadCurrentSource(key, pending);
            if (current is null) return Outside();
            var (sourceMessage, element) = current.Value;
            if (element.Attributes.TryGetValue("size", out var size) &&
                long.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var declared) && declared > MaximumDownloadBytes)
                return Unavailable(OversizeNotice);
            using var response = await QqImageDownload.ReadAsync(_http, cancellation => _resolveImage(sourceMessage, element, cancellation), element,
                () => QqImageDownload.VerifySameSource(sourceMessage, element, ReadCurrentSource(key, pending)?.Source), token,
                _readNative is null ? null : cancellation => _readNative(sourceMessage, element, cancellation)).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return Unavailable(QqAttachmentFailures.Explain("qq_download_rejected")!);
            if (response.Content.Headers.ContentEncoding.Count != 0 ||
                response.Content.Headers.ContentLength is > MaximumDownloadBytes) return Unavailable();
            await using (var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false))
            using (var buffer = new MemoryStream())
            {
                var block = new byte[32768];
                try
                {
                    while (await source.ReadAsync(block, token).ConfigureAwait(false) is var read && read != 0)
                    {
                        if (buffer.Length + read > MaximumDownloadBytes) return Unavailable();
                        await buffer.WriteAsync(block.AsMemory(0, read), token).ConfigureAwait(false);
                    }
                    original = buffer.ToArray();
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(block);
                    if (buffer.TryGetBuffer(out var bytes)) CryptographicOperations.ZeroMemory(bytes.AsSpan());
                }
            }
            if (ReadCurrentElement(key, pending) is null) return Outside();
            var preview = await _encode(original, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (preview.State != QqImagePreviewState.Ready || preview.JpegBytes.Length is < 1 or > MaximumPreviewBytes)
                return Unavailable(QqAttachmentFailures.Explain("qq_image_invalid")!);
            if (ReadCurrentElement(key, pending) is null) return Outside();
            lock (_sync)
            {
                if (!CurrentLocked(key, pending.Generation)) return Outside();
                RemoveCachedLocked(key);
                var copy = preview.JpegBytes.ToArray();
                _cache.Add(key, new(copy, preview.Notice, _lru.AddLast(key)));
                _cachedBytes += copy.Length;
                while (_cachedBytes > MaximumCachedBytes || _cache.Count > MaximumCacheEntries)
                    RemoveCachedLocked(_lru.First!.Value);
            }
            return preview;
        }
        catch (OperationCanceledException)
        {
            lock (_sync) return CurrentLocked(key, pending.Generation)
                ? Unavailable(QqAttachmentFailures.Explain("qq_download_timeout")!) : Outside();
        }
        catch (Attachments.AttachmentReadException exception)
        { return Unavailable(QqAttachmentFailures.Explain(exception.Code) ?? "QQ 暂未返回可显示的图片，请重试获取。"); }
        catch (HttpRequestException) { return Unavailable(QqAttachmentFailures.Explain("qq_download_transport")!); }
        catch { return Unavailable(); }
        finally
        {
            if (original is not null) CryptographicOperations.ZeroMemory(original);
            if (entered) _downloads.Release();
            lock (_sync)
                if (_pending.TryGetValue(key, out var current) && ReferenceEquals(current, pending)) _pending.Remove(key);
            pending.Cancellation.Dispose();
        }
    }

    private MessageElement? ReadCurrentElement(PreviewKey key, Pending pending) => ReadCurrentSource(key, pending)?.Element;

    private (CanonicalMessage Source, MessageElement Element)? ReadCurrentSource(PreviewKey key, Pending pending)
    {
        pending.Cancellation.Token.ThrowIfCancellationRequested();
        lock (_sync) if (!CurrentLocked(key, pending.Generation)) return null;
        if (pending.Timestamp == DateTimeOffset.MaxValue) return null;
        var scope = new QueryScope([key.Conversation], pending.Timestamp, pending.Timestamp.AddTicks(1));
        var source = _readMessage(scope, key.Message);
        if (source is null || source.MessageId != key.Message || source.GroupId != key.Conversation ||
            source.ServerTimestampUtc != pending.Timestamp || !scope.Contains(source.GroupId, source.ServerTimestampUtc)) return null;
        lock (_sync) if (!CurrentLocked(key, pending.Generation)) return null;
        var element = source.Elements.SingleOrDefault(element => element.Position == key.Position && element.Kind == MessageElementKind.Image);
        return element is null ? null : (source, element);
    }
    private bool CurrentLocked(PreviewKey key, long? generation = null) => !_disposed && !_lifetime.IsCancellationRequested &&
        _conversation == key.Conversation && (generation is null || _generation == generation) &&
        _loaded.TryGetValue(key.Message, out var shown) && shown.ImagePositions.Contains(key.Position);
    internal (int Entries, int Bytes) CacheSize
    { get { lock (_sync) return (_cache.Count, _cachedBytes); } }
    internal void Clear()
    { lock (_sync) if (!_disposed) ResetViewLocked(null); }
    internal void Pause()
    { lock (_sync) if (!_disposed) ResetViewLocked(_conversation, preserveShown: true); }
    private void ResetViewLocked(string? conversation, bool preserveShown = false)
    {
        _generation++; _conversation = conversation;
        var previous = _view; _view = new();
        previous.Cancel(); previous.Dispose();
        if (!preserveShown) { _loaded.Clear(); _loadedOrder.Clear(); _failures.Clear(); }
        _pending.Clear();
        foreach (var cached in _cache.Values) CryptographicOperations.ZeroMemory(cached.Bytes);
        _cache.Clear(); _lru.Clear(); _cachedBytes = 0;
    }
    private void RemoveCachedLocked(PreviewKey key)
    {
        if (!_cache.Remove(key, out var cached)) return;
        _lru.Remove(cached.Node); _cachedBytes -= cached.Bytes.Length;
        CryptographicOperations.ZeroMemory(cached.Bytes);
    }
    public void Dispose()
    {
        lock (_sync) { if (_disposed) return; ResetViewLocked(null); _disposed = true; _view.Dispose(); }
        _lifetimeRegistration.Unregister();
        _http.Dispose();
    }
    private static QqImagePreview Outside() => new([], QqImagePreviewState.OutsideView, "当前收件页没有这张图片。");
    private static QqImagePreview Unavailable(string notice = "图片预览暂不可用，可重试；用于提问时仍会单独读取并授权原图。") =>
        new([], QqImagePreviewState.Unavailable, notice);
    private readonly record struct PreviewKey(string Conversation, string Message, int Position);
    private sealed record ShownMessage(DateTimeOffset Timestamp, HashSet<int> ImagePositions);
    private sealed record Cached(byte[] Bytes, string Notice, LinkedListNode<PreviewKey> Node);
    private sealed class Pending(long generation, DateTimeOffset timestamp, CancellationTokenSource cancellation)
    {
        internal long Generation { get; } = generation;
        internal DateTimeOffset Timestamp { get; } = timestamp;
        internal CancellationTokenSource Cancellation { get; } = cancellation;
        internal Task<QqImagePreview> Work { get; set; } = null!;
        internal int Waiters = 1;
    }
}
