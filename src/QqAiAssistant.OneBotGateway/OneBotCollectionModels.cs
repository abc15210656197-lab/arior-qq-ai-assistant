using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.OneBotGateway;

/// <summary>The host owns storage policy and encryption. The gateway never receives a database key.</summary>
public interface IOneBotArchiveSink
{
    ValueTask StoreAsync(IReadOnlyList<SourceMessageEnvelope> messages, CancellationToken cancellationToken);
}

public enum OneBotCollectionActivity { Realtime, History }

public enum OneBotCollectionState { WaitingForEvents, Receiving, RetryWaiting, Started, Progress, Finished, Paused, Failed }

/// <summary>Trusted status text only: no upstream exception wording, message body, token, or login data.</summary>
public sealed record OneBotCollectionUpdate(
    OneBotCollectionActivity Activity,
    OneBotCollectionState State,
    IReadOnlyList<string> GroupIds,
    DateTimeOffset ObservedAtUtc,
    string Detail,
    int Attempt = 0,
    int PagesRead = 0,
    int MessagesStored = 0);

/// <summary>
/// Returned boundaries are not complete coverage. MessagesStored counts accepted observations,
/// including replays; the archive owns the separate count of newly inserted canonical messages.
/// </summary>
public sealed record OneBotHistoryCollectionResult(
    string GroupId,
    DateTimeOffset RequestedStartUtcInclusive,
    DateTimeOffset RequestedEndUtcExclusive,
    int PagesRead,
    int MessagesStored,
    bool ReachedRequestedStart,
    bool PageLimitReached,
    string StopReason,
    DateTimeOffset? OldestReturnedTimestampUtc,
    DateTimeOffset? NewestReturnedTimestampUtc,
    string? OlderCursor,
    bool Failed = false);

public enum OneBotCollectionFailure { StorageFailure, InvalidEnvelope, ObserverFailure }

public sealed class OneBotCollectionException(OneBotCollectionFailure failure)
    : Exception(failure switch
    {
        OneBotCollectionFailure.StorageFailure => "Message collection stopped because the archive could not safely accept data.",
        OneBotCollectionFailure.InvalidEnvelope => "Message collection stopped because the source returned an invalid envelope.",
        _ => "Message collection stopped because its status observer failed."
    })
{
    public OneBotCollectionFailure Failure { get; } = failure;
}

public sealed class OneBotCollectionOptions
{
    public OneBotCollectionOptions(
        int historyPageSize = 50,
        int maximumHistoryPages = 20,
        int maximumReconnects = 4,
        TimeSpan? initialReconnectDelay = null,
        TimeSpan? maximumReconnectDelay = null)
    {
        if (historyPageSize is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(historyPageSize));
        if (maximumHistoryPages is < 1 or > 50) throw new ArgumentOutOfRangeException(nameof(maximumHistoryPages));
        if (maximumReconnects is < 0 or > 5) throw new ArgumentOutOfRangeException(nameof(maximumReconnects));
        var initialDelay = initialReconnectDelay ?? TimeSpan.FromSeconds(2);
        var maximumDelay = maximumReconnectDelay ?? TimeSpan.FromSeconds(30);
        if (initialDelay < TimeSpan.FromMilliseconds(100) || initialDelay > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(initialReconnectDelay));
        if (maximumDelay < initialDelay || maximumDelay > TimeSpan.FromSeconds(60))
            throw new ArgumentOutOfRangeException(nameof(maximumReconnectDelay));
        HistoryPageSize = historyPageSize;
        MaximumHistoryPages = maximumHistoryPages;
        MaximumReconnects = maximumReconnects;
        InitialReconnectDelay = initialDelay;
        MaximumReconnectDelay = maximumDelay;
    }

    public int HistoryPageSize { get; }
    public int MaximumHistoryPages { get; }
    public int MaximumReconnects { get; }
    public TimeSpan InitialReconnectDelay { get; }
    public TimeSpan MaximumReconnectDelay { get; }
}
