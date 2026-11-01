using System.Runtime.CompilerServices;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.OneBotGateway.Tests;

public sealed class OneBotCollectionCoordinatorTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1787209000);
    private static readonly DateTimeOffset End = DateTimeOffset.FromUnixTimeSeconds(1787209300);
    private static readonly IReadOnlyDictionary<string, string> Groups = new Dictionary<string, string> { ["123456"] = "课程群" };

    [Fact]
    public async Task HistoryCommitsEachPageAndStopsAtRequestedStartWithoutClaimingComplete()
    {
        var client = new FakeClient();
        client.Pages.Enqueue(new OneBotHistoryPage(new[] { Message("1", 1787209200) }, "1"));
        client.Pages.Enqueue(new OneBotHistoryPage(new[] { Message("2", 1787209000), Message("3", 1787208900) }, "3"));
        var sink = new RecordingSink();
        var updates = new List<OneBotCollectionUpdate>();
        var coordinator = new OneBotCollectionCoordinator(client, sink, updates.Add);

        var result = Assert.Single(await coordinator.BackfillAsync(Groups, Start, End));

        Assert.Equal(2, result.PagesRead);
        Assert.Equal(2, result.MessagesStored);
        Assert.True(result.ReachedRequestedStart);
        Assert.False(result.PageLimitReached);
        Assert.False(result.Failed);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1787208900), result.OldestReturnedTimestampUtc);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1787209200), result.NewestReturnedTimestampUtc);
        Assert.Equal("3", result.OlderCursor);
        Assert.Equal(new[] { "0", "1" }, client.HistoryRequests.Select(request => request.Cursor ?? "0"));
        Assert.Equal(2, sink.Batches.Count);
        Assert.Equal(2, sink.Batches.Sum(batch => batch.Count));
        Assert.Contains("缺口", result.StopReason, StringComparison.Ordinal);
        Assert.Equal(OneBotCollectionState.Finished, updates[^1].State);
    }

    [Fact]
    public async Task HistoryFiltersHalfOpenEndAndRepeatedPagesDoNotLoop()
    {
        var client = new FakeClient();
        var page = new OneBotHistoryPage(new[] { Message("1", 1787209200), Message("2", 1787209300) }, "1");
        client.Pages.Enqueue(page);
        client.Pages.Enqueue(page);
        var sink = new RecordingSink();
        var result = Assert.Single(await new OneBotCollectionCoordinator(client, sink).BackfillAsync(Groups, Start, End));

        Assert.Equal(2, result.PagesRead);
        Assert.Equal(2, result.MessagesStored);
        Assert.Equal(2, sink.Batches.Count);
        Assert.All(sink.Batches, batch => Assert.Single(batch));
        Assert.False(result.ReachedRequestedStart);
        Assert.Contains("未前进", result.StopReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HistoryCapsPagesAndStopsOnEmptyPage()
    {
        var cappedClient = new FakeClient();
        cappedClient.Pages.Enqueue(new OneBotHistoryPage(new[] { Message("1", 1787209200) }, "1"));
        var capped = Assert.Single(await new OneBotCollectionCoordinator(cappedClient, new RecordingSink(),
            options: new OneBotCollectionOptions(maximumHistoryPages: 1)).BackfillAsync(Groups, Start, End));
        Assert.True(capped.PageLimitReached);
        Assert.False(capped.ReachedRequestedStart);

        var emptyClient = new FakeClient();
        emptyClient.Pages.Enqueue(new OneBotHistoryPage(Array.Empty<SourceMessageEnvelope>(), null));
        var empty = Assert.Single(await new OneBotCollectionCoordinator(emptyClient, new RecordingSink()).BackfillAsync(Groups, Start, End));
        Assert.Equal(1, empty.PagesRead);
        Assert.Equal(0, empty.MessagesStored);
        Assert.False(empty.PageLimitReached);
        Assert.False(empty.ReachedRequestedStart);
        Assert.Null(empty.OldestReturnedTimestampUtc);
    }

    [Fact]
    public async Task HistoryFailureKeepsPriorPageAndContinuesOtherSelectedGroupWithSanitizedStatus()
    {
        var client = new FakeClient();
        client.Pages.Enqueue(new OneBotHistoryPage(new[] { Message("1", 1787209200) }, "1"));
        client.PageFailures.Enqueue(null);
        client.PageFailures.Enqueue(new OneBotGatewayException("SECRET-UPSTREAM-TOKEN"));
        client.PageFailures.Enqueue(null);
        client.Pages.Enqueue(new OneBotHistoryPage(Array.Empty<SourceMessageEnvelope>(), null));
        var sink = new RecordingSink();
        var updates = new List<OneBotCollectionUpdate>();
        var results = await new OneBotCollectionCoordinator(client, sink, updates.Add).BackfillAsync(
            new Dictionary<string, string> { ["123456"] = "甲", ["654321"] = "乙" }, Start, End);

        Assert.True(results[0].Failed);
        Assert.Equal(1, results[0].MessagesStored);
        Assert.False(results[1].Failed);
        Assert.Single(sink.Batches);
        Assert.All(updates, update => Assert.DoesNotContain("SECRET", update.Detail, StringComparison.Ordinal));
        Assert.DoesNotContain("SECRET", results[0].StopReason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("654321", MessageSourceType.NapCatBackfill)]
    [InlineData("123456", MessageSourceType.NapCatRealtime)]
    public async Task HistoryRejectsUnselectedOrWrongSourceMessagesBeforeStorage(string group, MessageSourceType source)
    {
        var client = new FakeClient();
        client.Pages.Enqueue(new OneBotHistoryPage(new[] { Message("1", 1787209200, source, group) }, "1"));
        var sink = new RecordingSink();
        var error = await Assert.ThrowsAsync<OneBotCollectionException>(() =>
            new OneBotCollectionCoordinator(client, sink).BackfillAsync(Groups, Start, End));
        Assert.Equal(OneBotCollectionFailure.InvalidEnvelope, error.Failure);
        Assert.Empty(sink.Batches);
    }

    [Fact]
    public async Task HistoryRejectsOversizedPageBeforeStorage()
    {
        var client = new FakeClient();
        client.Pages.Enqueue(new OneBotHistoryPage(new[] { Message("1", 1787209200), Message("2", 1787209201) }, "1"));
        var sink = new RecordingSink();
        await Assert.ThrowsAsync<OneBotCollectionException>(() =>
            new OneBotCollectionCoordinator(client, sink, options: new OneBotCollectionOptions(historyPageSize: 1))
                .BackfillAsync(Groups, Start, End));
        Assert.Empty(sink.Batches);
    }

    [Fact]
    public async Task HistoryStorageFailureStopsImmediatelyAndDoesNotExposeStorageException()
    {
        var client = new FakeClient();
        client.Pages.Enqueue(new OneBotHistoryPage(new[] { Message("1", 1787209200) }, "1"));
        var sink = new RecordingSink { Failure = new IOException("private-message-and-key") };
        var error = await Assert.ThrowsAsync<OneBotCollectionException>(() =>
            new OneBotCollectionCoordinator(client, sink).BackfillAsync(Groups, Start, End));
        Assert.Equal(OneBotCollectionFailure.StorageFailure, error.Failure);
        Assert.Single(client.HistoryRequests);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("private-message", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RealtimeReconnectsOnlyBoundedTimesAndEmitsPotentialGapStatus()
    {
        var client = new FakeClient
        {
            EventsFactory = (_, _) => EventSequence(new OneBotGatewayException("SECRET"))
        };
        var updates = new List<OneBotCollectionUpdate>();
        var sink = new RecordingSink();
        await new OneBotCollectionCoordinator(client, sink, updates.Add,
            new OneBotCollectionOptions(maximumReconnects: 2, initialReconnectDelay: TimeSpan.FromMilliseconds(100),
                maximumReconnectDelay: TimeSpan.FromMilliseconds(100))).RunRealtimeAsync(Groups);

        Assert.Equal(3, client.EventCalls);
        Assert.Equal(2, updates.Count(update => update.State == OneBotCollectionState.RetryWaiting));
        Assert.Equal(OneBotCollectionState.Failed, updates[^1].State);
        Assert.Contains("缺口", updates[^1].Detail, StringComparison.Ordinal);
        Assert.All(updates, update => Assert.DoesNotContain("SECRET", update.Detail, StringComparison.Ordinal));
        Assert.Empty(sink.Batches);
    }

    [Fact]
    public async Task RealtimeStorageFailureIsNeverTreatedAsReconnectableNetworkFailure()
    {
        var client = new FakeClient
        {
            EventsFactory = (_, _) => EventSequence(null, Message("1", 1787209200, MessageSourceType.NapCatRealtime))
        };
        var sink = new RecordingSink { Failure = new OneBotGatewayException("SECRET-STORAGE") };
        var updates = new List<OneBotCollectionUpdate>();
        var error = await Assert.ThrowsAsync<OneBotCollectionException>(() =>
            new OneBotCollectionCoordinator(client, sink, updates.Add).RunRealtimeAsync(Groups));
        Assert.Equal(OneBotCollectionFailure.StorageFailure, error.Failure);
        Assert.Equal(1, client.EventCalls);
        Assert.DoesNotContain(updates, update => update.State == OneBotCollectionState.RetryWaiting);
        Assert.Equal(OneBotCollectionState.Failed, updates[^1].State);
    }

    [Fact]
    public async Task RealtimeCapturedSelectionCannotBeExpandedByMutatingCallerDictionary()
    {
        var callerGroups = new Dictionary<string, string> { ["123456"] = "课程群" };
        var client = new FakeClient
        {
            EventsFactory = (snapshot, _) =>
            {
                callerGroups["654321"] = "不应访问";
                Assert.Single(snapshot);
                return EventSequence(null, Message("1", 1787209200, MessageSourceType.NapCatRealtime, "654321"));
            }
        };
        var sink = new RecordingSink();
        var error = await Assert.ThrowsAsync<OneBotCollectionException>(() =>
            new OneBotCollectionCoordinator(client, sink).RunRealtimeAsync(callerGroups));
        Assert.Equal(OneBotCollectionFailure.InvalidEnvelope, error.Failure);
        Assert.Empty(sink.Batches);
    }

    [Fact]
    public async Task RealtimeCancellationDuringBackoffStopsPromptlyAndEmitsPaused()
    {
        using var cancellation = new CancellationTokenSource();
        var client = new FakeClient { EventsFactory = (_, _) => EventSequence(null) };
        var updates = new List<OneBotCollectionUpdate>();
        var coordinator = new OneBotCollectionCoordinator(client, new RecordingSink(), update =>
        {
            updates.Add(update);
            if (update.State == OneBotCollectionState.RetryWaiting) cancellation.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.RunRealtimeAsync(Groups, cancellation.Token));
        Assert.Equal(1, client.EventCalls);
        Assert.Equal(OneBotCollectionState.Paused, updates[^1].State);
    }

    [Fact]
    public async Task RealtimePersistsAnEventBeforePublishingReceivedAndCanRestartAfterCancellation()
    {
        using var firstCancellation = new CancellationTokenSource();
        var client = new FakeClient
        {
            EventsFactory = (_, _) => EventSequence(null, Message("1", 1787209200, MessageSourceType.NapCatRealtime))
        };
        var sink = new RecordingSink();
        var coordinator = new OneBotCollectionCoordinator(client, sink, update =>
        {
            if (update.State == OneBotCollectionState.Receiving)
            {
                Assert.NotEmpty(sink.Batches);
                firstCancellation.Cancel();
            }
        }, new OneBotCollectionOptions(maximumReconnects: 0));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.RunRealtimeAsync(Groups, firstCancellation.Token));
        client.EventsFactory = (_, _) => EventSequence(null);
        await coordinator.RunRealtimeAsync(Groups);
        Assert.Equal(2, client.EventCalls);
        Assert.Single(sink.Batches);
    }

    [Fact]
    public async Task ValidatesSelectionAndRangeBeforeContactingSource()
    {
        var client = new FakeClient();
        var coordinator = new OneBotCollectionCoordinator(client, new RecordingSink());
        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.RunRealtimeAsync(new Dictionary<string, string>()));
        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.RunRealtimeAsync(
            Enumerable.Range(1, ConversationLimits.MaximumSelected + 1).ToDictionary(index => index.ToString(), _ => "样例")));
        await Assert.ThrowsAsync<ArgumentException>(() => coordinator.BackfillAsync(Groups, End, Start));
        Assert.Equal(0, client.EventCalls);
        Assert.Empty(client.HistoryRequests);
    }

    [Fact]
    public async Task CapturesMoreThanThreeGroupsWithoutAnArtificialSelectionLimit()
    {
        var client = new FakeClient();
        for (var index = 0; index < 4; index++) client.Pages.Enqueue(new OneBotHistoryPage([], null));
        var groups = Enumerable.Range(1, 4).ToDictionary(index => index.ToString(), _ => "课程群");
        var results = await new OneBotCollectionCoordinator(client, new RecordingSink())
            .BackfillAsync(groups, Start, End);
        Assert.Equal(4, results.Count);
        Assert.Equal(groups.Keys, client.HistoryRequests.Select(request => request.GroupId));
    }

    [Fact]
    public async Task DoesNotAllowOverlappingRealtimeTasksOnTheSameCoordinator()
    {
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeClient
        {
            EventsFactory = (_, token) => WaitingForCancellation(entered, token)
        };
        var coordinator = new OneBotCollectionCoordinator(client, new RecordingSink());
        var first = coordinator.RunRealtimeAsync(Groups, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.RunRealtimeAsync(Groups));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(1, client.EventCalls);
    }

    [Fact]
    public async Task StatusObserverFailureStopsBeforeContactingSourceAndIsSanitized()
    {
        var client = new FakeClient();
        var error = await Assert.ThrowsAsync<OneBotCollectionException>(() =>
            new OneBotCollectionCoordinator(client, new RecordingSink(), _ => throw new IOException("private-key"))
                .RunRealtimeAsync(Groups));
        Assert.Equal(OneBotCollectionFailure.ObserverFailure, error.Failure);
        Assert.Equal(0, client.EventCalls);
        Assert.DoesNotContain("private-key", error.ToString(), StringComparison.Ordinal);
        Assert.Null(error.InnerException);
    }

    [Theory]
    [InlineData(0, 20, 4)]
    [InlineData(101, 20, 4)]
    [InlineData(50, 0, 4)]
    [InlineData(50, 51, 4)]
    [InlineData(50, 20, -1)]
    [InlineData(50, 20, 6)]
    public void OptionsRejectUnboundedValues(int pageSize, int pageLimit, int reconnects) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new OneBotCollectionOptions(pageSize, pageLimit, reconnects));

    private static SourceMessageEnvelope Message(string id, long timestamp,
        MessageSourceType source = MessageSourceType.NapCatBackfill, string groupId = "123456")
    {
        var json = OneBotMessageNormalizerTests.GroupMessage
            .Replace("\"message_id\":-123456", "\"message_id\":" + id, StringComparison.Ordinal)
            .Replace("\"time\":1787209200", "\"time\":" + timestamp, StringComparison.Ordinal)
            .Replace("\"group_id\":123456", "\"group_id\":" + groupId, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(json);
        return OneBotMessageNormalizer.NormalizeGroupMessage(document.RootElement, "课程群",
            DateTimeOffset.Parse("2026-10-13T01:00:00Z"), source, "batch_test");
    }

    private static async IAsyncEnumerable<SourceMessageEnvelope> EventSequence(Exception? failure,
        params SourceMessageEnvelope[] messages)
    {
        await Task.Yield();
        foreach (var message in messages) yield return message;
        if (failure is not null) throw failure;
    }

    private static async IAsyncEnumerable<SourceMessageEnvelope> WaitingForCancellation(TaskCompletionSource entered,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        entered.SetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        yield break;
    }

    private sealed class RecordingSink : IOneBotArchiveSink
    {
        public List<IReadOnlyList<SourceMessageEnvelope>> Batches { get; } = [];
        public Exception? Failure { get; init; }
        public ValueTask StoreAsync(IReadOnlyList<SourceMessageEnvelope> messages, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Failure is not null) throw Failure;
            Batches.Add(messages.ToArray());
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeClient : IReadOnlyOneBotClient
    {
        public Queue<OneBotHistoryPage> Pages { get; } = new();
        public Queue<Exception?> PageFailures { get; } = new();
        public List<(string GroupId, string? Cursor, int Count)> HistoryRequests { get; } = [];
        public int EventCalls { get; private set; }
        public Func<IReadOnlyDictionary<string, string>, CancellationToken, IAsyncEnumerable<SourceMessageEnvelope>> EventsFactory
            { get; set; } = (_, _) => EventSequence(null);

        public Task<OneBotHistoryPage> GetGroupHistoryPageAsync(string groupId, string groupName,
            string? olderCursor = null, int count = 50, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HistoryRequests.Add((groupId, olderCursor, count));
            if (PageFailures.Count > 0 && PageFailures.Dequeue() is { } failure) throw failure;
            return Task.FromResult(Pages.Dequeue());
        }

        public async IAsyncEnumerable<SourceMessageEnvelope> ReadGroupEventsAsync(
            IReadOnlyDictionary<string, string> selectedGroups,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            EventCalls++;
            await foreach (var envelope in EventsFactory(selectedGroups, cancellationToken).WithCancellation(cancellationToken))
                yield return envelope;
        }

        public Task<OneBotLoginInfo> GetLoginInfoAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<OneBotGroup>> GetGroupsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OneBotHistoryRead> ReadGroupHistoryAsync(string groupId, string groupName,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<OneBotForwardNode>> GetForwardMessagesAsync(string forwardId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<OneBotGroupFiles> GetGroupRootFilesAsync(string groupId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Uri> GetGroupFileUrlAsync(string groupId, string fileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
