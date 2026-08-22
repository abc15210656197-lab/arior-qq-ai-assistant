using System.IO;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;
using QqAiAssistant.Sources.Import.Fixtures;

namespace QqAiAssistant.App.Services;

public sealed record SanitizedDemoGroup(
    string GroupId,
    string DisplayName,
    DateTimeOffset StartUtcInclusive,
    DateTimeOffset EndUtcExclusive,
    int MessageCount);

/// <summary>
/// An in-memory session for the non-publishable desktop prototype. It has no
/// user-supplied path, network, database, or persistence capability.
/// </summary>
public sealed class SanitizedDemoSession
{
    private const int ExpectedMessageCount = 21;
    private static readonly DateTimeOffset FixedObservationTime =
        DateTimeOffset.Parse("2026-08-25T00:00:00Z");
    private static readonly (string FileName, string BatchId)[] FixtureFiles =
    [
        ("academic-group.ndjson", "sanitized-ui-academic-v1"),
        ("ui-extra-groups.ndjson", "sanitized-ui-extra-v1")
    ];
    private static readonly string[] ExpectedGroupIds =
    [
        "group-campus-service",
        "group-cs-2026",
        "group-english-2026",
        "group-math-2026"
    ];

    private SanitizedDemoSession(
        IReadOnlyList<SanitizedDemoGroup> groups,
        DateTimeOffset availableStartUtcInclusive,
        DateTimeOffset availableEndUtcExclusive,
        LocalMessageQueryService queryService,
        int messageCount)
    {
        Groups = groups;
        AvailableStartUtcInclusive = availableStartUtcInclusive;
        AvailableEndUtcExclusive = availableEndUtcExclusive;
        QueryService = queryService;
        MessageCount = messageCount;
    }

    public IReadOnlyList<SanitizedDemoGroup> Groups { get; }

    public DateTimeOffset AvailableStartUtcInclusive { get; }

    public DateTimeOffset AvailableEndUtcExclusive { get; }

    public LocalMessageQueryService QueryService { get; }

    public int MessageCount { get; }

    public static async Task<SanitizedDemoSession> LoadAsync(
        CancellationToken cancellationToken = default)
    {
        var catalog = new InMemoryMessageCatalog();
        foreach (var (fileName, batchId) in FixtureFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fixturePath = Path.Combine(
                AppContext.BaseDirectory,
                "Fixtures",
                fileName);
            var source = new FixtureMessageSource(
                fixturePath,
                batchId,
                FixedObservationTime);
            await catalog.IngestAsync(
                ValidatedMessageSource.Create(source),
                cancellationToken).ConfigureAwait(false);
        }

        var messages = catalog.SnapshotMessages();
        if (messages.Count != ExpectedMessageCount)
        {
            throw new InvalidDataException(
                "The bundled sanitized demo fixtures do not match the expected message set.");
        }

        var groups = messages
            .GroupBy(message => message.GroupId, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var groupMessages = group.ToArray();
                var displayNames = groupMessages
                    .Select(message => message.GroupDisplayName)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                if (displayNames.Length != 1)
                {
                    throw new InvalidDataException(
                        "A sanitized demo group has inconsistent display names.");
                }
                if (!displayNames[0].Contains("虚构", StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        "Every sanitized demo group must remain visibly marked as fictional.");
                }

                return new SanitizedDemoGroup(
                    group.Key,
                    displayNames[0],
                    groupMessages.Min(message => message.ServerTimestampUtc),
                    ToExclusiveEnd(
                        groupMessages.Max(message => message.ServerTimestampUtc)),
                    groupMessages.Length);
            })
            .ToArray();
        if (!groups.Select(group => group.GroupId).SequenceEqual(
                ExpectedGroupIds,
                StringComparer.Ordinal))
        {
            throw new InvalidDataException(
                "The bundled sanitized demo fixtures contain an unexpected group.");
        }

        return new SanitizedDemoSession(
            Array.AsReadOnly(groups),
            messages.Min(message => message.ServerTimestampUtc),
            ToExclusiveEnd(messages.Max(message => message.ServerTimestampUtc)),
            new LocalMessageQueryService(catalog),
            messages.Count);
    }

    private static DateTimeOffset ToExclusiveEnd(DateTimeOffset inclusiveValue)
    {
        var utc = inclusiveValue.ToUniversalTime();
        var visibleMinute = new DateTimeOffset(
            utc.Year,
            utc.Month,
            utc.Day,
            utc.Hour,
            utc.Minute,
            second: 0,
            TimeSpan.Zero);
        return visibleMinute.AddMinutes(1);
    }
}
