using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.Platform.Windows.Storage;

/// <summary>
/// <paramref name="MessageBytes"/> is an estimate from a bounded sample of stored message rows;
/// <paramref name="FileBytes"/> sums the retained originals whose source message is in this conversation.
/// </summary>
public sealed record ArchiveStorageConversation(string ScopeKey, string Name, long Messages,
    DateTimeOffset? OldestUtc, DateTimeOffset? NewestUtc, DateTimeOffset? ClearedBeforeUtc,
    long MessageBytes = 0, long FileBytes = 0);
public sealed record ArchiveStorageMetadata(IReadOnlyList<ArchiveStorageConversation> Conversations,
    long MessageBytes, long ObservationBytes, long ChatBytes, long ChatTurns, long ParsedBytes,
    long ParsedUnits, long FreePageBytes, bool LogicalBytesComplete = true);
public sealed record ArchiveStorageMessageLocation(string ScopeKey, DateTimeOffset SentUtc);
public sealed record ArchiveStorageDeleteResult(long Messages, long ChatTurns, long LogicalBytes);
public sealed class ArchiveStoragePlanException(string message, string code = "stale_plan") : InvalidOperationException(message)
{
    public string Code { get; } = code;
}

/// <summary>Opaque, account-bound exact preview. Candidate identities never come from the UI.</summary>
public sealed class ArchiveStorageDeletePlan
{
    internal ArchiveStorageDeletePlan(EncryptedMessageArchive owner, string accountId, string[] groups,
        DateTimeOffset cutoff, bool messages, bool chats, string? protectedChat, string signature,
        long messageCount, long protectedMessages, long turnCount, long bytes)
    {
        Owner = owner; AccountId = accountId; Groups = groups; Cutoff = cutoff; DeleteMessages = messages;
        DeleteChats = chats; ProtectedChat = protectedChat; Signature = signature;
        Messages = messageCount; ProtectedMessages = protectedMessages; ChatTurns = turnCount; LogicalBytes = bytes;
    }
    internal EncryptedMessageArchive Owner { get; }
    internal string AccountId { get; }
    internal string[] Groups { get; }
    internal DateTimeOffset Cutoff { get; }
    internal bool DeleteMessages { get; }
    internal bool DeleteChats { get; }
    internal string? ProtectedChat { get; }
    internal string Signature { get; }
    internal bool Executed { get; set; }
    public long Messages { get; }
    public long ProtectedMessages { get; }
    public long ChatTurns { get; }
    public long LogicalBytes { get; }
}

public sealed partial class EncryptedMessageArchive
{
    private void InitializeStorageManagement() => _connection.Execute(
        "CREATE TABLE IF NOT EXISTS manual_retention(scope_key TEXT PRIMARY KEY,cutoff_ticks INTEGER NOT NULL,recorded_ticks INTEGER NOT NULL)");

    public ArchiveStorageMetadata ReadStorageMetadata(string accountId, CancellationToken token = default)
    {
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId); token.ThrowIfCancellationRequested();
            // Aggregate the covering time index once. Joining the raw message table and
            // evaluating payload lengths here used to hold intake's lock for minutes on old archives.
            var rows = _connection.Query("WITH message_totals AS (SELECT group_id,count(*) AS total,min(sent_ticks) AS oldest,max(sent_ticks) AS newest " +
                "FROM messages INDEXED BY message_scope GROUP BY group_id) " +
                "SELECT c.scope_key,c.display_name,coalesce(m.total,0),m.oldest,m.newest,r.cutoff_ticks " +
                "FROM conversations c LEFT JOIN message_totals m ON m.group_id=c.scope_key LEFT JOIN manual_retention r ON r.scope_key=c.scope_key " +
                "WHERE c.account_id=? ORDER BY c.display_name,c.scope_key", accountId);
            // Retained originals per conversation: one primary-key lookup per library entry, no message bodies.
            var files = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var row in _connection.Query("""
                SELECT group_id,coalesce(sum(original_bytes),0) FROM (
                    SELECT DISTINCT m.group_id AS group_id,l.blob_id AS blob_id,l.original_bytes AS original_bytes FROM attachment_library l
                    JOIN messages m ON m.id = CASE WHEN json_valid(l.manifest) THEN json_extract(l.manifest,'$.SourceMessageId') END
                    WHERE l.account_id=? AND l.blob_id IS NOT NULL AND l.original_bytes>0
                ) GROUP BY group_id
                """, accountId))
                files[row[0]!] = ParseLong(row[1]!);
            token.ThrowIfCancellationRequested();
            var conversations = rows.Select(row =>
            {
                token.ThrowIfCancellationRequested();
                var messages = ParseLong(row[2]!);
                return new ArchiveStorageConversation(row[0]!, row[1]!, messages,
                    StorageTimestamp(row[3]), StorageTimestamp(row[4]), StorageTimestamp(row[5]),
                    EstimateConversationMessageBytesLocked(row[0]!, messages), files.GetValueOrDefault(row[0]!));
            }).ToArray();
            // These older tables have no separately persisted byte counters. Unknown is
            // explicit, never a fabricated zero or an uninterruptible full-body scan.
            var chats = _connection.Query("""
                SELECT count(*),coalesce(sum(t.payload_bytes+coalesce(p.payload_bytes,0)+coalesce(a.payload_bytes,0)),0)
                FROM chat_turns t JOIN chat_sessions s ON s.session_id=t.session_id
                LEFT JOIN chat_turn_progress p ON p.turn_sequence=t.sequence
                LEFT JOIN chat_turn_academic a ON a.turn_sequence=t.sequence WHERE s.account_id=?
                """, accountId)[0];
            var parsedUnits = ParseLong(_connection.Query("SELECT count(*) FROM attachment_units u JOIN attachments a ON a.id=u.attachment_id WHERE a.account_id=?", accountId)[0][0]!);
            token.ThrowIfCancellationRequested();
            return new(Array.AsReadOnly(conversations), 0, 0, ParseLong(chats[1]!), ParseLong(chats[0]!),
                0, parsedUnits, checked(StorageScalar("PRAGMA freelist_count") * StorageScalar("PRAGMA page_size")), LogicalBytesComplete: false);
        }
    }

    public ArchiveStorageMessageLocation? ReadStorageMessageLocation(string accountId, string messageId)
    {
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            var row = _connection.Query("SELECT m.group_id,m.sent_ticks FROM messages m JOIN conversations c ON c.scope_key=m.group_id WHERE c.account_id=? AND m.id=?", accountId, messageId).FirstOrDefault();
            return row is null ? null : new(row[0]!, StorageTimestamp(row[1])!.Value);
        }
    }

    public DateTimeOffset? GetManuallyClearedBefore(string scopeKey)
    {
        ValidateScopeKey(scopeKey);
        lock (_sync)
        {
            ThrowIfDisposed(); EnsureScopeBelongsToAccount(scopeKey);
            return StorageTimestamp(_connection.Query("SELECT cutoff_ticks FROM manual_retention WHERE scope_key=?", scopeKey).FirstOrDefault()?[0]);
        }
    }

    private Dictionary<string, long> ReadManualRetentionCutoffsLocked(IEnumerable<string> scopeKeys)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var batch in scopeKeys.Distinct(StringComparer.Ordinal).Chunk(ConversationScopeBatchSize))
        {
            var slots = string.Join(',', batch.Select(_ => '?'));
            foreach (var row in _connection.Query($"SELECT scope_key,cutoff_ticks FROM manual_retention WHERE scope_key IN ({slots})",
                batch.Cast<object?>().ToArray()))
                result.Add(row[0]!, ParseLong(row[1]!));
        }
        return result;
    }

    public ArchiveStorageDeletePlan PreviewStorageDeletion(string accountId, IReadOnlyList<string> conversationIds,
        DateTimeOffset cutoffUtc, bool deleteMessages, bool deleteChats, string? protectedChatSessionId = null,
        CancellationToken token = default)
    {
        if (cutoffUtc == default || cutoffUtc > DateTimeOffset.UtcNow || conversationIds.Count > 5000)
            throw new ArgumentException("Invalid storage cleanup range.");
        var groups = conversationIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (groups.Length == 0 && deleteMessages) throw new ArgumentException("Explicit conversation identities are required.");
        if (protectedChatSessionId is not null) ValidateChatId(protectedChatSessionId);
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            foreach (var group in groups) ValidateStorageConversationLocked(accountId, group);
            var candidates = CaptureStorageCandidates(accountId, groups, cutoffUtc, deleteMessages, deleteChats, protectedChatSessionId, token);
            return new(this, accountId, groups, cutoffUtc, deleteMessages, deleteChats, protectedChatSessionId,
                candidates.Signature, candidates.MessageRows.Count, candidates.ProtectedMessages,
                candidates.ChatRows.Sum(row => ParseLong(row[2]!)), candidates.Bytes);
        }
    }

    public void ValidateStorageDeletion(ArchiveStorageDeletePlan plan, CancellationToken token = default)
    {
        lock (_sync) { ThrowIfDisposed(); _ = ValidateStoragePlanLocked(plan, token); }
    }

    public ArchiveStorageDeleteResult ExecuteStorageDeletion(ArchiveStorageDeletePlan plan, CancellationToken token = default) =>
        Write(checked(plan.LogicalBytes * 3 + 65536), () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                _connection.Execute("BEGIN IMMEDIATE");
                StorageCandidates candidates;
                try
                {
                    candidates = ValidateStoragePlanLocked(plan, token);
                    foreach (var row in candidates.MessageRows)
                    {
                        token.ThrowIfCancellationRequested();
                        var id = row[0]!;
                        _connection.Execute("DELETE FROM unavailable_source_content WHERE message_id=?", id);
                        _connection.Execute("DELETE FROM history_content_conflicts WHERE message_id=?", id);
                        _connection.Execute("DELETE FROM observations WHERE message_id=?", id);
                        _connection.Execute("DELETE FROM messages WHERE id=?", id);
                    }
                    foreach (var row in candidates.ChatRows)
                    {
                        token.ThrowIfCancellationRequested();
                        _connection.Execute("DELETE FROM chat_turns WHERE session_id=?", row[0]!);
                        _connection.Execute("DELETE FROM chat_sessions WHERE account_id=? AND session_id=?", plan.AccountId, row[0]!);
                    }
                    if (plan.DeleteMessages)
                        foreach (var group in plan.Groups)
                        {
                            token.ThrowIfCancellationRequested();
                            // Intentional local removal is not successful source coverage. Invalidate the
                            // affected receipts and cursors, and atomically persist a separate exclusion.
                            _connection.Execute("DELETE FROM coverage WHERE group_id=? AND start_ticks<?", group, plan.Cutoff.UtcTicks);
                            _connection.Execute("DELETE FROM history_checkpoints WHERE scope_key=? AND start_ticks<?", group, plan.Cutoff.UtcTicks);
                            _connection.Execute("INSERT INTO manual_retention VALUES(?,?,?) ON CONFLICT(scope_key) DO UPDATE SET cutoff_ticks=max(cutoff_ticks,excluded.cutoff_ticks),recorded_ticks=excluded.recorded_ticks",
                                group, plan.Cutoff.UtcTicks, DateTimeOffset.UtcNow.UtcTicks);
                        }
                    token.ThrowIfCancellationRequested();
                    _connection.Execute("COMMIT");
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
                plan.Executed = true;
                if (candidates.MessageRows.Count != 0) MarkArchiveMessagesRemoved();
                SelectionArchiveMaterialChangedLocked(candidates.MessageGroups);
                return new ArchiveStorageDeleteResult(plan.Messages, plan.ChatTurns, plan.LogicalBytes);
            }
        });

    public void RestoreManuallyClearedRanges(string accountId, IReadOnlyList<string> conversationIds, CancellationToken token = default)
    {
        var groups = conversationIds.Distinct(StringComparer.Ordinal).ToArray();
        if (groups.Length is < 1 or > 5000) throw new ArgumentException("Explicit conversation identities are required.");
        Write(65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed(); RequireBoundAccount(accountId);
                foreach (var group in groups) ValidateStorageConversationLocked(accountId, group);
                _connection.Execute("BEGIN IMMEDIATE");
                try
                {
                    foreach (var group in groups) { token.ThrowIfCancellationRequested(); _connection.Execute("DELETE FROM manual_retention WHERE scope_key=?", group); }
                    _connection.Execute("COMMIT"); return true;
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
            }
        });
    }

    private StorageCandidates ValidateStoragePlanLocked(ArchiveStorageDeletePlan plan, CancellationToken token)
    {
        if (!ReferenceEquals(plan.Owner, this) || plan.Executed || ReadBoundAccount() != plan.AccountId)
            throw new ArchiveStoragePlanException("清理预览已失效，请重新预览。");
        var current = CaptureStorageCandidates(plan.AccountId, plan.Groups, plan.Cutoff, plan.DeleteMessages, plan.DeleteChats, plan.ProtectedChat, token);
        if (current.Signature != plan.Signature) throw new ArchiveStoragePlanException("预览后数据发生变化，请重新预览再确认；本次未清理。");
        return current;
    }

    private StorageCandidates CaptureStorageCandidates(string accountId, string[] groups, DateTimeOffset cutoff,
        bool messages, bool chats, string? protectedChat, CancellationToken token)
    {
        var protectedSources = new HashSet<string>(StringComparer.Ordinal);
        // Preserve source rows for every retained parsed/original copy, including legacy library entries.
        if (messages)
        {
            foreach (var row in _connection.Query("SELECT source_message_id FROM attachments WHERE account_id=? AND source_message_id IS NOT NULL", accountId)) protectedSources.Add(row[0]!);
            foreach (var row in _connection.Query("SELECT manifest FROM attachment_library WHERE account_id=?", accountId))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var json = JsonDocument.Parse(row[0]!);
                    if (json.RootElement.ValueKind != JsonValueKind.Object)
                        throw new ArchiveStoragePlanException("文件库来源信息无法核实，暂未清理消息；请先检查文件库中的旧项目。");
                    if (json.RootElement.TryGetProperty("SourceMessageId", out var source) && source.ValueKind == JsonValueKind.String) protectedSources.Add(source.GetString()!);
                }
                catch (JsonException) { throw new ArchiveStoragePlanException("文件库来源信息无法核实，暂未清理消息；请先检查文件库中的旧项目。"); }
            }
        }
        var rows = new List<string?[]>(); long protectedCount = 0, bytes = 0;
        var changedMaterialGroups = new HashSet<string>(StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string?[] row) { foreach (var value in row) { var valueBytes = Encoding.UTF8.GetBytes(value ?? ""); hash.AppendData(BitConverter.GetBytes(valueBytes.Length)); hash.AppendData(valueBytes); } }
        if (messages)
            foreach (var group in groups)
            {
                token.ThrowIfCancellationRequested();
                var groupRows = _connection.Query("SELECT id,content_hash,sent_ticks,length(CAST(payload AS BLOB))+length(CAST(search_text AS BLOB)) FROM messages WHERE group_id=? AND sent_ticks<? ORDER BY id", group, cutoff.UtcTicks);
                var selectedIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var row in groupRows)
                {
                    token.ThrowIfCancellationRequested(); Add(row);
                    if (protectedSources.Contains(row[0]!)) { protectedCount++; continue; }
                    rows.Add(row); selectedIds.Add(row[0]!); bytes += ParseLong(row[3]!);
                }
                if (selectedIds.Count != 0) changedMaterialGroups.Add(group);
                // One indexed join per conversation, rather than one SQL call per message.
                foreach (var observation in _connection.Query("SELECT o.id,length(CAST(o.payload AS BLOB)),o.message_id FROM observations o JOIN messages m ON m.id=o.message_id WHERE m.group_id=? AND m.sent_ticks<? ORDER BY o.id", group, cutoff.UtcTicks))
                    if (selectedIds.Contains(observation[2]!)) { Add(observation); bytes += ParseLong(observation[1]!); }
                foreach (var marker in _connection.Query("SELECT u.observation_id,u.message_id,u.observed_ticks FROM unavailable_source_content u JOIN messages m ON m.id=u.message_id WHERE m.group_id=? AND m.sent_ticks<? ORDER BY u.observation_id", group, cutoff.UtcTicks))
                    if (selectedIds.Contains(marker[1]!)) Add(marker);
                foreach (var marker in _connection.Query("SELECT observation_id,message_id,observed_ticks FROM history_content_conflicts WHERE group_id=? AND sent_ticks<? ORDER BY observation_id,message_id", group, cutoff.UtcTicks))
                    if (selectedIds.Contains(marker[1]!)) Add(marker);
            }
        // Source-reference membership is part of the exact preview, not only the final count.
        foreach (var source in protectedSources.Order(StringComparer.Ordinal)) Add([source]);
        var chatRows = chats ? _connection.Query("""
            SELECT s.session_id,s.updated_ticks,count(t.sequence),coalesce(sum(t.payload_bytes+coalesce(p.payload_bytes,0)+coalesce(a.payload_bytes,0)),0)
            FROM chat_sessions s LEFT JOIN chat_turns t ON t.session_id=s.session_id
            LEFT JOIN chat_turn_progress p ON p.turn_sequence=t.sequence
            LEFT JOIN chat_turn_academic a ON a.turn_sequence=t.sequence
            WHERE s.account_id=? AND s.updated_ticks<? AND (? IS NULL OR s.session_id<>?)
            GROUP BY s.session_id ORDER BY s.session_id
            """,
            accountId, cutoff.UtcTicks, protectedChat, protectedChat).ToArray() : [];
        foreach (var row in chatRows)
        {
            token.ThrowIfCancellationRequested(); Add(row); bytes += ParseLong(row[3]!);
            // Hash locally to distinguish same-length edited answers. No payload enters a plan or UI.
            foreach (var turn in _connection.Query("""
                SELECT t.sequence,t.turn_id,t.payload,p.payload,a.payload FROM chat_turns t
                LEFT JOIN chat_turn_progress p ON p.turn_sequence=t.sequence
                LEFT JOIN chat_turn_academic a ON a.turn_sequence=t.sequence WHERE t.session_id=? ORDER BY t.sequence
                """, row[0]!))
            {
                token.ThrowIfCancellationRequested();
                Add(turn);
            }
        }
        return new(rows, chatRows, changedMaterialGroups, protectedCount, bytes, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private sealed record StorageCandidates(IReadOnlyList<string?[]> MessageRows, IReadOnlyList<string?[]> ChatRows,
        IReadOnlySet<string> MessageGroups, long ProtectedMessages, long Bytes, string Signature);
    private void ValidateStorageConversationLocked(string accountId, string group)
    {
        ValidateScopeKey(group); EnsureScopeBelongsToAccount(group);
        if (_connection.Query("SELECT 1 FROM conversations WHERE account_id=? AND scope_key=?", accountId, group).Count != 1)
            throw new ArchiveStoragePlanException("所选会话无法核实，请刷新会话后重新预览。");
    }
    private long StorageScalar(string sql) => ParseLong(_connection.Query(sql)[0][0]!);

    // Reads at most this many newest rows of a conversation through its index and scales by the exact
    // row count, so the cost stays bounded per conversation however large the archive is.
    internal const int StorageMessageSampleRows = 24;

    private long EstimateConversationMessageBytesLocked(string scopeKey, long messages)
    {
        if (messages <= 0) return 0;
        var sample = _connection.Query("SELECT count(*),coalesce(sum(length(CAST(payload AS BLOB))+length(CAST(search_text AS BLOB))),0) FROM " +
            "(SELECT payload,search_text FROM messages INDEXED BY message_scope WHERE group_id=? ORDER BY sent_ticks DESC,id DESC LIMIT ?)",
            scopeKey, StorageMessageSampleRows)[0];
        var rows = ParseLong(sample[0]!); var bytes = ParseLong(sample[1]!);
        if (rows <= 0) return 0;
        return rows >= messages ? bytes : (long)Math.Round(bytes / (double)rows * messages);
    }
    private static DateTimeOffset? StorageTimestamp(string? value) => value is null ? null : new DateTimeOffset(ParseLong(value), TimeSpan.Zero);
}
