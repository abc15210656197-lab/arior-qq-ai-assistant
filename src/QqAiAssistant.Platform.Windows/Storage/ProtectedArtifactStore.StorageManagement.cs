namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record ProtectedArtifactMetadata(string Id, long Bytes, DateTimeOffset WrittenUtc, DateTimeOffset CreatedUtc);
public sealed partial class ProtectedArtifactStore
{
    public ProtectedArtifactMetadata? ReadCleanupMetadata(string id)
    {
        var path = GetPath(id);
        lock (_state.InventoryLock)
        {
            Check(path);
            var length = TryGetFileLength(path);
            ObserveStoredLengthLocked(id, length);
            if (length is null) return null;
            var info = new FileInfo(path);
            return new(id.ToUpperInvariant(), length.Value, new DateTimeOffset(info.LastWriteTimeUtc), new DateTimeOffset(info.CreationTimeUtc));
        }
    }

    /// <summary>Never removes a checkpoint that was replaced after the user previewed it.</summary>
    public async Task<long> DeleteUnchangedAsync(ProtectedArtifactMetadata expected, CancellationToken token = default)
    {
        var path = GetPath(expected.Id);
        await _state.Writes.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (_state.InventoryLock)
            {
                token.ThrowIfCancellationRequested();
                if (ReadCleanupMetadata(expected.Id) != expected)
                    throw new ArchiveStoragePlanException("缓存自预览后已改变，请重新预览；未删除这个文件。");
                lock (_state.PathLock) File.Delete(path);
                SetStoredLengthLocked(expected.Id, null);
                return expected.Bytes;
            }
        }
        finally { _state.Writes.Release(); }
    }
}
