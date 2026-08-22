using System.Collections.Frozen;

namespace QqAiAssistant.Search.Authorization;

public sealed class QueryScope
{
    public QueryScope(
        IEnumerable<string> groupIds,
        DateTimeOffset startInclusive,
        DateTimeOffset endExclusive)
    {
        ArgumentNullException.ThrowIfNull(groupIds);
        var normalizedGroups = groupIds
            .Select(NormalizeGroupId)
            .ToFrozenSet(StringComparer.Ordinal);
        if (normalizedGroups.Count is < 1 or > 3)
        {
            throw new ArgumentException(
                "A query scope must contain between 1 and 3 groups.",
                nameof(groupIds));
        }
        if (startInclusive == default || endExclusive == default)
        {
            throw new ArgumentException("Scope timestamps must be present.");
        }

        var startUtc = startInclusive.ToUniversalTime();
        var endUtc = endExclusive.ToUniversalTime();
        if (endUtc <= startUtc)
        {
            throw new ArgumentException(
                "Scope end must be later than its start.",
                nameof(endExclusive));
        }

        GroupIds = normalizedGroups;
        StartUtcInclusive = startUtc;
        EndUtcExclusive = endUtc;
    }

    public IReadOnlySet<string> GroupIds { get; }

    public DateTimeOffset StartUtcInclusive { get; }

    public DateTimeOffset EndUtcExclusive { get; }

    public bool Contains(string groupId, DateTimeOffset timestamp)
    {
        var normalizedGroup = NormalizeGroupId(groupId);
        var utc = timestamp.ToUniversalTime();
        return GroupIds.Contains(normalizedGroup) &&
            utc >= StartUtcInclusive &&
            utc < EndUtcExclusive;
    }

    public bool IsCoverageSubsetOf(QueryScope other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return GroupIds.IsSubsetOf(other.GroupIds) &&
            StartUtcInclusive >= other.StartUtcInclusive &&
            EndUtcExclusive <= other.EndUtcExclusive;
    }

    public bool HasSameCoverage(QueryScope other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return GroupIds.SetEquals(other.GroupIds) &&
            StartUtcInclusive == other.StartUtcInclusive &&
            EndUtcExclusive == other.EndUtcExclusive;
    }

    private static string NormalizeGroupId(string groupId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        var normalized = groupId.Trim();
        if (normalized.Length > 160 ||
            normalized.Any(character =>
                !(char.IsAsciiLetterOrDigit(character) ||
                  character is '.' or '_' or ':' or '@' or '/' or '-')))
        {
            throw new ArgumentException(
                "Group IDs must be bounded opaque tokens.",
                nameof(groupId));
        }

        return normalized;
    }
}
