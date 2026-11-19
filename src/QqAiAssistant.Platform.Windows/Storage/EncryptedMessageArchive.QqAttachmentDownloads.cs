using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record PendingQqAttachmentDownload(string MessageId, string ScopeKey, DateTimeOffset SentAtUtc,
    int Position, int Attempts);

public sealed record ArchiveQqLibraryOriginal(string AssetId, string BlobId, long OriginalBytes, string ScopeKey,
    DateTimeOffset SentAtUtc);

public sealed partial class EncryptedMessageArchive
{
    private void InitializeQqAttachmentDownloads()
    {
        _connection.Execute("CREATE TABLE IF NOT EXISTS qq_attachment_downloads(message_id TEXT NOT NULL REFERENCES messages(id) ON DELETE CASCADE,source_position INTEGER NOT NULL,due_ticks INTEGER,attempts INTEGER NOT NULL DEFAULT 0,asset_id TEXT,PRIMARY KEY(message_id,source_position))");
        _connection.Execute("CREATE INDEX IF NOT EXISTS qq_attachment_downloads_due ON qq_attachment_downloads(due_ticks) WHERE due_ticks IS NOT NULL");
    }

    private void QueueQqAttachmentDownloadsLocked(CanonicalMessage message, bool realtime)
    {
        // Realtime arrivals go ahead of backlog while preserving FIFO inside each class.
        var due = realtime ? 0L : 1L;
        foreach (var element in message.Elements)
        {
            if (element.Kind is not (MessageElementKind.Image or MessageElementKind.File) ||
                element.Attributes.GetValueOrDefault(SourceTextEncoding.PartKey) is { } part && part != "0") continue;
            _connection.Execute("INSERT INTO qq_attachment_downloads(message_id,source_position,due_ticks) VALUES(?,?,?) ON CONFLICT(message_id,source_position) DO NOTHING",
                message.MessageId, element.Position, due);
        }
    }

    /// <param name="scopeKeys">When given, only items of these conversations are returned; others stay queued.</param>
    public IReadOnlyList<PendingQqAttachmentDownload> ReadDueQqAttachmentDownloads(string accountId, DateTimeOffset now, int count,
        IReadOnlyCollection<string>? scopeKeys = null)
    {
        if (count is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(count));
        var scopes = scopeKeys?.Distinct(StringComparer.Ordinal).ToArray();
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            if (scopes is { Length: 0 }) return [];
            var filter = scopes is null ? "" : $" AND m.group_id IN ({string.Join(',', scopes.Select(_ => '?'))})";
            object?[] parameters = [now.UtcTicks, .. scopes ?? [], count];
            return _connection.Query("SELECT q.message_id,m.group_id,m.sent_ticks,q.source_position,q.attempts FROM qq_attachment_downloads q JOIN messages m ON m.id=q.message_id WHERE q.due_ticks<=?" +
                    filter + " ORDER BY q.due_ticks,q.rowid LIMIT ?", parameters)
                .Select(row => new PendingQqAttachmentDownload(row[0]!, row[1]!, new DateTimeOffset(ParseLong(row[2]!), TimeSpan.Zero),
                    checked((int)ParseLong(row[3]!)), checked((int)ParseLong(row[4]!)))).ToArray();
        }
    }

    public void FinishQqAttachmentDownload(string accountId, PendingQqAttachmentDownload item, string? assetId, DateTimeOffset? retryAfter = null)
    {
        if (assetId is not null) ValidateAttachmentId(assetId);
        Write(65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed(); RequireBoundAccount(accountId);
                _connection.Execute("UPDATE qq_attachment_downloads SET due_ticks=?,attempts=attempts+1,asset_id=? WHERE message_id=? AND source_position=? AND due_ticks IS NOT NULL",
                    retryAfter?.UtcTicks, assetId, item.MessageId, item.Position);
                return true;
            }
        }, StorageWriteKind.Database);
    }

    public ArchiveLibraryAsset? ReadRetainedQqAttachment(string accountId, string messageId, int position)
    {
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            var row = _connection.Query("SELECT l.id,l.blob_id,l.original_bytes,l.manifest,l.source_position,coalesce(sum(length(CAST(u.payload AS BLOB))),0),count(u.unit_number),t.imported_ticks FROM qq_attachment_downloads q JOIN attachment_library l ON l.id=q.asset_id AND l.account_id=? LEFT JOIN attachment_units u ON u.attachment_id=l.id LEFT JOIN attachment_library_import_times t ON t.id=l.id WHERE q.message_id=? AND q.source_position=? GROUP BY l.id",
                accountId, messageId, position).FirstOrDefault();
            return row is null ? null : DecodeLibraryAsset(row);
        }
    }

    /// <summary>
    /// Every retained QQ original of the account with its source conversation and message time, oldest message first.
    /// Local files chosen by the user have no source message and are never listed.
    /// </summary>
    public IReadOnlyList<ArchiveQqLibraryOriginal> ReadQqLibraryOriginalsByMessageTime(string accountId)
    {
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            return _connection.Query("""
                SELECT l.id,l.blob_id,l.original_bytes,m.group_id,m.sent_ticks FROM attachment_library l
                JOIN messages m ON m.id = CASE WHEN json_valid(l.manifest) THEN json_extract(l.manifest,'$.SourceMessageId') END
                WHERE l.account_id=? AND l.blob_id IS NOT NULL AND l.original_bytes>0
                ORDER BY m.sent_ticks,l.id
                """, accountId)
                .Select(row => new ArchiveQqLibraryOriginal(row[0]!, row[1]!, ParseLong(row[2]!), row[3]!,
                    new DateTimeOffset(ParseLong(row[4]!), TimeSpan.Zero))).ToArray();
        }
    }

    /// <summary>Finds an exact library original even when the automatic queue or parsed cache has no entry.</summary>
    public string? ReadScopedQqLibraryOriginal(string accountId, QueryScope scope, string messageId, int position)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (position < 0) throw new ArgumentOutOfRangeException(nameof(position));
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            var source = _connection.Query("SELECT group_id,sent_ticks FROM messages WHERE id=?", messageId).FirstOrDefault();
            if (source is null || !scope.Contains(source[0]!, new DateTimeOffset(ParseLong(source[1]!), TimeSpan.Zero))) return null;
            EnsureScopeBelongsToAccount(source[0]!);
            // SourceMessageId is retained in the library manifest after the user clears parsed text.
            // Reject different originals claiming the same exact source position instead of picking an arbitrary one.
            var matches = _connection.Query("""
                SELECT DISTINCT blob_id FROM attachment_library WHERE account_id=? AND source_position=?
                AND blob_id IS NOT NULL AND original_bytes>0
                AND CASE WHEN json_valid(manifest) THEN json_extract(manifest,'$.SourceMessageId') END = ?
                LIMIT 2
                """, accountId, position, messageId);
            return matches.Count == 1 ? matches[0][0] : null;
        }
    }
}
