using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed partial class EncryptedMessageArchive
{
    private (IReadOnlyList<CanonicalMessage> Messages, bool ListingIsComplete) ReadScopedMediaMessages(
        QueryScope scope, int maximum, string marker, MessageElementKind kind, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (maximum is < 1 or > MaximumFullReadMessages) throw new ArgumentOutOfRangeException(nameof(maximum));
        token.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfDisposed();
            var groups = scope.GroupIds.Order(StringComparer.Ordinal).ToArray();
            foreach (var group in groups) EnsureScopeBelongsToAccount(group);
            var placeholders = string.Join(',', groups.Select(_ => '?'));
            var parameters = groups.Cast<object?>()
                .Concat([scope.StartUtcInclusive.UtcTicks, scope.EndUtcExclusive.UtcTicks, marker, maximum + 1])
                .ToArray();
            // The text marker finds candidates. The extra row signals truncation even if some
            // candidates contain only a literal marker and are removed after decoding.
            var rows = _connection.Query(
                $"SELECT id,group_id,sent_ticks,length(CAST(payload AS BLOB)) FROM messages WHERE group_id IN ({placeholders}) " +
                "AND sent_ticks>=? AND sent_ticks<? AND instr(search_text,?)>0 ORDER BY sent_ticks DESC,id DESC LIMIT ?", parameters);
            var candidates = new List<CanonicalMessage>();
            var complete = rows.Count <= maximum;
            long bytes = 0;
            foreach (var row in rows.Take(maximum))
            {
                token.ThrowIfCancellationRequested();
                var length = ParseLong(row[3]!);
                if (bytes + length > MaximumFullReadPayloadBytes)
                {
                    complete = false;
                    continue;
                }
                bytes += length;
                var payload = _connection.Query("SELECT payload FROM messages WHERE id=?", row[0]!)[0][0]!;
                var message = StoredMessageCodec.Decode(payload);
                if (message.MessageId != row[0] || message.GroupId != row[1] ||
                    message.ServerTimestampUtc.UtcTicks != ParseLong(row[2]!) ||
                    !scope.Contains(message.GroupId, message.ServerTimestampUtc))
                    throw new InvalidDataException(kind == MessageElementKind.File
                        ? "Scoped file index is inconsistent."
                        : "Scoped image index is inconsistent.");
                if (message.Elements.Any(element => element.Kind == kind)) candidates.Add(message);
            }
            token.ThrowIfCancellationRequested();
            return (candidates.AsReadOnly(), complete);
        }
    }
}
