using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record ArchiveMediaElement(string MessageId, string GroupId, string GroupDisplayName,
    DateTimeOffset SentAtUtc, int ElementPosition, string? FileText, string? DeclaredSize)
{
    public string? ImageFileName { get; init; }
}

public sealed partial class EncryptedMessageArchive
{
    private const int MediaCatalogPageSize = 256;

    public IReadOnlyList<ArchiveMediaElement> ReadScopedMediaElements(QueryScope scope, MessageElementKind kind,
        CancellationToken token = default)
    {
        var marker = kind switch
        {
            MessageElementKind.Image => "[图片]",
            MessageElementKind.File => "[文件 ",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        return ReadScopedMediaCatalog<ArchiveMediaElement>(scope, null, marker, kind, token, (message, items) =>
        {
            foreach (var element in message.Elements)
            {
                if (element.Kind != kind) continue;
                items.Add(new(message.MessageId, message.GroupId, message.GroupDisplayName, message.ServerTimestampUtc,
                    element.Position, kind == MessageElementKind.File ? element.Text : null,
                    kind == MessageElementKind.File ? element.Attributes.GetValueOrDefault("size") : null)
                {
                    ImageFileName = kind == MessageElementKind.Image ? element.Attributes.GetValueOrDefault("file") : null
                });
            }
        }).Items;
    }

    private (IReadOnlyList<CanonicalMessage> Messages, bool ListingIsComplete) ReadScopedMediaMessages(
        QueryScope scope, int maximum, string marker, MessageElementKind kind, CancellationToken token)
    {
        if (maximum is < 1 or > MaximumFullReadMessages) throw new ArgumentOutOfRangeException(nameof(maximum));
        return ReadScopedMediaCatalog<CanonicalMessage>(scope, maximum, marker, kind, token, (message, candidates) =>
        {
            if (message.Elements.Any(element => element.Kind == kind)) candidates.Add(message);
        });
    }

    private (IReadOnlyList<T> Items, bool ListingIsComplete) ReadScopedMediaCatalog<T>(QueryScope scope, int? maximum,
        string marker, MessageElementKind kind, CancellationToken token, Action<CanonicalMessage, List<T>> select)
    {
        ArgumentNullException.ThrowIfNull(scope);
        token.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfDisposed();
            var groups = scope.GroupIds.Order(StringComparer.Ordinal).ToArray();
            EnsureScopesBelongToAccount(groups, token);
            var placeholders = string.Join(',', groups.Select(_ => '?'));
            var scopeParameters = groups.Cast<object?>()
                .Concat([scope.StartUtcInclusive.UtcTicks, scope.EndUtcExclusive.UtcTicks, marker]).ToArray();
            var candidates = new List<T>();
            long? beforeTicks = null;
            string? beforeId = null;
            var remaining = maximum;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                // The extra index row signals truncation for capped catalog callers, including
                // candidates that merely contain a literal instance of the text marker.
                var take = remaining is { } count ? Math.Min(MediaCatalogPageSize, count + 1) : MediaCatalogPageSize;
                var parameters = beforeTicks is null ? scopeParameters.Concat([take]).ToArray()
                    : scopeParameters.Concat([beforeTicks.Value, beforeId, take]).ToArray();
                var cursor = beforeTicks is null ? "" : "AND (sent_ticks,id)<(?,?) ";
                var rows = _connection.ReadRows(
                    $"SELECT id,group_id,sent_ticks,payload FROM messages WHERE group_id IN ({placeholders}) " +
                    "AND sent_ticks>=? AND sent_ticks<? AND instr(search_text,?)>0 " +
                    cursor + "ORDER BY sent_ticks DESC,id DESC LIMIT ?", parameters);
                var rowsRead = 0;
                foreach (var row in rows)
                {
                    token.ThrowIfCancellationRequested();
                    if (remaining == 0) return (candidates.AsReadOnly(), false);
                    rowsRead++;
                    remaining--;
                    beforeId = row[0]!;
                    beforeTicks = ParseLong(row[2]!);
                    var message = StoredMessageCodec.Decode(row[3]!);
                    if (message.MessageId != beforeId || message.GroupId != row[1] ||
                        message.ServerTimestampUtc.UtcTicks != beforeTicks ||
                        !scope.Contains(message.GroupId, message.ServerTimestampUtc))
                        throw new InvalidDataException(kind == MessageElementKind.File
                            ? "Scoped file index is inconsistent."
                            : "Scoped image index is inconsistent.");
                    select(message, candidates);
                }
                token.ThrowIfCancellationRequested();
                if (rowsRead < take) return (candidates.AsReadOnly(), true);
            }
        }
    }
}
