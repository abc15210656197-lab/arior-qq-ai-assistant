using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.Core.Storage;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed partial class ProtectedArtifactStore
{
    /// <summary>Spools a non-seekable download to an encrypted, delete-on-close D: file.</summary>
    public Task<Stream> SnapshotAsync(Stream source, CancellationToken token = default) =>
        SnapshotAsync(source, token, computeContentHash: false);

    public Task<Stream> SnapshotAsync(Stream source, CancellationToken token, bool computeContentHash)
    {
        if (!source.CanRead) throw new ArgumentException("Invalid attachment source.", nameof(source));
        return SnapshotFromChunksAsync(async (write, cancellation) =>
        {
            var plain = new byte[ChunkSize];
            try
            {
                while (true)
                {
                    var count = await source.ReadAtLeastAsync(plain, plain.Length, false, cancellation).ConfigureAwait(false);
                    if (count == 0) break;
                    await write(plain.AsMemory(0, count), cancellation).ConfigureAwait(false);
                    if (count != ChunkSize) break;
                }
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }, token, computeContentHash);
    }

    /// <summary>Returns the SHA-256 accumulated from accepted bytes when creating a hashed snapshot.</summary>
    public static string? GetSnapshotContentHash(Stream snapshot) => (snapshot as OriginalReadStream)?.SnapshotContentHash;

    /// <summary>Receives verified 64 KiB chunks in order, with only the final chunk allowed to be shorter.</summary>
    public Task<Stream> SnapshotFromChunksAsync(
        Func<Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>, CancellationToken, Task> receive,
        CancellationToken token = default) => SnapshotFromChunksAsync(receive, token, computeContentHash: false);

    public async Task<Stream> SnapshotFromChunksAsync(
        Func<Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>, CancellationToken, Task> receive,
        CancellationToken token, bool computeContentHash)
    {
        if (_area != "originals") throw new InvalidOperationException("Invalid attachment area.");
        var key = RandomNumberGenerator.GetBytes(32);
        AesGcm? cipher = null;
        FileStream? file = null;
        using var hash = computeContentHash ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        try
        {
            cipher = new AesGcm(key, 16);
            var activeCipher = cipher;
            var identity = Guid.NewGuid().ToString("N");
            var path = Path.Combine(_directory, "." + identity + ".download");
            await _runtime.WriteGate.ExecuteAsync(StorageWriteKind.Attachment, 128 * 1024, cancellation =>
            {
                cancellation.ThrowIfCancellationRequested();
                ManagedPathGuard.CreateDirectory(_runtime.Layout, _directory);
                Check(path);
                file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, ChunkSize,
                    FileOptions.Asynchronous | FileOptions.RandomAccess | FileOptions.DeleteOnClose);
                return ValueTask.FromResult(true);
            }, token).ConfigureAwait(false);

            var output = file!;
            byte[] Aad(long part) => Encoding.ASCII.GetBytes(FormattableString.Invariant($"snapshot:{identity}:{part}"));
            var record = new byte[ChunkSize + 32];
            long length = 0;
            long checkAgain = 0;
            await receive(async (chunk, cancellation) =>
            {
                var count = chunk.Length;
                if (count is < 1 or > ChunkSize || length % ChunkSize != 0)
                    throw new InvalidDataException("Invalid attachment chunk sequence.");
                if (length >= checkAgain)
                {
                    var headroom = AvailableBytes - StartupReserveBytes - WorkingReserveBytes;
                    if (headroom < count + 32) throw new IOException("Attachment scratch disk is full.");
                    checkAgain = checked(length + Math.Min(headroom / 2, 16L * 1024 * 1024));
                }
                BitConverter.TryWriteBytes(record.AsSpan(0, 4), count);
                RandomNumberGenerator.Fill(record.AsSpan(4, 12));
                activeCipher.Encrypt(record.AsSpan(4, 12), chunk.Span, record.AsSpan(16, count),
                    record.AsSpan(16 + count, 16), Aad(length / ChunkSize));
                hash?.AppendData(chunk.Span);
                await output.WriteAsync(record.AsMemory(0, count + 32), cancellation).ConfigureAwait(false);
                length = checked(length + count);
            }, token).ConfigureAwait(false);
            await output.FlushAsync(token).ConfigureAwait(false);
            output.Position = 0;
            var snapshot = new OriginalReadStream(output, length, activeCipher, Aad, token)
            { SnapshotContentHash = hash is null ? null : Convert.ToHexString(hash.GetHashAndReset()) };
            file = null;
            cipher = null;
            return snapshot;
        }
        finally
        {
            file?.Dispose();
            cipher?.Dispose();
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
