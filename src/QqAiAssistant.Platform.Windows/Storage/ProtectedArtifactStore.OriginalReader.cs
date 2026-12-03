using System.Security.Cryptography;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed partial class ProtectedArtifactStore
{
    public Stream OpenOriginal(string id, CancellationToken token = default)
    {
        if (_area != "originals") throw new InvalidOperationException("Only attachment originals support seekable reads.");
        var path = GetPath(id);
        _gate.Wait(token);
        try
        {
            Check(path);
            var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, ChunkSize, FileOptions.RandomAccess);
            try
            {
                using var header = new BinaryReader(input, System.Text.Encoding.UTF8, leaveOpen: true);
                if (!header.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic))
                    throw new InvalidDataException("Invalid artifact header.");
                var keyLength = header.ReadInt32();
                if (keyLength is < 32 or > 4096) throw new InvalidDataException("Invalid artifact key.");
                var wrapped = header.ReadBytes(keyLength);
                try
                {
                    if (wrapped.Length != keyLength) throw new EndOfStreamException();
                    var length = header.ReadInt64();
                    if (length < 1 || checked(input.Position + length + ((length - 1) / ChunkSize + 1) * 32) != input.Length)
                        throw new InvalidDataException("Invalid artifact content length.");
                    var key = WindowsProtectedSecret.Unprotect(wrapped);
                    try
                    {
                        if (key.Length != 32) throw new InvalidDataException("Invalid artifact key length.");
                        return new OriginalReadStream(input, length, new AesGcm(key, 16), part => Associated(id, part, length), token);
                    }
                    finally { CryptographicOperations.ZeroMemory(key); }
                }
                finally { CryptographicOperations.ZeroMemory(wrapped); }
            }
            catch { input.Dispose(); throw; }
        }
        finally { _gate.Release(); }
    }

    private sealed class OriginalReadStream(FileStream input, long length, AesGcm cipher,
        Func<long, byte[]> associated, CancellationToken token) : Stream
    {
        private readonly long _dataStart = input.Position;
        private readonly byte[] _chunk = new byte[ChunkSize];
        private readonly byte[] _ciphertext = new byte[ChunkSize];
        private long _loadedPart = -1;
        private long _position;
        private bool _disposed;

        internal string? SnapshotContentHash { get; init; }

        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => Seek(value, SeekOrigin.Begin); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            var remaining = (int)Math.Clamp(length - _position, 0, buffer.Length);
            var total = remaining;
            while (remaining > 0)
            {
                var part = _position / ChunkSize;
                if (_loadedPart != part) Load(part);
                var offset = (int)(_position % ChunkSize);
                var count = Math.Min(remaining, ChunkSize - offset);
                _chunk.AsSpan(offset, count).CopyTo(buffer);
                buffer = buffer[count..];
                _position += count;
                remaining -= count;
            }
            return total;
        }

        private void Load(long part)
        {
            token.ThrowIfCancellationRequested();
            _loadedPart = -1;
            input.Position = checked(_dataStart + part * (ChunkSize + 32));
            Span<byte> header = stackalloc byte[16];
            input.ReadExactly(header);
            var count = (int)Math.Min(ChunkSize, length - part * ChunkSize);
            if (BitConverter.ToInt32(header) != count) throw new InvalidDataException("Invalid artifact chunk.");
            input.ReadExactly(_ciphertext.AsSpan(0, count));
            Span<byte> tag = stackalloc byte[16];
            input.ReadExactly(tag);
            cipher.Decrypt(header[4..], _ciphertext.AsSpan(0, count), tag, _chunk.AsSpan(0, count), associated(part));
            _loadedPart = part;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var position = checked(offset + (origin switch
            {
                SeekOrigin.Begin => 0, SeekOrigin.Current => _position, SeekOrigin.End => length,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            }));
            if (position < 0) throw new IOException("Cannot seek before the original.");
            return _position = position;
        }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                CryptographicOperations.ZeroMemory(_chunk);
                cipher.Dispose();
                input.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
