using System.Globalization;
using System.IO;
using System.Text.Json;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.Attachments;

/// <summary>A confirmed file removal completed before its database cleanup could finish.</summary>
internal sealed class FileLibraryPartialCleanupException(long removedFileBytes, bool cancelled) : Exception(
    "助手保存的文件副本已移除；文件库记录尚未完成清理，已停止后续操作。请刷新后重新预览剩余内容。")
{
    public long RemovedFileBytes { get; } = removedFileBytes;
    public bool Cancelled { get; } = cancelled;
}

/// <summary>Only assistant-owned copies and caches. Never deletes a user's source path.</summary>
public sealed class FileLibraryService(EncryptedMessageArchive archive, AttachmentWorkspace workspace,
    ProtectedArtifactStore originals, ProtectedArtifactStore checkpoints) : IFileLibraryService
{
    private readonly SemaphoreSlim _actions = new(1, 1);
    private string Account => archive.BoundAccountId ?? throw new AttachmentReadException("account_required", "文件库尚未绑定账号。");
    public Task<FileLibrarySnapshot> ReadSnapshotAsync(CancellationToken token = default) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        var assets = archive.ReadLibraryAssets(Account);
        var rows = assets.Select(asset =>
        {
            token.ThrowIfCancellationRequested();
            var info = Decode(asset);
            var retained = asset.BlobId is not null && originals.Contains(asset.BlobId);
            return new FileLibraryItem(asset.Id, info.DisplayName, info.Format, info.SourceMessageId is null ? "本机选择" : "QQ 附件",
                retained ? originals.StoredBytes(asset.BlobId!) : 0, asset.ParsedPayloadBytes, asset.ParsedUnits,
                retained, asset.ParsedUnits != 0 && !info.IsStatusOnly, info.HasUnreadVisuals, info.Notice, info.SourceMessageId);
        }).OrderBy(item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
        var database = Path.Combine(originals.RuntimeRoot, "Data", "Database", "messages.db");
        var databaseBytes = (File.Exists(database) ? new FileInfo(database).Length : 0) +
            (File.Exists(database + "-wal") ? new FileInfo(database + "-wal").Length : 0);
        return new FileLibrarySnapshot(rows, originals.TotalStoredBytes(), assets.Sum(a => a.ParsedPayloadBytes), 0,
            databaseBytes, checkpoints.TotalStoredBytes(), originals.AvailableBytes, ProtectedArtifactStore.StartupReserveBytes,
            ProtectedArtifactStore.WorkingReserveBytes, workspace.CacheQuotaBytes);
    }, token);

    public async Task<AttachmentDocumentInfo> PrepareForQuestionAsync(string id, CancellationToken token = default)
    {
        await _actions.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var asset = RequireAsset(id);
            if (asset.ParsedUnits == 0) return await workspace.ReparseLibraryAsync(asset, token).ConfigureAwait(false);
            var cache = archive.ReadAttachmentInfo(Account, id) ?? throw new AttachmentReadException("cache_unavailable", "文件缓存不可用。");
            workspace.GrantLibrarySelection(id);
            return JsonSerializer.Deserialize<AttachmentDocumentInfo>(cache.Manifest) ?? throw new InvalidDataException();
        }
        finally { _actions.Release(); }
    }

    public async Task<FileLibraryActionResult> ClearParsedCacheAsync(string id, CancellationToken token = default)
    {
        await _actions.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var asset = RequireAsset(id);
            if (asset.BlobId is null || !originals.Contains(asset.BlobId))
                throw new AttachmentReadException("original_unavailable", "未保留原件，不能把唯一解析副本当作可重建缓存清除；如确需移除，请使用删除助手副本。");
            token.ThrowIfCancellationRequested();
            var reusable = archive.ClearAttachmentTextCache(Account, id);
            workspace.RevokeLibrarySelection(id);
            return new("解析缓存已清除，原件保留；数据库页可复用，数据库文件未缩小。", ReusableDatabaseBytes: reusable);
        }
        finally { _actions.Release(); }
    }

    public async Task<FileLibraryActionResult> DeleteManagedCopyAsync(string id, CancellationToken token = default)
    {
        await _actions.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var asset = RequireAsset(id);
            token.ThrowIfCancellationRequested();
            long removed = 0;
            if (asset.BlobId is not null && archive.CountLibraryBlobReferences(Account, asset.BlobId) <= 1)
                removed = await originals.DeleteAsync(asset.BlobId, token).ConfigureAwait(false);
            var reusable = archive.ClearAttachmentTextCache(Account, id, removeLibraryEntry: true);
            workspace.RevokeLibrarySelection(id);
            return new("助手保存的副本和解析缓存已移除；用户原始来源文件未操作。数据库页可复用，物理可用空间以刷新数值为准。", removed, reusable);
        }
        finally { _actions.Release(); }
    }

    internal StorageMaintenanceLease AcquireStorageMaintenance()
    {
        if (!_actions.Wait(0)) throw new ArchiveStoragePlanException("文件库正在使用，请结束后再清理。", "busy");
        try
        {
            return new StorageMaintenanceLease(this, _actions, workspace.AcquireStorageMaintenance());
        }
        catch { _actions.Release(); throw; }
    }

    internal sealed class StorageMaintenanceLease(FileLibraryService owner, SemaphoreSlim gate, IDisposable importLease) : IDisposable
    {
        private bool _disposed;
        internal bool IsActiveFor(FileLibraryService candidate) => !_disposed && ReferenceEquals(owner, candidate);
        public void Dispose() { if (_disposed) return; _disposed = true; importLease.Dispose(); gate.Release(); }
    }

    internal async Task<FileLibraryActionResult> ApplyStorageCleanupAsync(StorageMaintenanceLease lease, ArchiveLibraryAsset expected,
        bool deleteManagedCopy, ProtectedArtifactMetadata? originalStamp, CancellationToken token)
    {
        if (!lease.IsActiveFor(this)) throw new ArchiveStoragePlanException("清理操作已结束，请重新预览。");
        {
            var asset = RequireAsset(expected.Id);
            if (asset != expected || (asset.BlobId is not null && originals.ReadCleanupMetadata(asset.BlobId) != originalStamp))
                throw new ArchiveStoragePlanException("文件库自预览后已改变，请重新预览；未清理这个项目。");
            if (!deleteManagedCopy && originalStamp is null)
                throw new ArchiveStoragePlanException("未保留原件，不能清除唯一解析副本。");
            token.ThrowIfCancellationRequested();
            long removed = 0;
            if (deleteManagedCopy && asset.BlobId is not null && originalStamp is not null &&
                archive.CountLibraryBlobReferences(Account, asset.BlobId) <= 1)
                removed = await originals.DeleteUnchangedAsync(originalStamp, token).ConfigureAwait(false);
            long reusable;
            try
            {
                token.ThrowIfCancellationRequested();
                reusable = archive.ClearAttachmentTextCache(Account, asset.Id, removeLibraryEntry: deleteManagedCopy);
            }
            catch (Exception error) when (removed > 0)
            {
                workspace.RevokeLibrarySelection(asset.Id);
                // There is no cross-filesystem/database transaction. Retain the exact completed
                // file progress without forwarding exception text, source links, or account data.
                throw new FileLibraryPartialCleanupException(removed,
                    token.IsCancellationRequested || error is OperationCanceledException);
            }
            workspace.RevokeLibrarySelection(asset.Id);
            return new("所选助手副本已清理。", removed, reusable);
        }
    }

    public Task SetCacheQuotaAsync(long bytes, CancellationToken token = default)
    {
        if (bytes is < 0 or > 64L * 1024 * 1024 * 1024) throw new AttachmentReadException("storage_quota", "文件库限额须在 0–65536 MiB 内。");
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            archive.SetState("file-library-quota-v1", bytes.ToString(CultureInfo.InvariantCulture));
            if (workspace.CacheQuotaBytes != bytes) throw new IOException("File library quota readback failed.");
        }, token);
    }

    internal async Task<byte[]> ReadOriginalAsync(string id, CancellationToken token)
    {
        var asset = RequireAsset(id);
        if (asset.BlobId is null || !originals.Contains(asset.BlobId)) throw new AttachmentReadException("original_unavailable", "原件副本不存在，请从来源重新添加。");
        return await originals.ReadAsync(asset.BlobId, token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<QqAiAssistant.App.Services.Harness.HarnessImageAsset>> PrepareImageAssetsAsync(
        IReadOnlyList<string> explicitlySelectedIds, CancellationToken token = default)
    {
        if (explicitlySelectedIds.Count > AttachmentWorkspace.MaximumSelected ||
            explicitlySelectedIds.Distinct(StringComparer.Ordinal).Count() != explicitlySelectedIds.Count)
            throw new AttachmentReadException("selection_limit", "图片选择超出上限。");
        var selected = new List<QqAiAssistant.App.Services.Harness.HarnessImageAsset>();
        try
        {
            long total = 0;
            foreach (var id in explicitlySelectedIds)
            {
                token.ThrowIfCancellationRequested();
                var info = workspace.RequireInfo(id);
                if (!AttachmentWorkspace.IsImageFormat(info.Format)) continue;
                var raw = await ReadOriginalAsync(id, token).ConfigureAwait(false);
                try
                {
                    var image = await AttachmentImageReader.PrepareAsync(info, raw, token).ConfigureAwait(false);
                    selected.Add(image);
                    total += image.EncodedBytes.Length;
                    if (total > 5 * 1024 * 1024) throw new AttachmentReadException("image_size", "所选图片总量过大，请分批提问；没有发送给模型。");
                }
                finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(raw); }
                _ = workspace.RequireInfo(id);
            }
            token.ThrowIfCancellationRequested();
            return selected.AsReadOnly();
        }
        catch { foreach (var image in selected) image.Dispose(); throw; }
    }
    private ArchiveLibraryAsset RequireAsset(string id) => archive.ReadLibraryAssets(Account).SingleOrDefault(item => item.Id == id) ??
        throw new AttachmentReadException("attachment_unavailable", "文件库中找不到这份文件。");
    private static AttachmentDocumentInfo Decode(ArchiveLibraryAsset row)
    {
        var info = JsonSerializer.Deserialize<AttachmentDocumentInfo>(row.Manifest) ?? throw new InvalidDataException();
        if (info.Id != row.Id || string.IsNullOrWhiteSpace(info.DisplayName)) throw new InvalidDataException();
        return info;
    }
}
