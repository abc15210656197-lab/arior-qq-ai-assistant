using System.Text;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record ArchiveAttachmentInfo(string Id, string? SourceMessageId, string Manifest, int UnitCount);
public sealed record ArchiveAttachmentUnit(int Number, string Payload, int StartOffset = 0, int TextLength = 0,
    bool IsStatusOnly = false);
public sealed record ArchiveLibraryAsset(string Id, string? BlobId, long OriginalBytes, string Manifest,
    long ParsedPayloadBytes, int ParsedUnits, int? SourcePosition = null, DateTimeOffset? ImportedAt = null);
public sealed record ArchiveLibrarySource(string ConversationKey, string ConversationName, DateTimeOffset SentAt);
/// <summary>The identity and manifest of a library entry, without its parsed-content totals.</summary>
public sealed record ArchiveLibraryManifest(string Id, string? BlobId, string Manifest);

public sealed partial class EncryptedMessageArchive
{
    private readonly Dictionary<string, long> _parsedAttachmentBytesByAccount = new(StringComparer.Ordinal);

    private void InitializeAttachments()
    {
        _connection.Execute("CREATE TABLE IF NOT EXISTS attachments(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,source_message_id TEXT,manifest TEXT NOT NULL,unit_count INTEGER NOT NULL)");
        _connection.Execute("CREATE INDEX IF NOT EXISTS attachments_source ON attachments(account_id,source_message_id,id)");
        _connection.Execute("CREATE TABLE IF NOT EXISTS attachment_units(attachment_id TEXT NOT NULL REFERENCES attachments(id),unit_number INTEGER NOT NULL,payload TEXT NOT NULL,start_offset INTEGER NOT NULL,text_length INTEGER NOT NULL,PRIMARY KEY(attachment_id,unit_number))");
        _connection.Execute("CREATE INDEX IF NOT EXISTS attachment_unit_offset ON attachment_units(attachment_id,start_offset)");
        // Overflow authorization belongs to this live archive connection. Only the cache's pending marker survives a restart.
        _connection.Execute("CREATE TEMP TABLE attachment_ocr_backfill(sequence INTEGER PRIMARY KEY,attachment_id TEXT NOT NULL UNIQUE,account_id TEXT NOT NULL,owner TEXT NOT NULL,authorization TEXT NOT NULL)");
        _connection.Execute("CREATE INDEX IF NOT EXISTS attachment_ocr_backfill_owner ON attachment_ocr_backfill(owner,sequence)");
        _connection.Execute("CREATE TABLE IF NOT EXISTS attachment_library(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,blob_id TEXT,original_bytes INTEGER NOT NULL,manifest TEXT NOT NULL,source_position INTEGER)");
        _connection.Execute("CREATE INDEX IF NOT EXISTS attachment_library_account_blob ON attachment_library(account_id,blob_id)");
        _connection.Execute("CREATE TABLE IF NOT EXISTS attachment_library_import_times(id TEXT PRIMARY KEY REFERENCES attachment_library(id) ON DELETE CASCADE,imported_ticks INTEGER NOT NULL)");
    }

    // New parser revisions create a new identity. A completed cache entry is immutable.
    public void SaveAttachment(string accountId, string id, string? sourceMessageId, string manifest,
        IReadOnlyList<ArchiveAttachmentUnit> units) =>
        _ = WriteAttachment(accountId, id, sourceMessageId, manifest, units);

    /// <summary>Promotes exactly one pending parse and its matching retained original in a single transaction.</summary>
    public bool TryPromotePendingAttachment(string accountId, ArchiveAttachmentInfo pending, string blobId,
        string manifest, IReadOnlyList<ArchiveAttachmentUnit> units)
    {
        ValidateAttachmentId(blobId);
        using var before = JsonDocument.Parse(pending.Manifest);
        using var after = JsonDocument.Parse(manifest);
        if (!before.RootElement.TryGetProperty("PendingOcrId", out var attempt) || !attempt.TryGetGuid(out _) ||
            after.RootElement.TryGetProperty("PendingOcrId", out _))
            throw new ArgumentException("Attachment promotion requires a pending OCR result.");
        return WriteAttachment(accountId, pending.Id, pending.SourceMessageId, manifest, units, pending, blobId);
    }

    private bool WriteAttachment(string accountId, string id, string? sourceMessageId, string manifest,
        IReadOnlyList<ArchiveAttachmentUnit> units, ArchiveAttachmentInfo? expected = null, string? blobId = null)
    {
        ValidateAttachmentId(id);
        if (string.IsNullOrWhiteSpace(manifest) || Encoding.UTF8.GetByteCount(manifest) > 65536 ||
            units.Count is < 1 or > 10000 || units.Where((u, i) => u.Number != i + 1).Any() ||
            units.Any(u => string.IsNullOrEmpty(u.Payload) || Encoding.UTF8.GetByteCount(u.Payload) > 65536 ||
                u.StartOffset < 0 || (u.IsStatusOnly
                    ? units.Count != 1 || u.TextLength != 0 || u.StartOffset != 0
                    : u.TextLength is < 1 or > 8000)))
            throw new ArgumentException("Invalid attachment cache.");
        var expectedOffset = 0;
        foreach (var unit in units)
        {
            if (unit.StartOffset != expectedOffset) throw new ArgumentException("Attachment text offsets are incomplete.");
            if (unit.IsStatusOnly) ValidateAttachmentStatusCache(manifest, unit);
            expectedOffset = checked(expectedOffset + unit.TextLength);
        }
        var bytes = units.Sum(unit => (long)Encoding.UTF8.GetByteCount(unit.Payload));
        if (bytes > 96L * 1024 * 1024) throw new ArgumentException("Attachment cache exceeds its limit.");
        return Write(bytes * 3 + 1024 * 1024, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed(); RequireBoundAccount(accountId);
                if (sourceMessageId is not null && _connection.Query("SELECT id FROM messages WHERE id=?", sourceMessageId).Count != 1)
                    throw new InvalidDataException("Attachment source is unavailable.");
                var prior = _connection.Query("SELECT account_id,source_message_id,manifest,unit_count FROM attachments WHERE id=?", id).FirstOrDefault();
                if (expected is not null)
                {
                    if (prior is null || prior[0] != accountId || prior[1] != sourceMessageId ||
                        prior[2] != expected.Manifest || ParseLong(prior[3]!) != expected.UnitCount ||
                        _connection.Query("SELECT id FROM attachment_library WHERE account_id=? AND id=? AND blob_id=? AND manifest=?",
                            accountId, id, blobId, expected.Manifest).Count != 1)
                        return false;
                }
                else if (prior is not null)
                {
                    if (prior[0] != accountId || prior[1] != sourceMessageId || prior[2] != manifest || ParseLong(prior[3]!) != units.Count)
                        throw new InvalidDataException("Attachment cache identity conflicts.");
                    return true;
                }
                _connection.Execute("BEGIN IMMEDIATE");
                try
                {
                    if (expected is null)
                        _connection.Execute("INSERT INTO attachments VALUES(?,?,?,?,?)", id, accountId, sourceMessageId, manifest, units.Count);
                    else
                    {
                        _connection.Execute("UPDATE attachments SET manifest=?,unit_count=? WHERE id=?", manifest, units.Count, id);
                        _connection.Execute("UPDATE attachment_library SET manifest=? WHERE id=?", manifest, id);
                        _connection.Execute("DELETE FROM attachment_units WHERE attachment_id=?", id);
                        _connection.Execute("DELETE FROM attachment_ocr_backfill WHERE attachment_id=?", id);
                    }
                    foreach (var unit in units)
                        _connection.Execute("INSERT INTO attachment_units VALUES(?,?,?,?,?)", id, unit.Number, unit.Payload, unit.StartOffset, unit.TextLength);
                    _connection.Execute("COMMIT");
                    if (expected is not null)
                        _parsedAttachmentBytesByAccount.Remove(accountId);
                    else if (_parsedAttachmentBytesByAccount.TryGetValue(accountId, out var cachedBytes))
                        _parsedAttachmentBytesByAccount[accountId] = checked(cachedBytes + bytes);
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
                return true;
            }
        }, StorageWriteKind.Attachment);
    }

    public ArchiveAttachmentInfo? ReadAttachmentInfo(string accountId, string id)
    {
        ValidateAttachmentId(id);
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            var row = _connection.Query("SELECT source_message_id,manifest,unit_count FROM attachments WHERE account_id=? AND id=?", accountId, id).FirstOrDefault();
            return row is null ? null : new(id, row[0], row[1]!, checked((int)ParseLong(row[2]!)));
        }
    }

    public (ArchiveAttachmentInfo Info, IReadOnlyList<ArchiveAttachmentUnit> Units)? ReadAttachmentSnapshot(
        string accountId, string id, int? unit = null)
    {
        lock (_sync)
        {
            var info = ReadAttachmentInfo(accountId, id);
            if (info is null) return null;
            var rows = unit is { } target
                ? _connection.Query("SELECT unit_number,payload,start_offset,text_length FROM attachment_units WHERE attachment_id=? AND unit_number=?", id, target)
                : _connection.Query("SELECT unit_number,payload,start_offset,text_length FROM attachment_units WHERE attachment_id=? ORDER BY unit_number", id);
            return (info, rows.Select(DecodeStoredAttachmentUnit).ToArray());
        }
    }

    public bool QueueAttachmentOcrBackfill(string accountId, ArchiveAttachmentInfo pending, Guid owner, string authorization)
    {
        ValidateAttachmentId(pending.Id);
        if (authorization.Length is < 1 or > 1024) throw new ArgumentException("Invalid OCR backfill authorization.");
        return Write(65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed(); RequireBoundAccount(accountId);
                if (_connection.Query("SELECT id FROM attachments WHERE account_id=? AND id=? AND manifest=?",
                    accountId, pending.Id, pending.Manifest).Count != 1) return false;
                _connection.Execute("""
                    INSERT INTO attachment_ocr_backfill(attachment_id,account_id,owner,authorization) VALUES(?,?,?,?)
                    ON CONFLICT(attachment_id) DO UPDATE SET owner=excluded.owner,authorization=excluded.authorization
                    """, pending.Id, accountId, owner.ToString("N"), authorization);
                return true;
            }
        }, StorageWriteKind.Attachment);
    }

    public (string Id, string Authorization)? TakeAttachmentOcrBackfill(string accountId, Guid owner)
    {
        return Write(65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed(); RequireBoundAccount(accountId);
                var row = _connection.Query("""
                    DELETE FROM attachment_ocr_backfill WHERE sequence=(
                        SELECT sequence FROM attachment_ocr_backfill
                        WHERE owner=? AND account_id=? ORDER BY sequence LIMIT 1
                    ) RETURNING attachment_id,authorization
                    """, owner.ToString("N"), accountId).FirstOrDefault();
                return row is null ? ((string, string)?)null : (row[0]!, row[1]!);
            }
        }, StorageWriteKind.Attachment);
    }

    public IReadOnlyList<ArchiveAttachmentInfo> ListMessageAttachments(string accountId, string messageId)
    {
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            return _connection.Query("SELECT id,manifest,unit_count FROM attachments WHERE account_id=? AND source_message_id=? ORDER BY id LIMIT 101", accountId, messageId)
                .Select(row => new ArchiveAttachmentInfo(row[0]!, messageId, row[1]!, checked((int)ParseLong(row[2]!)))).ToArray();
        }
    }

    public IReadOnlyList<ArchiveAttachmentUnit> ReadAttachmentUnits(string accountId, string id, int offset = 0, int maximum = 50)
    {
        ValidateAttachmentId(id);
        if (offset < 0 || maximum is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(maximum));
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            if (_connection.Query("SELECT id FROM attachments WHERE account_id=? AND id=?", accountId, id).Count != 1)
                throw new InvalidDataException("Attachment is unavailable.");
            return _connection.Query("SELECT unit_number,payload,start_offset,text_length FROM attachment_units WHERE attachment_id=? AND unit_number>? ORDER BY unit_number LIMIT ?", id, offset, maximum)
                .Select(DecodeStoredAttachmentUnit).ToArray();
        }
    }

    public CanonicalMessage? ReadScopedMessage(QueryScope scope, string messageId)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            var row = _connection.Query("""
                SELECT payload FROM messages WHERE id=? AND sent_ticks>=? AND sent_ticks<?
                AND group_id IN (SELECT value FROM json_each(?))
                """, messageId, scope.StartUtcInclusive.UtcTicks, scope.EndUtcExclusive.UtcTicks,
                JsonSerializer.Serialize(scope.GroupIds)).FirstOrDefault();
            if (row is null) return null;
            var message = StoredMessageCodec.Decode(row[0]!);
            return scope.Contains(message.GroupId, message.ServerTimestampUtc) ? message : null;
        }
    }

    public IReadOnlyList<ArchiveAttachmentInfo> ListScopedAttachments(string accountId, QueryScope scope, string? messageId, int maximum, int offset = 0)
    {
        if (maximum is < 1 or > 100 || offset is < 0 or > 100_000) throw new ArgumentOutOfRangeException(nameof(maximum));
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            var groups = scope.GroupIds.Order(StringComparer.Ordinal).ToArray();
            var sql = "SELECT a.id,a.source_message_id,a.manifest,a.unit_count FROM attachments a JOIN messages m ON m.id=a.source_message_id WHERE a.account_id=? AND m.sent_ticks>=? AND m.sent_ticks<? AND m.group_id IN (" +
                string.Join(",", groups.Select(_ => "?")) + ")" + (messageId is null ? "" : " AND m.id=?") + " ORDER BY a.id LIMIT ? OFFSET ?";
            var parameters = new List<object?> { accountId, scope.StartUtcInclusive.UtcTicks, scope.EndUtcExclusive.UtcTicks };
            parameters.AddRange(groups);
            if (messageId is not null) parameters.Add(messageId);
            parameters.Add(maximum);
            parameters.Add(offset);
            return _connection.Query(sql, parameters.ToArray()).Select(row => new ArchiveAttachmentInfo(row[0]!, row[1], row[2]!, checked((int)ParseLong(row[3]!)))).ToArray();
        }
    }

    public ArchiveAttachmentUnit? ReadAttachmentAtOffset(string accountId, string id, int offset)
    {
        ValidateAttachmentId(id);
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            var row = _connection.Query("SELECT u.unit_number,u.payload,u.start_offset,u.text_length FROM attachment_units u JOIN attachments a ON a.id=u.attachment_id WHERE a.account_id=? AND a.id=? AND u.start_offset<=? ORDER BY u.start_offset DESC LIMIT 1", accountId, id, offset).FirstOrDefault();
            if (row is null || offset > ParseLong(row[2]!) + ParseLong(row[3]!)) return null;
            return DecodeStoredAttachmentUnit(row);
        }
    }

    private static ArchiveAttachmentUnit DecodeStoredAttachmentUnit(string?[] row)
    {
        var number = checked((int)ParseLong(row[0]!));
        var start = checked((int)ParseLong(row[2]!));
        var length = checked((int)ParseLong(row[3]!));
        var statusOnly = length == 0;
        if (statusOnly)
        {
            try
            {
                using var payload = JsonDocument.Parse(row[1]!);
                if (number != 1 || start != 0 || !IsStatusPayload(payload.RootElement))
                    throw new InvalidDataException("Invalid attachment status cache.");
            }
            catch (JsonException) { throw new InvalidDataException("Invalid attachment status cache."); }
        }
        return new(number, row[1]!, start, length, statusOnly);
    }

    private static void ValidateAttachmentStatusCache(string manifest, ArchiveAttachmentUnit unit)
    {
        try
        {
            using var metadata = JsonDocument.Parse(manifest);
            using var payload = JsonDocument.Parse(unit.Payload);
            var info = metadata.RootElement;
            if (info.ValueKind != JsonValueKind.Object || !IsStatusPayload(payload.RootElement))
                throw new ArgumentException("Invalid attachment status cache.");
            var streamText = IsStreamText(info);
            if (!info.TryGetProperty("IsStatusOnly", out var only) || only.ValueKind != JsonValueKind.True ||
                !info.TryGetProperty("HasUnreadVisuals", out var visuals) ||
                visuals.ValueKind != (streamText ? JsonValueKind.False : JsonValueKind.True) ||
                !info.TryGetProperty("UnitCount", out var count) || count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var units) || units != 1 ||
                !info.TryGetProperty("TextCharacters", out var characters) || characters.ValueKind != JsonValueKind.Number || !characters.TryGetInt64(out var text) || text != 0 ||
                !info.TryGetProperty("Format", out var format) || format.ValueKind != JsonValueKind.String ||
                (streamText ? format.GetString() is not ("txt" or "md" or "csv" or "json" or "pdf" or "docx" or "pptx" or "xlsx")
                    : format.GetString() is not ("pdf" or "docx" or "pptx" or "xlsx" or
                        "png" or "jpg" or "jpeg" or "bmp" or "webp" or "gif" or "tif" or "tiff")) ||
                streamText != IsStreamText(payload.RootElement))
                throw new ArgumentException("Invalid attachment status cache.");
        }
        catch (JsonException) { throw new ArgumentException("Invalid attachment status cache."); }
    }

    private static bool IsStreamText(JsonElement value) =>
        value.TryGetProperty("IsStreamingText", out var streaming) && streaming.ValueKind == JsonValueKind.True;

    private static bool IsStatusPayload(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty("IsStatusOnly", out var only) && only.ValueKind == JsonValueKind.True &&
        value.TryGetProperty("HasUnreadVisuals", out var visuals) &&
        visuals.ValueKind == (IsStreamText(value) ? JsonValueKind.False : JsonValueKind.True) &&
        value.TryGetProperty("Number", out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out var unit) && unit == 1 &&
        value.TryGetProperty("Text", out var text) && text.ValueKind == JsonValueKind.String && text.GetString() == string.Empty &&
        (!value.TryGetProperty("IsOcr", out var ocr) || ocr.ValueKind == JsonValueKind.False);

    private static void ValidateAttachmentId(string id)
    {
        if (id.Length != 64 || !id.All(char.IsAsciiHexDigit)) throw new ArgumentException("Invalid attachment identity.");
    }

    public void SaveLibraryAsset(string accountId, string id, string? blobId, long originalBytes, string manifest, int? sourcePosition = null)
    {
        ValidateAttachmentId(id);
        if (blobId is not null) ValidateAttachmentId(blobId);
        if (originalBytes < 0 || string.IsNullOrWhiteSpace(manifest) ||
            Encoding.UTF8.GetByteCount(manifest) > 65536 || sourcePosition < 0)
            throw new ArgumentException("Invalid file library metadata.");
        Write(Encoding.UTF8.GetByteCount(manifest) * 3L + 65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed(); RequireBoundAccount(accountId);
                var prior = _connection.Query("SELECT account_id FROM attachment_library WHERE id=?", id).FirstOrDefault();
                if (prior is not null && prior[0] != accountId) throw new InvalidDataException("File library account mismatch.");
                _connection.Execute("BEGIN IMMEDIATE");
                try
                {
                    _connection.Execute("INSERT INTO attachment_library(id,account_id,blob_id,original_bytes,manifest,source_position) VALUES(?,?,?,?,?,?) ON CONFLICT(id) DO UPDATE SET blob_id=coalesce(excluded.blob_id,blob_id),original_bytes=max(original_bytes,excluded.original_bytes),manifest=excluded.manifest,source_position=coalesce(source_position,excluded.source_position)",
                        id, accountId, blobId, originalBytes, manifest, sourcePosition);
                    if (prior is null)
                        _connection.Execute("INSERT INTO attachment_library_import_times VALUES(?,?)", id, DateTimeOffset.UtcNow.UtcTicks);
                    _connection.Execute("COMMIT");
                    return true;
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
            }
        }, StorageWriteKind.Attachment);
    }

    public IReadOnlyList<ArchiveLibraryAsset> ReadLibraryAssets(string accountId)
    {
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            return _connection.Query("""
                SELECT l.id,l.blob_id,l.original_bytes,l.manifest,l.source_position,coalesce(c.bytes,0),coalesce(c.units,0),t.imported_ticks
                FROM (
                    SELECT id,blob_id,original_bytes,manifest,source_position FROM attachment_library WHERE account_id=?
                    UNION ALL
                    SELECT a.id,NULL,0,a.manifest,NULL FROM attachments a WHERE a.account_id=?
                    AND NOT EXISTS(SELECT 1 FROM attachment_library l WHERE l.id=a.id)
                ) l LEFT JOIN (
                    SELECT attachment_id,sum(length(CAST(payload AS BLOB))) AS bytes,count(*) AS units
                    FROM attachment_units GROUP BY attachment_id
                ) c ON c.attachment_id=l.id
                LEFT JOIN attachment_library_import_times t ON t.id=l.id ORDER BY l.id
                """,
                accountId, accountId).Select(DecodeLibraryAsset).ToArray();
        }
    }

    /// <summary>
    /// The same entries as <see cref="ReadLibraryAssets(string)"/> without aggregating parsed content, so
    /// storage previews can choose their candidates without reading every stored parsed unit.
    /// </summary>
    public IReadOnlyList<ArchiveLibraryManifest> ReadLibraryManifests(string accountId)
    {
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            return _connection.Query("""
                SELECT l.id,l.blob_id,l.manifest FROM (
                    SELECT id,blob_id,manifest FROM attachment_library WHERE account_id=?
                    UNION ALL
                    SELECT a.id,NULL,a.manifest FROM attachments a WHERE a.account_id=?
                    AND NOT EXISTS(SELECT 1 FROM attachment_library l WHERE l.id=a.id)
                ) l ORDER BY l.id
                """, accountId, accountId).Select(row => new ArchiveLibraryManifest(row[0]!, row[1], row[2]!)).ToArray();
        }
    }

    /// <summary>
    /// The entries of <see cref="ReadLibraryAssets(string)"/> with these identities, with identical values;
    /// parsed content is aggregated only for them. Unknown identities are omitted.
    /// </summary>
    public IReadOnlyList<ArchiveLibraryAsset> ReadLibraryAssetsById(string accountId, IEnumerable<string> ids, CancellationToken token)
    {
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            var assets = new List<ArchiveLibraryAsset>();
            // Three uses of each batch plus two account parameters stay well below SQLite's 999-variable floor.
            foreach (var batch in ids.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Chunk(200))
            {
                token.ThrowIfCancellationRequested();
                var placeholders = string.Join(',', batch.Select(_ => '?'));
                var identities = batch.Cast<object?>().ToArray();
                var parameters = identities.Prepend(accountId).Concat(identities.Prepend(accountId)).Concat(identities).ToArray();
                assets.AddRange(_connection.Query($"""
                    SELECT l.id,l.blob_id,l.original_bytes,l.manifest,l.source_position,coalesce(c.bytes,0),coalesce(c.units,0),t.imported_ticks
                    FROM (
                        SELECT id,blob_id,original_bytes,manifest,source_position FROM attachment_library WHERE account_id=? AND id IN ({placeholders})
                        UNION ALL
                        SELECT a.id,NULL,0,a.manifest,NULL FROM attachments a WHERE a.account_id=? AND a.id IN ({placeholders})
                        AND NOT EXISTS(SELECT 1 FROM attachment_library l WHERE l.id=a.id)
                    ) l LEFT JOIN (
                        SELECT attachment_id,sum(length(CAST(payload AS BLOB))) AS bytes,count(*) AS units
                        FROM attachment_units WHERE attachment_id IN ({placeholders}) GROUP BY attachment_id
                    ) c ON c.attachment_id=l.id
                    LEFT JOIN attachment_library_import_times t ON t.id=l.id ORDER BY l.id
                    """, parameters).Select(DecodeLibraryAsset));
            }
            return assets;
        }
    }

    public IReadOnlyDictionary<string, ArchiveLibrarySource> ReadLibrarySources(string accountId,
        IEnumerable<string> sourceMessageIds, CancellationToken token)
    {
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            var sources = new Dictionary<string, ArchiveLibrarySource>(StringComparer.Ordinal);
            foreach (var batch in sourceMessageIds.Distinct(StringComparer.Ordinal).Chunk(200))
            {
                token.ThrowIfCancellationRequested();
                var placeholders = string.Join(',', batch.Select(_ => '?'));
                var parameters = batch.Cast<object?>().Prepend(accountId).ToArray();
                foreach (var row in _connection.Query($"SELECT m.id,c.scope_key,c.display_name,m.sent_ticks FROM messages m JOIN conversations c ON c.scope_key=m.group_id AND c.account_id=? WHERE m.id IN ({placeholders})", parameters))
                    sources.Add(row[0]!, new ArchiveLibrarySource(row[1]!, row[2]!, new DateTimeOffset(ParseLong(row[3]!), TimeSpan.Zero)));
            }
            return sources;
        }
    }

    public ArchiveLibraryAsset? ReadLibraryAsset(string accountId, string id)
    {
        ValidateAttachmentId(id);
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            var row = _connection.Query("""
                SELECT l.id,l.blob_id,l.original_bytes,l.manifest,l.source_position,coalesce(c.bytes,0),coalesce(c.units,0),t.imported_ticks
                FROM (
                    SELECT id,blob_id,original_bytes,manifest,source_position FROM attachment_library WHERE account_id=? AND id=?
                    UNION ALL
                    SELECT a.id,NULL,0,a.manifest,NULL FROM attachments a WHERE a.account_id=? AND a.id=?
                    AND NOT EXISTS(SELECT 1 FROM attachment_library l WHERE l.id=a.id)
                ) l LEFT JOIN (
                    SELECT attachment_id,sum(length(CAST(payload AS BLOB))) AS bytes,count(*) AS units
                    FROM attachment_units WHERE attachment_id=? GROUP BY attachment_id
                ) c ON c.attachment_id=l.id
                LEFT JOIN attachment_library_import_times t ON t.id=l.id
                """, accountId, id, accountId, id, id).SingleOrDefault();
            return row is null ? null : DecodeLibraryAsset(row);
        }
    }

    private static ArchiveLibraryAsset DecodeLibraryAsset(string?[] row) => new(row[0]!, row[1], ParseLong(row[2]!), row[3]!,
        ParseLong(row[5]!), checked((int)ParseLong(row[6]!)), row[4] is null ? null : checked((int)ParseLong(row[4]!)), ParseTimestamp(row[7]));

    public long GetParsedAttachmentBytes(string accountId)
    {
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            if (_parsedAttachmentBytesByAccount.TryGetValue(accountId, out var cached)) return cached;
            var total = ParseLong(_connection.Query("SELECT coalesce(sum(length(CAST(u.payload AS BLOB))),0) FROM attachment_units u JOIN attachments a ON a.id=u.attachment_id WHERE a.account_id=?", accountId)[0][0]!);
            _parsedAttachmentBytesByAccount[accountId] = total;
            return total;
        }
    }

    public bool HasLibraryBlob(string accountId, string assetId, string blobId)
    {
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            return _connection.Query("SELECT 1 FROM attachment_library WHERE id=? AND account_id=? AND blob_id=?", assetId, accountId, blobId).Count != 0;
        }
    }

    public int CountLibraryBlobReferences(string accountId, string blobId)
    {
        ValidateAttachmentId(blobId);
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            return checked((int)ParseLong(_connection.Query("SELECT count(*) FROM attachment_library WHERE account_id=? AND blob_id=?", accountId, blobId)[0][0]!));
        }
    }

    public IReadOnlyDictionary<string, int> ReadLibraryBlobReferenceCounts(string accountId)
    {
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            return _connection.Query("SELECT blob_id,count(*) FROM attachment_library WHERE account_id=? AND blob_id IS NOT NULL GROUP BY blob_id",
                    accountId)
                .ToDictionary(row => row[0]!, row => checked((int)ParseLong(row[1]!)), StringComparer.Ordinal);
        }
    }

    /// <summary>Removes only reconstructible attachment text; SQLite pages become reusable, not physically smaller.</summary>
    public long ClearAttachmentTextCache(string accountId, string id, bool removeLibraryEntry = false)
    {
        ValidateAttachmentId(id);
        return Write(65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed(); RequireBoundAccount(accountId);
                var existing = _connection.Query("SELECT manifest,source_message_id,unit_count FROM attachments WHERE account_id=? AND id=?", accountId, id).FirstOrDefault();
                var bytes = ParseLong(_connection.Query("SELECT coalesce(sum(length(CAST(payload AS BLOB))),0) FROM attachment_units WHERE attachment_id=?", id)[0][0]!);
                _connection.Execute("BEGIN IMMEDIATE");
                try
                {
                    if (!removeLibraryEntry && existing is not null)
                        _connection.Execute("INSERT INTO attachment_library(id,account_id,blob_id,original_bytes,manifest,source_position) VALUES(?,?,NULL,0,?,NULL) ON CONFLICT(id) DO NOTHING", id, accountId, existing[0]!);
                    _connection.Execute("DELETE FROM attachment_units WHERE attachment_id=?", id);
                    _connection.Execute("DELETE FROM attachment_ocr_backfill WHERE attachment_id=?", id);
                    _connection.Execute("DELETE FROM attachments WHERE account_id=? AND id=?", accountId, id);
                    if (removeLibraryEntry) _connection.Execute("DELETE FROM attachment_library WHERE account_id=? AND id=?", accountId, id);
                    _connection.Execute("COMMIT");
                    _parsedAttachmentBytesByAccount.Remove(accountId);
                    return bytes;
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
            }
        });
    }
}
