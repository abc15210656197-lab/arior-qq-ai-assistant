using System.Text;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record ArchiveChatSession(string SessionId, string Title, DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc, long TurnCount);
public sealed record ArchiveChatTurn(long Sequence, string TurnId, string Payload)
{
    public string? ProgressPayload { get; init; }
    public string? AcademicPayload { get; init; }
}
public sealed record ArchiveChatTurnPage(IReadOnlyList<ArchiveChatTurn> Turns, long? OlderSequence);

/// <summary>
/// A full question-history quota is not a disk fault. It must never be an IOException:
/// the shared storage write gate latches every archive write read-only on IOException,
/// which would also stop realtime intake and history backfill until restart.
/// </summary>
public sealed class ChatHistoryLimitException()
    : InvalidOperationException("Chat history storage limit reached; no history was removed.");

public sealed partial class EncryptedMessageArchive
{
    public const int MaximumChatTurnBytes = 4 * 1024 * 1024;
    public const int MaximumChatTurnProgressBytes = 256 * 1024;
    public const long MaximumChatHistoryBytes = 256L * 1024 * 1024;

    private void InitializeChatHistory()
    {
        _connection.Execute("CREATE TABLE IF NOT EXISTS chat_sessions(session_id TEXT PRIMARY KEY, account_id TEXT NOT NULL, title TEXT NOT NULL, created_ticks INTEGER NOT NULL, updated_ticks INTEGER NOT NULL)");
        _connection.Execute("CREATE INDEX IF NOT EXISTS chat_sessions_account_updated ON chat_sessions(account_id,updated_ticks DESC,session_id)");
        _connection.Execute("CREATE TABLE IF NOT EXISTS chat_turns(sequence INTEGER PRIMARY KEY AUTOINCREMENT, session_id TEXT NOT NULL REFERENCES chat_sessions(session_id), turn_id TEXT NOT NULL, payload TEXT NOT NULL, payload_bytes INTEGER NOT NULL, UNIQUE(session_id,turn_id))");
        _connection.Execute("CREATE INDEX IF NOT EXISTS chat_turns_session_sequence ON chat_turns(session_id,sequence DESC)");
        _connection.Execute("CREATE TABLE IF NOT EXISTS chat_turn_progress(turn_sequence INTEGER PRIMARY KEY REFERENCES chat_turns(sequence) ON DELETE CASCADE, payload TEXT NOT NULL, payload_bytes INTEGER NOT NULL)");
        _connection.Execute("CREATE TABLE IF NOT EXISTS chat_turn_academic(turn_sequence INTEGER PRIMARY KEY REFERENCES chat_turns(sequence) ON DELETE CASCADE, payload TEXT NOT NULL, payload_bytes INTEGER NOT NULL)");
        _connection.Execute("""
            CREATE TRIGGER IF NOT EXISTS chat_turn_academic_invalidate AFTER UPDATE OF payload ON chat_turns
            BEGIN
                DELETE FROM chat_turn_academic WHERE turn_sequence=OLD.sequence;
            END
            """);
        // An older client can update the original turn without writing a corresponding progress record.
        _connection.Execute("""
            CREATE TRIGGER IF NOT EXISTS chat_turn_progress_invalidate AFTER UPDATE OF payload ON chat_turns
            BEGIN
                DELETE FROM chat_turn_progress WHERE turn_sequence=OLD.sequence;
            END
            """);
    }

    /// <summary>Question and answer payloads never leave the already encrypted database.</summary>
    public void SaveChatHistoryTurn(string accountId, string sessionId, string title,
        DateTimeOffset createdAtUtc, DateTimeOffset updatedAtUtc, string turnId, string payload) =>
        SaveChatHistoryTurn(accountId, sessionId, title, createdAtUtc, updatedAtUtc, turnId, payload, progressPayload: null);

    public void SaveChatHistoryTurn(string accountId, string sessionId, string title,
        DateTimeOffset createdAtUtc, DateTimeOffset updatedAtUtc, string turnId, string payload, string? progressPayload,
        string? academicPayload = null)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        ValidateChatId(sessionId); ValidateChatId(turnId);
        if (string.IsNullOrWhiteSpace(title) || title.Length > 160 || title.Contains('\0') ||
            createdAtUtc == default || updatedAtUtc < createdAtUtc || string.IsNullOrEmpty(payload))
            throw new ArgumentException("Invalid chat history metadata.");
        var bytes = Encoding.UTF8.GetByteCount(payload);
        var progressBytes = progressPayload is null ? 0 : Encoding.UTF8.GetByteCount(progressPayload);
        var academicBytes = academicPayload is null ? 0 : Encoding.UTF8.GetByteCount(academicPayload);
        if (progressBytes > MaximumChatTurnProgressBytes ||
            (long)bytes + progressBytes + academicBytes > MaximumChatTurnBytes)
            throw new ArgumentException("Chat history turn exceeds its storage limit.");
        EnsureChatHistoryObject(payload);
        if (progressPayload is not null) EnsureChatHistoryObject(progressPayload);
        if (academicPayload is not null) EnsureChatHistoryObject(academicPayload);
        var totalBytes = bytes + progressBytes + academicBytes;
        Write(totalBytes * 3L + 65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed(); RequireBoundAccount(accountId);
                _connection.Execute("BEGIN IMMEDIATE");
                try
                {
                    var prior = _connection.Query("SELECT account_id,created_ticks FROM chat_sessions WHERE session_id=?", sessionId).FirstOrDefault();
                    if (prior is not null && (prior[0] != accountId || ParseLong(prior[1]!) != createdAtUtc.UtcTicks))
                        throw new InvalidDataException("Chat history identity does not match.");
                    var oldBytes = _connection.Query("""
                        SELECT t.payload_bytes+coalesce(p.payload_bytes,0)+coalesce(a.payload_bytes,0) FROM chat_turns t
                        LEFT JOIN chat_turn_progress p ON p.turn_sequence=t.sequence
                        LEFT JOIN chat_turn_academic a ON a.turn_sequence=t.sequence
                        WHERE t.session_id=? AND t.turn_id=?
                        """, sessionId, turnId).FirstOrDefault();
                    var totals = _connection.Query("""
                        SELECT count(*),coalesce(sum(payload_bytes),0)+(SELECT coalesce(sum(payload_bytes),0) FROM chat_turn_progress)
                            +(SELECT coalesce(sum(payload_bytes),0) FROM chat_turn_academic)
                        FROM chat_turns
                        """)[0];
                    if ((oldBytes is null && ParseLong(totals[0]!) >= 100_000) ||
                        ParseLong(totals[1]!) - (oldBytes is null ? 0 : ParseLong(oldBytes[0]!)) + totalBytes > MaximumChatHistoryBytes ||
                        (prior is null && ParseLong(_connection.Query("SELECT count(*) FROM chat_sessions")[0][0]!) >= 5000))
                        throw new ChatHistoryLimitException();
                    _connection.Execute("INSERT INTO chat_sessions VALUES(?,?,?,?,?) ON CONFLICT(session_id) DO UPDATE SET updated_ticks=max(updated_ticks,excluded.updated_ticks)",
                        sessionId, accountId, title, createdAtUtc.UtcTicks, updatedAtUtc.UtcTicks);
                    _connection.Execute("INSERT INTO chat_turns(session_id,turn_id,payload,payload_bytes) VALUES(?,?,?,?) ON CONFLICT(session_id,turn_id) DO UPDATE SET payload=excluded.payload,payload_bytes=excluded.payload_bytes",
                        sessionId, turnId, payload, bytes);
                    if (progressPayload is not null)
                        _connection.Execute("""
                            INSERT INTO chat_turn_progress(turn_sequence,payload,payload_bytes)
                            SELECT sequence,?,? FROM chat_turns WHERE session_id=? AND turn_id=?
                            """, progressPayload, progressBytes, sessionId, turnId);
                    if (academicPayload is not null)
                        _connection.Execute("""
                            INSERT INTO chat_turn_academic(turn_sequence,payload,payload_bytes)
                            SELECT sequence,?,? FROM chat_turns WHERE session_id=? AND turn_id=?
                            ON CONFLICT(turn_sequence) DO UPDATE SET payload=excluded.payload,payload_bytes=excluded.payload_bytes
                            """, academicPayload, academicBytes, sessionId, turnId);
                    _connection.Execute("COMMIT");
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
            }
            return true;
        });
    }

    public IReadOnlyList<ArchiveChatSession> ListChatHistorySessions(string accountId, int offset = 0, int count = 50)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        if (offset is < 0 or > 5000 || count is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(count));
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            return _connection.Query("SELECT s.session_id,s.title,s.created_ticks,s.updated_ticks,count(t.sequence) FROM chat_sessions s LEFT JOIN chat_turns t ON t.session_id=s.session_id WHERE s.account_id=? GROUP BY s.session_id ORDER BY s.updated_ticks DESC,s.session_id LIMIT ? OFFSET ?", accountId, count, offset)
                .Select(row => new ArchiveChatSession(row[0]!, row[1]!, new DateTimeOffset(ParseLong(row[2]!), TimeSpan.Zero),
                    new DateTimeOffset(ParseLong(row[3]!), TimeSpan.Zero), ParseLong(row[4]!))).ToArray();
        }
    }

    public ArchiveChatTurnPage ReadChatHistoryTurns(string accountId, string sessionId, long? beforeSequence = null, int count = 50)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId)); ValidateChatId(sessionId);
        if (count is < 1 or > 100 || beforeSequence is <= 0) throw new ArgumentOutOfRangeException(nameof(count));
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            var owner = _connection.Query("SELECT account_id FROM chat_sessions WHERE session_id=?", sessionId).FirstOrDefault();
            if (owner is null || owner[0] != accountId) throw new InvalidDataException("Chat history session is unavailable.");
            var rows = _connection.Query("""
                SELECT t.sequence,t.turn_id,t.payload_bytes,length(CAST(t.payload AS BLOB)),
                    coalesce(p.payload_bytes,0),coalesce(length(CAST(p.payload AS BLOB)),0),
                    coalesce(a.payload_bytes,0),coalesce(length(CAST(a.payload AS BLOB)),0)
                FROM chat_turns t LEFT JOIN chat_turn_progress p ON p.turn_sequence=t.sequence
                LEFT JOIN chat_turn_academic a ON a.turn_sequence=t.sequence
                WHERE t.session_id=? AND t.sequence<? ORDER BY t.sequence DESC LIMIT ?
                """, sessionId, beforeSequence ?? long.MaxValue, count + 1);
            if (rows.Any(row => ParseLong(row[2]!) is < 1 or > MaximumChatTurnBytes || row[2] != row[3]))
                throw new InvalidDataException("Chat history payload size is invalid.");
            // Inspect lengths before loading payload bytes. A large page is shortened, never silently dropped.
            var selected = new List<ArchiveChatTurn>();
            long pageBytes = 0;
            foreach (var row in rows.Take(count))
            {
                var bytes = ParseLong(row[2]!);
                var hasProgress = long.TryParse(row[4], out var progressBytes) &&
                    progressBytes is > 0 and <= MaximumChatTurnProgressBytes &&
                    row[4] == row[5] && bytes <= MaximumChatTurnBytes - progressBytes;
                var hasAcademic = long.TryParse(row[6], out var academicBytes) &&
                    academicBytes > 0 && row[6] == row[7] && academicBytes <= MaximumChatTurnBytes - bytes -
                    (hasProgress ? progressBytes : 0);
                var totalBytes = bytes + (hasProgress ? progressBytes : 0) + (hasAcademic ? academicBytes : 0);
                if (pageBytes + totalBytes > 32L * 1024 * 1024) break;
                var sequence = ParseLong(row[0]!);
                var payloads = _connection.Query("""
                    SELECT t.payload,CASE WHEN ? THEN p.payload END,CASE WHEN ? THEN a.payload END FROM chat_turns t
                    LEFT JOIN chat_turn_progress p ON p.turn_sequence=t.sequence
                    LEFT JOIN chat_turn_academic a ON a.turn_sequence=t.sequence WHERE t.sequence=?
                    """, hasProgress ? 1 : 0, hasAcademic ? 1 : 0, sequence)[0];
                selected.Add(new ArchiveChatTurn(sequence, row[1]!, payloads[0]!)
                { ProgressPayload = payloads[1], AcademicPayload = payloads[2] });
                pageBytes += totalBytes;
            }
            selected.Reverse();
            return new(selected.ToArray(), rows.Count > selected.Count ? selected[0].Sequence : null);
        }
    }

    private static void ValidateChatId(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("Invalid chat history identity.");
    }

    private static void EnsureChatHistoryObject(string payload)
    {
        using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 32 });
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid chat history payload.");
    }
}
