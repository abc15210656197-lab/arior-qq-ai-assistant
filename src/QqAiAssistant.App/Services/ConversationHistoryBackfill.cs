using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.OneBotGateway;
using System.Diagnostics;

namespace QqAiAssistant.App.Services;

public sealed record ConversationBackfillCheckpoint(string? OlderCursor, bool Completed, string Status);
public sealed record ConversationBackfillProgress(string ScopeKey, int Pages, int Stored, string Status,
    HistoryFailureCode ErrorCode = HistoryFailureCode.None, bool RequestFinished = false, int Conflicts = 0);
public sealed record ConversationBackfillResult(int Pages, int Stored, int Failed, bool Paused, int Conflicts = 0);
public sealed record HistoryPageStoreResult(int Stored, int Conflicts);
/// <summary>
/// The original authorized storage window may be wider than the window being checked.
/// This only retains in-scope messages already returned on a page; it never expands paging.
/// </summary>
public sealed record HistoryBackfillReadOptions(DateTimeOffset StoreStartUtcInclusive,
    DateTimeOffset StoreEndUtcExclusive, bool StartFromNewest = false, bool RetryFromCheckpoint = false)
{
    internal bool IsQuestionPreflight { get; init; }
    internal bool IsStartupBackfill { get; init; }
}

/// <summary>Resumable, page-persisted best-effort history. A completed request is never a completeness assertion.</summary>
public sealed class ConversationHistoryBackfill(
    IReadOnlyOneBotClient client,
    Func<string, ConversationBackfillCheckpoint?> readCheckpoint,
    Action<string, ConversationBackfillCheckpoint> saveCheckpoint,
    Action<IReadOnlyList<SourceMessageEnvelope>> store,
    Action<ConversationBackfillProgress>? progress = null,
    int? maximumPages = null,
    Func<IReadOnlyList<SourceMessageEnvelope>, HistoryPageStoreResult>? storeWithReport = null,
    Action? sourceBackoff = null,
    HistoryPageBudget? budget = null,
    HistoryBackfillReadOptions? readOptions = null,
    Func<string, DateTimeOffset?>? readRetentionCutoff = null,
    Func<string, CancellationToken, Task>? verifyPageAccount = null)
{
    // Consecutive QQ timeouts/transport failures across conversations before the run stops asking.
    internal const int SourceFailuresBeforeBackoff = HistoryPageBudget.SourceFailuresBeforeBackoff;

    public async Task<ConversationBackfillResult> RunAsync(IReadOnlyList<ConversationDescriptor> conversations,
        DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken)
    {
        if (start >= end || conversations.Count is < 1 or > ConversationLimits.MaximumSelected || maximumPages is < 1)
            throw new ArgumentException("A bounded, non-empty conversation and time scope is required.");
        var storeStart = readOptions?.StoreStartUtcInclusive ?? start;
        var storeEnd = readOptions?.StoreEndUtcExclusive ?? end;
        if (storeStart > start || storeEnd < end)
            throw new ArgumentException("The checked window must be inside the authorized storage window.", nameof(readOptions));
        var pages = 0;
        var stored = 0;
        var failed = 0;
        var totalConflicts = 0;
        var conversationOrdinal = 0;
        var pageSize = client.PreferredHistoryPageSize;
        var consecutiveSourceFailures = 0;
        var backingOff = false;
        // The page limit counts the whole run. Windows that already completed are only
        // rechecked after unfinished ones, so a repeated run spends its budget on progress.
        var ordered = readOptions?.StartFromNewest == true ? conversations.ToArray() :
            conversations.OrderBy(item => readCheckpoint(item.Identity.ScopeKey)?.Completed == true).ToArray();
        foreach (var conversation in ordered)
        {
            conversationOrdinal++;
            cancellationToken.ThrowIfCancellationRequested();
            var key = conversation.Identity.ScopeKey;
            progress?.Invoke(new(key, pages, stored, "正在准备当前会话的历史补查。"));
            var checkpoint = readOptions is { StartFromNewest: true, RetryFromCheckpoint: false } ? null : readCheckpoint(key);
            // A user-requested repeat rechecks completed windows: QQ may have fetched more source history later.
            // Only paused/incomplete jobs resume their stored cursor.
            var cursor = checkpoint?.Completed == true ? null : checkpoint?.OlderCursor;
            var retainedAfter = readRetentionCutoff?.Invoke(key);
            var conversationStoreStart = retainedAfter is { } cutoff && cutoff > storeStart ? cutoff : storeStart;
            // A cursor saved while another kernel was connected is not an anchor here; start newest.
            if (cursor is not null && !client.AcceptsHistoryCursor(cursor)) cursor = null;
            var mayRestartStaleCursor = checkpoint?.Completed == false && cursor is not null;
            var conversationConflicts = 0;
            var seenCursors = new HashSet<string>(StringComparer.Ordinal);
            // Canonical MessageId includes the selected conversation and native
            // identity (or a distinct heuristic occurrence), not content/time.
            // Cursor changes alone do not prove the source made progress.
            var seenMessageIds = new HashSet<string>(StringComparer.Ordinal);
            var consecutiveOverlappingPages = 0;
            if (cursor is not null) seenCursors.Add(cursor);
            var savingCheckpoint = false;
            if (backingOff || budget?.BackingOff == true)
            {
                // No request at all: the checkpoint stays resumable for a later run.
                Save(false, "QQ 连续多次超时或中断，本轮已暂停其余补查以减少请求；已保存记录和断点保留，稍后续传。",
                    HistoryFailureCode.RateLimitDeferred);
                failed++;
                continue;
            }
            while (true)
            {
                var persisting = false;
                var readStarted = Stopwatch.GetTimestamp();
                // Every attempted request counts, successful or not.
                if (budget is not null && !budget.TryTake(key))
                {
                    Save(false, budget.BackingOff
                        ? "QQ 连续多次超时或中断，本轮已暂停其余补查以减少请求；已保存记录和断点保留，稍后续传。"
                        : "已达本轮请求上限，为减少对 QQ 的请求暂缓后续页；已保存记录和断点保留，稍后续传。",
                        HistoryFailureCode.RateLimitDeferred);
                    failed++;
                    break;
                }
                if (maximumPages is { } pageLimit && pages >= pageLimit)
                {
                    Save(false, "已达本轮页数上限；请再次补查以续传，尚未完成。");
                    return new(pages, stored, failed, true, totalConflicts);
                }
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var page = await client.GetConversationHistoryPageAsync(conversation, cursor, pageSize, cancellationToken);
                    // A history page may omit self_id, including an empty terminal page. Verify the source
                    // after it replies and before writing any messages, cursor, or finished receipt.
                    if (verifyPageAccount is not null)
                        await verifyPageAccount(conversation.Identity.AccountId, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    pages++;
                    if (page.ForwardReadFailure is null)
                    {
                        budget?.ObserveSuccess();
                        consecutiveSourceFailures = 0;
                    }
                    progress?.Invoke(new(key, pages, stored, "正在核验当前历史页；仅统计已完成写入的记录。"));
                    if (page.Messages.Any(item => item.Message.GroupId != key ||
                            item.Message.Conversation != conversation.Identity))
                        throw new OneBotGatewayException("The history source crossed the selected conversation identity.",
                            OneBotGatewayFailure.IdentityMismatch);
                    var inRange = page.Messages.Where(item => item.Message.ServerTimestampUtc >= conversationStoreStart &&
                        item.Message.ServerTimestampUtc < storeEnd).ToArray();
                    if (inRange.Length != 0)
                    {
                        persisting = true;
                        if (storeWithReport is null)
                        {
                            store(inRange);
                            stored += inRange.Length;
                        }
                        else
                        {
                            var report = storeWithReport(inRange);
                            if (report.Stored < 0 || report.Conflicts < 0 || report.Stored + report.Conflicts != inRange.Length)
                                throw new InvalidOperationException("History page storage report did not match the page.");
                            stored += report.Stored;
                            conversationConflicts = checked(conversationConflicts + report.Conflicts);
                            totalConflicts = checked(totalConflicts + report.Conflicts);
                        }
                        persisting = false;
                    }
                    if (page.ForwardContinuationCursor is { } forward)
                    {
                        // Every forward page advances the saved cursor only after its rows are persisted.
                        if (!seenCursors.Add(forward))
                        {
                            Save(false, "QQ 返回了相同的新消息断点，已保存记录和断点保留，可稍后继续。",
                                HistoryFailureCode.Incomplete);
                            failed++;
                            break;
                        }
                        cursor = forward;
                        mayRestartStaleCursor = false;
                        if (page.ForwardReadFailure is { } failure)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            throw failure;
                        }
                        Save(false, "正在继续补查 QQ 的新消息；本页已保存，可续传。");
                        continue;
                    }
                    // The start boundary is inclusive: several pages can share
                    // the same second, so equality alone must not stop paging.
                    var reachedStart = page.Messages.Any(item => item.Message.ServerTimestampUtc < start);
                    // NapCat never returns an empty anchored page; it echoes only the
                    // anchor instead. Both mean the source has no older record.
                    if ((page.Messages.Count == 0 && page.OlderCursor is null) || reachedStart || page.SourceEarliestReached)
                    {
                        cursor = page.OlderCursor;
                        var reached = reachedStart
                            ? "已翻至请求开始时间；本次请求结束，不代表 QQ 历史完整。"
                            : "来源已无更早记录；本次请求结束，不代表 QQ 历史完整。";
                        Save(true, conversationConflicts == 0 ? reached :
                            $"{reached} 另有 {conversationConflicts} 条同 ID 内容冲突：保留已有原文、跳过冲突版本并标记不确定性。");
                        break;
                    }
                    var foundNewIdentity = false;
                    var identityBudgetExceeded = false;
                    foreach (var item in page.Messages)
                    {
                        if (seenMessageIds.Contains(item.Message.MessageId)) continue;
                        // Bound memory when tracking progress independently of source cursors.
                        if (seenMessageIds.Count >= 500_000) { identityBudgetExceeded = true; break; }
                        seenMessageIds.Add(item.Message.MessageId);
                        foundNewIdentity = true;
                    }
                    consecutiveOverlappingPages = foundNewIdentity ? 0 : consecutiveOverlappingPages + 1;
                    if (identityBudgetExceeded || consecutiveOverlappingPages >= 3)
                    {
                        // All source messages on this page have already passed
                        // the normal persistence path. Keep its continuation
                        // checkpoint, but never turn repeated data into coverage.
                        cursor = page.OlderCursor;
                        var code = identityBudgetExceeded ? HistoryFailureCode.Incomplete : HistoryFailureCode.CursorRepeated;
                        Save(false, identityBudgetExceeded
                            ? "已达本轮消息身份核对上限；已保存记录和断点保留，可再次补查，尚未完成。"
                            : "QQ 连续 3 批只返回已读取的消息，虽然游标变化但消息未前进；已保存记录和断点保留，可重试，仍可能有缺口。", code);
                        DiagnosticEvents.RecordHistorySource(code, conversation.Identity.Kind, conversationOrdinal,
                            pages, stored, (long)Stopwatch.GetElapsedTime(readStarted).TotalMilliseconds);
                        failed++;
                        break;
                    }
                    if (page.OlderCursor is null || !seenCursors.Add(page.OlderCursor))
                    {
                        var code = page.OlderCursor is null ? HistoryFailureCode.CursorMissing : HistoryFailureCode.CursorRepeated;
                        if (mayRestartStaleCursor)
                        {
                            RestartNewest(code);
                            continue;
                        }
                        // Never save the same unusable anchor again. The next
                        // explicit attempt starts newest exactly once; this run
                        // stops without claiming the requested history is full.
                        cursor = null;
                        Save(false, code == HistoryFailureCode.CursorMissing
                            ? "QQ 未提供下一批历史游标，已暂停；已保存记录保留，下次补查从最新记录重新核对，仍可能有缺口。"
                            : "QQ 历史游标未前进，已暂停；已保存记录保留，下次补查从最新记录重新核对，仍可能有缺口。", code);
                        DiagnosticEvents.RecordHistorySource(code, conversation.Identity.Kind, conversationOrdinal,
                            pages, stored, (long)Stopwatch.GetElapsedTime(readStarted).TotalMilliseconds);
                        failed++;
                        break;
                    }
                    mayRestartStaleCursor = false;
                    cursor = page.OlderCursor;
                    Save(false, conversationConflicts == 0
                        ? "正在逐页补查；当前批次已保存，可暂停后续传。"
                        : $"正在逐页补查；当前批次已保存，已隔离 {conversationConflicts} 条内容冲突并继续后续页。");
                }
                catch (OperationCanceledException)
                {
                    Save(false, "用户暂停或会话关闭；已保存页可续传，尚未完成。");
                    throw;
                }
                catch (OneBotGatewayException exception) when (exception.Failure == OneBotGatewayFailure.IdentityMismatch &&
                    exception.ValidationField == SourceValidationField.AccountId)
                {
                    // The connection belongs to a different account. No subsequent conversation or checkpoint is safe.
                    throw;
                }
                catch (Exception exception) when (persisting || savingCheckpoint)
                {
                    // Do not consume further pages or retry a latched read-only storage gate.
                    throw new InvalidOperationException("History persistence failed; no further pages were consumed.", exception);
                }
                catch (Exception exception)
                {
                    var code = HistoryFailureClassifier.Classify(exception);
                    var source = exception as OneBotGatewayException;
                    if (mayRestartStaleCursor && source?.Failure is OneBotGatewayFailure.Unspecified or
                        OneBotGatewayFailure.ApiRejected or OneBotGatewayFailure.HistoryAnchorUnavailable)
                    {
                        // NapCat's short-ID lookup is process-local and bounded.
                        // A saved anchor may expire after restart/eviction. Retry
                        // from newest once; ordinary strict archive dedup applies.
                        // SnowLuma reports that same stale-anchor case explicitly.
                        RestartNewest(code, source);
                        continue;
                    }
                    Save(false, SourceFailureText(code, source), code);
                    DiagnosticEvents.RecordHistorySource(code, conversation.Identity.Kind, conversationOrdinal,
                        pages, stored, (long)Stopwatch.GetElapsedTime(readStarted).TotalMilliseconds, source);
                    failed++;
                    // Repeated timeouts or broken transport across conversations can mean QQ is
                    // throttling this account: stop asking. A run budget counts across all its
                    // windows; any other failure is a definite answer and resets the count.
                    bool startsBackoff;
                    if (budget is not null) startsBackoff = budget.ObserveFailure(code);
                    else
                    {
                        consecutiveSourceFailures = HistoryPageBudget.IsSourceTransportFailure(code) ? consecutiveSourceFailures + 1 : 0;
                        startsBackoff = consecutiveSourceFailures >= SourceFailuresBeforeBackoff && !backingOff;
                    }
                    if (startsBackoff)
                    {
                        backingOff = true;
                        sourceBackoff?.Invoke();
                    }
                    break;
                }
            }

            void RestartNewest(HistoryFailureCode reason, OneBotGatewayException? source = null)
            {
                mayRestartStaleCursor = false;
                cursor = null;
                seenCursors.Clear();
                // This is a new traversal from newest. A successfully read
                // stale-anchor page must not pre-seed its identity baseline.
                seenMessageIds.Clear();
                consecutiveOverlappingPages = 0;
                Save(false, "旧续传游标无法继续；本次仅从最新记录重新核对一次，尚未完成。", reason);
                DiagnosticEvents.RecordHistorySource(reason, conversation.Identity.Kind, conversationOrdinal,
                    pages, stored, source: source, recovering: true);
            }

            void Save(bool complete, string status, HistoryFailureCode errorCode = HistoryFailureCode.None)
            {
                savingCheckpoint = true;
                saveCheckpoint(key, new(cursor, complete, status));
                savingCheckpoint = false;
                progress?.Invoke(new(key, pages, stored, status,
                    errorCode == HistoryFailureCode.None && conversationConflicts > 0
                        ? HistoryFailureCode.MessageIdentityConflict : errorCode,
                    complete, conversationConflicts));
            }
        }
        return new(pages, stored, failed, false, totalConflicts);
    }

    internal static string SourceFailureText(HistoryFailureCode code, OneBotGatewayException? source = null) => (code switch
    {
        HistoryFailureCode.SourceTimeout => "QQ 历史读取超时",
        HistoryFailureCode.SourceTransport => "本机 QQ 历史读取通道未能完成传输",
        HistoryFailureCode.SourceHttpRejected => "本机 QQ 历史 HTTP 接口拒绝请求",
        HistoryFailureCode.SourceApiRejected => "QQ 历史接口返回失败代码",
        HistoryFailureCode.SourcePayloadTooLarge => "QQ 返回的历史批次超出安全大小限制",
        HistoryFailureCode.SourceInvalidJson or HistoryFailureCode.SourceInvalidShape => "QQ 返回的历史格式未通过校验",
        HistoryFailureCode.SourceIdentityMismatch => "QQ 返回的账号或会话身份不匹配，本批未写入",
        HistoryFailureCode.SourceInvalidMessage => "QQ 返回的消息格式未通过校验",
        HistoryFailureCode.SourceUnsupported => "当前 QQ 接入不支持此类历史请求",
        _ => "来源历史读取未完成"
    }) + ValidationDetail(source) + "；已保存记录保留，可重试。";

    internal static string ValidationDetail(OneBotGatewayException? source)
    {
        if (source is null || source.ValidationField == SourceValidationField.None) return string.Empty;
        var field = source.ValidationField switch
        {
            SourceValidationField.AccountId => "账号",
            SourceValidationField.ConversationId => "会话",
            SourceValidationField.SenderId => "发送者",
            SourceValidationField.MessageId => "消息编号",
            SourceValidationField.Time => "发送时间",
            SourceValidationField.Message => "消息结构",
            SourceValidationField.SegmentType => "消息段类型",
            SourceValidationField.SegmentData => "消息段数据",
            SourceValidationField.Text => "正文",
            SourceValidationField.File => "文件信息",
            SourceValidationField.Url => "附件或分享链接",
            SourceValidationField.ReplyId => "回复编号",
            SourceValidationField.DisplayName => "昵称",
            _ => "附件属性"
        };
        var reason = source.ValidationReason switch
        {
            SourceValidationReason.Missing => "缺少内容",
            SourceValidationReason.WrongType => "类型不符",
            SourceValidationReason.InvalidIdentifier => "标识格式不符",
            SourceValidationReason.OutOfRange => "超出可用范围",
            SourceValidationReason.TooManySegments => "消息段过多",
            SourceValidationReason.TextTooLong => "正文过长",
            SourceValidationReason.AttributeTooLong => "属性过长",
            SourceValidationReason.UnsupportedControl => "包含不支持的控制字符",
            SourceValidationReason.InvalidLink => "链接格式不支持",
            _ => "未通过校验"
        };
        return $"（{field}：{reason}）";
    }
}
