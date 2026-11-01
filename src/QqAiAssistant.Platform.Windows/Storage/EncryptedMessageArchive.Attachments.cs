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
    long ParsedPayloadBytes, int ParsedUnits, int? SourcePosition = null);

public sealed partial class EncryptedMessageArchive
{
    private void InitializeAttachments()
    {
        _connection.Execute("CREATE TABLE IF NOT EXISTS attachments(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,source_message_id TEXT,manifest TEXT NOT NULL,unit_count INTEGER NOT NULL)");
        _connection.Execute("CREATE INDEX IF NOT EXISTS attachments_source ON attachments(account_id,source_message_id,id)");
        _connection.Execute("CREATE TABLE IF NOT EXISTS attachment_units(attachment_id TEXT NOT NULL REFERENCES attachments(id),unit_number INTEGER NOT NULL,payload TEXT NOT NULL,start_offset INTEGER NOT NULL,text_length INTEGER NOT NULL,PRIMARY KEY(attachment_id,unit_number))");
        _connection.Execute("CREATE INDEX IF NOT EXISTS attachment_unit_offset ON attachment_units(attachment_id,start_offset)");
        _connection.Execute("CREATE TABLE IF NOT EXISTS attachment_library(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,blob_id TEXT,original_bytes INTEGER NOT NULL,manifest TEXT NOT NULL,source_position INTEGER)");
    }

    // New parser revisions create a new identity. A completed cache entry is immutable.
    public void SaveAttachment(string accountId, string id, string? sourceMessageId, string manifest,
        IReadOnlyList<ArchiveAttachmentUnit> units)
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
            if (unit.IsStatusOnly) ValidateVisualStatusCache(manifest, unit);
            expectedOffset = checked(expectedOffset + unit.TextLength);
        }
        var bytes = units.Sum(unit => (long)Encoding.UTF8.GetByteCount(unit.Payload));
        if (bytes > 96L * 1024 * 1024) throw new ArgumentException("Attachment cache exceeds its limit.");
        Write(bytes * 3 + 1024 * 1024, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed(); RequireBoundAccount(accountId);
                if (sourceMessageId is not null && _connection.Query("SELECT id FROM messages WHERE id=?", sourceMessageId).Count != 1)
                    throw new InvalidDataException("Attachment source is unavailable.");
                var prior = _connection.Query("SELECT account_id,source_message_id,manifest,unit_count FROM attachments WHERE id=?", id).FirstOrDefault();
                if (prior is not null)
                {
                    if (prior[0] != accountId || prior[1] != sourceMessageId || prior[2] != manifest || ParseLong(prior[3]!) != units.Count)
                        throw new InvalidDataException("Attachment cache identity conflicts.");
                    return true;
                }
                _connection.Execute("BEGIN IMMEDIATE");
                try
                {
                    _connection.Execute("INSERT INTO attachments VALUES(?,?,?,?,?)", id, accountId, sourceMessageId, manifest, units.Count);
                    foreach (var unit in units)
                        _connection.Execute("INSERT INTO attachment_units VALUES(?,?,?,?,?)", id, unit.Number, unit.Payload, unit.StartOffset, unit.TextLength);
                    _connection.Execute("COMMIT");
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
            var row = _connection.Query("SELECT payload FROM messages WHERE id=?", messageId).FirstOrDefault();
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
                if (number != 1 || start != 0 || !IsVisualStatusPayload(payload.RootElement))
                    throw new InvalidDataException("Invalid attachment status cache.");
            }
            catch (JsonException) { throw new InvalidDataException("Invalid attachment status cache."); }
        }
        return new(number, row[1]!, start, length, statusOnly);
    }

    private static void ValidateVisualStatusCache(string manifest, ArchiveAttachmentUnit unit)
    {
        try
        {
            using var metadata = JsonDocument.Parse(manifest);
            using var payload = JsonDocument.Parse(unit.Payload);
            var info = metadata.RootElement;
            if (info.ValueKind != JsonValueKind.Object ||
                !info.TryGetProperty("IsStatusOnly", out var only) || only.ValueKind != JsonValueKind.True ||
                !info.TryGetProperty("HasUnreadVisuals", out var visuals) || visuals.ValueKind != JsonValueKind.True ||
                !info.TryGetProperty("UnitCount", out var count) || count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var units) || units != 1 ||
                !info.TryGetProperty("TextCharacters", out var characters) || characters.ValueKind != JsonValueKind.Number || !characters.TryGetInt64(out var text) || text != 0 ||
                !info.TryGetProperty("Format", out var format) || format.ValueKind != JsonValueKind.String ||
                format.GetString() is not ("pdf" or "docx" or "pptx" or "xlsx") ||
                !IsVisualStatusPayload(payload.RootElement))
                throw new ArgumentException("Invalid visual attachment status cache.");
        }
        catch (JsonException) { throw new ArgumentException("Invalid visual attachment status cache."); }
    }

    private static bool IsVisualStatusPayload(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty("IsStatusOnly", out var only) && only.ValueKind == JsonValueKind.True &&
        value.TryGetProperty("HasUnreadVisuals", out var visuals) && visuals.ValueKind == JsonValueKind.True &&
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
        if (originalBytes is < 0 or > 128L * 1024 * 1024 || string.IsNullOrWhiteSpace(manifest) ||
            Encoding.UTF8.GetByteCount(manifest) > 65536 || sourcePosition < 0)
            throw new ArgumentException("Invalid file library metadata.");
        Write(Encoding.UTF8.GetByteCount(manifest) * 3L + 65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed(); RequireBoundAccount(accountId);
                var prior = _connection.Query("SELECT account_id FROM attachment_library WHERE id=?", id).FirstOrDefault();
                if (prior is not null && prior[0] != accountId) throw new InvalidDataException("File library account mismatch.");
                _connection.Execute("INSERT INTO attachment_library VALUES(?,?,?,?,?,?) ON CONFLICT(id) DO UPDATE SET blob_id=coalesce(excluded.blob_id,blob_id),original_bytes=max(original_bytes,excluded.original_bytes),manifest=excluded.manifest,source_position=coalesce(source_position,excluded.source_position)",
                    id, accountId, blobId, originalBytes, manifest, sourcePosition);
                return true;
            }
        }, StorageWriteKind.Attachment);
    }

    public IReadOnlyList<ArchiveLibraryAsset> ReadLibraryAssets(string accountId)
    {
        lock (_sync)
        {
            ThrowIfDisposed(); RequireBoundAccount(accountId);
            var rows = _connection.Query("SELECT l.id,l.blob_id,l.original_bytes,l.manifest,l.source_position FROM attachment_library l WHERE l.account_id=? UNION ALL SELECT a.id,NULL,0,a.manifest,NULL FROM attachments a WHERE a.account_id=? AND NOT EXISTS(SELECT 1 FROM attachment_library l WHERE l.id=a.id) ORDER BY 1 LIMIT 5001", accountId, accountId);
            if (rows.Count > 5000) throw new InvalidDataException("File library exceeds the local listing limit.");
            return rows.Select(row =>
            {
                var cache = _connection.Query("SELECT coalesce(sum(length(CAST(payload AS BLOB))),0),count(*) FROM attachment_units WHERE attachment_id=?", row[0]!)[0];
                return new ArchiveLibraryAsset(row[0]!, row[1], ParseLong(row[2]!), row[3]!, ParseLong(cache[0]!),
                    checked((int)ParseLong(cache[1]!)), row[4] is null ? null : checked((int)ParseLong(row[4]!)));
            }).ToArray();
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
                    _connection.Execute("DELETE FROM attachments WHERE account_id=? AND id=?", accountId, id);
                    if (removeLibraryEntry) _connection.Execute("DELETE FROM attachment_library WHERE account_id=? AND id=?", accountId, id);
                    _connection.Execute("COMMIT"); return bytes;
                }
                catch { _connection.Execute("ROLLBACK"); throw; }
            }
        });
    }
}
