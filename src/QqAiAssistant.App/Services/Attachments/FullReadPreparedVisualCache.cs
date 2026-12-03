using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.Attachments;

/// <summary>Session-local, encrypted scratch space for identical prepared visuals. The caller must authorize each read.</summary>
internal sealed class FullReadPreparedVisualCache(Func<ProtectedReadMediaSpool> openSpool) : IAsyncDisposable
{
    private const int MaximumEntries = 4096;
    private const long MaximumBytes = 256L * 1024 * 1024;
    private const int RecordOverheadAllowance = 32;
    private static readonly TimeSpan MaximumAge = TimeSpan.FromHours(3);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Key, Entry> _entries = [];
    private ProtectedReadMediaSpool? _spool;
    private long _bytes;
    private DateTimeOffset _expiresAt;
    private DateTimeOffset _retryAfter;
    private bool _disposed;

    // This process runs one version of each fixed conversion recipe: direct image normalization, or PDF render
    // at one exact page followed by the same normalization. Only bytes/technical metadata are cached.
    internal readonly record struct Key(string Account, string OriginalFingerprint, int PdfPage = 0);
    private sealed record Entry(Func<Stream> Read, int EncodedLength, string ImageId, string MimeType, long Tokens, string Notice,
        int Width, int Height);

    internal async ValueTask<HarnessImageAsset?> TryReadAsync(Key key, CancellationToken token, string? imageId = null)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            Expire();
            if (_disposed || !_entries.TryGetValue(key, out var entry)) return null;
            using var source = entry.Read();
            var bytes = new byte[entry.EncodedLength];
            try
            {
                await source.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                imageId ??= entry.ImageId;
                return new(imageId, "attachment_" + imageId + "_1", entry.MimeType, bytes, entry.Tokens, entry.Notice)
                { PixelWidth = entry.Width, PixelHeight = entry.Height };
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception error) when (IsCacheFailure(error)) { Pause(); return null; }
        finally { _gate.Release(); }
    }

    internal async ValueTask TryRememberAsync(Key key, HarnessImageAsset image, CancellationToken token)
    {
        if (!image.TryGetInMemoryEncodedBytes(out var bytes)) return;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            Expire();
            var now = DateTimeOffset.UtcNow;
            var cost = (long)bytes.Length + RecordOverheadAllowance;
            // Retain admitted copies when a larger scan reaches the limit. Evicting the oldest continuously
            // would make a second run in the same order miss on every image.
            if (_disposed || now < _retryAfter || _entries.Count >= MaximumEntries ||
                cost > MaximumBytes - _bytes || _entries.ContainsKey(key)) return;
            if (_spool is null)
            {
                _spool = openSpool();
                _expiresAt = now + MaximumAge;
            }
            var read = await _spool.AppendAsync(bytes, token).ConfigureAwait(false);
            _entries.Add(key, new(read, bytes.Length, image.Id, image.MimeType, image.InputTokenUpperBound, image.Notice,
                image.PixelWidth, image.PixelHeight));
            _bytes += cost;
        }
        catch (Exception error) when (IsCacheFailure(error)) { Pause(); }
        finally { _gate.Release(); }
    }

    private static bool IsCacheFailure(Exception error) => error is IOException or UnauthorizedAccessException or CryptographicException;

    private void Expire()
    {
        if (_spool is not null && DateTimeOffset.UtcNow >= _expiresAt) Clear();
    }

    private void Pause()
    {
        Clear();
        _retryAfter = DateTimeOffset.UtcNow.AddMinutes(1);
    }

    private void Clear()
    {
        var spool = _spool;
        _spool = null;
        _entries.Clear();
        _bytes = 0;
        try { spool?.Dispose(); }
        catch (IOException) { /* The delete-on-close spool is best-effort scratch space. */ }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            Clear();
        }
        finally { _gate.Release(); }
    }
}
