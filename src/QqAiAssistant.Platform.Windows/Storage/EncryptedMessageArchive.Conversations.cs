using System.Text;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record ArchiveConversation(ConversationDescriptor Descriptor, long Messages, long UnreadMessages, DateTimeOffset? LastMessageUtc)
{
    /// <summary>Messages after the point up to which an AI summary has read this conversation; all of them if never.</summary>
    public long UnsummarizedMessages { get; init; }
}
public sealed record ArchiveConversationPage(IReadOnlyList<CanonicalMessage> Messages, string? OlderCursor);
public sealed record ArchiveConversationMessageContext(string ScopeKey, ArchiveConversationPage Page)
{
    public string? AnchorMessageId { get; init; }
    public IReadOnlyList<string> BatchMessageIds { get; init; } = [];
}
public sealed record ArchiveHistoryCheckpoint(string? OlderCursor, bool Completed, string Status);
public sealed record ArchiveResumableHistoryWindow(string ScopeKey, DateTimeOffset StartUtc, DateTimeOffset EndUtc);

public sealed partial class EncryptedMessageArchive
{
    private const int MaximumCatalogUtf8Bytes = 4 * 1024 * 1024;
    private const int MaximumConversationPage = 500;
    private const int ConversationScopeBatchSize = 200;
    public const int MaximumResumableHistoryWindows = 512;
    private string? _boundAccountId;

    private void InitializeConversations()
    {
        // All changes are additive. Existing message IDs, payloads, and schema version remain untouched.
        _connection.Execute("CREATE TABLE IF NOT EXISTS archive_account(singleton INTEGER PRIMARY KEY CHECK(singleton=1), account_id TEXT NOT NULL)");
        _connection.Execute("CREATE TABLE IF NOT EXISTS conversations(scope_key TEXT PRIMARY KEY, account_id TEXT NOT NULL, kind INTEGER NOT NULL, peer_id TEXT NOT NULL, display_name TEXT NOT NULL, remark TEXT, is_current INTEGER NOT NULL, last_activity_ticks INTEGER)");
        _connection.Execute("CREATE TABLE IF NOT EXISTS conversation_read(scope_key TEXT PRIMARY KEY, through_ticks INTEGER NOT NULL)");
        // Separate from conversation_read: how far background AI summaries have read, not what the user opened.
        _connection.Execute("CREATE TABLE IF NOT EXISTS conversation_summarized(scope_key TEXT PRIMARY KEY, through_ticks INTEGER NOT NULL)");
        _connection.Execute("CREATE TABLE IF NOT EXISTS history_checkpoints(scope_key TEXT NOT NULL, start_ticks INTEGER NOT NULL, end_ticks INTEGER NOT NULL, older_cursor TEXT, completed INTEGER NOT NULL, status TEXT NOT NULL, PRIMARY KEY(scope_key,start_ticks,end_ticks))");
    }

    public string? BoundAccountId
    {
        get { lock (_sync) { ThrowIfDisposed(); return ReadBoundAccount(); } }
    }

    /// <summary>Called only after a trusted authenticated login. A bound archive cannot silently switch accounts.</summary>
    public void BindAccount(string accountId)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        Write(1024 * 1024, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                var bound = ReadBoundAccount();
                if (bound is not null && bound != accountId) throw new InvalidOperationException("This archive belongs to a different QQ account.");
                if (bound is not null) return true;
                _connection.Execute("BEGIN IMMEDIATE");
                try
                {
                    // A second connection may have bound the archive since the initial read.
                    bound = ReadBoundAccount();
                    if (bound is not null && bound != accountId) throw new InvalidOperationException("This archive belongs to a different QQ account.");
                    if (bound is null)
                    {
                        _connection.Execute("INSERT INTO archive_account VALUES(1,?)", accountId);
                        foreach (var descriptor in ReadLegacyGroupDescriptors(accountId))
                            WriteDescriptor(descriptor);
                    }
                    _connection.Execute("COMMIT");
                    _boundAccountId = accountId;
                    return true;
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
            }
        });
    }

    public void UpsertConversations(string accountId, IReadOnlyList<ConversationDescriptor> conversations, bool complete = false)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        ArgumentNullException.ThrowIfNull(conversations);
        if (conversations.Count > ConversationLimits.MaximumSelected) throw new ArgumentException("Conversation catalog is too large.", nameof(conversations));
        var entries = conversations.ToArray();
        if (entries.Any(value => value is null || value.Identity.AccountId != accountId))
            throw new ArgumentException("Conversation catalog account does not match.", nameof(conversations));
        if (entries.Select(value => value.Identity.ScopeKey).Distinct(StringComparer.Ordinal).Count() != entries.Length)
            throw new ArgumentException("Conversation catalog contains duplicate identities.", nameof(conversations));
        var bytes = entries.Sum(value => (long)Encoding.UTF8.GetByteCount(value.DisplayName) + Encoding.UTF8.GetByteCount(value.Remark ?? "") + 256);
        if (bytes > MaximumCatalogUtf8Bytes) throw new ArgumentException("Conversation catalog is too large.", nameof(conversations));
        Write(checked(bytes * 3 + 65536), () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                RequireBoundAccount(accountId);
                _connection.Execute("BEGIN IMMEDIATE");
                try
                {
                    if (complete) _connection.Execute("UPDATE conversations SET is_current=0 WHERE account_id=?", accountId);
                    foreach (var descriptor in entries) WriteDescriptor(descriptor);
                    _connection.Execute("COMMIT");
                    return true;
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
            }
        });
    }

    public IReadOnlyList<ArchiveConversation> GetConversations()
    {
        PrepareConversationIndexOnce();
        lock (_sync)
        {
            ThrowIfDisposed();
            var account = ReadBoundAccount();
            // An old archive has no proven account identity. Its group-only fallback remains available
            // through GetGroups(), but do not manufacture a QQ account to present a full directory.
            if (account is null) return [];
            var rows = _connection.Query("SELECT c.account_id,c.kind,c.peer_id,c.display_name,c.remark,c.is_current,c.last_activity_ticks," +
                "count(m.id),coalesce(sum(CASE WHEN m.sender_id<>? AND m.sent_ticks>coalesce(r.through_ticks,0) THEN 1 ELSE 0 END),0),max(m.sent_ticks)," +
                "coalesce(sum(CASE WHEN m.id IS NOT NULL AND m.sent_ticks>coalesce(s.through_ticks,0) THEN 1 ELSE 0 END),0) " +
                "FROM conversations c LEFT JOIN messages m ON m.group_id=c.scope_key LEFT JOIN conversation_read r ON r.scope_key=c.scope_key " +
                "LEFT JOIN conversation_summarized s ON s.scope_key=c.scope_key " +
                "WHERE c.account_id=? GROUP BY c.scope_key ORDER BY coalesce(max(m.sent_ticks),c.last_activity_ticks,0) DESC,c.scope_key LIMIT ?",
                account, account, ConversationLimits.MaximumSelected + 1);
            if (rows.Count > ConversationLimits.MaximumSelected) throw new InvalidDataException("Conversation catalog exceeds the local resource limit.");
            return rows.Select(row => new ArchiveConversation(
                new ConversationDescriptor(new ConversationRef(row[0]!, (ConversationKind)ParseLong(row[1]!), row[2]!), row[3]!, row[4], row[5] == "1", ParseTimestamp(row[6])),
                ParseLong(row[7]!), ParseLong(row[8]!), ParseTimestamp(row[9])) { UnsummarizedMessages = ParseLong(row[10]!) }).ToArray();
        }
    }

    private bool _conversationIndexAttempted;

    /// <summary>
    /// Covering index for the counted directory. The unread count reads sender_id, which
    /// message_scope lacks, so every directory read decrypted the whole message table
    /// (measured 14.5 s cold / 3 s warm on a 121k-message archive; 0.3 s with this index).
    /// That made a QQ connect outlast the startup restore budget. Additive and optional:
    /// a denied index write never turns a directory read into a failure.
    /// </summary>
    private void PrepareConversationIndexOnce()
    {
        long rows;
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_conversationIndexAttempted) return;
            _conversationIndexAttempted = true;
            if (_connection.Query("SELECT 1 FROM sqlite_master WHERE type='index' AND name='message_scope_reader'").Count != 0) return;
            rows = ParseLong(_connection.Query("SELECT count(*) FROM messages")[0][0]!);
        }
        try
        {
            Write(checked(16L * 1024 * 1024 + rows * 256), () =>
            {
                lock (_sync)
                {
                    ThrowIfDisposed();
                    _connection.Execute("CREATE INDEX IF NOT EXISTS message_scope_reader ON messages(group_id, sent_ticks, sender_id, id)");
                    return true;
                }
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException) { }
    }

    /// <summary>
    /// Directory rows only. Unlike <see cref="GetConversations"/> it never aggregates
    /// messages, which needs a full archive scan (~1 s on a large archive) under the
    /// archive lock; use it when only identities, names and activity are needed.
    /// </summary>
    public IReadOnlyList<ConversationDescriptor> GetConversationDescriptors()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            var account = ReadBoundAccount();
            if (account is null) return [];
            var rows = _connection.Query("SELECT account_id,kind,peer_id,display_name,remark,is_current,last_activity_ticks " +
                "FROM conversations WHERE account_id=? ORDER BY scope_key LIMIT ?", account, ConversationLimits.MaximumSelected + 1);
            if (rows.Count > ConversationLimits.MaximumSelected) throw new InvalidDataException("Conversation catalog exceeds the local resource limit.");
            return rows.Select(row => new ConversationDescriptor(new ConversationRef(row[0]!, (ConversationKind)ParseLong(row[1]!), row[2]!),
                row[3]!, row[4], row[5] == "1", ParseTimestamp(row[6]))).ToArray();
        }
    }

    // Match the message_scope index lexicographically. Expanding these ranges with
    // OR makes SQLite scan from the edge of the conversation on every page.
    internal const string ConversationCountFromSql =
        "SELECT count(*) FROM messages WHERE group_id=? AND (sent_ticks,id)>=(?,?)";
    internal const string OlderConversationPageSql =
        "FROM messages WHERE group_id=? AND (sent_ticks,id)<(?,?) ORDER BY sent_ticks DESC,id DESC LIMIT ?";

    /// <summary>
    /// Archived messages of one conversation from <paramref name="oldestMessageId"/> (inclusive) to the newest,
    /// in the inbox order (sent_ticks, id). Null when that message is not in the conversation.
    /// </summary>
    public long? CountConversationMessagesFrom(string scopeKey, string oldestMessageId)
    {
        ValidateScopeKey(scopeKey);
        if (oldestMessageId.Length is 0 or > 160 || oldestMessageId.Any(char.IsControl))
            throw new ArgumentException("Message cursor is invalid.", nameof(oldestMessageId));
        lock (_sync)
        {
            ThrowIfDisposed();
            EnsureScopeBelongsToAccount(scopeKey);
            var cursor = _connection.Query("SELECT sent_ticks FROM messages WHERE group_id=? AND id=?", scopeKey, oldestMessageId);
            if (cursor.Count != 1) return null;
            var ticks = ParseLong(cursor[0][0]!);
            var rows = _connection.Query(ConversationCountFromSql, scopeKey, ticks, oldestMessageId);
            return ParseLong(rows[0][0]!);
        }
    }

    /// <summary>Newest page, returned chronologically. Cursor IDs are opaque and must belong to the same conversation.</summary>
    public ArchiveConversationPage GetConversationPage(string scopeKey, string? beforeMessageId = null, int count = 100)
    {
        if (count is < 1 or > MaximumConversationPage) throw new ArgumentOutOfRangeException(nameof(count));
        ValidateScopeKey(scopeKey);
        if (beforeMessageId is not null && (beforeMessageId.Length > 160 || beforeMessageId.Any(char.IsControl)))
            throw new ArgumentException("Message cursor is invalid.", nameof(beforeMessageId));
        lock (_sync)
        {
            ThrowIfDisposed();
            EnsureScopeBelongsToAccount(scopeKey);
            var parameters = new List<object?> { scopeKey };
            var pageSql = "FROM messages WHERE group_id=? ORDER BY sent_ticks DESC,id DESC LIMIT ?";
            if (beforeMessageId is not null)
            {
                var cursor = _connection.Query("SELECT sent_ticks FROM messages WHERE group_id=? AND id=?", scopeKey, beforeMessageId);
                if (cursor.Count != 1) throw new ArgumentException("Message cursor does not belong to this conversation.", nameof(beforeMessageId));
                pageSql = OlderConversationPageSql;
                parameters.Add(ParseLong(cursor[0][0]!));
                parameters.Add(beforeMessageId);
            }
            parameters.Add(count + 1);
            // The extra row only signals another page. Never charge or fetch its payload here.
            var metadata = _connection.Query("SELECT octet_length(payload) " + pageSql, parameters.ToArray());
            if (metadata.Take(count).Sum(row => ParseLong(row[0]!)) > MaximumFullReadPayloadBytes) throw new FullScopeReadLimitException();
            parameters[^1] = count;
            var rows = _connection.Query("SELECT payload " + pageSql, parameters.ToArray());
            var hasOlder = metadata.Count > count && rows.Count == count;
            var result = rows.Select(row => StoredMessageCodec.Decode(row[0]!)).Reverse().ToArray();
            if (result.Any(message => message.GroupId != scopeKey)) throw new InvalidDataException("Archive payload does not match its conversation index.");
            return new ArchiveConversationPage(ResolveMentionDisplayNamesLocked(result), hasOlder ? result[0].MessageId : null);
        }
    }

    /// <summary>Reads one archived message and its nearest neighbors without updating unread state.</summary>
    public ArchiveConversationMessageContext? ReadConversationMessageContext(string accountId, string? scopeKey,
        string messageId, int neighbors = 16)
    {
        if (neighbors is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(neighbors));
        if (!IsConversationContextMessageId(messageId)) return null;
        if (scopeKey is not null) ValidateScopeKey(scopeKey);
        lock (_sync)
        {
            var location = ReadStorageMessageLocation(accountId, messageId);
            if (location is null || scopeKey is not null && scopeKey != location.ScopeKey) return null;
            return ReadConversationContextLocked(location.ScopeKey, messageId, location.SentUtc.UtcTicks, neighbors);
        }
    }

    /// <summary>Locates exact batch sources in a single conversation without changing unread state.</summary>
    public ArchiveConversationMessageContext? ReadConversationMessageBatchContext(string accountId, string scopeKey,
        IReadOnlyList<string> messageIds, string? requestedAnchor = null, CancellationToken cancellationToken = default)
    {
        ValidateScopeKey(scopeKey);
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            EnsureScopeBelongsToAccount(scopeKey);
            var sources = new List<(string Id, long Ticks)>();
            foreach (var chunk in messageIds.Where(IsConversationContextMessageId).Distinct(StringComparer.Ordinal)
                .Chunk(MaximumConversationPage))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var placeholders = string.Join(",", Enumerable.Repeat("?", chunk.Length));
                var rows = _connection.Query($"SELECT id,sent_ticks FROM messages WHERE group_id=? AND id IN ({placeholders})",
                    [scopeKey, .. chunk]);
                foreach (var row in rows) sources.Add((row[0]!, ParseLong(row[1]!)));
            }
            cancellationToken.ThrowIfCancellationRequested();
            var ordered = sources.OrderBy(source => source.Ticks).ThenBy(source => source.Id, StringComparer.Ordinal).ToArray();
            if (ordered.Length == 0) return null;

            var requestedIndex = Array.FindIndex(ordered, source => source.Id == requestedAnchor);
            var anchor = requestedIndex >= 0 ? ordered[requestedIndex] : ordered[^1];
            var oldestSourceToInclude = requestedIndex < 0 && ordered.Length > 1 ? ordered[0].Id : null;
            var context = ReadConversationContextLocked(scopeKey, anchor.Id, anchor.Ticks, 16, oldestSourceToInclude);
            var orderedIds = ordered.Select(source => source.Id).ToArray();
            var sourceIds = orderedIds.ToHashSet(StringComparer.Ordinal);
            return context with
            {
                AnchorMessageId = requestedIndex >= 0 ? anchor.Id
                    : context.Page.Messages.First(message => sourceIds.Contains(message.MessageId)).MessageId,
                BatchMessageIds = orderedIds
            };
        }
    }

    private static bool IsConversationContextMessageId(string messageId) =>
        !string.IsNullOrWhiteSpace(messageId) && messageId.Length <= 160 && !messageId.Any(char.IsControl);

    private ArchiveConversationMessageContext ReadConversationContextLocked(string scopeKey, string messageId,
        long ticks, int neighbors, string? oldestSourceToInclude = null)
    {
        EnsureScopeBelongsToAccount(scopeKey);
        var olderLimit = oldestSourceToInclude is null ? neighbors : MaximumConversationPage - neighbors - 1;
        var older = _connection.Query("SELECT id,length(CAST(payload AS BLOB)) FROM messages " +
            "WHERE group_id=? AND (sent_ticks,id)<(?,?) ORDER BY sent_ticks DESC,id DESC LIMIT ?",
            scopeKey, ticks, messageId, olderLimit + 1);
        var newer = _connection.Query("SELECT id,length(CAST(payload AS BLOB)) FROM messages " +
            "WHERE group_id=? AND (sent_ticks,id)>=(?,?) ORDER BY sent_ticks,id LIMIT ?",
            scopeKey, ticks, messageId, neighbors + 1);
        var olderCount = neighbors;
        if (oldestSourceToInclude is not null)
        {
            olderCount = olderLimit;
            for (var index = 0; index < older.Count; index++)
            {
                if (older[index][0] != oldestSourceToInclude) continue;
                olderCount = Math.Min(olderLimit, index + 1 + neighbors);
                break;
            }
            if (older.Take(olderCount).Concat(newer).Sum(row => ParseLong(row[1]!)) > MaximumFullReadPayloadBytes)
                olderCount = neighbors;
        }
        var included = older.Take(olderCount).Concat(newer).ToArray();
        if (included.Sum(row => ParseLong(row[1]!)) > MaximumFullReadPayloadBytes)
            throw new FullScopeReadLimitException();
        var placeholders = string.Join(",", Enumerable.Repeat("?", included.Length));
        var messages = _connection.Query($"SELECT payload FROM messages WHERE id IN ({placeholders}) " +
            "ORDER BY sent_ticks,id", included.Select(row => (object?)row[0]).ToArray())
            .Select(row => StoredMessageCodec.Decode(row[0]!)).ToArray();
        if (messages.Any(message => message.GroupId != scopeKey) ||
            !messages.Any(message => message.MessageId == messageId))
            throw new InvalidDataException("Archive payload does not match its conversation index.");
        return new(scopeKey, new(ResolveMentionDisplayNamesLocked(messages),
            older.Count > olderCount ? messages[0].MessageId : null));
    }

    /// <summary>
    /// Records that a background AI summary has read this conversation up to the given send time. Only
    /// moves forward. Local bookkeeping; it touches no message and no QQ state.
    /// </summary>
    public void MarkConversationSummarized(string scopeKey, DateTimeOffset throughUtc)
    {
        ValidateScopeKey(scopeKey);
        if (throughUtc == default) throw new ArgumentException("Summary timestamp is invalid.", nameof(throughUtc));
        Write(65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                EnsureScopeBelongsToAccount(scopeKey);
                _connection.Execute("INSERT INTO conversation_summarized VALUES(?,?) ON CONFLICT(scope_key) DO UPDATE SET through_ticks=max(through_ticks,excluded.through_ticks)", scopeKey, throughUtc.UtcTicks);
                return true;
            }
        });
    }

    /// <summary>
    /// Local unread marker only. This never emits a QQ read receipt or network request.
    /// Returns false, without a write, when the stored marker already covers <paramref name="throughUtc"/>.
    /// </summary>
    public bool MarkConversationRead(string scopeKey, DateTimeOffset throughUtc)
    {
        ValidateScopeKey(scopeKey);
        if (throughUtc == default) throw new ArgumentException("Read timestamp is invalid.", nameof(throughUtc));
        lock (_sync)
        {
            ThrowIfDisposed();
            EnsureScopeBelongsToAccount(scopeKey);
            // Reopening an already read conversation is the common case: skip the synchronous write.
            var stored = _connection.Query("SELECT through_ticks FROM conversation_read WHERE scope_key=?", scopeKey);
            if (stored.Count == 1 && ParseLong(stored[0][0]!) >= throughUtc.UtcTicks) return false;
        }
        return Write(65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                EnsureScopeBelongsToAccount(scopeKey);
                _connection.Execute("INSERT INTO conversation_read VALUES(?,?) ON CONFLICT(scope_key) DO UPDATE SET through_ticks=max(through_ticks,excluded.through_ticks)", scopeKey, throughUtc.UtcTicks);
                return true;
            }
        });
    }

    public void SaveHistoryCheckpoint(string scopeKey, DateTimeOffset startUtc, DateTimeOffset endUtc, string? olderCursor, bool completed, string status)
    {
        ValidateCheckpoint(scopeKey, startUtc, endUtc);
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        if (status.Length > 256 || status.Any(char.IsControl)) throw new ArgumentException("Checkpoint status is invalid.", nameof(status));
        if (olderCursor is not null && (olderCursor.Length > 256 || olderCursor.Any(char.IsControl))) throw new ArgumentException("History cursor is invalid.", nameof(olderCursor));
        Write(65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                EnsureScopeBelongsToAccount(scopeKey);
                _connection.Execute("INSERT INTO history_checkpoints VALUES(?,?,?,?,?,?) ON CONFLICT(scope_key,start_ticks,end_ticks) DO UPDATE SET older_cursor=excluded.older_cursor,completed=excluded.completed,status=excluded.status",
                    scopeKey, startUtc.UtcTicks, endUtc.UtcTicks, olderCursor, completed ? 1 : 0, status);
                return true;
            }
        });
    }

    public ArchiveHistoryCheckpoint? GetHistoryCheckpoint(string scopeKey, DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        ValidateCheckpoint(scopeKey, startUtc, endUtc);
        lock (_sync)
        {
            ThrowIfDisposed();
            EnsureScopeBelongsToAccount(scopeKey);
            var row = _connection.Query("SELECT older_cursor,completed,status FROM history_checkpoints WHERE scope_key=? AND start_ticks=? AND end_ticks=?", scopeKey, startUtc.UtcTicks, endUtc.UtcTicks).FirstOrDefault();
            return row is null ? null : new ArchiveHistoryCheckpoint(row[0], row[1] == "1", row[2]!);
        }
    }

    /// <summary>Terminal receipt for one exact previously requested interval. No message or cursor is read.</summary>
    public ArchiveTimelineReceipt? GetExactHistoryRequestReceipt(string scopeKey, DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        ValidateCheckpoint(scopeKey, startUtc, endUtc);
        lock (_sync)
        {
            ThrowIfDisposed();
            EnsureScopeBelongsToAccount(scopeKey);
            var row = _connection.Query("SELECT group_id,start_ticks,end_ticks,kind,status,observed_ticks FROM coverage " +
                "WHERE group_id=? AND start_ticks=? AND end_ticks=? AND ((kind=? AND status=?) OR kind=?) " +
                "ORDER BY observed_ticks DESC,rowid DESC LIMIT 1", scopeKey, startUtc.UtcTicks, endUtc.UtcTicks,
                TimelineFinishedKind, TimelineFinishedStatus, TimelineOutcomeKind).FirstOrDefault();
            return row is not null && TryReadTimelineReceipt(row, out var receipt) ? receipt : null;
        }
    }

    /// <summary>
    /// Exact requested windows whose latest terminal receipt is paused or failed (the windows
    /// <see cref="GetExactHistoryRequestReceipt"/> accepts for a retry), newest first. Metadata only.
    /// </summary>
    public IReadOnlyList<ArchiveTimelineReceipt> ListUnfinishedHistoryRequests(IReadOnlyCollection<string> scopeKeys,
        DateTimeOffset sinceUtc, int maximum)
    {
        ArgumentNullException.ThrowIfNull(scopeKeys);
        if (maximum is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(maximum));
        lock (_sync)
        {
            ThrowIfDisposed();
            var found = new List<ArchiveTimelineReceipt>();
            foreach (var batch in scopeKeys.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Chunk(ConversationScopeBatchSize))
            {
                foreach (var id in batch) ValidateScopeKey(id);
                EnsureScopesBelongToAccount(batch);
                var slots = string.Join(',', batch.Select(_ => '?'));
                var parameters = batch.Cast<object?>().ToList();
                parameters.Add(sinceUtc.UtcTicks); parameters.Add(TimelineFinishedKind); parameters.Add(TimelineFinishedStatus); parameters.Add(TimelineOutcomeKind);
                var latest = new HashSet<(string, string, string)>();
                foreach (var row in _connection.Query($"SELECT group_id,start_ticks,end_ticks,kind,status,observed_ticks FROM coverage " +
                    $"WHERE group_id IN ({slots}) AND end_ticks>? AND ((kind=? AND status=?) OR kind=?) ORDER BY observed_ticks DESC,rowid DESC",
                    parameters.ToArray()))
                {
                    // Only the newest terminal receipt of each exact window counts, as in a retry.
                    if (!latest.Add((row[0]!, row[1]!, row[2]!))) continue;
                    if (TryReadTimelineReceipt(row, out var receipt) &&
                        receipt!.State is ArchiveTimelineReceiptState.Paused or ArchiveTimelineReceiptState.Failed) found.Add(receipt);
                }
            }
            return found.OrderByDescending(item => item.ObservedUtc).Take(maximum).ToArray();
        }
    }

    /// <summary>
    /// Bounded checkpoint-window metadata only. Cursor values and messages stay
    /// in the archive; exact old windows can later resume via GetHistoryCheckpoint.
    /// Older candidates beyond the bound are an optional optimization, never
    /// coverage: the startup planner still requests every uncovered remainder.
    /// </summary>
    public IReadOnlyList<ArchiveResumableHistoryWindow> GetResumableHistoryWindows(string scopeKey,
        DateTimeOffset startUtc, DateTimeOffset endUtc, CancellationToken cancellationToken = default)
    {
        ValidateCheckpoint(scopeKey, startUtc, endUtc);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            var account = ReadBoundAccount() ?? throw new InvalidOperationException("History continuation requires a bound account.");
            EnsureScopeBelongsToAccount(scopeKey);
            if (_connection.Query("SELECT 1 FROM conversations WHERE scope_key=? AND account_id=?", scopeKey, account).Count != 1)
                throw new InvalidOperationException("History continuation scope is not in the verified catalog.");
            var rows = _connection.Query("SELECT start_ticks,end_ticks FROM history_checkpoints WHERE scope_key=? " +
                "AND start_ticks>=? AND end_ticks<=? AND completed=0 AND older_cursor IS NOT NULL AND length(older_cursor)>0 " +
                "ORDER BY end_ticks DESC,start_ticks LIMIT ?", scopeKey, startUtc.UtcTicks, endUtc.UtcTicks, MaximumResumableHistoryWindows);
            var windows = new List<ArchiveResumableHistoryWindow>(rows.Count);
            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var start = new DateTimeOffset(ParseLong(row[0]!), TimeSpan.Zero);
                var end = new DateTimeOffset(ParseLong(row[1]!), TimeSpan.Zero);
                if (start < startUtc || end > endUtc || end <= start) throw new InvalidDataException("Invalid continuation window metadata.");
                windows.Add(new(scopeKey, start, end));
            }
            return windows.AsReadOnly();
        }
    }

    private string? ReadBoundAccount()
    {
        if (_boundAccountId is not null) return _boundAccountId;
        var account = _connection.Query("SELECT account_id FROM archive_account WHERE singleton=1").FirstOrDefault()?[0];
        if (!string.IsNullOrEmpty(account)) _boundAccountId = account;
        return account;
    }

    private void RequireBoundAccount(string accountId)
    {
        var bound = ReadBoundAccount();
        if (string.IsNullOrEmpty(bound) || bound != accountId)
            throw new InvalidOperationException("The authenticated QQ account does not own this archive.");
    }

    private void EnsureMessageAccount(CanonicalMessage message) => EnsureMessageAccount(message, ReadBoundAccount());

    private static void EnsureMessageAccount(CanonicalMessage message, string? bound)
    {
        if (bound is null)
        {
            if (message.Conversation is not null) throw new InvalidOperationException("Bind the authenticated QQ account before live ingestion.");
            return; // Legacy group-only imports remain readable; live code binds before ingestion.
        }
        if (message.Conversation?.AccountId != bound) throw new InvalidOperationException("Incoming message does not identify the archive's authenticated QQ account.");
    }

    private void UpsertMessageConversation(CanonicalMessage firstMessage, long lastActivityTicks)
    {
        var identity = firstMessage.Conversation!;
        _connection.Execute("INSERT INTO conversations VALUES(?,?,?,?,?,?,1,?) ON CONFLICT(scope_key) DO UPDATE SET last_activity_ticks=max(coalesce(last_activity_ticks,0),excluded.last_activity_ticks)",
            identity.ScopeKey, identity.AccountId, (int)identity.Kind, identity.PeerId, firstMessage.GroupDisplayName, null, lastActivityTicks);
    }

    private void WriteDescriptor(ConversationDescriptor descriptor)
    {
        var identity = descriptor.Identity;
        _connection.Execute("INSERT INTO conversations VALUES(?,?,?,?,?,?,?,?) ON CONFLICT(scope_key) DO UPDATE SET display_name=excluded.display_name,remark=excluded.remark,is_current=excluded.is_current,last_activity_ticks=CASE WHEN excluded.last_activity_ticks IS NULL THEN last_activity_ticks WHEN last_activity_ticks IS NULL THEN excluded.last_activity_ticks ELSE max(last_activity_ticks,excluded.last_activity_ticks) END",
            identity.ScopeKey, identity.AccountId, (int)identity.Kind, identity.PeerId, descriptor.DisplayName, descriptor.Remark, descriptor.IsCurrent ? 1 : 0, descriptor.LastActivityUtc?.UtcTicks);
    }

    private IReadOnlyList<ConversationDescriptor> ReadLegacyGroupDescriptors(string accountId)
    {
        var rows = _connection.Query("SELECT group_id,max(sent_ticks) FROM messages WHERE group_id NOT LIKE 'qqdm:%' GROUP BY group_id LIMIT ?", ConversationLimits.MaximumSelected + 1);
        if (rows.Count > ConversationLimits.MaximumSelected) throw new InvalidDataException("Legacy conversation catalog exceeds the local resource limit.");
        var result = new List<ConversationDescriptor>();
        foreach (var row in rows)
        {
            if (row[0]!.Length > 20 || row[0]!.Any(character => character is < '0' or > '9')) continue;
            var latest = _connection.Query("SELECT payload FROM messages WHERE group_id=? ORDER BY sent_ticks DESC,id DESC LIMIT 1", row[0]!);
            var message = StoredMessageCodec.Decode(latest[0][0]!);
            result.Add(new ConversationDescriptor(new ConversationRef(accountId, ConversationKind.Group, row[0]!), message.GroupDisplayName, lastActivityUtc: ParseTimestamp(row[1])));
        }
        return result;
    }

    private void EnsureScopeBelongsToAccount(string scopeKey)
    {
        var bound = ReadBoundAccount();
        EnsurePrivateScopeBelongsToAccount(scopeKey, bound);
        var owner = _connection.Query("SELECT account_id FROM conversations WHERE scope_key=?", scopeKey).FirstOrDefault()?[0];
        if (owner is not null && owner != bound) throw new InvalidOperationException("Conversation belongs to another QQ account.");
    }

    private void EnsureScopesBelongToAccount(IReadOnlyCollection<string> scopeKeys, CancellationToken token = default)
    {
        var bound = ReadBoundAccount();
        foreach (var batch in scopeKeys.Chunk(ConversationScopeBatchSize))
        {
            token.ThrowIfCancellationRequested();
            foreach (var scopeKey in batch) EnsurePrivateScopeBelongsToAccount(scopeKey, bound);
            var slots = string.Join(',', batch.Select(_ => '?'));
            // A legacy group can lack a directory row. Reject any known foreign owner.
            if (_connection.Query($"SELECT 1 FROM conversations WHERE scope_key IN ({slots}) AND account_id IS NOT ? LIMIT 1",
                batch.Cast<object?>().Append(bound).ToArray()).Count != 0)
                throw new InvalidOperationException("Conversation belongs to another QQ account.");
        }
    }

    private static void EnsurePrivateScopeBelongsToAccount(string scopeKey, string? account)
    {
        if (!scopeKey.StartsWith("qqdm:", StringComparison.Ordinal)) return;
        var parts = scopeKey.Split(':');
        if (account is null || parts.Length != 3 || parts[1] != account)
            throw new InvalidOperationException("Private conversation belongs to another QQ account.");
        _ = new ConversationRef(parts[1], ConversationKind.Private, parts[2]);
    }

    private static void ValidateScopeKey(string scopeKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKey);
        if (scopeKey.Length > 160 || scopeKey.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is ':' or '_' or '-' or '.' or '@' or '/')))
            throw new ArgumentException("Conversation scope key is invalid.", nameof(scopeKey));
    }

    private static void ValidateCheckpoint(string scopeKey, DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        ValidateScopeKey(scopeKey);
        if (startUtc == default || endUtc <= startUtc) throw new ArgumentException("History checkpoint time range is invalid.");
    }

    private static DateTimeOffset? ParseTimestamp(string? value) => value is null ? null : new DateTimeOffset(ParseLong(value), TimeSpan.Zero);
}
