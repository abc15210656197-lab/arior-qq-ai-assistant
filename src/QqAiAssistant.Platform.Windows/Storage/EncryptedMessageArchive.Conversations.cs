using System.Text;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record ArchiveConversation(ConversationDescriptor Descriptor, long Messages, long UnreadMessages, DateTimeOffset? LastMessageUtc);
public sealed record ArchiveConversationPage(IReadOnlyList<CanonicalMessage> Messages, string? OlderCursor);
public sealed record ArchiveHistoryCheckpoint(string? OlderCursor, bool Completed, string Status);
public sealed record ArchiveResumableHistoryWindow(string ScopeKey, DateTimeOffset StartUtc, DateTimeOffset EndUtc);

public sealed partial class EncryptedMessageArchive
{
    private const int MaximumCatalogUtf8Bytes = 4 * 1024 * 1024;
    private const int MaximumConversationPage = 500;
    public const int MaximumResumableHistoryWindows = 512;

    private void InitializeConversations()
    {
        // All changes are additive. Existing message IDs, payloads, and schema version remain untouched.
        _connection.Execute("CREATE TABLE IF NOT EXISTS archive_account(singleton INTEGER PRIMARY KEY CHECK(singleton=1), account_id TEXT NOT NULL)");
        _connection.Execute("CREATE TABLE IF NOT EXISTS conversations(scope_key TEXT PRIMARY KEY, account_id TEXT NOT NULL, kind INTEGER NOT NULL, peer_id TEXT NOT NULL, display_name TEXT NOT NULL, remark TEXT, is_current INTEGER NOT NULL, last_activity_ticks INTEGER)");
        _connection.Execute("CREATE TABLE IF NOT EXISTS conversation_read(scope_key TEXT PRIMARY KEY, through_ticks INTEGER NOT NULL)");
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
                    _connection.Execute("INSERT INTO archive_account VALUES(1,?)", accountId);
                    foreach (var descriptor in ReadLegacyGroupDescriptors(accountId))
                        WriteDescriptor(descriptor);
                    _connection.Execute("COMMIT");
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
                "count(m.id),coalesce(sum(CASE WHEN m.sender_id<>? AND m.sent_ticks>coalesce(r.through_ticks,0) THEN 1 ELSE 0 END),0),max(m.sent_ticks) " +
                "FROM conversations c LEFT JOIN messages m ON m.group_id=c.scope_key LEFT JOIN conversation_read r ON r.scope_key=c.scope_key " +
                "WHERE c.account_id=? GROUP BY c.scope_key ORDER BY coalesce(max(m.sent_ticks),c.last_activity_ticks,0) DESC,c.scope_key LIMIT ?",
                account, account, ConversationLimits.MaximumSelected + 1);
            if (rows.Count > ConversationLimits.MaximumSelected) throw new InvalidDataException("Conversation catalog exceeds the local resource limit.");
            return rows.Select(row => new ArchiveConversation(
                new ConversationDescriptor(new ConversationRef(row[0]!, (ConversationKind)ParseLong(row[1]!), row[2]!), row[3]!, row[4], row[5] == "1", ParseTimestamp(row[6])),
                ParseLong(row[7]!), ParseLong(row[8]!), ParseTimestamp(row[9]))).ToArray();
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

    /// <summary>Newest page, returned chronologically. Cursor IDs are opaque and must belong to the same conversation.</summary>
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
            var rows = _connection.Query("SELECT count(*) FROM messages WHERE group_id=? AND (sent_ticks>? OR (sent_ticks=? AND id>=?))",
                scopeKey, ticks, ticks, oldestMessageId);
            return ParseLong(rows[0][0]!);
        }
    }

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
            var where = "group_id=?";
            if (beforeMessageId is not null)
            {
                var cursor = _connection.Query("SELECT sent_ticks FROM messages WHERE group_id=? AND id=?", scopeKey, beforeMessageId);
                if (cursor.Count != 1) throw new ArgumentException("Message cursor does not belong to this conversation.", nameof(beforeMessageId));
                where += " AND (sent_ticks<? OR (sent_ticks=? AND id<?))";
                parameters.Add(ParseLong(cursor[0][0]!));
                parameters.Add(ParseLong(cursor[0][0]!));
                parameters.Add(beforeMessageId);
            }
            parameters.Add(count + 1);
            var metadata = _connection.Query($"SELECT id,length(CAST(payload AS BLOB)) FROM messages WHERE {where} ORDER BY sent_ticks DESC,id DESC LIMIT ?", parameters.ToArray());
            if (metadata.Sum(row => ParseLong(row[1]!)) > MaximumFullReadPayloadBytes) throw new FullScopeReadLimitException();
            var rows = _connection.Query($"SELECT payload FROM messages WHERE {where} ORDER BY sent_ticks DESC,id DESC LIMIT ?", parameters.ToArray());
            var hasOlder = rows.Count > count;
            var result = rows.Take(count).Select(row => StoredMessageCodec.Decode(row[0]!)).Reverse().ToArray();
            if (result.Any(message => message.GroupId != scopeKey)) throw new InvalidDataException("Archive payload does not match its conversation index.");
            return new ArchiveConversationPage(result, hasOlder ? result[0].MessageId : null);
        }
    }

    /// <summary>Local unread marker only. This never emits a QQ read receipt or network request.</summary>
    public void MarkConversationRead(string scopeKey, DateTimeOffset throughUtc)
    {
        ValidateScopeKey(scopeKey);
        if (throughUtc == default) throw new ArgumentException("Read timestamp is invalid.", nameof(throughUtc));
        Write(65536, () =>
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

    private string? ReadBoundAccount() => _connection.Query("SELECT account_id FROM archive_account WHERE singleton=1").FirstOrDefault()?[0];

    private void RequireBoundAccount(string accountId)
    {
        if (ReadBoundAccount() != accountId) throw new InvalidOperationException("The authenticated QQ account does not own this archive.");
    }

    private void EnsureMessageAccount(CanonicalMessage message)
    {
        var bound = ReadBoundAccount();
        if (bound is null)
        {
            if (message.Conversation is not null) throw new InvalidOperationException("Bind the authenticated QQ account before live ingestion.");
            return; // Legacy group-only imports remain readable; live code binds before ingestion.
        }
        if (message.Conversation?.AccountId != bound) throw new InvalidOperationException("Incoming message does not identify the archive's authenticated QQ account.");
    }

    private void UpsertMessageConversation(CanonicalMessage message)
    {
        var identity = message.Conversation!;
        _connection.Execute("INSERT INTO conversations VALUES(?,?,?,?,?,?,1,?) ON CONFLICT(scope_key) DO UPDATE SET last_activity_ticks=max(coalesce(last_activity_ticks,0),excluded.last_activity_ticks)",
            identity.ScopeKey, identity.AccountId, (int)identity.Kind, identity.PeerId, message.GroupDisplayName, null, message.ServerTimestampUtc.UtcTicks);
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
        if (scopeKey.StartsWith("qqdm:", StringComparison.Ordinal))
        {
            var parts = scopeKey.Split(':');
            if (bound is null || parts.Length != 3 || parts[1] != bound) throw new InvalidOperationException("Private conversation belongs to another QQ account.");
            _ = new ConversationRef(parts[1], ConversationKind.Private, parts[2]);
        }
        var owner = _connection.Query("SELECT account_id FROM conversations WHERE scope_key=?", scopeKey).FirstOrDefault()?[0];
        if (owner is not null && owner != bound) throw new InvalidOperationException("Conversation belongs to another QQ account.");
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
