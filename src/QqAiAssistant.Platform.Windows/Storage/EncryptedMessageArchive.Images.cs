using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record ArchiveScopedImageMessages(IReadOnlyList<CanonicalMessage> Messages, bool ListingIsComplete);

public sealed partial class EncryptedMessageArchive
{
    /// <summary>Newest bounded metadata candidates in the explicit scope, never an entire-archive snapshot.</summary>
    public ArchiveScopedImageMessages ReadScopedImageMessages(QueryScope scope, int maximum = MaximumFullReadMessages, CancellationToken token = default)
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
            // search_text is the normalized visible text. False positives are filtered by the
            // canonical element kind; the sentinel still makes any truncated scan explicit.
            var rows = _connection.Query($"SELECT id,length(CAST(payload AS BLOB)) FROM messages WHERE group_id IN ({string.Join(',', groups.Select(_ => '?'))}) " +
                "AND sent_ticks>=? AND sent_ticks<? AND instr(search_text,'[图片]')>0 ORDER BY sent_ticks DESC,id DESC LIMIT ?", parameters);
            var candidates = new List<CanonicalMessage>();
            var complete = rows.Count <= maximum; long bytes = 0;
            foreach (var row in rows.Take(maximum))
            {
                token.ThrowIfCancellationRequested(); var size = ParseLong(row[1]!);
                if (bytes + size > MaximumFullReadPayloadBytes) { complete = false; continue; }
                bytes += size;
                var message = StoredMessageCodec.Decode(_connection.Query("SELECT payload FROM messages WHERE id=?", row[0]!)[0][0]!);
                if (message.Elements.Any(element => element.Kind == MessageElementKind.Image)) candidates.Add(message);
            }
            token.ThrowIfCancellationRequested();
            return new(candidates.AsReadOnly(), complete);
        }
    }
}
