using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record AcademicArchiveMessageIndex(string MessageId, string GroupId, DateTimeOffset SentAtUtc, string SenderId);

public sealed partial class EncryptedMessageArchive
{
    public IReadOnlyList<AcademicArchiveMessageIndex> ReadAcademicRealtimeReceipts(string accountId, int limit,
        IReadOnlyCollection<string>? groupIds = null)
    {
        if (limit is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(limit));
        var groups = groupIds?.Distinct(StringComparer.Ordinal).ToArray();
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            if (groups is { Length: 0 }) return [];
            var filter = groups is null ? string.Empty :
                $" WHERE m.group_id IN ({string.Join(',', groups.Select(_ => '?'))})";
            var parameters = groups is null ? new object?[] { limit } : groups.Cast<object?>().Append(limit).ToArray();
            return _connection.Query($"""
                SELECT m.id,m.group_id,m.sent_ticks,m.sender_id FROM academic_realtime_receipts r JOIN messages m ON m.id=r.message_id
                {filter}
                ORDER BY r.rowid LIMIT ?
                """, parameters).Select(ToAcademicIndex).ToArray();
        }
    }

    public void CompleteAcademicRealtimeReceipts(string accountId, IReadOnlyList<string> ids)
    {
        if (ids.Count is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(ids));
        Write(65536, () =>
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                RequireBoundAccount(accountId);
                var placeholders = string.Join(',', ids.Select(_ => '?'));
                _connection.Execute($"DELETE FROM academic_realtime_receipts WHERE message_id IN ({placeholders})",
                    ids.Cast<object?>().ToArray());
            }
            return true;
        });
    }

    public IReadOnlyList<AcademicArchiveMessageIndex> ReadAcademicMessageReferences(
        string accountId, QueryScope scope, int limit, CancellationToken cancellationToken, string? afterMessageId = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            cancellationToken.ThrowIfCancellationRequested();
            var groups = scope.GroupIds.Order(StringComparer.Ordinal).ToArray();
            var placeholders = string.Join(',', groups.Select(_ => '?'));
            var arguments = groups.Cast<object?>().Concat(
                [scope.StartUtcInclusive.UtcTicks, scope.EndUtcExclusive.UtcTicks]).ToList();
            var after = "";
            if (afterMessageId is not null)
            {
                after = " AND (sent_ticks>? OR (sent_ticks=? AND id>?))";
                arguments.AddRange([scope.StartUtcInclusive.UtcTicks, scope.StartUtcInclusive.UtcTicks, afterMessageId]);
            }
            arguments.Add(limit);
            var rows = _connection.Query(
                $"SELECT id,group_id,sent_ticks,sender_id FROM messages WHERE group_id IN ({placeholders}) AND sent_ticks>=? AND sent_ticks<?{after} ORDER BY sent_ticks,id LIMIT ?",
                arguments.ToArray());
            cancellationToken.ThrowIfCancellationRequested();
            return rows.Select(ToAcademicIndex).ToArray();
        }
    }

    public IReadOnlyList<CanonicalMessage> ReadAcademicNeighbors(string accountId, QueryScope scope,
        CanonicalMessage anchor, int limitPerSide, CancellationToken cancellationToken)
    {
        if (limitPerSide is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(limitPerSide));
        if (!scope.AllowContext || scope.GroupIds.Count != 1 || !scope.Contains(anchor.GroupId, anchor.ServerTimestampUtc) ||
            anchor.GroupId.StartsWith("qqdm:", StringComparison.Ordinal))
            throw new ArgumentException("The academic context must be confined to the anchor group and authorized time.", nameof(scope));
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            var arguments = new object?[] { anchor.GroupId, scope.StartUtcInclusive.UtcTicks, scope.EndUtcExclusive.UtcTicks,
                anchor.ServerTimestampUtc.UtcTicks, anchor.ServerTimestampUtc.UtcTicks, anchor.MessageId, limitPerSide };
            var previous = _connection.Query("""
                SELECT payload FROM messages WHERE group_id=? AND sent_ticks>=? AND sent_ticks<?
                    AND (sent_ticks<? OR (sent_ticks=? AND id<?))
                    AND length(CAST(payload AS BLOB))<=524288
                ORDER BY sent_ticks DESC,id DESC LIMIT ?
                """, arguments);
            cancellationToken.ThrowIfCancellationRequested();
            var following = _connection.Query("""
                SELECT payload FROM messages WHERE group_id=? AND sent_ticks>=? AND sent_ticks<?
                    AND (sent_ticks>? OR (sent_ticks=? AND id>?))
                    AND length(CAST(payload AS BLOB))<=524288
                ORDER BY sent_ticks,id LIMIT ?
                """, arguments);
            cancellationToken.ThrowIfCancellationRequested();
            var result = DecodeRows(previous.Concat(following).ToArray());
            if (result.Any(message => !scope.Contains(message.GroupId, message.ServerTimestampUtc)))
                throw new InvalidDataException("Academic context payload does not match its indexed scope.");
            return result;
        }
    }

    public CanonicalMessage? ReadAcademicContextReply(string accountId, QueryScope scope, string messageId)
    {
        if (!scope.AllowContext || scope.GroupIds.Count != 1 || scope.GroupIds.Single().StartsWith("qqdm:", StringComparison.Ordinal))
            throw new ArgumentException("The academic reply must be confined to one group.", nameof(scope));
        ValidateAcademicJobId(messageId);
        lock (_sync)
        {
            ThrowIfDisposed();
            RequireBoundAccount(accountId);
            var row = _connection.Query("""
                SELECT payload FROM messages WHERE id=? AND group_id=? AND sent_ticks>=? AND sent_ticks<?
                    AND length(CAST(payload AS BLOB))<=524288
                """, messageId, scope.GroupIds.Single(), scope.StartUtcInclusive.UtcTicks, scope.EndUtcExclusive.UtcTicks)
                .FirstOrDefault();
            if (row is null) return null;
            var message = StoredMessageCodec.Decode(row[0]!);
            if (message.MessageId != messageId || !scope.Contains(message.GroupId, message.ServerTimestampUtc))
                throw new InvalidDataException("Academic reply payload does not match its indexed scope.");
            return message;
        }
    }

    private static AcademicArchiveMessageIndex ToAcademicIndex(string?[] row) => new(row[0]!, row[1]!,
        new DateTimeOffset(ParseLong(row[2]!), TimeSpan.Zero), row[3]!);
}
