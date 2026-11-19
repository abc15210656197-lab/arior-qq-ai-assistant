using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.Platform.Windows.Storage;

public enum ProtectedArtifactArea { OriginalAttachments, HarnessCheckpoints }

/// <summary>Chunked AES-GCM files with a current-user DPAPI-wrapped key. No plaintext temporary file.</summary>
public sealed partial class ProtectedArtifactStore
{
    public const int MaximumPlaintextBytes = 128 * 1024 * 1024;
    public const long StartupReserveBytes = StoragePressurePolicy.InstallationMinimumBytes;
    public const long WorkingReserveBytes = 128L * 1024 * 1024;
    private const int ChunkSize = 64 * 1024;
    private static readonly byte[] Magic = "QQAIART1"u8.ToArray();
    private readonly VerifiedRuntimeLayout _runtime;
    private readonly string _directory;
    private readonly string _area;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate;
    private readonly Func<long> _availableBytes;
    public ProtectedArtifactStore(VerifiedRuntimeLayout runtime, ProtectedArtifactArea area)
        : this(runtime, area, () => new DriveInfo(Path.GetPathRoot(runtime.Root)!).AvailableFreeSpace) { }
    internal ProtectedArtifactStore(VerifiedRuntimeLayout runtime, ProtectedArtifactArea area, Func<long> availableBytes)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _area = area switch { ProtectedArtifactArea.OriginalAttachments => "originals", ProtectedArtifactArea.HarnessCheckpoints => "harness", _ => throw new ArgumentOutOfRangeException(nameof(area)) };
        _directory = area == ProtectedArtifactArea.OriginalAttachments ? Path.Combine(runtime.Attachments, "Originals") : Path.Combine(runtime.State, "HarnessCheckpoints");
        _gate = Gates.GetOrAdd(_directory, _ => new SemaphoreSlim(1, 1));
        _availableBytes = availableBytes ?? throw new ArgumentNullException(nameof(availableBytes));
    }
    public string RuntimeRoot => _runtime.Root;
    public long AvailableBytes => _availableBytes();
    public bool Contains(string id) { var path = GetPath(id); Check(path); return File.Exists(path); }
    public long StoredBytes(string id) { var path = GetPath(id); Check(path); return File.Exists(path) ? new FileInfo(path).Length : 0; }
    public long TotalStoredBytes()
    {
        Check(_directory);
        if (!Directory.Exists(_directory)) return 0;
        long result = 0;
        foreach (var path in Directory.EnumerateFiles(_directory, "*.qenc", SearchOption.TopDirectoryOnly))
        { Check(path); result = checked(result + new FileInfo(path).Length); }
        return result;
    }

    public async Task WriteAsync(string id, ReadOnlyMemory<byte> plaintext, bool replace = false,
        long quotaBytes = 512L * 1024 * 1024, CancellationToken token = default)
    {
        if (plaintext.Length is < 1 or > MaximumPlaintextBytes || quotaBytes < 0) throw new ArgumentException("Invalid protected artifact size.");
        await WriteChunksAsync(id, plaintext.Length, (offset, buffer, _) =>
        {
            plaintext.Span.Slice((int)offset, buffer.Length).CopyTo(buffer.Span);
            return ValueTask.CompletedTask;
        }, replace, quotaBytes, token).ConfigureAwait(false);
    }

    public Task WriteOriginalAsync(string id, Stream plaintext, long length, long quotaBytes, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        if (_area != "originals" || !plaintext.CanRead || length < 1 || quotaBytes < 0)
            throw new ArgumentException("Invalid attachment original.");
        return WriteChunksAsync(id, length, (_, buffer, cancellation) => plaintext.ReadExactlyAsync(buffer, cancellation),
            replace: false, quotaBytes, token);
    }

    private async Task WriteChunksAsync(string id, long length,
        Func<long, Memory<byte>, CancellationToken, ValueTask> read, bool replace, long quotaBytes, CancellationToken token)
    {
        var path = GetPath(id);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        byte[]? key = null;
        byte[]? wrapped = null;
        string? pending = null;
        try
        {
            Check(path);
            if (File.Exists(path) && !replace) return;
            var planned = checked(length + length / ChunkSize * 64L + 64 * 1024);
            var existing = StoredBytes(id);
            if (TotalStoredBytes() - existing + planned > quotaBytes || AvailableBytes - planned < StartupReserveBytes + WorkingReserveBytes)
                throw new InvalidOperationException("Artifact quota or reserved startup space would be exceeded.");
            key = RandomNumberGenerator.GetBytes(32);
            wrapped = WindowsProtectedSecret.Protect(key);
            var encryptionKey = key;
            var protectedKey = wrapped;
            await _runtime.WriteGate.ExecuteAsync(StorageWriteKind.Attachment, planned, async cancellation =>
            {
                ManagedPathGuard.CreateDirectory(_runtime.Layout, _directory);
                pending = Path.Combine(_directory, "." + id + "-" + Guid.NewGuid().ToString("N") + ".pending");
                Check(pending);
                using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, ChunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    await output.WriteAsync(Magic, cancellation).ConfigureAwait(false);
                    await output.WriteAsync(BitConverter.GetBytes(protectedKey.Length), cancellation).ConfigureAwait(false);
                    await output.WriteAsync(protectedKey, cancellation).ConfigureAwait(false);
                    await output.WriteAsync(BitConverter.GetBytes(length), cancellation).ConfigureAwait(false);
                    using var cipher = new AesGcm(encryptionKey, 16);
                    var plain = new byte[ChunkSize];
                    var encrypted = new byte[ChunkSize];
                    var tag = new byte[16];
                    try
                    {
                        for (long offset = 0; offset < length;)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            var count = (int)Math.Min(ChunkSize, length - offset);
                            await read(offset, plain.AsMemory(0, count), cancellation).ConfigureAwait(false);
                            var nonce = RandomNumberGenerator.GetBytes(12);
                            cipher.Encrypt(nonce, plain.AsSpan(0, count), encrypted.AsSpan(0, count), tag,
                                Associated(id, offset / ChunkSize, length));
                            await output.WriteAsync(BitConverter.GetBytes(count), cancellation).ConfigureAwait(false);
                            await output.WriteAsync(nonce, cancellation).ConfigureAwait(false);
                            await output.WriteAsync(encrypted.AsMemory(0, count), cancellation).ConfigureAwait(false);
                            await output.WriteAsync(tag, cancellation).ConfigureAwait(false);
                            offset += count;
                        }
                    }
                    finally { CryptographicOperations.ZeroMemory(plain); }
                    output.Flush(true);
                }
                cancellation.ThrowIfCancellationRequested();
                Check(path); Check(pending);
                if (File.Exists(path)) File.Replace(pending, path, null); else File.Move(pending, path);
                pending = null;
                Check(path);
                return true;
            }, token).ConfigureAwait(false);
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            if (wrapped is not null) CryptographicOperations.ZeroMemory(wrapped);
            if (pending is not null && File.Exists(pending)) { Check(pending); File.Delete(pending); }
            _gate.Release();
        }
    }

    public async Task<byte[]> ReadAsync(string id, CancellationToken token = default)
    {
        var path = GetPath(id); Check(path);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        byte[]? key = null;
        byte[]? plaintext = null;
        try
        {
            Check(path);
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (input.Length > MaximumPlaintextBytes + 1024 * 1024L) throw new InvalidDataException("Invalid artifact length.");
            var magic = new byte[Magic.Length]; await input.ReadExactlyAsync(magic, token).ConfigureAwait(false);
            if (!magic.AsSpan().SequenceEqual(Magic)) throw new InvalidDataException("Invalid artifact header.");
            var lengthBytes = new byte[4]; await input.ReadExactlyAsync(lengthBytes, token).ConfigureAwait(false);
            var keyLength = BitConverter.ToInt32(lengthBytes);
            if (keyLength is < 32 or > 4096) throw new InvalidDataException("Invalid artifact key.");
            var protectedKey = new byte[keyLength]; await input.ReadExactlyAsync(protectedKey, token).ConfigureAwait(false);
            try { key = WindowsProtectedSecret.Unprotect(protectedKey); } finally { CryptographicOperations.ZeroMemory(protectedKey); }
            if (key.Length != 32) throw new InvalidDataException("Invalid artifact key length.");
            var totalBytes = new byte[8]; await input.ReadExactlyAsync(totalBytes, token).ConfigureAwait(false);
            var total = BitConverter.ToInt64(totalBytes);
            if (total is < 1 or > MaximumPlaintextBytes) throw new InvalidDataException("Invalid artifact content length.");
            plaintext = new byte[(int)total];
            using var cipher = new AesGcm(key, 16);
            var part = 0;
            for (var offset = 0; offset < plaintext.Length;)
            {
                token.ThrowIfCancellationRequested();
                await input.ReadExactlyAsync(lengthBytes, token).ConfigureAwait(false);
                var length = BitConverter.ToInt32(lengthBytes);
                if (length < 1 || length != Math.Min(ChunkSize, plaintext.Length - offset)) throw new InvalidDataException("Invalid artifact chunk.");
                var nonce = new byte[12]; var encrypted = new byte[length]; var tag = new byte[16];
                await input.ReadExactlyAsync(nonce, token).ConfigureAwait(false);
                await input.ReadExactlyAsync(encrypted, token).ConfigureAwait(false);
                await input.ReadExactlyAsync(tag, token).ConfigureAwait(false);
                cipher.Decrypt(nonce, encrypted, tag, plaintext.AsSpan(offset, length), Associated(id, part++, plaintext.Length));
                offset += length;
            }
            if (input.Position != input.Length) throw new InvalidDataException("Trailing artifact data.");
            var result = plaintext; plaintext = null; return result;
        }
        finally
        {
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            _gate.Release();
        }
    }

    public async Task<long> DeleteAsync(string id, CancellationToken token = default)
    {
        var path = GetPath(id);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Check(path); if (!File.Exists(path)) return 0;
            var length = new FileInfo(path).Length; File.Delete(path); return length;
        }
        finally { _gate.Release(); }
    }
    private string GetPath(string id)
    {
        if (id is not { Length: 64 } || !id.All(char.IsAsciiHexDigit)) throw new ArgumentException("Invalid protected artifact identity.");
        return Path.Combine(_directory, id.ToUpperInvariant() + ".qenc");
    }
    private byte[] Associated(string id, long part, long total) =>
        Encoding.ASCII.GetBytes(FormattableString.Invariant($"{_area}:{id.ToUpperInvariant()}:{part}:{total}"));
    private void Check(string path)
    {
        ManagedPathGuard.ValidateExistingPathChain(_runtime.Layout, path);
        if (!WindowsAcl.Inspect(_runtime.Root).IsAcceptable) throw new UnauthorizedAccessException("Managed artifact root is unavailable.");
        for (var current = path; !current.Equals(_runtime.Root, StringComparison.OrdinalIgnoreCase); current = Path.GetDirectoryName(current)!)
            if (Path.Exists(current) && !WindowsAcl.InspectManagedChild(current).IsAcceptable)
                throw new UnauthorizedAccessException("Managed artifact path is unavailable.");
    }
}
