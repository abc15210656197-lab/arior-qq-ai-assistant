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
    private const string LibrarySourceMessageIdSql =
        "CASE WHEN json_valid(manifest) THEN json_extract(manifest,'$.SourceMessageId') END";
    private const string FindQqLibrarySourceSql =
        " FROM attachment_library WHERE account_id=? AND source_position=? AND " + LibrarySourceMessageIdSql + " = ?";
    private const string FindQqLibraryOriginalSql = FindQqLibrarySourceSql + " AND blob_id IS NOT NULL AND original_bytes>0";
    private const string QqAttachmentSourceIndexName = "attachment_library_qq_source";
    private bool _qqAttachmentSourceIndexAttempted;
    private bool _qqAttachmentDownloadScopeIndexAttempted;
    private bool _qqAttachmentDownloadScopeIndexReady;

    private void InitializeQqAttachmentDownloads()
    {
        _connection.Execute("CREATE TABLE IF NOT EXISTS qq_attachment_downloads(message_id TEXT NOT NULL REFERENCES messages(id) ON DELETE CASCADE,source_position INTEGER NOT NULL,due_ticks INTEGER,attempts INTEGER NOT NULL DEFAULT 0,asset_id TEXT,group_id TEXT,PRIMARY KEY(message_id,source_position))");
        _connection.Execute("CREATE INDEX IF NOT EXISTS qq_attachment_downloads_due ON qq_attachment_downloads(due_ticks) WHERE due_ticks IS NOT NULL");
        if (!_connection.Query("PRAGMA table_info(qq_attachment_downloads)").Any(row => row[1] == "group_id"))
            _connection.Execute("ALTER TABLE qq_attachment_downloads ADD COLUMN group_id TEXT");
        if (_connection.Query("SELECT 1 FROM qq_attachment_downloads WHERE due_ticks IS NOT NULL AND group_id IS NULL LIMIT 1").Count == 0)
        {
            _connection.Execute("CREATE INDEX IF NOT EXISTS qq_attachment_downloads_scope_due ON qq_attachment_downloads(group_id, due_ticks) WHERE due_ticks IS NOT NULL");
            _qqAttachmentDownloadScopeIndexAttempted = true;
            _qqAttachmentDownloadScopeIndexReady = true;
        }
    }

    private void PrepareQqAttachmentDownloadScopeIndexOnce()
    {
        long rows;
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_qqAttachmentDownloadScopeIndexAttempted) return;
            _qqAttachmentDownloadScopeIndexAttempted = true;
            if (_connection.Query("SELECT 1 FROM qq_attachment_downloads WHERE due_ticks IS NOT NULL AND group_id IS NULL LIMIT 1").Count == 0 &&
                _connection.Query("SELECT 1 FROM sqlite_master WHERE type='index' AND name='qq_attachment_downloads_scope_due'").Count != 0)
            {
                _qqAttachmentDownloadScopeIndexReady = true;
                return;
            }
            rows = ParseLong(_connection.Query("SELECT count(*) FROM qq_attachment_downloads WHERE due_ticks IS NOT NULL")[0][0]!);
        }
        try
        {
            Write(checked(4L * 1024 * 1024 + rows * 256), () =>
            {
                lock (_sync)
                {
                    ThrowIfDisposed();
                    _connection.Execute("BEGIN IMMEDIATE");
                    try
                    {
                        _connection.Execute(
                            "UPDATE qq_attachment_downloads SET group_id=(SELECT m.group_id FROM messages m WHERE m.id=qq_attachment_downloads.message_id) " +
                            "WHERE due_ticks IS NOT NULL AND group_id IS NULL");
                        _connection.Execute(
                            "CREATE INDEX IF NOT EXISTS qq_attachment_downloads_scope_due ON qq_attachment_downloads(group_id, due_ticks) WHERE due_ticks IS NOT NULL");
                        _connection.Execute("COMMIT");
                    }
                    catch { _connection.Execute("ROLLBACK"); throw; }
                    _qqAttachmentDownloadScopeIndexReady =
                        _connection.Query("SELECT 1 FROM qq_attachment_downloads WHERE due_ticks IS NOT NULL AND group_id IS NULL LIMIT 1").Count == 0;
                    return true;
                }
            }, StorageWriteKind.Database);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not AccessViolationException) { }
    }

    private void PrepareQqAttachmentSourceIndexOnce()
    {
        long rows;
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_qqAttachmentSourceIndexAttempted) return;
            _qqAttachmentSourceIndexAttempted = true;
            if (_connection.Query("SELECT 1 FROM sqlite_master WHERE type='index' AND name=?", QqAttachmentSourceIndexName).Count != 0)
                return;
            rows = ParseLong(_connection.Query("SELECT count(*) FROM attachment_library")[0][0]!);
        }
        try
        {
            // Build on first use under the write quota. Old manifests are indexed without rewriting them.
            Write(checked(4L * 1024 * 1024 + rows * 1024), () =>
            {
                lock (_sync)
                {
                    ThrowIfDisposed();
                    _connection.Execute($"CREATE INDEX IF NOT EXISTS {QqAttachmentSourceIndexName} " +
                        $"ON attachment_library(account_id,({LibrarySourceMessageIdSql}),source_position,id)");
                    return true;
                }
            });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A read can still use the original expression when index creation is denied.
        }
    }

    private void QueueQqAttachmentDownloadsLocked(CanonicalMessage message, bool realtime)
    {
        // Realtime arrivals go ahead of backlog while preserving FIFO inside each class.
        var due = realtime ? 0L : 1L;
        foreach (var element in message.Elements)
        {
            if (element.Kind is not (MessageElementKind.Image or MessageElementKind.File) ||
                element.Attributes.GetValueOrDefault(SourceTextEncoding.PartKey) is { } part && part != "0") continue;
            _connection.Execute("INSERT INTO qq_attachment_downloads(message_id,source_position,due_ticks,group_id) VALUES(?,?,?,?) ON CONFLICT(message_id,source_position) DO NOTHING",
                message.MessageId, element.Position, due, message.GroupId);
        }
    }

    /// <param name="scopeKeys">When given, only items of these conversations are returned; others stay queued.</param>
    public IReadOnlyList<PendingQqAttachmentDownload> ReadDueQqAttachmentDownloads(string accountId, DateTimeOffset now, int count,
        IReadOnlyCollection<string>? scopeKeys = null)
    {
        if (count is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(count));
        var scopes = scopeKeys?.Distinct(StringComparer.Ordinal).ToArray();
        if (scopes is { Length: > 0 }) PrepareQqAttachmentDownloadScopeIndexOnce();
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            if (scopes is { Length: 0 }) return [];
            if (scopes is not null && _qqAttachmentDownloadScopeIndexReady)
            {
                var placeholders = string.Join(',', scopes.Select(_ => '?'));
                object?[] scopedParameters = [now.UtcTicks, .. scopes, count];
                return _connection.Query(
                    "WITH matched AS MATERIALIZED (" +
                    "SELECT message_id,group_id,source_position,attempts,due_ticks,rowid AS queue_rowid " +
                    $"FROM qq_attachment_downloads WHERE due_ticks IS NOT NULL AND due_ticks<=? AND group_id IN ({placeholders}) " +
                    "ORDER BY due_ticks,rowid LIMIT ?" +
                    ") SELECT q.message_id,q.group_id,m.sent_ticks,q.source_position,q.attempts " +
                    "FROM matched q JOIN messages m ON m.id=q.message_id " +
                    "ORDER BY q.due_ticks,q.queue_rowid", scopedParameters)
                    .Select(row => new PendingQqAttachmentDownload(row[0]!, row[1]!, new DateTimeOffset(ParseLong(row[2]!), TimeSpan.Zero),
                        checked((int)ParseLong(row[3]!)), checked((int)ParseLong(row[4]!)))).ToArray();
            }
            var filter = scopes is null ? "" : $" AND m.group_id IN ({string.Join(',', scopes.Select(_ => '?'))})";
            object?[] parameters = [now.UtcTicks, .. scopes ?? [], count];
            return _connection.Query("SELECT q.message_id,m.group_id,m.sent_ticks,q.source_position,q.attempts FROM qq_attachment_downloads q JOIN messages m ON m.id=q.message_id WHERE q.due_ticks IS NOT NULL AND q.due_ticks<=?" +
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
        PrepareQqAttachmentSourceIndexOnce();
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            if (!HasScopedQqLibrarySource(scope, messageId)) return null;
            // SourceMessageId is retained in the library manifest after the user clears parsed text.
            // Reject different originals claiming the same exact source position instead of picking an arbitrary one.
            var matches = _connection.Query("SELECT DISTINCT blob_id" + FindQqLibraryOriginalSql + " LIMIT 2",
                accountId, position, messageId);
            return matches.Count == 1 ? matches[0][0] : null;
        }
    }

    /// <summary>Finds a single authorized library asset and its original for exact local reuse.</summary>
    public (string AssetId, string BlobId, long OriginalBytes)? ReadScopedQqLibraryOriginalLocation(
        string accountId, QueryScope scope, string messageId, int position)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (position < 0) throw new ArgumentOutOfRangeException(nameof(position));
        PrepareQqAttachmentSourceIndexOnce();
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            if (!HasScopedQqLibrarySource(scope, messageId)) return null;
            var matches = _connection.Query("SELECT id,blob_id,original_bytes" + FindQqLibraryOriginalSql + " LIMIT 2",
                accountId, position, messageId);
            return matches.Count == 1 ? (matches[0][0]!, matches[0][1]!, ParseLong(matches[0][2]!)) : null;
        }
    }

    public ArchiveLibraryAsset? ReadScopedPreparedQqAttachment(string accountId, QueryScope scope, string messageId, int position)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (position < 0) throw new ArgumentOutOfRangeException(nameof(position));
        PrepareQqAttachmentSourceIndexOnce();
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            if (!HasScopedQqLibrarySource(scope, messageId)) return null;
            // Older manual QQ imports have a source in their manifest without an automatic-download record.
            var id = _connection.Query("SELECT id" + FindQqLibrarySourceSql + " ORDER BY id LIMIT 1",
                accountId, position, messageId).FirstOrDefault()?[0];
            return id is null ? null : ReadLibraryAsset(accountId, id);
        }
    }

    private bool HasScopedQqLibrarySource(QueryScope scope, string messageId)
    {
        var source = _connection.Query("SELECT group_id,sent_ticks FROM messages WHERE id=?", messageId).FirstOrDefault();
        if (source is null || !scope.Contains(source[0]!, new DateTimeOffset(ParseLong(source[1]!), TimeSpan.Zero))) return false;
        EnsureScopeBelongsToAccount(source[0]!);
        return true;
    }
}
