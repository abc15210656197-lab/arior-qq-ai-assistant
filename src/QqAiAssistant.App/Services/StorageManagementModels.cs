namespace QqAiAssistant.App.Services;

[Flags]
public enum StorageCleanupContent
{
    None = 0, Messages = 1, QuestionHistory = 2, ParsedCache = 4,
    ManagedFiles = 8, HarnessCache = 16, Logs = 32
}

public sealed record StorageUsageCategory(string Id, string Name, long Bytes, long Count = 0,
    bool CanClean = false, bool IsComplete = true);
/// <summary>MessageBytes is a sampled estimate; FileBytes counts retained QQ originals of this conversation.</summary>
public sealed record StorageConversation(string Id, string Name, long Messages,
    DateTimeOffset? OldestUtc, DateTimeOffset? NewestUtc, DateTimeOffset? ClearedBeforeUtc,
    long MessageBytes = 0, long FileBytes = 0)
{
    public long EstimatedBytes => MessageBytes + FileBytes;
}
public sealed record StorageSnapshot(DateTimeOffset CapturedAtUtc, long DriveAvailableBytes,
    IReadOnlyList<StorageUsageCategory> PhysicalCategories, IReadOnlyList<StorageUsageCategory> LogicalCategories,
    IReadOnlyList<StorageConversation> Conversations, long DatabaseFreePageBytes, IReadOnlyList<string> Notices,
    bool LogicalBytesComplete = true)
{
    public long PhysicalTotalBytes => PhysicalCategories.Sum(item => item.Bytes);
}
/// <summary>
/// <paramref name="ConversationScopedOnly"/>: a single-conversation action. Only content that belongs to the
/// chosen conversations (their messages and QQ files) is planned; local files and account-wide caches are skipped.
/// </summary>
public sealed record StorageCleanupSelection(DateTimeOffset CutoffUtc, IReadOnlyList<string> ConversationIds,
    StorageCleanupContent Content, IReadOnlyList<string>? ProtectedAssetIds = null, string? ProtectedChatSessionId = null,
    bool ConversationScopedOnly = false);
public sealed record StorageCleanupPlan(string Id, string AccountId, StorageCleanupSelection Selection,
    long Messages, long ProtectedMessages, long ChatTurns, long Files, long LogicalDatabaseBytes,
    long PhysicalFileBytes, IReadOnlyList<string> Notices)
{
    public bool HasChanges => Messages + ChatTurns + Files > 0;
}
public sealed record StorageCleanupResult(long Messages, long ChatTurns, long Files,
    long RemovedFileBytes, long RemovedLogicalDatabaseBytes, bool Cancelled, string Notice, bool IsPartial = false);
/// <summary>The sizes shown in the 缓存文件 card. Assets named here are left out, as a cleanup preview protects them.</summary>
public sealed record StorageCacheEstimateRequest(DateTimeOffset CutoffUtc, IReadOnlyList<string> ProtectedAssetIds);
/// <summary>
/// What each cache kind would clear. <paramref name="Library"/> is null when the library cannot be read (no QQ account).
/// </summary>
public sealed record StorageCacheEstimate(long HarnessBytes, long HarnessFiles, StorageLibraryCacheEstimate? Library);
/// <summary>
/// <paramref name="ParsedBytes"/>: parsed text a parsed-cache-only cleanup would clear (database content).
/// <paramref name="MediaFileBytes"/>: local copies of QQ images and files and of local files that removing them would free;
/// removing a copy also clears its parsed text, <paramref name="MediaParsedBytes"/> in total.
/// </summary>
public sealed record StorageLibraryCacheEstimate(long ParsedBytes, long ParsedFiles, long MediaFileBytes, long MediaParsedBytes, long MediaFiles);
public interface IStorageManagementService
{
    Task<StorageSnapshot> ReadSnapshotAsync(CancellationToken token = default);
    Task<StorageCleanupPlan> PreviewCleanupAsync(StorageCleanupSelection selection, CancellationToken token = default);
    Task<StorageCleanupResult> ExecuteCleanupAsync(string confirmedPlanId, CancellationToken token = default);
    Task RestoreClearedRangesAsync(IReadOnlyList<string> confirmedConversationIds, CancellationToken token = default);

    /// <summary>Installed program versions, newest first, with which may be removed.</summary>
    Task<IReadOnlyList<QqAiAssistant.Platform.Windows.Storage.AppReleaseEntry>> ReadReleasesAsync(CancellationToken token = default) =>
        Task.FromResult<IReadOnlyList<QqAiAssistant.Platform.Windows.Storage.AppReleaseEntry>>([]);
    Task<QqAiAssistant.Platform.Windows.Storage.MaintenanceCleanupResult> DeleteOldReleasesAsync(IReadOnlyList<string> confirmedNames,
        CancellationToken token = default) => Task.FromResult(new QqAiAssistant.Platform.Windows.Storage.MaintenanceCleanupResult(0, 0, 0, 0));
    /// <summary>The program's own scratch files old enough to remove.</summary>
    Task<QqAiAssistant.Platform.Windows.Storage.TemporaryFilesSummary> ReadTemporaryFilesAsync(CancellationToken token = default) =>
        Task.FromResult(new QqAiAssistant.Platform.Windows.Storage.TemporaryFilesSummary(0, 0, true));
    Task<QqAiAssistant.Platform.Windows.Storage.MaintenanceCleanupResult> DeleteTemporaryFilesAsync(CancellationToken token = default) =>
        Task.FromResult(new QqAiAssistant.Platform.Windows.Storage.MaintenanceCleanupResult(0, 0, 0, 0));
    /// <summary>Per-kind cache sizes. Read-only: holds no preview, so it never invalidates one.</summary>
    Task<StorageCacheEstimate> EstimateCacheAsync(StorageCacheEstimateRequest request, CancellationToken token = default) =>
        Task.FromResult(new StorageCacheEstimate(0, 0, null));
    Task<QqAiAssistant.Platform.Windows.Storage.ArchiveKeyBackupSummary> ExportArchiveKeyRecoveryAsync(
        string destinationPath, string passphrase, CancellationToken token = default) =>
        throw new NotSupportedException();
    Task<QqAiAssistant.Platform.Windows.Storage.ArchiveKeyVerificationResult> VerifyArchiveKeyRecoveryAsync(
        string backupPath, string passphrase, CancellationToken token = default) =>
        throw new NotSupportedException();
    Task<ArchivePortableExportResult> ExportPortableArchiveAsync(string targetParentDirectory,
        IProgress<ArchiveExportProgress>? progress = null, CancellationToken token = default) =>
        throw new NotSupportedException();
}
public sealed class StorageManagementException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
