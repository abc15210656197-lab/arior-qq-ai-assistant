namespace QqAiAssistant.App.Services.Attachments;

public sealed record FileLibraryItem(string Id, string DisplayName, string Format, string SourceLabel,
    long OriginalBytes, long ParsedTextBytes, int UnitCount, bool HasOriginal, bool HasParsedText,
    bool HasUnreadVisuals, string Notice, string? SourceMessageId = null);

public sealed record FileLibrarySnapshot(IReadOnlyList<FileLibraryItem> Files, long OriginalFileBytes,
    long ParsedTextBytes, long PreviewFileBytes, long DatabasePhysicalBytes, long HarnessStateBytes,
    long DriveAvailableBytes, long StartupReserveBytes, long WorkingReserveBytes, long CacheQuotaBytes)
{
    public long AvailableCacheBytes => Math.Max(0, Math.Min(CacheQuotaBytes - OriginalFileBytes - ParsedTextBytes - PreviewFileBytes,
        DriveAvailableBytes - StartupReserveBytes - WorkingReserveBytes));
}

public sealed record FileLibraryActionResult(string Message, long RemovedFileBytes = 0,
    long ReusableDatabaseBytes = 0);

public interface IFileLibraryService
{
    Task<FileLibrarySnapshot> ReadSnapshotAsync(CancellationToken token = default);
    Task<AttachmentDocumentInfo> PrepareForQuestionAsync(string id, CancellationToken token = default);
    Task<FileLibraryActionResult> ClearParsedCacheAsync(string id, CancellationToken token = default);
    Task<FileLibraryActionResult> DeleteManagedCopyAsync(string id, CancellationToken token = default);
    Task SetCacheQuotaAsync(long bytes, CancellationToken token = default);
}
