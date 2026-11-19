using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record ArchiveScopedFileMessages(IReadOnlyList<CanonicalMessage> Messages, bool ListingIsComplete);

public sealed partial class EncryptedMessageArchive
{
    /// <summary>Bounded newest file-message metadata inside the explicit scope. No attachment is downloaded or opened.</summary>
    public ArchiveScopedFileMessages ReadScopedFileMessages(QueryScope scope, int maximum = MaximumFullReadMessages, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (maximum is < 1 or > MaximumFullReadMessages) throw new ArgumentOutOfRangeException(nameof(maximum));
        token.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfDisposed();
            var groups = scope.GroupIds.Order(StringComparer.Ordinal).ToArray();
            foreach (var group in groups) EnsureScopeBelongsToAccount(group);
            var parameters = groups.Cast<object?>().Concat([scope.StartUtcInclusive.UtcTicks, scope.EndUtcExclusive.UtcTicks, maximum + 1]).ToArray();
            var rows = _connection.Query($"SELECT id,group_id,sent_ticks,length(CAST(payload AS BLOB)) FROM messages WHERE group_id IN ({string.Join(',', groups.Select(_ => '?'))}) " +
                "AND sent_ticks>=? AND sent_ticks<? AND instr(search_text,'[文件 ')>0 ORDER BY sent_ticks DESC,id DESC LIMIT ?", parameters);
            var candidates = new List<CanonicalMessage>();
            var complete = rows.Count <= maximum; long bytes = 0;
            foreach (var row in rows.Take(maximum))
            {
                token.ThrowIfCancellationRequested();
                var length = ParseLong(row[3]!);
                if (bytes + length > MaximumFullReadPayloadBytes) { complete = false; continue; }
                bytes += length;
                var payload = _connection.Query("SELECT payload FROM messages WHERE id=?", row[0]!)[0][0]!;
                var message = StoredMessageCodec.Decode(payload);
                if (message.MessageId != row[0] || message.GroupId != row[1] || message.ServerTimestampUtc.UtcTicks != ParseLong(row[2]!) ||
                    !scope.Contains(message.GroupId, message.ServerTimestampUtc)) throw new InvalidDataException("Scoped file index is inconsistent.");
                if (message.Elements.Any(element => element.Kind == MessageElementKind.File)) candidates.Add(message);
            }
            token.ThrowIfCancellationRequested();
            return new(candidates.AsReadOnly(), complete);
        }
    }
}
