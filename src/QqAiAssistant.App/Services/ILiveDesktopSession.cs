using System.IO;
using QqAiAssistant.App.Models;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.OneBotGateway;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Services;

public sealed record DesktopGroup(string GroupId, string DisplayName,
    ConversationDescriptor? Conversation = null, long UnreadMessages = 0, long ArchivedMessages = 0,
    DateTimeOffset? LastMessageUtc = null)
{
    /// <summary>Archived messages that no background AI summary has read yet.</summary>
    public long UnsummarizedMessages { get; init; }
}
public sealed record DesktopCollectionChoice(string GroupId, string DisplayName, GroupCollectionMode Mode);
public enum ReceptionHealthState { Idle, Starting, Receiving, Reconnecting, Paused, Failed }

/// <summary>Safe task health, independent of the user's saved automatic-receive preference.</summary>
public sealed record DesktopReceptionHealth(ReceptionHealthState State, int RetryAttempt = 0,
    bool HasPotentialGap = false, DateTimeOffset? LastReceiptUtc = null);

public sealed record DesktopSessionStatus(bool Connected, string Message, string CollectorState,
    DesktopHistoryProgress? HistoryProgress = null, DesktopReceptionHealth? ReceptionHealth = null);

public enum DesktopHistoryPhase { NotStarted, Starting, Reading, Completed, Failed, Paused }
public enum HistoryFailureCode
{
    None, MessageIdentityConflict, StorageWriteDenied, InvalidData, AccessDenied,
    StorageIo, SourceUnavailable, InvalidRequest, StateInvalid, Unknown,
    CursorMissing, CursorRepeated, Incomplete, SourceTimeout, SourceTransport, SourceHttpRejected,
    SourceApiRejected, SourcePayloadTooLarge, SourceInvalidJson, SourceInvalidShape,
    SourceIdentityMismatch, SourceInvalidMessage, SourceUnsupported,
    // SnowLuma has no stored paging anchor for the conversation yet; never a source end.
    SourceNoHistoryAnchor,
    // Deliberately not requested now (run page budget reached, or backing off after repeated
    // QQ timeouts) to keep request volume low; the checkpoint resumes later.
    RateLimitDeferred
}

/// <summary>Safe, independent history status. It contains no source messages or exception text.</summary>
public sealed record DesktopHistoryProgress(DesktopHistoryPhase Phase, int Pages = 0, int Processed = 0,
    int FailedConversations = 0, HistoryFailureCode ErrorCode = HistoryFailureCode.None,
    int RetainedUnavailableObservations = 0, int ConflictedMessages = 0)
{
    // Request-local progress identity. Gap runs restart their counters; reception events do not count.
    public Guid HistoryRunId { get; init; }
    public string? ConversationScopeKey { get; init; }
    public long ProgressTimestamp { get; init; }
    public bool IsQuestionPreflight { get; init; }
    internal bool IsStartupBackfill { get; init; }

    /// <summary>QQ refused the newest page of conversations that have no archived message.</summary>
    public bool EmptyConversationRejected { get; init; }

    /// <summary>
    /// Every unfinished conversation hit a by-design source limit (no kernel paging anchor yet, or an
    /// empty conversation QQ will not page). Checking the QQ connection or retrying cannot change it,
    /// so it is reported as such rather than as a failure.
    /// </summary>
    public bool IsSourceLimitation => Phase == DesktopHistoryPhase.Failed &&
        (ErrorCode is HistoryFailureCode.SourceNoHistoryAnchor or HistoryFailureCode.RateLimitDeferred || EmptyConversationRejected);

    public string DisplayText => (IsSourceLimitation
        ? ErrorCode == HistoryFailureCode.RateLimitDeferred
            ? "暂缓补查：为减少对 QQ 的请求，本轮剩余部分稍后续传；已保存记录保留"
            : (ErrorCode == HistoryFailureCode.SourceNoHistoryAnchor, EmptyConversationRejected) switch
        {
            (true, true) => "暂不能补查：当前内核尚无翻页起点，或 QQ 不提供本地尚无消息会话的记录；已保存记录保留",
            (true, false) => "暂不能补查：当前内核尚无翻页起点，收到新消息后可再补查；已保存记录保留",
            _ => "暂不能补查：QQ 不提供本地尚无消息的会话的最新记录；已保存记录保留"
        }
        : Phase switch
    {
        DesktopHistoryPhase.NotStarted => "尚未补查历史",
        DesktopHistoryPhase.Starting => "历史补查正在启动",
        DesktopHistoryPhase.Reading => "历史补查进行中",
        DesktopHistoryPhase.Completed => "历史补查请求结束（不代表历史完整）",
        DesktopHistoryPhase.Failed when ErrorCode == HistoryFailureCode.Incomplete => "历史补查未完成；已保存记录保留",
        DesktopHistoryPhase.Failed => "历史补查失败；已保存记录保留",
        DesktopHistoryPhase.Paused => "历史补查已暂停；可续传",
        _ => "历史补查状态未知"
    }) + $" · {Pages} 页 / 已处理 {Processed} 条" +
        (FailedConversations > 0 ? $" · {FailedConversations} 个会话未完成" : string.Empty) +
        (RetainedUnavailableObservations > 0 ? $" · 保留历史原文 {RetainedUnavailableObservations} 次（本次来源内容不可用）" : string.Empty) +
        (ConflictedMessages > 0 ? $" · {ConflictedMessages} 条同 ID 内容冲突，已保留原文并继续其他页" : string.Empty) +
        (IsSourceLimitation || ErrorCode is HistoryFailureCode.None or HistoryFailureCode.MessageIdentityConflict ? string.Empty : $" · 错误码：{ErrorCode}");
}

public static class HistoryFailureClassifier
{
    /// <summary>Only allowlisted enum codes leave this boundary; never expose Message/StackTrace.</summary>
    public static HistoryFailureCode Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var fallback = HistoryFailureCode.Unknown;
        var depth = 0;
        for (Exception? current = exception; current is not null && depth++ < 32; current = current.InnerException)
        {
            switch (current)
            {
                case MessageIdentityConflictException: return HistoryFailureCode.MessageIdentityConflict;
                case StorageWriteDeniedException: return HistoryFailureCode.StorageWriteDenied;
                case InvalidDataException: return HistoryFailureCode.InvalidData;
                case UnauthorizedAccessException: return HistoryFailureCode.AccessDenied;
                case OneBotGatewayException gateway: return gateway.Failure switch
                {
                    OneBotGatewayFailure.Timeout => HistoryFailureCode.SourceTimeout,
                    OneBotGatewayFailure.Transport => HistoryFailureCode.SourceTransport,
                    OneBotGatewayFailure.HttpRejected => HistoryFailureCode.SourceHttpRejected,
                    OneBotGatewayFailure.ApiRejected => HistoryFailureCode.SourceApiRejected,
                    OneBotGatewayFailure.PayloadTooLarge => HistoryFailureCode.SourcePayloadTooLarge,
                    OneBotGatewayFailure.InvalidJson => HistoryFailureCode.SourceInvalidJson,
                    OneBotGatewayFailure.InvalidShape => HistoryFailureCode.SourceInvalidShape,
                    OneBotGatewayFailure.IdentityMismatch => HistoryFailureCode.SourceIdentityMismatch,
                    OneBotGatewayFailure.InvalidMessage => HistoryFailureCode.SourceInvalidMessage,
                    OneBotGatewayFailure.UnsupportedOperation => HistoryFailureCode.SourceUnsupported,
                    OneBotGatewayFailure.HistoryAnchorUnavailable => HistoryFailureCode.SourceNoHistoryAnchor,
                    _ => HistoryFailureCode.SourceUnavailable
                };
                case IOException: fallback = HistoryFailureCode.StorageIo; break;
                case ArgumentException when fallback == HistoryFailureCode.Unknown:
                    fallback = HistoryFailureCode.InvalidRequest; break;
                case InvalidOperationException when fallback == HistoryFailureCode.Unknown:
                    fallback = HistoryFailureCode.StateInvalid; break;
            }
        }
        return fallback;
    }
}

/// <summary>The view model receives operations and status, never QQ credentials.</summary>
public interface ILiveDesktopSession
{
    ActiveQueryScopeManager ScopeManager { get; }
    event Action<DesktopSessionStatus>? StatusChanged;
    Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken);
    Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups,
        DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken);
    void StopCollection();
}

/// <summary>Read-only local inbox. Reading marks local unread state only, never QQ read receipts.</summary>
public interface IConversationDesktopSession : ILiveDesktopSession
{
    event Action<IReadOnlyList<DesktopGroup>>? CatalogChanged;
    bool PublishesConnectedCatalog => false;
    IReadOnlyList<DesktopGroup> GetCachedConversations();
    Task StartAllCollectionAsync(CancellationToken cancellationToken);
    Task<DesktopInboxPage> ReadInboxPageAsync(string scopeKey, string? olderCursor,
        CancellationToken cancellationToken);
}

public interface IAutomaticReceptionSession
{
    void StopAutomaticReception();
}

public interface IHistoryCollectionSession
{
    void StopHistoryCollection();
}

/// <summary>Explicit user history requests for the selected conversations and time range.</summary>
public interface IArchiveRefreshSession : IArchiveReadinessSession
{
    /// <summary>Fill remaining gaps, resuming a saved cursor when its window still matches.</summary>
    Task<ArchiveRangeReadiness> RefreshArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> conversations,
        DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken);
}

/// <summary>Recheck the full selected source interval, including covered sections.</summary>
public interface IArchiveFullRecheckSession : IArchiveRefreshSession
{
    Task<ArchiveRangeReadiness> RecheckArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> conversations,
        DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken);
}

/// <summary>
/// The selected-range backfill reports its own outcome, so the caller does not have to infer it
/// from a status event whose dispatch may be ordered after the awaiting continuation.
/// </summary>
public interface IReportingSynchronizeSession
{
    Task<ArchiveRangeReadiness> SynchronizeWithReadinessAsync(IReadOnlyList<DesktopCollectionChoice> groups,
        DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken);
}

/// <summary>Counts archived messages from a shown inbox message to the newest, read after the page it checks.</summary>
public interface IInboxWindowCountSession
{
    Task<long?> CountInboxWindowAsync(string scopeKey, string oldestShownMessageId, CancellationToken cancellationToken);
}

public interface IInboxMessageContextSession
{
    Task<DesktopInboxMessageContext?> ReadInboxMessageContextAsync(string? scopeKey, string messageId,
        CancellationToken cancellationToken);
}

public interface IInboxBatchMessageContextSession
{
    Task<DesktopInboxMessageContext?> ReadInboxBatchMessageContextAsync(string scopeKey,
        IReadOnlyList<string> messageIds, string? requestedAnchor, CancellationToken cancellationToken);
}

/// <summary>Closed per-run completion state. It never reads prior coverage or source content.</summary>
public sealed class ArchiveRefreshRunTracker
{
    private readonly string[] _selected;
    private readonly HashSet<string> _visited = new(StringComparer.Ordinal);
    private readonly HashSet<string> _finished = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HistoryFailureCode> _errors = new(StringComparer.Ordinal);
    private readonly HashSet<string> _conflicted = new(StringComparer.Ordinal);

    public ArchiveRefreshRunTracker(IEnumerable<string> selectedScopeKeys)
    {
        ArgumentNullException.ThrowIfNull(selectedScopeKeys);
        _selected = selectedScopeKeys.Distinct(StringComparer.Ordinal).ToArray();
        if (_selected.Length is < 1 or > ConversationLimits.MaximumSelected)
            throw new ArgumentException("A bounded non-empty selection is required.", nameof(selectedScopeKeys));
    }

    public void Observe(ConversationBackfillProgress update)
    {
        if (!_selected.Contains(update.ScopeKey, StringComparer.Ordinal)) throw new InvalidDataException();
        _visited.Add(update.ScopeKey);
        if (update.ErrorCode == HistoryFailureCode.MessageIdentityConflict) _conflicted.Add(update.ScopeKey);
        else if (update.ErrorCode != HistoryFailureCode.None) _errors[update.ScopeKey] = update.ErrorCode;
        if (update.RequestFinished && update.ErrorCode is HistoryFailureCode.None or HistoryFailureCode.MessageIdentityConflict)
        {
            _finished.Add(update.ScopeKey);
            _errors.Remove(update.ScopeKey);
        }
    }

    /// <summary>
    /// A run paused by its page limit never reached later conversations. They are
    /// incomplete and resumable, not a connection or state change.
    /// </summary>
    public void MarkUnvisitedIncomplete()
    {
        foreach (var key in _selected) _visited.Add(key);
    }

    public void FailLatest(string? scopeKey, HistoryFailureCode code)
    {
        if (scopeKey is null || !_selected.Contains(scopeKey, StringComparer.Ordinal)) return;
        _visited.Add(scopeKey);
        _finished.Remove(scopeKey);
        _conflicted.Remove(scopeKey);
        _errors[scopeKey] = code == HistoryFailureCode.None ? HistoryFailureCode.Unknown : code;
    }

    public ArchiveRangeReadiness Snapshot()
    {
        var issues = _selected.Where(key => !_finished.Contains(key)).Select(key => new ArchiveSyncIssue(key,
            _errors.GetValueOrDefault(key, _visited.Contains(key)
                ? HistoryFailureCode.Incomplete : HistoryFailureCode.StateInvalid))).ToArray();
        var warnings = _selected.Where(key => _finished.Contains(key) && _conflicted.Contains(key))
            .Select(key => new ArchiveSyncIssue(key, HistoryFailureCode.MessageIdentityConflict)).ToArray();
        return new(issues.Length == 0, issues) { Warnings = warnings };
    }
}

public sealed record DesktopInboxPage(IReadOnlyList<CanonicalMessage> Messages, string? OlderCursor, string? Notice = null);
public sealed record DesktopInboxMessageContext(string ScopeKey, DesktopInboxPage Page)
{
    internal Action? ActivateImagePreviews { get; init; }
    internal string? AnchorMessageId { get; init; }
    internal IReadOnlyList<string> BatchMessageIds { get; init; } = [];
}
