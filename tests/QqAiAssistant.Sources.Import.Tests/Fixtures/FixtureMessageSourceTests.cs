using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Sources.Import.Fixtures;

namespace QqAiAssistant.Sources.Import.Tests.Fixtures;

public sealed class FixtureMessageSourceTests
{
    [Fact]
    public async Task ReadAsync_ProducesCanonicalMessagesAndHashOnlyObservations()
    {
        var source = CreateSource("batch-a");

        var envelopes = await ReadAllAsync(source);

        Assert.Equal(12, envelopes.Count);
        Assert.All(envelopes, envelope =>
        {
            Assert.Equal(source.SourceType, envelope.Observation.SourceType);
            Assert.Equal(envelope.Message.MessageId, envelope.Observation.MessageId);
            Assert.Equal(MessageSourceType.Fixture, envelope.Observation.SourceType);
            Assert.Equal(64, envelope.Observation.RawPayloadSha256.Length);
            Assert.StartsWith("msg_", envelope.Message.MessageId);
            Assert.StartsWith("obs_", envelope.Observation.ObservationId);
            Assert.NotEmpty(envelope.Message.VisibleText);
        });
        Assert.DoesNotContain(
            typeof(MessageObservation).GetProperties(),
            property => property.Name.Contains("Payload", StringComparison.Ordinal) &&
                        property.Name != nameof(MessageObservation.RawPayloadSha256));
        Assert.IsNotAssignableFrom<IProductionMessageSource>(source);

        var visibleTokens = envelopes
            .SelectMany(envelope => envelope.Message.Elements)
            .Select(element => element.Text)
            .Where(text => text.Length >= 4)
            .ToArray();
        var observationStrings = envelopes
            .SelectMany(envelope => GetObservationStrings(envelope.Observation))
            .ToArray();
        Assert.DoesNotContain(
            observationStrings,
            metadata => visibleTokens.Any(token =>
                metadata.Contains(token, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ReadAsync_KeepsMessageIdentityStableAcrossImportBatches()
    {
        var first = await ReadAllAsync(CreateSource("batch-a"));
        var second = await ReadAllAsync(CreateSource("batch-b"));

        Assert.Equal(
            first.Select(item => item.Message.MessageId),
            second.Select(item => item.Message.MessageId));
        Assert.NotEqual(
            first[0].Observation.ObservationId,
            second[0].Observation.ObservationId);
    }

    [Fact]
    public async Task ReadAsync_PreservesElementOrderAndUtcTime()
    {
        var envelopes = await ReadAllAsync(CreateSource("batch-a"));
        var multiElement = envelopes.First(item =>
            item.Message.Elements.Count > 1 &&
            item.Observation.SourceTimestamp.TimeZoneStatus ==
            SourceTimeZoneStatus.ExplicitUtcDesignator);

        Assert.Equal(
            Enumerable.Range(0, multiElement.Message.Elements.Count),
            multiElement.Message.Elements.Select(element => element.Position));
        Assert.Equal(TimeSpan.Zero, multiElement.Message.ServerTimestampUtc.Offset);
        Assert.Equal(
            SourceTimeZoneStatus.ExplicitUtcDesignator,
            multiElement.Observation.SourceTimestamp.TimeZoneStatus);
        var offsetMessage = envelopes[0];
        Assert.Equal(
            SourceTimeZoneStatus.ExplicitOffset,
            offsetMessage.Observation.SourceTimestamp.TimeZoneStatus);
        Assert.Equal(
            8 * 60,
            offsetMessage.Observation.SourceTimestamp.OriginalUtcOffsetMinutes);
        Assert.Equal(
            "2026-08-17T08:10:00+08:00",
            offsetMessage.Observation.SourceTimestamp.NormalizedSourceValue);
        Assert.Equal(
            offsetMessage.Message.ServerTimestampUtc,
            offsetMessage.Observation.SourceTimestamp.UtcInstant);
    }

    [Fact]
    public async Task ReadAsync_PreservesOriginalElementWhitespace()
    {
        var envelope = Assert.Single(await ReadAllAsync(
            CreateSource("batch-a", "whitespace-preservation.ndjson")));

        Assert.Equal("  第一行\n第二行\t ", envelope.Message.Elements[0].Text);
    }

    [Fact]
    public async Task ReadAsync_NormalizesOpaqueIdsBeforeComputingStableIdentity()
    {
        var source = CreateSource("batch-a", "normalized-identity.ndjson");

        var envelopes = await ReadAllAsync(source);

        Assert.Equal(2, envelopes.Count);
        Assert.Equal(
            envelopes[0].Message.MessageId,
            envelopes[1].Message.MessageId);
        Assert.Equal("group-001", envelopes[0].Message.GroupId);
        Assert.Equal("group-001", envelopes[1].Message.GroupId);
        Assert.Equal("message-001", envelopes[0].Observation.ExternalId);
        Assert.Equal("message-001", envelopes[1].Observation.ExternalId);
        Assert.NotEqual(
            envelopes[0].Observation.ObservationId,
            envelopes[1].Observation.ObservationId);
    }

    [Fact]
    public async Task ReadAsync_RejectsMissingRequiredTimestamp()
    {
        var source = CreateSource("batch-a", "invalid-missing-time.ndjson");

        var exception = await Assert.ThrowsAsync<FixtureFormatException>(async () =>
            await ReadAllAsync(source));

        Assert.Equal(1, exception.LineNumber);
        Assert.Contains("sent_at is required", exception.Message);
    }

    [Fact]
    public async Task Contracts_DoNotExposeMutableBackingCollections()
    {
        var envelope = (await ReadAllAsync(CreateSource("batch-a")))[0];

        Assert.IsNotType<MessageElement[]>(envelope.Message.Elements);
        Assert.IsNotType<Dictionary<string, string>>(
            envelope.Message.Elements[0].Attributes);
        Assert.IsNotType<string[]>(envelope.Observation.ParserWarnings);
        var elements = Assert.IsAssignableFrom<IList<MessageElement>>(
            envelope.Message.Elements);
        Assert.Throws<NotSupportedException>(() =>
            elements[0] = new MessageElement(0, MessageElementKind.Text, "篡改"));
    }

    [Fact]
    public void Constructor_RejectsFilesOutsideTheFixtureOutputDirectory()
    {
        var outsidePath = Path.Combine(
            AppContext.BaseDirectory,
            "outside-fixture.ndjson");

        Assert.Throws<ArgumentException>(() =>
            new FixtureMessageSource(
                outsidePath,
                "batch-a",
                DateTimeOffset.Parse("2026-08-20T14:00:00Z")));
    }

    [Fact]
    public async Task Contracts_RejectMismatchedEnvelopeAndBodyShapedMetadata()
    {
        var message = (await ReadAllAsync(CreateSource("batch-a")))[0].Message;
        var hash = new string('a', 64);
        var mismatched = new MessageObservation(
            observationId: $"obs_{hash}",
            messageId: $"msg_{new string('b', 64)}",
            MessageSourceType.Fixture,
            batchId: "batch-a",
            externalId: "message-999",
            rawPayloadSha256: hash,
            schemaVersion: "qq-ai-fixture/v1",
            parserVersion: "fixture-parser/1",
            sourceTimestamp: TimestampMetadata(),
            parserWarnings: [],
            observedAt: DateTimeOffset.Parse("2026-08-20T14:00:00Z"));

        Assert.Throws<ArgumentException>(() =>
            new SourceMessageEnvelope(message, mismatched));
        Assert.Throws<ArgumentException>(() =>
            new MessageObservation(
                observationId: $"obs_{hash}",
                messageId: message.MessageId,
                MessageSourceType.Fixture,
                batchId: "batch-a",
                externalId: "这里不允许夹带一整段消息正文",
                rawPayloadSha256: hash,
                schemaVersion: "qq-ai-fixture/v1",
                parserVersion: "fixture-parser/1",
                sourceTimestamp: TimestampMetadata(),
                parserWarnings: [],
                observedAt: DateTimeOffset.Parse("2026-08-20T14:00:00Z")));
    }

    [Fact]
    public async Task ValidatedSource_RejectsAnObservationWithTheWrongSourceType()
    {
        var message = (await ReadAllAsync(CreateSource("batch-a")))[0].Message;
        var hash = new string('a', 64);
        var observation = new MessageObservation(
            observationId: $"obs_{hash}",
            messageId: message.MessageId,
            sourceType: MessageSourceType.UserImport,
            batchId: "batch-a",
            externalId: "message-999",
            rawPayloadSha256: hash,
            schemaVersion: "qq-ai-fixture/v1",
            parserVersion: "fixture-parser/1",
            sourceTimestamp: TimestampMetadata(),
            parserWarnings: [],
            observedAt: DateTimeOffset.Parse("2026-08-20T14:00:00Z"));
        var source = ValidatedMessageSource.Create(
            new SingleEnvelopeSource(
                MessageSourceType.Fixture,
                new SourceMessageEnvelope(message, observation)));

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in source.ReadAsync())
            {
            }
        });
    }

    [Fact]
    public void SourceTimestampMetadata_StrictlyValidatesKindZoneOffsetAndPrecision()
    {
        var valid = new SourceTimestampMetadata(
            "2026-08-20T22:00:00.125+08:00",
            SourceTimestampKind.Iso8601,
            SourceTimeZoneStatus.ExplicitOffset,
            originalUtcOffsetMinutes: 8 * 60,
            fractionalSecondDigits: 3);

        Assert.Equal(
            DateTimeOffset.Parse("2026-08-20T14:00:00.125Z"),
            valid.UtcInstant);
        Assert.Throws<ArgumentException>(() => new SourceTimestampMetadata(
            "2026-08-20T22:00:00+08:00",
            SourceTimestampKind.Iso8601,
            SourceTimeZoneStatus.ExplicitUtcDesignator,
            originalUtcOffsetMinutes: 0,
            fractionalSecondDigits: 0));
        Assert.Throws<ArgumentException>(() => new SourceTimestampMetadata(
            "2026-08-20T22:00:00.125+08:00",
            SourceTimestampKind.Iso8601,
            SourceTimeZoneStatus.ExplicitOffset,
            originalUtcOffsetMinutes: 8 * 60,
            fractionalSecondDigits: 2));
        Assert.Throws<ArgumentException>(() => new SourceTimestampMetadata(
            "2026-08-20T22:00:00+08:00",
            SourceTimestampKind.UnixSeconds,
            SourceTimeZoneStatus.Absent,
            originalUtcOffsetMinutes: null,
            fractionalSecondDigits: 0));
    }

    [Fact]
    public async Task ValidatedSource_RejectsContradictorySourceAndObservationTimes()
    {
        var original = (await ReadAllAsync(CreateSource("batch-a")))[0];
        var wrongSourceTime = CopyObservation(
            original.Observation,
            sourceTimestamp: new SourceTimestampMetadata(
                "2026-08-19T14:00:00Z",
                SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitUtcDesignator,
                originalUtcOffsetMinutes: 0,
                fractionalSecondDigits: 0));
        var wrongObservedAt = CopyObservation(
            original.Observation,
            observedAt: original.Message.LastObservedAtUtc.AddSeconds(1));

        await AssertValidatedFixtureRejectsAsync(
            new SourceMessageEnvelope(original.Message, wrongSourceTime));
        await AssertValidatedFixtureRejectsAsync(
            new SourceMessageEnvelope(original.Message, wrongObservedAt));
    }

    [Fact]
    public void MessageIdentity_SeparatesStableNativeFromAmbiguousHeuristics()
    {
        var stableA = MessageIdentity.CreateStableNative("group-001", "native-001");
        var stableB = MessageIdentity.CreateStableNative("group-001", "native-001");
        var elements = new[]
        {
            new MessageElement(0, MessageElementKind.Text, "  同一原文  ")
        };
        var firstCandidate = MessageIdentity.CreateAmbiguousHeuristic(
            "group-001",
            "sender-001",
            DateTimeOffset.Parse("2026-08-20T14:00:00Z"),
            elements,
            occurrenceDiscriminator: "fixture-row-1");
        var secondCandidate = MessageIdentity.CreateAmbiguousHeuristic(
            "group-001",
            "sender-001",
            DateTimeOffset.Parse("2026-08-20T14:00:00Z"),
            elements,
            occurrenceDiscriminator: "napcat-event-1");

        Assert.Equal(stableA, stableB);
        Assert.Equal(MessageIdentityKind.StableNative, stableA.Kind);
        Assert.Equal(MessageIdentityKind.AmbiguousHeuristic, firstCandidate.Kind);
        Assert.Equal(firstCandidate.CorrelationKey, secondCandidate.CorrelationKey);
        Assert.NotEqual(firstCandidate.MessageId, secondCandidate.MessageId);
    }

    [Fact]
    public void IdentifierContracts_UseOneSharedMaximumLength()
    {
        var maximum = new string('a', MessageContractLimits.IdentifierMaximumLength);
        var tooLong = maximum + "a";
        var identity = MessageIdentity.CreateStableNative(maximum, maximum);
        var time = DateTimeOffset.Parse("2026-08-20T14:00:00Z");
        var message = new CanonicalMessage(
            identity,
            maximum,
            "群",
            maximum,
            "成员",
            time,
            time,
            time,
            [new MessageElement(0, MessageElementKind.Text, "正文")]);
        var observation = new MessageObservation(
            maximum,
            message.MessageId,
            MessageSourceType.Fixture,
            maximum,
            maximum,
            new string('a', 64),
            maximum,
            maximum,
            TimestampMetadata(),
            [],
            time);

        Assert.Equal(maximum, observation.ObservationId);
        Assert.Throws<ArgumentException>(() =>
            MessageIdentity.CreateStableNative(tooLong, "native-001"));
        Assert.Throws<ArgumentException>(() => new MessageObservation(
            tooLong,
            message.MessageId,
            MessageSourceType.Fixture,
            "batch-a",
            null,
            new string('a', 64),
            "test/v1",
            "test/1",
            TimestampMetadata(),
            [],
            time));
    }

    [Fact]
    public async Task ValidatedCapabilities_KeepFixtureAndProductionTypesSeparate()
    {
        var envelope = (await ReadAllAsync(CreateSource("batch-a")))[0];
        var fixture = ValidatedMessageSource.Create(
            new SingleEnvelopeSource(MessageSourceType.Fixture, envelope));
        var production = ValidatedMessageSource.CreateProduction(
            new SingleEnvelopeProductionSource(
                MessageSourceType.NapCatRealtime,
                new SourceMessageEnvelope(
                    envelope.Message,
                    CopyObservation(
                        envelope.Observation,
                        sourceType: MessageSourceType.NapCatRealtime))));

        Assert.IsType<ValidatedFixtureMessageSource>(fixture);
        Assert.IsType<ValidatedProductionMessageSource>(production);
        Assert.NotEqual(fixture.GetType(), production.GetType());
        Assert.Throws<ArgumentException>(() => ValidatedMessageSource.Create(
            new SingleEnvelopeSource(MessageSourceType.UserImport, envelope)));
        Assert.Throws<ArgumentException>(() =>
            ValidatedMessageSource.CreateProduction(
                new SingleEnvelopeProductionSource(
                    MessageSourceType.Fixture,
                    envelope)));
    }

    private static FixtureMessageSource CreateSource(
        string batchId,
        string fileName = "academic-group.ndjson") =>
        new(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", fileName),
            batchId,
            DateTimeOffset.Parse("2026-08-20T14:00:00Z"));

    private static async Task<List<SourceMessageEnvelope>>
        ReadAllAsync(FixtureMessageSource source)
    {
        var results = new List<QqAiAssistant.Contracts.Sources.SourceMessageEnvelope>();
        await foreach (var item in source.ReadAsync())
        {
            results.Add(item);
        }

        return results;
    }

    private static IEnumerable<string> GetObservationStrings(
        MessageObservation observation)
    {
        yield return observation.ObservationId;
        yield return observation.MessageId;
        yield return observation.BatchId;
        if (observation.ExternalId is not null)
        {
            yield return observation.ExternalId;
        }
        yield return observation.RawPayloadSha256;
        yield return observation.SchemaVersion;
        yield return observation.ParserVersion;
        yield return observation.SourceTimestamp.NormalizedSourceValue;
        foreach (var warning in observation.ParserWarnings)
        {
            yield return warning.Code.ToString();
            yield return warning.FieldPath;
            yield return warning.OccurrenceCount.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static SourceTimestampMetadata TimestampMetadata() =>
        new(
            "2026-08-20T14:00:00Z",
            SourceTimestampKind.Iso8601,
            SourceTimeZoneStatus.ExplicitUtcDesignator,
            originalUtcOffsetMinutes: 0,
            fractionalSecondDigits: 0);

    private static MessageObservation CopyObservation(
        MessageObservation source,
        MessageSourceType? sourceType = null,
        SourceTimestampMetadata? sourceTimestamp = null,
        DateTimeOffset? observedAt = null) =>
        new(
            source.ObservationId,
            source.MessageId,
            sourceType ?? source.SourceType,
            source.BatchId,
            source.ExternalId,
            source.RawPayloadSha256,
            source.SchemaVersion,
            source.ParserVersion,
            sourceTimestamp ?? source.SourceTimestamp,
            source.ParserWarnings,
            observedAt ?? source.ObservedAtUtc);

    private static async Task AssertValidatedFixtureRejectsAsync(
        SourceMessageEnvelope envelope)
    {
        var validated = ValidatedMessageSource.Create(
            new SingleEnvelopeSource(MessageSourceType.Fixture, envelope));
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in validated.ReadAsync())
            {
            }
        });
    }

    private sealed class SingleEnvelopeSource(
        MessageSourceType sourceType,
        SourceMessageEnvelope envelope) : IFixtureMessageSource
    {
        public MessageSourceType SourceType => sourceType;

        public async IAsyncEnumerable<SourceMessageEnvelope> ReadAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return envelope;
        }
    }

    private sealed class SingleEnvelopeProductionSource(
        MessageSourceType sourceType,
        SourceMessageEnvelope envelope) : IProductionMessageSource
    {
        public MessageSourceType SourceType => sourceType;

        public async IAsyncEnumerable<SourceMessageEnvelope> ReadAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return envelope;
        }
    }
}
