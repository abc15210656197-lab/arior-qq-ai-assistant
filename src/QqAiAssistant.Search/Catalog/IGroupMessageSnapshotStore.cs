using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Search.Catalog;

/// <summary>A persisted membership snapshot of one explicitly authorized group's local archive.</summary>
public sealed record GroupMessageReadSnapshot(string SnapshotId, string AccountId, string GroupId,
    DateTimeOffset StartUtc, DateTimeOffset EndUtc, DateTimeOffset CreatedAtUtc, long TotalMessages,
    DateTimeOffset? EarliestAtUtc, DateTimeOffset? LatestAtUtc, long UpperSequence)
{
    public string? PreviousSnapshotId { get; init; }
    public DateTimeOffset? NewMessagesSinceUtc { get; init; }
    // Paging uses the new/changed messages only. Coverage includes the successful snapshots
    // on which the current read builds and counts each original ID once.
    public long CoveredMessageCount { get; init; } = TotalMessages;
    public DateTimeOffset? CoveredEarliestAtUtc { get; init; } = EarliestAtUtc;
    public DateTimeOffset? CoveredLatestAtUtc { get; init; } = LatestAtUtc;
}

/// <summary>Whole original messages; NextSequence is committed by the caller only after processing succeeds.</summary>
public sealed record GroupMessageSnapshotPage(IReadOnlyList<CanonicalMessage> Messages, long NextSequence,
    bool IsComplete, long PayloadBytes)
{
    public bool HasMore => !IsComplete;
}

/// <summary>The source changed or a frozen member is missing. No missing message may be silently skipped.</summary>
public sealed class GroupMessageSnapshotChangedException() : InvalidOperationException(
    "已冻结的归档快照有消息缺失或发生变化；本轮未完成，请重新建立快照，没有跳过缺失消息。");

/// <summary>A single payload exceeds the explicit per-message read guard, not a whole-history count limit.</summary>
public sealed class GroupMessageSnapshotReadLimitException() : InvalidOperationException(
    "单条归档载荷超过 64 MiB 读取保护上限；本轮未完成，没有截断或跳过该消息。");

/// <summary>
/// Stable, resumable full-history paging. Every call requires current scope authorization;
/// a snapshot identifier is a continuation token, never an authorization grant.
/// </summary>
public interface IGroupMessageSnapshotStore
{
    GroupMessageReadSnapshot CreateGroupReadSnapshot(string accountId, QueryScope scope,
        CancellationToken cancellationToken = default);

    GroupMessageReadSnapshot GetGroupReadSnapshot(string accountId, QueryScope authorizedScope, string snapshotId,
        CancellationToken cancellationToken = default);

    GroupMessageSnapshotPage ReadGroupSnapshotPage(string accountId, QueryScope authorizedScope, string snapshotId,
        long afterSequence = 0, int maximumMessages = 256, int maximumPayloadBytes = 4 * 1024 * 1024,
        CancellationToken cancellationToken = default);
}
