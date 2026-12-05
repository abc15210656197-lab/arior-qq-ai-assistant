using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record ArchiveExportConversation(string ScopeKey, string DisplayName, ConversationKind Kind,
    string PeerId, long MessageCount);

public sealed record ArchiveExportCatalog(string? AccountId, IReadOnlyList<ArchiveExportConversation> Conversations,
    IReadOnlyList<ArchiveChatSession> ChatSessions, string? AcademicWorkflowStateJson);

public sealed partial class EncryptedMessageArchive
{
    private const int ExportMessagePageSize = 2000;
    private const int ExportChatSessionLimit = 5000;

    /// <summary>
    /// Reads a read-only snapshot of every conversation with archived messages, chat history sessions,
    /// and academic workflow state for offline portable export. Never writes to the archive.
    /// </summary>
    public ArchiveExportCatalog ReadExportCatalog()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            var account = ReadBoundAccount();
            var counts = _connection.Query(
                    "SELECT group_id,count(*) FROM messages INDEXED BY message_scope GROUP BY group_id")
                .ToDictionary(row => row[0]!, row => ParseLong(row[1]!), StringComparer.Ordinal);

            var conversations = new List<ArchiveExportConversation>();
            if (account is not null)
            {
                var known = new Dictionary<string, (string DisplayName, ConversationKind Kind, string PeerId)>(
                    StringComparer.Ordinal);
                foreach (var row in _connection.Query(
                             "SELECT scope_key,display_name,kind,peer_id FROM conversations WHERE account_id=?", account))
                {
                    known[row[0]!] = (row[1]!, (ConversationKind)ParseLong(row[2]!), row[3]!);
                }

                foreach (var (scopeKey, count) in counts.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                {
                    if (count <= 0) continue;
                    if (known.TryGetValue(scopeKey, out var info))
                    {
                        conversations.Add(new ArchiveExportConversation(
                            scopeKey, info.DisplayName, info.Kind, info.PeerId, count));
                    }
                    else
                    {
                        var samplePayload = _connection.Query(
                            "SELECT payload FROM messages INDEXED BY message_scope WHERE group_id=? ORDER BY sent_ticks DESC,id DESC LIMIT 1",
                            scopeKey).FirstOrDefault()?[0];
                        var displayName = samplePayload is null
                            ? scopeKey
                            : StoredMessageCodec.Decode(samplePayload).GroupDisplayName;
                        var isPrivate = scopeKey.StartsWith("qqdm:", StringComparison.Ordinal);
                        var peerId = isPrivate ? scopeKey.Split(':').LastOrDefault() ?? scopeKey : scopeKey;
                        conversations.Add(new ArchiveExportConversation(
                            scopeKey,
                            displayName,
                            isPrivate ? ConversationKind.Private : ConversationKind.Group,
                            peerId,
                            count));
                    }
                }

                var chatSessions = _connection.Query(
                        "SELECT s.session_id,s.title,s.created_ticks,s.updated_ticks,count(t.sequence) " +
                        "FROM chat_sessions s LEFT JOIN chat_turns t ON t.session_id=s.session_id " +
                        "WHERE s.account_id=? GROUP BY s.session_id ORDER BY s.updated_ticks DESC,s.session_id LIMIT ?",
                        account, ExportChatSessionLimit)
                    .Select(row => new ArchiveChatSession(
                        row[0]!,
                        row[1]!,
                        new DateTimeOffset(ParseLong(row[2]!), TimeSpan.Zero),
                        new DateTimeOffset(ParseLong(row[3]!), TimeSpan.Zero),
                        ParseLong(row[4]!)))
                    .ToArray();
                var academicState = ReadAcademicWorkflowStateCore(account);
                return new ArchiveExportCatalog(account, conversations.AsReadOnly(), chatSessions, academicState);
            }

            foreach (var (groupId, count) in counts.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (count <= 0 || groupId.StartsWith("qqdm:", StringComparison.Ordinal)) continue;
                var latestPayload = _connection.Query(
                    "SELECT payload FROM messages INDEXED BY message_scope WHERE group_id=? ORDER BY sent_ticks DESC,id DESC LIMIT 1",
                    groupId).FirstOrDefault()?[0];
                var displayName = latestPayload is null
                    ? groupId
                    : StoredMessageCodec.Decode(latestPayload).GroupDisplayName;
                conversations.Add(new ArchiveExportConversation(
                    groupId, displayName, ConversationKind.Group, groupId, count));
            }

            return new ArchiveExportCatalog(null, conversations.AsReadOnly(), [], null);
        }
    }

    /// <summary>
    /// Streams all archived messages of one conversation in chronological order without holding the archive lock
    /// during caller processing. Strictly read-only.
    /// </summary>
    public long ForEachConversationMessage(string groupId, Action<CanonicalMessage> onMessage,
        CancellationToken cancellationToken = default)
    {
        ValidateScopeKey(groupId);
        ArgumentNullException.ThrowIfNull(onMessage);

        long exported = 0;
        long? lastSentTicks = null;
        string? lastId = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<string?[]> rows;
            lock (_sync)
            {
                ThrowIfDisposed();
                rows = lastSentTicks is null
                    ? _connection.Query(
                        "SELECT sent_ticks,id,payload FROM messages INDEXED BY message_scope " +
                        "WHERE group_id=? ORDER BY sent_ticks ASC,id ASC LIMIT ?",
                        groupId, ExportMessagePageSize)
                    : _connection.Query(
                        "SELECT sent_ticks,id,payload FROM messages INDEXED BY message_scope " +
                        "WHERE group_id=? AND (sent_ticks>? OR (sent_ticks=? AND id>?)) " +
                        "ORDER BY sent_ticks ASC,id ASC LIMIT ?",
                        groupId, lastSentTicks.Value, lastSentTicks.Value, lastId!, ExportMessagePageSize);
            }

            if (rows.Count == 0) break;

            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lastSentTicks = ParseLong(row[0]!);
                lastId = row[1]!;
                onMessage(StoredMessageCodec.Decode(row[2]!));
                exported++;
            }

            if (rows.Count < ExportMessagePageSize) break;
        }

        return exported;
    }

    /// <summary>Reads every saved turn of a chat history session in chronological order for offline export.</summary>
    public IReadOnlyList<ArchiveChatTurn> ReadAllChatHistoryTurnsForExport(string accountId, string sessionId,
        CancellationToken cancellationToken = default)
    {
        accountId = ConversationRef.RequireQqId(accountId, nameof(accountId));
        ValidateChatId(sessionId);

        var turns = new List<ArchiveChatTurn>();
        long afterSequence = 0;
        const int pageSize = 100;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<string?[]> rows;
            lock (_sync)
            {
                ThrowIfDisposed();
                RequireBoundAccount(accountId);
                if (afterSequence == 0)
                {
                    var owner = _connection.Query("SELECT account_id FROM chat_sessions WHERE session_id=?", sessionId)
                        .FirstOrDefault();
                    if (owner is null || owner[0] != accountId)
                        throw new InvalidDataException("Chat history session is unavailable.");
                }

                rows = _connection.Query("""
                    SELECT t.sequence,t.turn_id,t.payload,p.payload,a.payload
                    FROM chat_turns t
                    LEFT JOIN chat_turn_progress p ON p.turn_sequence=t.sequence
                    LEFT JOIN chat_turn_academic a ON a.turn_sequence=t.sequence
                    WHERE t.session_id=? AND t.sequence>?
                    ORDER BY t.sequence ASC
                    LIMIT ?
                    """, sessionId, afterSequence, pageSize);
            }

            if (rows.Count == 0) break;

            foreach (var row in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sequence = ParseLong(row[0]!);
                afterSequence = sequence;
                turns.Add(new ArchiveChatTurn(sequence, row[1]!, row[2]!)
                {
                    ProgressPayload = row[3],
                    AcademicPayload = row[4]
                });
            }

            if (rows.Count < pageSize) break;
        }

        return turns.AsReadOnly();
    }
}
