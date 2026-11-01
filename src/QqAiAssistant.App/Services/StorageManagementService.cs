using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services;

/// <summary>Preview-first manual maintenance. No timer or startup task invokes deletion.</summary>
public sealed class StorageManagementService(EncryptedMessageArchive archive, VerifiedRuntimeLayout runtime,
    FileLibraryService library, ProtectedArtifactStore originals, ProtectedArtifactStore checkpoints,
    Action? dataChanged = null, Func<IDisposable>? acquireMaintenance = null) : IStorageManagementService
{
    private readonly SemaphoreSlim _actions = new(1, 1);
    private readonly ManagedStorageInventory _inventory = new(runtime);
    private PlanLease? _preview;
    private string Account => archive.BoundAccountId ?? throw new StorageManagementException("account_required", "请先连接并确认本机归档的 QQ 账号。");
    private const StorageCleanupContent AllContent = StorageCleanupContent.Messages | StorageCleanupContent.QuestionHistory |
        StorageCleanupContent.ParsedCache | StorageCleanupContent.ManagedFiles | StorageCleanupContent.HarnessCache | StorageCleanupContent.Logs;

    public Task<StorageSnapshot> ReadSnapshotAsync(CancellationToken token = default) => Task.Run(() =>
    {
        var metadata = archive.ReadStorageMetadata(Account, token);
        var physical = _inventory.ReadCategories(token).Select(item => new StorageUsageCategory(item.Id, item.Name,
            item.Bytes, item.Files, item.CanClean, item.Complete)).ToArray();
        var logical = new StorageUsageCategory[]
        {
            new("messages", "消息正文与检索文本（数据库内）", metadata.MessageBytes, metadata.Conversations.Sum(item => item.Messages), true, metadata.LogicalBytesComplete),
            new("observations", "消息来源记录（数据库内）", metadata.ObservationBytes, IsComplete: metadata.LogicalBytesComplete),
            new("chat", "AI 问答历史（数据库内）", metadata.ChatBytes, metadata.ChatTurns, true),
            new("parsed", "文件解析内容（数据库内）", metadata.ParsedBytes, metadata.ParsedUnits, true, metadata.LogicalBytesComplete)
        };
        var notices = new List<string>
        {
            "磁盘占用按本机文件大小统计；数据库内各类内容与可复用页单独列出，不重复相加。",
            "清除数据库内容后页可复用，数据库文件不会立即缩小；此处不在运行中压缩数据库。",
            "只手动清理助手管理的副本；程序、工具、设置和备份仅统计。",
            "图片的即时预览只在内存中显示，不计入原件副本占用；用于提问或从本机导入并保留原件后，才会增加这类磁盘占用。"
        };
        if (!metadata.LogicalBytesComplete) notices.Add("消息、来源记录和解析内容的细分大小待统计；数据库总占用已按实际文件大小统计。");
        if (physical.Any(item => !item.IsComplete)) notices.Add("部分目录尚未统计完成或暂不可读取；只显示已核实部分，待统计不代表零占用。");
        return new StorageSnapshot(DateTimeOffset.UtcNow, _inventory.AvailableBytes, Array.AsReadOnly(physical), Array.AsReadOnly(logical),
            Array.AsReadOnly(metadata.Conversations.Select(item => new StorageConversation(item.ScopeKey, item.Name, item.Messages,
                item.OldestUtc, item.NewestUtc, item.ClearedBeforeUtc)).ToArray()), metadata.FreePageBytes, notices.AsReadOnly(), metadata.LogicalBytesComplete);
    }, token);

    public async Task<StorageCleanupPlan> PreviewCleanupAsync(StorageCleanupSelection selection, CancellationToken token = default)
    {
        await _actions.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _preview = null;
            return await Task.Run(() => PreviewCore(selection, token), token).ConfigureAwait(false);
        }
        catch (ArchiveStoragePlanException ex) { throw new StorageManagementException(ex.Code, ex.Message); }
        finally { _actions.Release(); }
    }

    private StorageCleanupPlan PreviewCore(StorageCleanupSelection requested, CancellationToken token)
    {
        if (requested.CutoffUtc == default || requested.CutoffUtc > DateTimeOffset.UtcNow || requested.Content == StorageCleanupContent.None ||
            (requested.Content & ~AllContent) != 0 || requested.ConversationIds.Count > 5000 || requested.ProtectedAssetIds?.Count > 100)
            throw new StorageManagementException("invalid_selection", "请选择有效的日期、会话和清理类型。");
        var account = Account;
        var selection = requested with
        {
            ConversationIds = Array.AsReadOnly(requested.ConversationIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()),
            ProtectedAssetIds = Array.AsReadOnly((requested.ProtectedAssetIds ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray())
        };
        var availableGroups = archive.GetConversationDescriptors().Select(item => item.Identity.ScopeKey).ToHashSet(StringComparer.Ordinal);
        if (selection.ConversationIds.Any(id => !availableGroups.Contains(id)))
            throw new StorageManagementException("conversation_changed", "所选会话已改变，请刷新后重新选择。");
        var groups = selection.ConversationIds.Count == 0 ? availableGroups.Order(StringComparer.Ordinal).ToArray() : selection.ConversationIds.ToArray();
        var selectedGroups = groups.ToHashSet(StringComparer.Ordinal);
        var protectedAssets = selection.ProtectedAssetIds!.ToHashSet(StringComparer.Ordinal);
        var notices = new List<string>
        {
            selection.ConversationIds.Count == 0 ? "QQ 消息范围：全部会话。" : $"QQ 消息范围：所选 {groups.Length} 个会话。",
            "日期之前为严格小于所选时间；QQ 附件按源消息时间，本机添加文件与引擎缓存按缓存写入时间。未知日期跳过。",
            "问答历史按整段对话最后更新时间；本机文件、问答历史、引擎缓存和日志按本账号/本机范围，不按 QQ 会话筛选。"
        };
        var fileCandidates = new List<FileCandidate>();
        var skippedUnique = 0; var unknownDate = 0; var selectedProtected = 0;
        if ((selection.Content & (StorageCleanupContent.ParsedCache | StorageCleanupContent.ManagedFiles)) != 0)
            foreach (var asset in archive.ReadLibraryAssets(account))
            {
                token.ThrowIfCancellationRequested();
                if (protectedAssets.Contains(asset.Id)) { selectedProtected++; continue; }
                var info = JsonSerializer.Deserialize<AttachmentDocumentInfo>(asset.Manifest);
                if (info is null || info.Id != asset.Id) { unknownDate++; continue; }
                var stamp = asset.BlobId is null ? null : originals.ReadCleanupMetadata(asset.BlobId);
                DateTimeOffset? date;
                if (info.SourceMessageId is not null)
                {
                    var source = archive.ReadStorageMessageLocation(account, info.SourceMessageId);
                    if (source is null) { unknownDate++; continue; }
                    if (!selectedGroups.Contains(source.ScopeKey)) continue;
                    date = source.SentUtc;
                }
                else date = stamp?.WrittenUtc;
                if (date is null || date == default) { unknownDate++; continue; }
                if (date >= selection.CutoffUtc) continue;
                var remove = selection.Content.HasFlag(StorageCleanupContent.ManagedFiles);
                if (!remove && stamp is null) { skippedUnique++; continue; }
                if (!remove && asset.ParsedUnits == 0) continue;
                fileCandidates.Add(new(asset, remove, stamp));
            }
        if (skippedUnique > 0) notices.Add($"已保护 {skippedUnique} 份没有保留原件的唯一解析副本。");
        if (unknownDate > 0) notices.Add($"{unknownDate} 个文件无法核实日期，已跳过。");
        if (selectedProtected > 0) notices.Add($"当前问题选中的 {selectedProtected} 个附件已保护。");
        var checkpointFiles = selection.Content.HasFlag(StorageCleanupContent.HarnessCache)
            ? _inventory.ReadCheckpointIds(token).Select(checkpoints.ReadCleanupMetadata).Where(item => item is not null && item.WrittenUtc < selection.CutoffUtc).Cast<ProtectedArtifactMetadata>().ToArray() : [];
        var logs = selection.Content.HasFlag(StorageCleanupContent.Logs) ? _inventory.ReadOldLogs(selection.CutoffUtc).ToArray() : [];
        var database = archive.PreviewStorageDeletion(account, groups, selection.CutoffUtc,
            selection.Content.HasFlag(StorageCleanupContent.Messages), selection.Content.HasFlag(StorageCleanupContent.QuestionHistory),
            selection.ProtectedChatSessionId, token);
        if (database.ProtectedMessages > 0) notices.Add($"已保护 {database.ProtectedMessages} 条仍被文件库引用的消息；清除文件后可重新预览这些消息。");
        if (selection.Content.HasFlag(StorageCleanupContent.Messages)) notices.Add("主动清理的消息时段会保留本机排除标记；重启与自动补查不会重新拉回。可明确重新允许补查。");
        if (selection.ProtectedChatSessionId is not null && selection.Content.HasFlag(StorageCleanupContent.QuestionHistory)) notices.Add("当前打开的 AI 对话已保护。");
        if (checkpointFiles.Length > 0) notices.Add("引擎续接缓存清除后，旧任务可能无法从原断点继续；原消息、原文件和已保存回答仍保留。");
        var physical = checkpointFiles.Sum(item => item.Bytes) + logs.Sum(item => item.Bytes);
        var assetsByBlob = fileCandidates.Where(item => item.RemoveOriginal && item.Asset.BlobId is not null).GroupBy(item => item.Asset.BlobId!, StringComparer.Ordinal);
        foreach (var blob in assetsByBlob)
            if (archive.CountLibraryBlobReferences(account, blob.Key) == blob.Count()) physical += blob.First().Original?.Bytes ?? 0;
        var plan = new StorageCleanupPlan(Guid.NewGuid().ToString("N"), account, selection, database.Messages, database.ProtectedMessages,
            database.ChatTurns, fileCandidates.Count + checkpointFiles.Length + logs.Length,
            database.LogicalBytes + fileCandidates.Sum(item => item.Asset.ParsedPayloadBytes), physical, notices.AsReadOnly());
        _preview = new(plan, database, fileCandidates.ToArray(), checkpointFiles, logs, DateTimeOffset.UtcNow);
        return plan;
    }

    public async Task<StorageCleanupResult> ExecuteCleanupAsync(string confirmedPlanId, CancellationToken token = default)
    {
        await _actions.WaitAsync(token).ConfigureAwait(false);
        long messages = 0, turns = 0, files = 0, removed = 0, reusable = 0;
        var changed = false;
        try
        {
            var lease = _preview;
            _preview = null; // A confirmation is single-use, including cancellation or a stale preview.
            if (lease is null || lease.Plan.Id != confirmedPlanId || lease.Plan.AccountId != Account ||
                DateTimeOffset.UtcNow - lease.CreatedUtc > TimeSpan.FromMinutes(10))
                throw new StorageManagementException("preview_expired", "清理预览已失效，请重新预览并确认。");
            try
            {
                using var liveLease = acquireMaintenance?.Invoke();
                using var libraryLease = library.AcquireStorageMaintenance();
                await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested(); archive.ValidateStorageDeletion(lease.Database, token);
                    var assets = archive.ReadLibraryAssets(Account).ToDictionary(item => item.Id, StringComparer.Ordinal);
                    foreach (var item in lease.Files)
                        if (!assets.TryGetValue(item.Asset.Id, out var current) || current != item.Asset ||
                            (item.Asset.BlobId is not null && originals.ReadCleanupMetadata(item.Asset.BlobId) != item.Original))
                            throw new ArchiveStoragePlanException("文件库自预览后已改变，请重新预览；本次未清理。");
                    foreach (var item in lease.Checkpoints)
                        if (checkpoints.ReadCleanupMetadata(item.Id) != item) throw new ArchiveStoragePlanException("引擎缓存已改变，请重新预览；本次未清理。");
                    foreach (var log in lease.Logs) _inventory.ValidateLog(log);
                    // File-only cleanup must remain usable without a database write, including
                    // when the disk's write safety gate has paused optional storage.
                    var deleted = (lease.Plan.Selection.Content & (StorageCleanupContent.Messages | StorageCleanupContent.QuestionHistory)) != 0
                        ? archive.ExecuteStorageDeletion(lease.Database, token) : new ArchiveStorageDeleteResult(0, 0, 0);
                    messages = deleted.Messages; turns = deleted.ChatTurns; reusable = deleted.LogicalBytes;
                    changed = lease.Plan.Selection.Content.HasFlag(StorageCleanupContent.Messages) || messages + turns > 0;
                }, token).ConfigureAwait(false);
                foreach (var item in lease.Files)
                {
                    token.ThrowIfCancellationRequested();
                    var result = await library.ApplyStorageCleanupAsync(libraryLease, item.Asset, item.RemoveOriginal, item.Original, token).ConfigureAwait(false);
                    files++; removed += result.RemovedFileBytes; reusable += result.ReusableDatabaseBytes; changed = true;
                }
                foreach (var item in lease.Checkpoints)
                { token.ThrowIfCancellationRequested(); removed += await checkpoints.DeleteUnchangedAsync(item, token).ConfigureAwait(false); files++; changed = true; }
                foreach (var log in lease.Logs)
                { token.ThrowIfCancellationRequested(); removed += _inventory.DeleteUnchangedLog(log, token); files++; changed = true; }
                return new(messages, turns, files, removed, reusable, false,
                    "所选内容已清理。已删除文件大小与数据库内移除内容分别统计；数据库文件未压缩，可用空间以刷新后为准。");
            }
            catch (FileLibraryPartialCleanupException progress)
            {
                files++; removed += progress.RemovedFileBytes; changed = true;
                return new(messages, turns, files, removed, reusable, token.IsCancellationRequested || progress.Cancelled,
                    progress.Message, IsPartial: true);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new(messages, turns, files, removed, reusable, true,
                    "已停止后续清理；已完成的项目保留结果，尚未开始的项目未清理。数据库文件未压缩。");
            }
            catch (ArchiveStoragePlanException ex) when (changed)
            {
                return new(messages, turns, files, removed, reusable, false,
                    "已完成部分清理，后续内容已变化，已停止。请刷新并重新预览剩余内容。" + ex.Message, IsPartial: true);
            }
        }
        catch (ArchiveStoragePlanException ex) { throw new StorageManagementException(ex.Code, ex.Message); }
        finally { try { if (changed) dataChanged?.Invoke(); } finally { _actions.Release(); } }
    }

    public async Task RestoreClearedRangesAsync(IReadOnlyList<string> confirmedConversationIds, CancellationToken token = default)
    {
        var ids = confirmedConversationIds.ToArray();
        await _actions.WaitAsync(token).ConfigureAwait(false);
        try
        {
            _preview = null;
            using var liveLease = acquireMaintenance?.Invoke();
            await Task.Run(() => archive.RestoreManuallyClearedRanges(Account, ids, token), token).ConfigureAwait(false);
            dataChanged?.Invoke();
        }
        catch (ArchiveStoragePlanException ex) { throw new StorageManagementException(ex.Code, ex.Message); }
        finally { _actions.Release(); }
    }
    private sealed record FileCandidate(ArchiveLibraryAsset Asset, bool RemoveOriginal, ProtectedArtifactMetadata? Original);
    private sealed record PlanLease(StorageCleanupPlan Plan, ArchiveStorageDeletePlan Database, IReadOnlyList<FileCandidate> Files,
        IReadOnlyList<ProtectedArtifactMetadata> Checkpoints, IReadOnlyList<ManagedStorageFile> Logs, DateTimeOffset CreatedUtc);
}
