namespace QqAiAssistant.App.Services;

[Flags]
public enum StorageCleanupContent
{
    None = 0, Messages = 1, QuestionHistory = 2, ParsedCache = 4,
    ManagedFiles = 8, HarnessCache = 16, Logs = 32
}

public sealed record StorageUsageCategory(string Id, string Name, long Bytes, long Count = 0,
    bool CanClean = false, bool IsComplete = true);
public sealed record StorageConversation(string Id, string Name, long Messages,
    DateTimeOffset? OldestUtc, DateTimeOffset? NewestUtc, DateTimeOffset? ClearedBeforeUtc);
public sealed record StorageSnapshot(DateTimeOffset CapturedAtUtc, long DriveAvailableBytes,
    IReadOnlyList<StorageUsageCategory> PhysicalCategories, IReadOnlyList<StorageUsageCategory> LogicalCategories,
    IReadOnlyList<StorageConversation> Conversations, long DatabaseFreePageBytes, IReadOnlyList<string> Notices,
    bool LogicalBytesComplete = true)
{
    public long PhysicalTotalBytes => PhysicalCategories.Sum(item => item.Bytes);
}
public sealed record StorageCleanupSelection(DateTimeOffset CutoffUtc, IReadOnlyList<string> ConversationIds,
    StorageCleanupContent Content, IReadOnlyList<string>? ProtectedAssetIds = null, string? ProtectedChatSessionId = null);
public sealed record StorageCleanupPlan(string Id, string AccountId, StorageCleanupSelection Selection,
    long Messages, long ProtectedMessages, long ChatTurns, long Files, long LogicalDatabaseBytes,
    long PhysicalFileBytes, IReadOnlyList<string> Notices)
{
    public bool HasChanges => Messages + ChatTurns + Files > 0;
}
public sealed record StorageCleanupResult(long Messages, long ChatTurns, long Files,
    long RemovedFileBytes, long RemovedLogicalDatabaseBytes, bool Cancelled, string Notice, bool IsPartial = false);
public interface IStorageManagementService
{
    Task<StorageSnapshot> ReadSnapshotAsync(CancellationToken token = default);
    Task<StorageCleanupPlan> PreviewCleanupAsync(StorageCleanupSelection selection, CancellationToken token = default);
    Task<StorageCleanupResult> ExecuteCleanupAsync(string confirmedPlanId, CancellationToken token = default);
    Task RestoreClearedRangesAsync(IReadOnlyList<string> confirmedConversationIds, CancellationToken token = default);
}
public sealed class StorageManagementException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
