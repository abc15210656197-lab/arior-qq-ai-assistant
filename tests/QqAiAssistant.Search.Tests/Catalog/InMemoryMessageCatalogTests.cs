using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Sources.Import.Fixtures;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.Search.Tests.Catalog;

public sealed class InMemoryMessageCatalogTests
{
    [Fact]
    public async Task IngestAsync_RejectsConflictingContentForOneStableMessageId()
    {
        var catalog = new InMemoryMessageCatalog();
        var source = new FixtureMessageSource(
            Path.Combine(
                AppContext.BaseDirectory,
                "Fixtures",
                "conflicting-identity.ndjson"),
            "batch-a",
            DateTimeOffset.Parse("2026-08-20T14:00:00Z"));

        await Assert.ThrowsAsync<MessageIdentityConflictException>(() =>
            catalog.IngestAsync(ValidatedMessageSource.Create(source)));
        Assert.Equal((0, 0), catalog.Count());
    }

    [Fact]
    public async Task IngestAsync_DeduplicatesStableNativeIdentityAcrossSourcesAndIgnoresRenames()
    {
        var catalog = new InMemoryMessageCatalog();
        var identity = MessageIdentity.CreateStableNative("group-001", "native-001");
        var fixtureEnvelope = CreateEnvelope(
            identity,
            MessageSourceType.Fixture,
            "原群名",
            "原昵称",
            'a');
        var productionEnvelope = CreateEnvelope(
            identity,
            MessageSourceType.NapCatRealtime,
            "更新后的群名",
            "更新后的昵称",
            'b');

        var first = await catalog.IngestAsync(ValidatedMessageSource.Create(
            new FixtureSequenceSource(fixtureEnvelope)));
        var second = await catalog.IngestAsync(ValidatedMessageSource.CreateProduction(
            new ProductionSequenceSource(productionEnvelope)));

        Assert.Equal(1, first.NewMessages);
        Assert.Equal(1, second.ExistingMessages);
        Assert.Equal((1, 2), catalog.Count());
        var stored = Assert.Single(catalog.SnapshotMessages());
        Assert.Equal(identity.MessageId, stored.MessageId);
        Assert.Equal("原群名", stored.GroupDisplayName);
        Assert.Equal("原昵称", stored.SenderDisplayName);
    }

    [Fact]
    public async Task IngestAsync_DoesNotMergeAmbiguousHeuristicCandidates()
    {
        var catalog = new InMemoryMessageCatalog();
        var elements = new[]
        {
            new MessageElement(0, MessageElementKind.Text, "相同正文")
        };
        var firstIdentity = MessageIdentity.CreateAmbiguousHeuristic(
            "group-001",
            "sender-001",
            DateTimeOffset.Parse("2026-08-20T14:00:00Z"),
            elements,
            occurrenceDiscriminator: "fixture-row-1");
        var secondIdentity = MessageIdentity.CreateAmbiguousHeuristic(
            "group-001",
            "sender-001",
            DateTimeOffset.Parse("2026-08-20T14:00:00Z"),
            elements,
            occurrenceDiscriminator: "napcat-event-1");

        var report = await catalog.IngestAsync(ValidatedMessageSource.Create(
            new FixtureSequenceSource(
                CreateEnvelope(firstIdentity, MessageSourceType.Fixture, "群", "成员", 'c'),
                CreateEnvelope(secondIdentity, MessageSourceType.Fixture, "群", "成员", 'd'))));

        Assert.Equal(firstIdentity.CorrelationKey, secondIdentity.CorrelationKey);
        Assert.Equal(2, report.NewMessages);
        Assert.Equal((2, 2), catalog.Count());
    }

    private static SourceMessageEnvelope CreateEnvelope(
        MessageIdentity identity,
        MessageSourceType sourceType,
        string groupDisplayName,
        string senderDisplayName,
        char hashCharacter)
    {
        var serverTime = DateTimeOffset.Parse("2026-08-20T14:00:00Z");
        var observedAt = DateTimeOffset.Parse("2026-08-20T15:00:00Z");
        var hash = new string(hashCharacter, 64);
        var message = new CanonicalMessage(
            identity,
            "group-001",
            groupDisplayName,
            "sender-001",
            senderDisplayName,
            serverTime,
            observedAt,
            observedAt,
            [new MessageElement(0, MessageElementKind.Text, "相同正文")]);
        var observation = new MessageObservation(
            $"obs_{hash}",
            message.MessageId,
            sourceType,
            batchId: $"batch-{hashCharacter}",
            externalId: "native-001",
            rawPayloadSha256: hash,
            schemaVersion: "test/v1",
            parserVersion: "test/1",
            sourceTimestamp: new SourceTimestampMetadata(
                "2026-08-20T14:00:00Z",
                SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitUtcDesignator,
                originalUtcOffsetMinutes: 0,
                fractionalSecondDigits: 0),
            parserWarnings: [],
            observedAt);
        return new SourceMessageEnvelope(message, observation);
    }

    private sealed class FixtureSequenceSource(
        params SourceMessageEnvelope[] envelopes) : IFixtureMessageSource
    {
        public MessageSourceType SourceType => MessageSourceType.Fixture;

        public async IAsyncEnumerable<SourceMessageEnvelope> ReadAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            foreach (var envelope in envelopes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return envelope;
            }
        }
    }

    private sealed class ProductionSequenceSource(
        params SourceMessageEnvelope[] envelopes) : IProductionMessageSource
    {
        public MessageSourceType SourceType => MessageSourceType.NapCatRealtime;

        public async IAsyncEnumerable<SourceMessageEnvelope> ReadAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            foreach (var envelope in envelopes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return envelope;
            }
        }
    }
}
