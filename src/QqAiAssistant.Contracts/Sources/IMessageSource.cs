using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.Contracts.Sources;

public sealed record SourceMessageEnvelope
{
    public SourceMessageEnvelope(
        CanonicalMessage message,
        MessageObservation observation)
    {
        Message = message ?? throw new ArgumentNullException(nameof(message));
        Observation = observation ??
            throw new ArgumentNullException(nameof(observation));
        if (!Message.MessageId.Equals(
                Observation.MessageId,
                StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "The observation must refer to the enclosed canonical message.",
                nameof(observation));
        }
    }

    public CanonicalMessage Message { get; }

    public MessageObservation Observation { get; }
}

public interface IMessageSource
{
    MessageSourceType SourceType { get; }

    IAsyncEnumerable<SourceMessageEnvelope> ReadAsync(
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Marker for sanitized fixture-only adapters. A fixture capability cannot be
/// passed to a production-only ingestion boundary.
/// </summary>
public interface IFixtureMessageSource : IMessageSource;

/// <summary>
/// Production adapters implement this marker and can only produce a validated
/// production capability. Fixture adapters use the separate fixture marker.
/// </summary>
public interface IProductionMessageSource : IMessageSource;

public static class ValidatedMessageSource
{
    public static ValidatedFixtureMessageSource Create(
        IFixtureMessageSource source) =>
        new(source ?? throw new ArgumentNullException(nameof(source)));

    public static ValidatedProductionMessageSource CreateProduction(
        IProductionMessageSource source) =>
        new(source ?? throw new ArgumentNullException(nameof(source)));
}

public sealed class ValidatedFixtureMessageSource
{
    private readonly IFixtureMessageSource _source;
    private readonly MessageSourceType _sourceType;

    internal ValidatedFixtureMessageSource(IFixtureMessageSource source)
    {
        _source = source;
        _sourceType = MessageSourceValidation.CaptureSourceType(source);
        if (_sourceType != MessageSourceType.Fixture)
        {
            throw new ArgumentException(
                "Fixture capabilities require the Fixture source type.",
                nameof(source));
        }
    }

    public MessageSourceType SourceType => _sourceType;

    public IAsyncEnumerable<SourceMessageEnvelope> ReadAsync(
        CancellationToken cancellationToken = default) =>
        MessageSourceValidation.ReadAsync(_source, _sourceType, cancellationToken);
}

public sealed class ValidatedProductionMessageSource
{
    private readonly IProductionMessageSource _source;
    private readonly MessageSourceType _sourceType;

    internal ValidatedProductionMessageSource(IProductionMessageSource source)
    {
        _source = source;
        _sourceType = MessageSourceValidation.CaptureSourceType(source);
        if (_sourceType == MessageSourceType.Fixture)
        {
            throw new ArgumentException(
                "Production capabilities cannot use the Fixture source type.",
                nameof(source));
        }
    }

    public MessageSourceType SourceType => _sourceType;

    public IAsyncEnumerable<SourceMessageEnvelope> ReadAsync(
        CancellationToken cancellationToken = default) =>
        MessageSourceValidation.ReadAsync(_source, _sourceType, cancellationToken);
}

internal static class MessageSourceValidation
{
    internal static MessageSourceType CaptureSourceType(IMessageSource source)
    {
        var sourceType = source.SourceType;
        if (!Enum.IsDefined(sourceType))
        {
            throw new ArgumentOutOfRangeException(
                nameof(source),
                "Source adapter returned an unknown source type.");
        }

        return sourceType;
    }

    internal static async IAsyncEnumerable<SourceMessageEnvelope> ReadAsync(
        IMessageSource source,
        MessageSourceType capturedSourceType,
        [System.Runtime.CompilerServices.EnumeratorCancellation]
        CancellationToken cancellationToken = default)
    {
        await foreach (var envelope in source.ReadAsync(cancellationToken))
        {
            if (source.SourceType != capturedSourceType)
            {
                throw new InvalidDataException(
                    "Source adapter changed its declared source type while reading.");
            }
            if (envelope is null)
            {
                throw new InvalidDataException("Source adapter returned a null envelope.");
            }
            if (envelope.Observation.SourceType != capturedSourceType)
            {
                throw new InvalidDataException(
                    "Observation source type does not match its source adapter.");
            }
            if (envelope.Observation.SourceTimestamp.UtcInstant !=
                envelope.Message.ServerTimestampUtc)
            {
                throw new InvalidDataException(
                    "Source timestamp does not match the canonical server timestamp.");
            }
            if (envelope.Observation.ObservedAtUtc <
                    envelope.Message.FirstObservedAtUtc ||
                envelope.Observation.ObservedAtUtc >
                    envelope.Message.LastObservedAtUtc)
            {
                throw new InvalidDataException(
                    "Observation time is outside the canonical observation window.");
            }

            yield return envelope;
        }
    }
}
