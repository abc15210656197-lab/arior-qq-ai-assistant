using System.Buffers.Binary;
using System.Security.Cryptography;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.Platform.Windows.Storage;

/// <summary>A question's normalized visual copies. The only encryption key lives in this process.</summary>
public sealed class ProtectedReadMediaSpool : IDisposable
{
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private readonly FileStream _file;
    private readonly Func<long> _availableBytes;
    private readonly SemaphoreSlim _appendGate = new(1, 1);
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private long _end;
    private long _checkAgainAt;
    private bool _disposed;

    public ProtectedReadMediaSpool(VerifiedRuntimeLayout runtime)
        : this(runtime, () => new DriveInfo(Path.GetPathRoot(runtime.Root)!).AvailableFreeSpace) { }

    internal ProtectedReadMediaSpool(VerifiedRuntimeLayout runtime, Func<long> availableBytes)
    {
        _availableBytes = availableBytes;
        var path = Path.Combine(runtime.Temp, $".full-read-{Guid.NewGuid():N}.media");
        _file = runtime.WriteGate.Execute(StorageWriteKind.Attachment, 4096, () =>
        {
            ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, path);
            if (!WindowsAcl.Inspect(runtime.Root).IsAcceptable || !WindowsAcl.InspectManagedChild(runtime.Temp).IsAcceptable)
                throw new UnauthorizedAccessException("The managed media scratch folder is unavailable.");
            return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1,
                FileOptions.Asynchronous | FileOptions.RandomAccess | FileOptions.DeleteOnClose);
        });
    }

    public async ValueTask<Func<Stream>> AppendAsync(ReadOnlyMemory<byte> encoded, CancellationToken token)
    {
        if (encoded.IsEmpty) throw new ArgumentException("The prepared visual copy is empty.", nameof(encoded));
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _appendGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // The gate authorized opening the managed handle. Recheck free space as the same scratch file
            // grows, using the bounded window used by encrypted attachment downloads.
            var offset = _end;
            var recordLength = checked(NonceBytes + TagBytes + encoded.Length);
            var end = checked(offset + recordLength);
            if (end > _checkAgainAt)
            {
                var headroom = _availableBytes() - ProtectedArtifactStore.StartupReserveBytes - ProtectedArtifactStore.WorkingReserveBytes;
                if (headroom < recordLength) throw new IOException("The managed media scratch volume is full.");
                _checkAgainAt = offset + Math.Min(headroom / 2, 16L * 1024 * 1024);
            }

            var ciphertext = new byte[recordLength];
            RandomNumberGenerator.Fill(ciphertext.AsSpan(0, NonceBytes));
            using var cipher = new AesGcm(_key, TagBytes);
            Span<byte> associatedData = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(associatedData, offset);
            cipher.Encrypt(ciphertext.AsSpan(0, NonceBytes), encoded.Span, ciphertext.AsSpan(NonceBytes + TagBytes),
                ciphertext.AsSpan(NonceBytes, TagBytes), associatedData);
            await RandomAccess.WriteAsync(_file.SafeFileHandle, ciphertext, offset, token).ConfigureAwait(false);
            _end = end;
            return CreateReader(offset, encoded.Length);
        }
        finally { _appendGate.Release(); }
    }

    private Func<Stream> CreateReader(long offset, int length) => () => Open(offset, length);

    private Stream Open(long offset, int length)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var ciphertext = new byte[NonceBytes + TagBytes + length];
        for (var read = 0; read < ciphertext.Length;)
        {
            var count = RandomAccess.Read(_file.SafeFileHandle, ciphertext.AsSpan(read), offset + read);
            if (count == 0) throw new EndOfStreamException("The prepared visual copy is incomplete.");
            read += count;
        }

        Span<byte> associatedData = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(associatedData, offset);
        using var cipher = new AesGcm(_key, TagBytes);
        var plaintext = new byte[length];
        try
        {
            cipher.Decrypt(ciphertext.AsSpan(0, NonceBytes), ciphertext.AsSpan(NonceBytes + TagBytes),
                ciphertext.AsSpan(NonceBytes, TagBytes), plaintext, associatedData);
            return new OwnedPlaintextStream(plaintext);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _file.Dispose(); _appendGate.Dispose(); }
        finally { CryptographicOperations.ZeroMemory(_key); }
    }

    private sealed class OwnedPlaintextStream : MemoryStream
    {
        private readonly byte[] _plaintext;

        internal OwnedPlaintextStream(byte[] plaintext) : base(plaintext, writable: false) => _plaintext = plaintext;

        protected override void Dispose(bool disposing)
        {
            if (disposing) CryptographicOperations.ZeroMemory(_plaintext);
            base.Dispose(disposing);
        }
    }
}
