using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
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
public sealed partial class FileLibraryService(EncryptedMessageArchive archive, AttachmentWorkspace workspace,
    ProtectedArtifactStore originals, ProtectedArtifactStore checkpoints,
    OpenedAttachmentStore? openedFiles = null) : IFileLibraryService
{
    private readonly SemaphoreSlim _actions = new(1, 1);
    private readonly SemaphoreSlim _thumbnailReads = new(4, 4);
    internal bool GrantWorkspaceSelection { get; init; } = true;
    private string Account => archive.BoundAccountId ?? throw new AttachmentReadException("account_required", "文件库尚未绑定账号。");
    public Task<FileLibrarySnapshot> ReadSnapshotAsync(CancellationToken token = default) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        var account = Account;
        var assets = archive.ReadLibraryAssets(account);
        var originalSizes = originals.ReadStoredFileLengths(token);
        var files = assets.Select(asset =>
        {
            token.ThrowIfCancellationRequested();
            return (Asset: asset, Info: Decode(asset));
        }).ToArray();
        var sources = archive.ReadLibrarySources(account,
            files.Select(file => file.Info.SourceMessageId).OfType<string>(), token);
        var rows = files.Select(file =>
        {
            token.ThrowIfCancellationRequested();
            var (asset, info) = file;
            var source = info.SourceMessageId is { } messageId ? sources.GetValueOrDefault(messageId) : null;
            var storedBytes = 0L;
            var retained = asset.BlobId is not null && originalSizes.TryGetValue(asset.BlobId, out storedBytes);
            return new FileLibraryItem(asset.Id, info.DisplayName, info.Format, info.SourceMessageId is null ? "本机选择" : "QQ 附件",
                storedBytes, asset.ParsedPayloadBytes, asset.ParsedUnits,
                retained, asset.ParsedUnits != 0 && !info.IsStatusOnly, info.HasUnreadVisuals, info.Notice, info.SourceMessageId)
            {
                SourceConversationKey = source?.ConversationKey,
                SourceConversationName = source?.ConversationName,
                FileDate = info.SourceMessageId is null ? asset.ImportedAt : source?.SentAt
            };
        }).OrderBy(item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
        var database = Path.Combine(originals.RuntimeRoot, "Data", "Database", "messages.db");
        var databaseBytes = (File.Exists(database) ? new FileInfo(database).Length : 0) +
            (File.Exists(database + "-wal") ? new FileInfo(database + "-wal").Length : 0);
        return new FileLibrarySnapshot(rows, originalSizes.Values.Sum(), assets.Sum(a => a.ParsedPayloadBytes), 0,
            databaseBytes, checkpoints.TotalStoredBytes(), originals.AvailableBytes, ProtectedArtifactStore.StartupReserveBytes,
            ProtectedArtifactStore.WorkingReserveBytes, workspace.CacheQuotaBytes)
        { OtherMediaRollingBytes = workspace.OtherMediaRollingBytes };
    }, token);

    public Task SetOtherMediaRollingBytesAsync(long bytes, CancellationToken token = default)
    {
        if (bytes is < 0 or > AttachmentWorkspace.MaximumOtherMediaRollingBytes)
            throw new AttachmentReadException("storage_quota", "其他会话的滚动保存上限须在 0–1024 GB 内。");
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            archive.SetState(AttachmentWorkspace.OtherMediaRollingStateKey, bytes.ToString(CultureInfo.InvariantCulture));
            if (workspace.OtherMediaRollingBytes != bytes) throw new IOException("Rolling limit readback failed.");
        }, token);
    }

    /// <summary>
    /// Keeps the saved QQ originals of conversations outside <paramref name="protectedScopes"/> within the rolling limit,
    /// removing the copies of the oldest messages first. A copy also used by a protected conversation is never removed
    /// or counted, nor is one the user has chosen for a question. Returns how many library entries were removed and the
    /// send time of the newest message whose copy was removed.
    /// </summary>
    internal async Task<(int Removed, DateTimeOffset? NewestRemoved)> EnforceOtherMediaRollingLimitAsync(IReadOnlySet<string> protectedScopes,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(protectedScopes);
        var account = Account;
        var limit = workspace.OtherMediaRollingBytes;
        var originalsBySource = await Task.Run(() => archive.ReadQqLibraryOriginalsByMessageTime(account), token).ConfigureAwait(false);
        if (originalsBySource.Count == 0) return (0, null);
        var originalSizes = originals.ReadStoredFileLengths(token);
        var referenceCounts = archive.ReadLibraryBlobReferenceCounts(account);
        var protectedBlobs = originalsBySource.Where(item => protectedScopes.Contains(item.ScopeKey) || workspace.IsLibrarySelected(item.AssetId))
            .Select(item => item.BlobId).ToHashSet(StringComparer.Ordinal);
        // One stored copy may back several entries (the same image forwarded); count and remove it once.
        var copies = originalsBySource.Where(item => !protectedBlobs.Contains(item.BlobId) && originalSizes.ContainsKey(item.BlobId))
            .GroupBy(item => item.BlobId, StringComparer.Ordinal)
            // A copy also used by a file the user added from this computer is never removed here, so its bytes
            // would not be freed: leave it out of both the count and the removal.
            .Where(group => referenceCounts.TryGetValue(group.Key, out var count) && count == group.Count())
            .Select(group => (Entries: group.ToArray(), Bytes: group.Max(item => item.OriginalBytes),
                Oldest: group.Min(item => item.SentAtUtc)))
            .OrderBy(copy => copy.Oldest).ToArray();
        var total = copies.Sum(copy => copy.Bytes);
        var removed = 0;
        DateTimeOffset? newestRemoved = null;
        foreach (var copy in copies)
        {
            if (total <= limit) break;
            token.ThrowIfCancellationRequested();
            foreach (var entry in copy.Entries)
            {
                // The library may have changed since it was listed; an entry already gone needs nothing.
                if (archive.ReadLibraryAsset(account, entry.AssetId)?.BlobId != copy.Entries[0].BlobId) continue;
                await DeleteManagedCopyAsync(entry.AssetId, token).ConfigureAwait(false);
                removed++;
                if (newestRemoved is null || entry.SentAtUtc > newestRemoved) newestRemoved = entry.SentAtUtc;
            }
            total -= copy.Bytes;
        }
        return (removed, newestRemoved);
    }

    public async Task<AttachmentDocumentInfo> PrepareForQuestionAsync(string id, CancellationToken token = default)
    {
        await _actions.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var asset = RequireAsset(id);
            if (asset.ParsedUnits == 0)
                return await workspace.ReparseLibraryAsync(asset, token, explicitSelection: GrantWorkspaceSelection).ConfigureAwait(false);
            var cache = archive.ReadAttachmentInfo(Account, id) ?? throw new AttachmentReadException("cache_unavailable", "文件缓存不可用。");
            if (GrantWorkspaceSelection) workspace.GrantLibrarySelection(id);
            var info = JsonSerializer.Deserialize<AttachmentDocumentInfo>(cache.Manifest) ?? throw new InvalidDataException();
            workspace.QueueLibraryOcr(info, asset);
            return info;
        }
        finally { _actions.Release(); }
    }

    public async Task<FileLibraryActionResult> ClearParsedCacheAsync(string id, CancellationToken token = default)
    {
        await _actions.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var storage = await workspace.LockStorageWritesAsync(token).ConfigureAwait(false);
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
            using var storage = await workspace.LockStorageWritesAsync(token).ConfigureAwait(false);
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
        if (bytes != long.MaxValue && (bytes is < 0 or > 64L * 1024 * 1024 * 1024)) throw new AttachmentReadException("storage_quota", "文件库限额须在 0–65536 MiB 内。");
        return Task.Run(async () =>
        {
            using var storage = await workspace.LockStorageWritesAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            archive.SetState("file-library-quota-v1", bytes == long.MaxValue ? "unlimited" : bytes.ToString(CultureInfo.InvariantCulture));
            if (workspace.CacheQuotaBytes != bytes) throw new IOException("File library quota readback failed.");
        }, token);
    }

    internal Stream OpenOriginal(string id, CancellationToken token) => OpenOriginal(id, token, out _);

    internal Stream OpenOriginal(string id, CancellationToken token, out string originalFingerprint)
    {
        var asset = RequireAsset(id);
        if (asset.BlobId is null || !originals.Contains(asset.BlobId)) throw new AttachmentReadException("original_unavailable", "原件副本不存在，请从来源重新添加。");
        originalFingerprint = asset.BlobId;
        return originals.OpenOriginal(originalFingerprint, token);
    }

    public Task<string> MaterializeForOpeningAsync(string id, CancellationToken token = default)
    {
        var account = Account;
        return Task.Run(async () =>
        {
            await _actions.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (openedFiles is null || archive.BoundAccountId != account ||
                    archive.ReadLibraryAsset(account, id) is not { BlobId: { } blobId } asset ||
                    !originals.Contains(blobId))
                    throw new AttachmentReadException("file_open_original_unavailable", "本机原件不可用。可以从来源重新保存。");

                using var original = originals.OpenOriginal(blobId, token);
                return await openedFiles.MaterializeAsync(account + "\nfile-library\n" + id,
                    Decode(asset).DisplayName, original, VerifySource, token).ConfigureAwait(false);

                void VerifySource()
                {
                    token.ThrowIfCancellationRequested();
                    if (archive.BoundAccountId != account || archive.ReadLibraryAsset(account, id)?.BlobId != blobId)
                        throw new AttachmentReadException("file_open_source_changed", "文件来源已改变，请刷新文件库。");
                }
            }
            finally { _actions.Release(); }
        }, token);
    }

    /// <summary>Read a display-only preview from the retained encrypted copy; never grants model access.</summary>
    public Task<BitmapSource?> ReadThumbnailAsync(string id, CancellationToken token = default)
    {
        string? account;
        try { account = archive.BoundAccountId; }
        catch { return Task.FromResult<BitmapSource?>(null); }
        if (account is null) return Task.FromResult<BitmapSource?>(null);
        return Task.Run(async () =>
        {
            var acquired = false;
            try
            {
                await _thumbnailReads.WaitAsync(token).ConfigureAwait(false);
                acquired = true;
                token.ThrowIfCancellationRequested();
                if (archive.BoundAccountId != account) return null;
                var asset = archive.ReadLibraryAsset(account, id);
                if (asset?.BlobId is null || !originals.Contains(asset.BlobId)) return null;
                var info = Decode(asset);
                if (!FileLibraryThumbnailReader.Supports(info.Format)) return null;
                using var original = originals.OpenOriginal(asset.BlobId, token);
                var image = await FileLibraryThumbnailReader.ReadAsync(original, info.Format, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                // A queued preview must not survive an account switch or a concurrently replaced entry.
                return archive.BoundAccountId == account && archive.ReadLibraryAsset(account, id) == asset ? image : null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { return null; } // Missing, corrupt, oversized or unsupported previews use the file-type placeholder.
            finally { if (acquired) _thumbnailReads.Release(); }
        }, token);
    }

    public Task<IReadOnlyList<QqAiAssistant.App.Services.Harness.HarnessImageAsset>> PrepareImageAssetsAsync(
        IReadOnlyList<string> explicitlySelectedIds, CancellationToken token = default) =>
        PrepareImageAssetsAsync(workspace, explicitlySelectedIds, token);

    internal async Task<IReadOnlyList<QqAiAssistant.App.Services.Harness.HarnessImageAsset>> PrepareImageAssetsAsync(
        AttachmentWorkspace authorizedWorkspace, IReadOnlyList<string> explicitlySelectedIds, CancellationToken token, bool readGif = true)
    {
        if (explicitlySelectedIds.Count > AttachmentWorkspace.MaximumSelected ||
            explicitlySelectedIds.Distinct(StringComparer.Ordinal).Count() != explicitlySelectedIds.Count)
            throw new AttachmentReadException("selection_limit", "图片选择超出上限。");
        var selected = new List<QqAiAssistant.App.Services.Harness.HarnessImageAsset>();
        try
        {
            foreach (var id in explicitlySelectedIds)
            {
                token.ThrowIfCancellationRequested();
                var info = authorizedWorkspace.RequireInfo(id);
                if (!AttachmentWorkspace.IsImageFormat(info.Format)) continue;
                using var raw = OpenOriginal(id, token);
                if (!readGif && (AttachmentReadBudget.IsGif(info.Format) || AttachmentImageReader.IsGifOriginal(raw)))
                    throw new AttachmentReadException("gif_ignored", "按当前设置跳过了 GIF 图片。");
                var image = await AttachmentImageReader.PrepareAsync(info, raw, token).ConfigureAwait(false);
                selected.Add(image);
                _ = authorizedWorkspace.RequireInfo(id);
            }
            token.ThrowIfCancellationRequested();
            return selected.AsReadOnly();
        }
        catch { foreach (var image in selected) image.Dispose(); throw; }
    }
    private ArchiveLibraryAsset RequireAsset(string id) => archive.ReadLibraryAsset(Account, id) ??
        throw new AttachmentReadException("attachment_unavailable", "文件库中找不到这份文件。");
    private static AttachmentDocumentInfo Decode(ArchiveLibraryAsset row)
    {
        var info = JsonSerializer.Deserialize<AttachmentDocumentInfo>(row.Manifest) ?? throw new InvalidDataException();
        if (info.Id != row.Id || string.IsNullOrWhiteSpace(info.DisplayName)) throw new InvalidDataException();
        return info;
    }
}
