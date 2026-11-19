using System.Windows.Media.Imaging;

namespace QqAiAssistant.App.Services.Attachments;

public sealed record FileLibraryItem(string Id, string DisplayName, string Format, string SourceLabel,
    long OriginalBytes, long ParsedTextBytes, int UnitCount, bool HasOriginal, bool HasParsedText,
    bool HasUnreadVisuals, string Notice, string? SourceMessageId = null)
{
    public string? SourceConversationKey { get; init; }
    public string? SourceConversationName { get; init; }
    public DateTimeOffset? FileDate { get; init; }
}

public sealed record FileLibrarySnapshot(IReadOnlyList<FileLibraryItem> Files, long OriginalFileBytes,
    long ParsedTextBytes, long PreviewFileBytes, long DatabasePhysicalBytes, long HarnessStateBytes,
    long DriveAvailableBytes, long StartupReserveBytes, long WorkingReserveBytes, long CacheQuotaBytes)
{
    public long OtherMediaRollingBytes { get; init; } = AttachmentWorkspace.DefaultOtherMediaRollingBytes;
    public long AvailableCacheBytes => Math.Max(0, Math.Min(CacheQuotaBytes - OriginalFileBytes - ParsedTextBytes - PreviewFileBytes,
        DriveAvailableBytes - StartupReserveBytes - WorkingReserveBytes));
}

public sealed record FileLibraryActionResult(string Message, long RemovedFileBytes = 0,
    long ReusableDatabaseBytes = 0);

public interface IFileLibraryService
{
    Task<FileLibrarySnapshot> ReadSnapshotAsync(CancellationToken token = default);
    Task<BitmapSource?> ReadThumbnailAsync(string id, CancellationToken token = default) => Task.FromResult<BitmapSource?>(null);
    Task<string> MaterializeForOpeningAsync(string id, CancellationToken token = default) =>
        Task.FromException<string>(new AttachmentReadException("original_unavailable", "本机原件不可用。"));
    Task<AttachmentDocumentInfo> PrepareForQuestionAsync(string id, CancellationToken token = default);
    Task<FileLibraryActionResult> ClearParsedCacheAsync(string id, CancellationToken token = default);
    Task<FileLibraryActionResult> DeleteManagedCopyAsync(string id, CancellationToken token = default);
    Task SetCacheQuotaAsync(long bytes, CancellationToken token = default);
    /// <summary>Rolling limit for saved QQ images and files outside "通知与学业".</summary>
    Task SetOtherMediaRollingBytesAsync(long bytes, CancellationToken token = default) => Task.CompletedTask;
}
