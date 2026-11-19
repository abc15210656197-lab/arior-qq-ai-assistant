using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed partial class EncryptedMessageArchive : IKeywordMessageQueryStore
{
    /// <summary>Per-row allowance for citation, group, sender and time around the text when planning a send.</summary>
    internal const int KeywordMatchFramingBytes = 256;

    /// <summary>
    /// Searches the whole scope, not a leading slice of it. The size of the matches is measured before any
    /// body is decoded; when they cannot be sent whole the result carries no messages.
    /// </summary>
    public KeywordMessageMatches ReadMessagesMatchingAny(QueryScope scope, IReadOnlyList<string> terms, long maximumTextBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(terms);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumTextBytes);
        if (terms.Count > 64 || terms.Any(term => string.IsNullOrWhiteSpace(term) || term.Length > 200))
            throw new ArgumentException("Search terms must be 1-200 characters, at most 64.", nameof(terms));
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfDisposed();
            var groupIds = scope.GroupIds.Order(StringComparer.Ordinal).ToArray();
            var scopeSql = $"FROM messages WHERE group_id IN ({string.Join(',', groupIds.Select(_ => '?'))}) AND sent_ticks>=? AND sent_ticks<?";
            var scopeParameters = groupIds.Cast<object?>().ToList();
            scopeParameters.Add(scope.StartUtcInclusive.UtcTicks);
            scopeParameters.Add(scope.EndUtcExclusive.UtcTicks);
            var scoped = ParseLong(_connection.Query("SELECT count(*) " + scopeSql, scopeParameters.ToArray())[0][0]!);

            var matchSql = scopeSql;
            var matchParameters = scopeParameters.ToList();
            if (terms.Count != 0)
            {
                matchSql += " AND (" + string.Join(" OR ", terms.Select(_ => "instr(search_text,?)>0")) + ")";
                matchParameters.AddRange(terms.Select(term => (object?)term.Trim().ToUpperInvariant()));
            }
            var size = _connection.Query("SELECT count(*),coalesce(sum(length(CAST(search_text AS BLOB))),0) " + matchSql,
                matchParameters.ToArray())[0];
            var matched = ParseLong(size[0]!);
            var plannedBytes = ParseLong(size[1]!) + matched * KeywordMatchFramingBytes;
            cancellationToken.ThrowIfCancellationRequested();
            if (plannedBytes > maximumTextBytes || matched > MaximumFullReadMessages)
                return new([], checked((int)Math.Min(scoped, int.MaxValue)), checked((int)Math.Min(matched, int.MaxValue)), true);
            var messages = DecodeRows(_connection.Query("SELECT payload " + matchSql + " ORDER BY sent_ticks,id", matchParameters.ToArray()));
            cancellationToken.ThrowIfCancellationRequested();
            return new(messages, (int)scoped, (int)matched, false);
        }
    }
}
