using System.Text;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed partial class EncryptedMessageArchive
{
    private const int MaximumAcademicProfileBytes = 2 * 1024 * 1024;
    private const int AcademicProfileScanPageSize = 256;
    private const int MaximumAcademicProfileMessageBytes = 64 * 1024;

    public string? ReadAcademicProfileState(string accountId)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            return ReadAcademicProfileStateCore(accountId);
        }
    }

    public void WriteAcademicProfileState(string accountId, string? previous, string payload)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        ArgumentException.ThrowIfNullOrEmpty(payload);
        var bytes = Encoding.UTF8.GetByteCount(payload);
        if (bytes > MaximumAcademicProfileBytes)
            throw new ArgumentException("Academic profile exceeds its storage limit.", nameof(payload));

        Write(bytes * 3L + 65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                RequireBoundAccount(accountId);
                _connection.Execute("BEGIN IMMEDIATE");
                try
                {
                    if (!string.Equals(ReadAcademicProfileStateCore(accountId), previous, StringComparison.Ordinal))
                        throw new InvalidOperationException("Academic profile changed. Reload it before writing.");
                    _connection.Execute("INSERT INTO app_state VALUES(?,?) ON CONFLICT(name) DO UPDATE SET payload=excluded.payload",
                        AcademicProfileKey(accountId), payload);
                    _connection.Execute("COMMIT");
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
            }
            return true;
        });
    }

    private string? ReadAcademicProfileStateCore(string accountId)
    {
        var row = _connection.Query("SELECT CASE WHEN length(CAST(payload AS BLOB)) BETWEEN 1 AND ? THEN payload END FROM app_state WHERE name=?",
            MaximumAcademicProfileBytes, AcademicProfileKey(accountId)).FirstOrDefault();
        return row is null ? null : row[0] ?? throw new InvalidDataException("Invalid academic profile storage size.");
    }

    private static string AcademicProfileKey(string accountId) => "academic-profile/v1:" + accountId;

    /// <summary>Scans the account's own messages in every indexed conversation, independently of AI search authorization.</summary>
    public IEnumerable<CanonicalMessage> ReadAcademicProfileSelfMessages(string accountId, CancellationToken token = default)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        token.ThrowIfCancellationRequested();
        long upperRowId;
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            upperRowId = ParseLong(_connection.Query("SELECT coalesce(max(rowid),0) FROM messages")[0][0]!);
        }

        var cursor = 0L;
        while (cursor < upperRowId)
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyList<string?[]> rows;
            lock (_sync)
            {
                ThrowIfDisposed();
                RequireBoundAccount(accountId);
                rows = _connection.Query("SELECT m.rowid,m.payload FROM messages m " +
                    "JOIN conversations c ON c.scope_key=m.group_id AND c.account_id=? " +
                    "WHERE m.sender_id=? AND m.rowid>? AND m.rowid<=? AND length(CAST(m.payload AS BLOB))<=? " +
                    "ORDER BY m.rowid LIMIT ?", accountId, accountId, cursor, upperRowId,
                    MaximumAcademicProfileMessageBytes, AcademicProfileScanPageSize);
            }
            if (rows.Count == 0) yield break;
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                var message = StoredMessageCodec.Decode(row[1]!);
                if (message.SenderId == accountId && (message.Conversation is null || message.Conversation.AccountId == accountId))
                    yield return message;
            }
            cursor = ParseLong(rows[^1][0]!);
        }
    }
}
