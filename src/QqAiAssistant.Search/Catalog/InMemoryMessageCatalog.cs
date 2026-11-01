using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.Search.Catalog;

public interface IMessageQueryStore
{
    IReadOnlyList<CanonicalMessage> SnapshotMessages();

    IReadOnlyList<CanonicalMessage> SnapshotMessages(Authorization.QueryScope scope) =>
        SnapshotMessages().Where(message => scope.Contains(message.GroupId, message.ServerTimestampUtc)).ToArray();
}

public interface IOptimizedMessageQueryStore : IMessageQueryStore
{
    IReadOnlyList<CanonicalMessage> SearchCandidates(Authorization.QueryScope scope, string query, int maximumResults);
}

public sealed record IngestionReport(
    int NewMessages,
    int ExistingMessages,
    int NewObservations,
    int ExistingObservations)
{
    /// <summary>New unavailable-source flags, not successful content revalidation or unique message count.</summary>
    public int RetainedUnavailableObservations { get; init; }
    /// <summary>Intentionally cleared local history is not silently recreated by replay or backfill.</summary>
    public int SkippedByManualRetention { get; init; }
}

public sealed class MessageIdentityConflictException(string message) :
    InvalidOperationException(message);

/// <summary>
/// Non-persistent vertical-slice catalog. It is suitable for sanitized fixtures
/// only; real QQ data must wait for the encrypted storage implementation.
/// </summary>
public sealed class InMemoryMessageCatalog : IMessageQueryStore
{
    private readonly Lock _sync = new();
    private Dictionary<string, CanonicalMessage> _messages =
        new(StringComparer.Ordinal);
    private Dictionary<string, MessageObservation> _observations =
        new(StringComparer.Ordinal);

    public async Task<IngestionReport> IngestAsync(
        ValidatedFixtureMessageSource source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        return await IngestCoreAsync(source.ReadAsync(cancellationToken), cancellationToken);
    }

    internal async Task<IngestionReport> IngestAsync(
        ValidatedProductionMessageSource source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        return await IngestCoreAsync(source.ReadAsync(cancellationToken), cancellationToken);
    }

    private async Task<IngestionReport> IngestCoreAsync(
        IAsyncEnumerable<SourceMessageEnvelope> envelopes,
        CancellationToken cancellationToken)
    {
        var pending = new List<SourceMessageEnvelope>();
        await foreach (var envelope in envelopes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pending.Add(envelope);
        }

        lock (_sync)
        {
            var stagedMessages = new Dictionary<string, CanonicalMessage>(
                _messages,
                StringComparer.Ordinal);
            var stagedObservations = new Dictionary<string, MessageObservation>(
                _observations,
                StringComparer.Ordinal);
            var newMessages = 0;
            var existingMessages = 0;
            var newObservations = 0;
            var existingObservations = 0;
            foreach (var envelope in pending)
            {
                if (stagedMessages.TryGetValue(
                        envelope.Message.MessageId,
                        out var existingMessage))
                {
                    if (!CanonicalContentEquals(existingMessage, envelope.Message))
                    {
                        throw new MessageIdentityConflictException(
                            $"Message ID {envelope.Message.MessageId} has conflicting content.");
                    }

                    stagedMessages[envelope.Message.MessageId] = MergeObservationWindow(
                        existingMessage,
                        envelope.Message);
                    existingMessages++;
                }
                else
                {
                    stagedMessages.Add(envelope.Message.MessageId, envelope.Message);
                    newMessages++;
                }

                if (stagedObservations.TryGetValue(
                        envelope.Observation.ObservationId,
                        out var existingObservation))
                {
                    if (!ObservationEquals(existingObservation, envelope.Observation))
                    {
                        throw new MessageIdentityConflictException(
                            $"Observation ID {envelope.Observation.ObservationId} conflicts.");
                    }

                    existingObservations++;
                }
                else
                {
                    stagedObservations.Add(
                        envelope.Observation.ObservationId,
                        envelope.Observation);
                    newObservations++;
                }
            }

            _messages = stagedMessages;
            _observations = stagedObservations;
            return new IngestionReport(
                newMessages,
                existingMessages,
                newObservations,
                existingObservations);
        }
    }

    public IReadOnlyList<CanonicalMessage> SnapshotMessages()
    {
        lock (_sync)
        {
            return Array.AsReadOnly(_messages.Values.ToArray());
        }
    }

    public (int Messages, int Observations) Count()
    {
        lock (_sync)
        {
            return (_messages.Count, _observations.Count);
        }
    }

    private static CanonicalMessage MergeObservationWindow(
        CanonicalMessage first,
        CanonicalMessage second) =>
        new(
            first.Identity,
            first.GroupId,
            first.GroupDisplayName,
            first.SenderId,
            first.SenderDisplayName,
            first.ServerTimestampUtc,
            first.FirstObservedAtUtc <= second.FirstObservedAtUtc
                ? first.FirstObservedAtUtc
                : second.FirstObservedAtUtc,
            first.LastObservedAtUtc >= second.LastObservedAtUtc
                ? first.LastObservedAtUtc
                : second.LastObservedAtUtc,
            first.Elements,
            first.Conversation ?? second.Conversation);

    private static bool CanonicalContentEquals(
        CanonicalMessage first,
        CanonicalMessage second) =>
        first.Identity == second.Identity &&
        first.GroupId == second.GroupId &&
        (first.Conversation is null || second.Conversation is null || first.Conversation == second.Conversation) &&
        first.SenderId == second.SenderId &&
        first.ServerTimestampUtc == second.ServerTimestampUtc &&
        first.Elements.Count == second.Elements.Count &&
        first.Elements.Zip(second.Elements).All(pair =>
            pair.First.Position == pair.Second.Position &&
            pair.First.Kind == pair.Second.Kind &&
            pair.First.Text == pair.Second.Text &&
            pair.First.Attributes.Count == pair.Second.Attributes.Count &&
            pair.First.Attributes.All(attribute =>
                pair.Second.Attributes.TryGetValue(attribute.Key, out var value) &&
                value == attribute.Value));

    private static bool ObservationEquals(
        MessageObservation first,
        MessageObservation second) =>
        first.ObservationId == second.ObservationId &&
        first.MessageId == second.MessageId &&
        first.SourceType == second.SourceType &&
        first.BatchId == second.BatchId &&
        first.ExternalId == second.ExternalId &&
        first.RawPayloadSha256 == second.RawPayloadSha256 &&
        first.SchemaVersion == second.SchemaVersion &&
        first.ParserVersion == second.ParserVersion &&
        first.SourceTimestamp == second.SourceTimestamp &&
        first.ObservedAtUtc == second.ObservedAtUtc &&
        first.ParserWarnings.SequenceEqual(second.ParserWarnings);
}
