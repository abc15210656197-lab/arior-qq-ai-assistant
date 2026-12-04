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
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DirectoryState> Directories = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan InventoryLifetime = TimeSpan.FromMinutes(5);
    private readonly DirectoryState _state;
    private readonly Func<long> _availableBytes;

    private sealed class DirectoryState
    {
        public SemaphoreSlim Writes { get; } = new(1, 1);
        public Lock InventoryLock { get; } = new();
        public Lock PathLock { get; } = new();
        public Dictionary<string, long>? FileLengths { get; set; }
        public long TotalStoredBytes { get; set; }
        public long InventoryTimestamp { get; set; }
    }
    public ProtectedArtifactStore(VerifiedRuntimeLayout runtime, ProtectedArtifactArea area)
        : this(runtime, area, () => new DriveInfo(Path.GetPathRoot(runtime.Root)!).AvailableFreeSpace) { }
    internal ProtectedArtifactStore(VerifiedRuntimeLayout runtime, ProtectedArtifactArea area, Func<long> availableBytes)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _area = area switch { ProtectedArtifactArea.OriginalAttachments => "originals", ProtectedArtifactArea.HarnessCheckpoints => "harness", _ => throw new ArgumentOutOfRangeException(nameof(area)) };
        _directory = area == ProtectedArtifactArea.OriginalAttachments ? Path.Combine(runtime.Attachments, "Originals") : Path.Combine(runtime.State, "HarnessCheckpoints");
        _state = Directories.GetOrAdd(_directory, _ => new DirectoryState());
        _availableBytes = availableBytes ?? throw new ArgumentNullException(nameof(availableBytes));
    }
    public string RuntimeRoot => _runtime.Root;
    public long AvailableBytes => _availableBytes();
    public bool Contains(string id) => ReadStoredLength(id) is not null;
    public long StoredBytes(string id) => ReadStoredLength(id) ?? 0;

    public long TotalStoredBytes()
    {
        lock (_state.InventoryLock)
        {
            var context = WindowsAcl.CaptureInspectionContext();
            Check(_directory, context);
            if (_state.FileLengths is null ||
                System.Diagnostics.Stopwatch.GetElapsedTime(_state.InventoryTimestamp) >= InventoryLifetime)
                RefreshInventoryLocked(context, CancellationToken.None);
            return _state.TotalStoredBytes;
        }
    }

    public IReadOnlyDictionary<string, long> ReadStoredFileLengths(CancellationToken token = default)
    {
        lock (_state.InventoryLock)
        {
            token.ThrowIfCancellationRequested();
            var context = WindowsAcl.CaptureInspectionContext();
            Check(_directory, context);
            RefreshInventoryLocked(context, token);
            return new Dictionary<string, long>(_state.FileLengths!, StringComparer.OrdinalIgnoreCase);
        }
    }

    private void RefreshInventoryLocked(WindowsAclInspectionContext context, CancellationToken token)
    {
        _state.FileLengths = null;
        var lengths = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0;
        if (Directory.Exists(_directory))
        {
            foreach (var path in Directory.EnumerateFiles(_directory, "*.qenc", SearchOption.TopDirectoryOnly))
            {
                token.ThrowIfCancellationRequested();
                try { CheckChild(path, context); }
                catch (FileNotFoundException) { continue; }
                if (TryGetFileLength(path) is not { } length) continue;
                lengths.Add(Path.GetFileNameWithoutExtension(path), length);
                bytes = checked(bytes + length);
            }
        }
        _state.FileLengths = lengths;
        _state.TotalStoredBytes = bytes;
        _state.InventoryTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    private long? ReadStoredLength(string id)
    {
        var path = GetPath(id);
        lock (_state.InventoryLock)
        {
            Check(path);
            var actual = TryGetFileLength(path);
            ObserveStoredLengthLocked(id, actual);
            return actual;
        }
    }

    private void ObserveStoredLengthLocked(string id, long? actual)
    {
        if (_state.FileLengths is { } known &&
            (known.TryGetValue(id, out var prior) ? actual != prior : actual is not null))
            _state.FileLengths = null;
    }

    private void SetStoredLengthLocked(string id, long? length)
    {
        if (_state.FileLengths is not { } known) return;
        var prior = known.Remove(id, out var previous) ? previous : 0;
        if (length is { } stored) known.Add(id, stored);
        _state.TotalStoredBytes = checked(_state.TotalStoredBytes - prior + (length ?? 0));
    }

    private static long? TryGetFileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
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

    public Task WriteOriginalAsync(string id, Stream plaintext, long length, long quotaBytes, CancellationToken token = default) =>
        WriteOriginalCoreAsync(id, plaintext, length, quotaBytes, replace: false, token);

    public Task ReplaceOriginalAsync(string id, Stream plaintext, long length, long quotaBytes, Action verifySource,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(verifySource);
        return WriteOriginalCoreAsync(id, plaintext, length, quotaBytes, replace: true, token, verifySource);
    }

    private Task WriteOriginalCoreAsync(string id, Stream plaintext, long length, long quotaBytes, bool replace,
        CancellationToken token, Action? verifySource = null)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        if (_area != "originals" || !plaintext.CanRead || length < 1 || quotaBytes < 0)
            throw new ArgumentException("Invalid attachment original.");
        return WriteChunksAsync(id, length, (_, buffer, cancellation) => plaintext.ReadExactlyAsync(buffer, cancellation),
            replace, quotaBytes, token, verifySource);
    }

    private async Task WriteChunksAsync(string id, long length,
        Func<long, Memory<byte>, CancellationToken, ValueTask> read, bool replace, long quotaBytes, CancellationToken token,
        Action? verifySource = null)
    {
        var path = GetPath(id);
        await _state.Writes.WaitAsync(token).ConfigureAwait(false);
        byte[]? key = null;
        byte[]? wrapped = null;
        string? pending = null;
        try
        {
            var planned = checked(length + length / ChunkSize * 64L + 64 * 1024);
            lock (_state.InventoryLock)
            {
                if (ReadStoredLength(id) is not null && !replace) return;
                CheckQuotaLocked(id, planned, quotaBytes, token);
            }
            if (AvailableBytes - planned < StartupReserveBytes + WorkingReserveBytes)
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
                lock (_state.InventoryLock)
                {
                    Check(path); Check(pending);
                    var previousLength = TryGetFileLength(path);
                    ObserveStoredLengthLocked(id, previousLength);
                    if (!replace && previousLength is not null) return true;
                    CheckQuotaLocked(id, planned, quotaBytes, cancellation, reconcileDisk: true);
                    cancellation.ThrowIfCancellationRequested();
                    verifySource?.Invoke();
                    try
                    {
                        lock (_state.PathLock)
                        {
                            if (File.Exists(path)) File.Replace(pending, path, null); else File.Move(pending, path);
                            pending = null;
                            Check(path);
                        }
                        SetStoredLengthLocked(id, new FileInfo(path).Length);
                    }
                    catch
                    {
                        _state.FileLengths = null;
                        throw;
                    }
                }
                return true;
            }, token).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (key is not null) CryptographicOperations.ZeroMemory(key);
                if (wrapped is not null) CryptographicOperations.ZeroMemory(wrapped);
                if (pending is not null && File.Exists(pending)) { Check(pending); File.Delete(pending); }
            }
            finally { _state.Writes.Release(); }
        }
    }

    public async Task<byte[]> ReadAsync(string id, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        byte[]? key = null;
        byte[]? plaintext = null;
        try
        {
            using var input = OpenReadFile(id, FileOptions.Asynchronous | FileOptions.SequentialScan);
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
        }
    }

    public async Task<long> DeleteAsync(string id, CancellationToken token = default)
    {
        var path = GetPath(id);
        await _state.Writes.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (_state.InventoryLock)
            {
                Check(path); token.ThrowIfCancellationRequested();
                var length = TryGetFileLength(path);
                ObserveStoredLengthLocked(id, length);
                if (length is null) return 0;
                lock (_state.PathLock) File.Delete(path);
                SetStoredLengthLocked(id, null);
                return length.Value;
            }
        }
        finally { _state.Writes.Release(); }
    }
    private string GetPath(string id)
    {
        if (id is not { Length: 64 } || !id.All(char.IsAsciiHexDigit)) throw new ArgumentException("Invalid protected artifact identity.");
        return Path.Combine(_directory, id.ToUpperInvariant() + ".qenc");
    }

    private void CheckQuotaLocked(string id, long planned, long quotaBytes, CancellationToken token, bool reconcileDisk = false)
    {
        var context = WindowsAcl.CaptureInspectionContext();
        Check(_directory, context);
        if (_state.FileLengths is null ||
            System.Diagnostics.Stopwatch.GetElapsedTime(_state.InventoryTimestamp) >= InventoryLifetime)
            RefreshInventoryLocked(context, token);
        else if ((reconcileDisk || ExceedsQuota()) && !InventoryMatchesDiskLocked(token))
            RefreshInventoryLocked(context, token);

        if (ExceedsQuota())
            throw new InvalidOperationException("Artifact quota or reserved startup space would be exceeded.");

        bool ExceedsQuota() =>
            checked(_state.TotalStoredBytes - _state.FileLengths!.GetValueOrDefault(id) + planned) > quotaBytes;
    }

    private bool InventoryMatchesDiskLocked(CancellationToken token)
    {
        var known = _state.FileLengths!;
        if (!Directory.Exists(_directory)) return known.Count == 0;
        var seen = 0;
        try
        {
            // Directory metadata checks the hard quota at commit, including changes by
            // other processes. A changed inventory is rebuilt with per-file ACL checks.
            foreach (var file in new DirectoryInfo(_directory).EnumerateFiles("*.qenc", SearchOption.TopDirectoryOnly))
            {
                token.ThrowIfCancellationRequested();
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    !known.TryGetValue(Path.GetFileNameWithoutExtension(file.Name), out var length) || length != file.Length)
                    return false;
                seen++;
            }
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        return seen == known.Count;
    }
    private byte[] Associated(string id, long part, long total) =>
        Encoding.ASCII.GetBytes(FormattableString.Invariant($"{_area}:{id.ToUpperInvariant()}:{part}:{total}"));
    private FileStream OpenReadFile(string id, FileOptions options)
    {
        var path = GetPath(id);
        try
        {
            // Windows replacement can temporarily prevent a new handle from opening.
            // Hold this lock only through validation and opening, so existing readers
            // can keep their file handles and continue during encryption and replacement.
            lock (_state.PathLock)
            {
                Check(path);
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, ChunkSize, options);
            }
        }
        catch (IOException exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            lock (_state.InventoryLock) ObserveStoredLengthLocked(id, null);
            throw;
        }
    }

    private void Check(string path) => Check(path, WindowsAcl.CaptureInspectionContext());

    private void Check(string path, WindowsAclInspectionContext context)
    {
        ManagedPathGuard.ValidateExistingPathChain(_runtime.Layout, path);
        if (!WindowsAcl.Inspect(_runtime.Root, context).IsAcceptable) throw new UnauthorizedAccessException("Managed artifact root is unavailable.");
        for (var current = path; !current.Equals(_runtime.Root, StringComparison.OrdinalIgnoreCase); current = Path.GetDirectoryName(current)!)
            if (Path.Exists(current)) CheckChild(current, context);
    }

    private static void CheckChild(string path, WindowsAclInspectionContext context)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0 ||
            !WindowsAcl.InspectManagedChild(path, (attributes & FileAttributes.Directory) != 0, context).IsAcceptable)
            throw new UnauthorizedAccessException("Managed artifact path is unavailable.");
    }
}
