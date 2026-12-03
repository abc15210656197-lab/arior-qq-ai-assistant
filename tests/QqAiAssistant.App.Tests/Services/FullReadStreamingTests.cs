using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadStreamingTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static readonly DateTimeOffset Start = new(2026, 10, 8, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ReadyArchiveReadsStartBeforeLaterMediaAndKeepFindingsInSegmentOrder()
    {
        var (active, planner) = Scope(4);
        var preparingSecond = Gate();
        var allowSecondMaterial = Gate();
        var firstStarted = Gate();
        var secondStarted = Gate();
        var thirdStarted = Gate();
        var thirdSealed = Gate();
        var dispatched = new ConcurrentQueue<int>();
        var preparingFourth = Gate();
        var releaseFirst = Gate();
        var releaseSecond = Gate();
        string[] arranged = [];
        using var cancel = new CancellationTokenSource(Deadline);
        var client = new ConcurrentClient(2, async (request, token) =>
        {
            if (request.FullReadResponse == FullReadResponseKind.Arrangement)
                return Arrange(request, out arranged);
            var group = Group(request);
            switch (group)
            {
                case "group-1":
                    Assert.Contains("原文第 1 段", request.Question, StringComparison.Ordinal);
                    firstStarted.TrySetResult();
                    await releaseFirst.Task.WaitAsync(token);
                    break;
                case "group-2":
                    secondStarted.TrySetResult();
                    await releaseSecond.Task.WaitAsync(token);
                    break;
                case "group-3":
                    thirdStarted.TrySetResult();
                    break;
            }
            return Finding(request);
        });
        var progress = new InlineProgress(update =>
        {
            if (update.DispatchedBatchIndex > 0) dispatched.Enqueue(update.DispatchedBatchIndex);
            if (update.Stage == "prepared_segment" && update.BatchIndex == 3)
                thirdSealed.TrySetResult();
        });
        var reading = new FullReadAiService(client, planner).AnswerStreamingAsync(active.Generation, "test", "总结", progress,
            cancel.Token, prepareForMessage: PrepareAsync);

        await preparingSecond.Task.WaitAsync(Deadline);
        await firstStarted.Task.WaitAsync(Deadline);
        Assert.False(secondStarted.Task.IsCompleted);
        allowSecondMaterial.SetResult();
        await secondStarted.Task.WaitAsync(Deadline);
        await thirdSealed.Task.WaitAsync(Deadline);
        Assert.Equal(new[] { 1, 2 }, dispatched.ToArray());
        Assert.False(thirdStarted.Task.IsCompleted);
        await Assert.ThrowsAsync<TimeoutException>(() => preparingFourth.Task.WaitAsync(TimeSpan.FromMilliseconds(100)));

        releaseSecond.SetResult();
        await thirdStarted.Task.WaitAsync(Deadline);
        await preparingFourth.Task.WaitAsync(Deadline);
        releaseFirst.SetResult();
        var result = await reading.WaitAsync(Deadline);

        Assert.Equal(new[] { "group-1", "group-2", "group-3", "group-4" }, arranged);
        Assert.Equal(4, result.ProcessedMessages);
        Assert.Equal(4, result.PlannedBatchCount);
        Assert.Equal(5, result.RequestCount);
        Assert.Equal(2, client.PeakActive);
        Assert.Equal(new[] { 1, 2, 3, 4 }, dispatched.ToArray());

        async IAsyncEnumerable<AiEvidence> PrepareAsync(AiEvidence message,
            [EnumeratorCancellation] CancellationToken token)
        {
            if (message.Metadata?.GroupId == "group-2")
            {
                Assert.True(firstStarted.Task.IsCompleted);
                preparingSecond.TrySetResult();
                await allowSecondMaterial.Task.WaitAsync(token);
            }
            if (message.Metadata?.GroupId == "group-4") preparingFourth.TrySetResult();
            yield break;
        }
    }

    [Fact]
    public async Task CancellationStopsProducerAndPendingDispatch()
    {
        var (active, planner) = Scope(3);
        var firstStarted = Gate();
        var preparingLater = Gate();
        var producerCanceled = Gate();
        var providerCanceled = Gate();
        var never = Gate();
        using var cancellation = new CancellationTokenSource();
        var client = new ConcurrentClient(2, async (request, token) =>
        {
            firstStarted.TrySetResult();
            try { await never.Task.WaitAsync(token); }
            finally { providerCanceled.TrySetResult(); }
            return Finding(request);
        });
        var reading = new FullReadAiService(client, planner).AnswerStreamingAsync(active.Generation, "test", "总结",
            null, cancellation.Token, prepareForMessage: PrepareAsync);
        try
        {
            await firstStarted.Task.WaitAsync(Deadline);
            await preparingLater.Task.WaitAsync(Deadline);
        }
        finally { cancellation.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(Deadline));
        Assert.True(producerCanceled.Task.IsCompleted);
        Assert.True(providerCanceled.Task.IsCompleted);
        Assert.Single(client.Requests);

        async IAsyncEnumerable<AiEvidence> PrepareAsync(AiEvidence message,
            [EnumeratorCancellation] CancellationToken token)
        {
            if (message.Metadata?.GroupId == "group-2")
            {
                preparingLater.TrySetResult();
                try { await never.Task.WaitAsync(token); }
                finally { producerCanceled.TrySetResult(); }
            }
            yield break;
        }
    }

    [Fact]
    public async Task UndispatchedOversizeReleasesBudgetBeforeChildReads()
    {
        var (active, planner) = Scope(1, messagesPerGroup: 3);
        var original = 0;
        var dispatched = new List<int>();
        var client = new ConcurrentClient(2, (request, token) =>
        {
            if (request.FullReadResponse == FullReadResponseKind.Arrangement)
                return Task.FromResult(Arrange(request, out _));
            if (Interlocked.Increment(ref original) == 1)
                throw new LocalAiException("input_too_large", "test request size rejection")
                    { RejectedBeforeDispatch = true };
            request.OnFullReadBatchDispatched?.Invoke();
            return Task.FromResult(Finding(request));
        }, automaticDispatch: false);
        var progress = new InlineProgress(update =>
        {
            if (update.DispatchedBatchIndex > 0) dispatched.Add(update.DispatchedBatchIndex);
        });
        var result = await new FullReadAiService(client, planner).AnswerStreamingAsync(active.Generation, "test", "总结",
            progress, CancellationToken.None, budgetSettings: new(maximumOutputTokens: 128)).WaitAsync(Deadline);
        Assert.Equal(3, original);
        Assert.Equal(new[] { 1, 1 }, dispatched);
        Assert.Equal(2, result.OriginalReadParts);
        Assert.Equal(3, result.RequestCount);
        Assert.Equal(3, result.BudgetStatus?.StartedRequests);
        Assert.Equal(0, result.BudgetStatus?.UncertainReservedTokens);
    }

    [Fact]
    public async Task PendingBudgetReservationPreventsLaterDispatchAndCancelsTheRun()
    {
        var (active, planner) = Scope(3);
        var firstStarted = Gate();
        var canceled = Gate();
        var never = Gate();
        using var tokenSource = new CancellationTokenSource(Deadline);
        var client = new ConcurrentClient(2, async (request, token) =>
        {
            firstStarted.TrySetResult();
            try { await never.Task.WaitAsync(token); }
            finally { canceled.TrySetResult(); }
            return Finding(request);
        });
        var reading = new FullReadAiService(client, planner).AnswerStreamingAsync(active.Generation, "test", "总结",
            null, tokenSource.Token, budgetSettings: new(12_000, 128));
        await firstStarted.Task.WaitAsync(Deadline);
        var rejected = await Assert.ThrowsAsync<AiQuestionBudgetException>(() => reading.WaitAsync(Deadline));
        Assert.Equal("full_read_token_budget_exceeded", rejected.Code);
        Assert.Equal(1, rejected.BudgetStatus.StartedRequests);
        Assert.Equal(0, rejected.BudgetStatus.PendingReservationTokens);
        Assert.True(rejected.BudgetStatus.HasUncertainUsage);
        Assert.True(canceled.Task.IsCompleted);
        Assert.Single(client.Requests);
    }

    private static string Group(AiRequest request) => Assert.Single(request.Evidence
        .Where(item => !item.IsReadOnlyOverlapContext).Select(item =>
            item.Metadata?.GroupId ?? throw new InvalidOperationException("Expected original group metadata.")).Distinct());

    private static AiCompletion Finding(AiRequest request)
    {
        var source = request.Evidence.First(item => !item.IsReadOnlyOverlapContext);
        return Complete(new
        {
            findings = new[] { new { text = Group(request), sources = new[] { new { message_id = source.MessageId, quote = source.Text } } } },
            sections = Array.Empty<object>()
        });
    }

    private static AiCompletion Arrange(AiRequest request, out string[] arranged)
    {
        var findings = request.Evidence.Select(item => JsonDocument.Parse(item.Text)).ToArray();
        try
        {
            arranged = findings.Select(item => item.RootElement.GetProperty("text").GetString()!).ToArray();
            var ids = findings.Select(item => item.RootElement.GetProperty("finding_id").GetString()!).ToArray();
            var sections = new[] { new { title = "汇总", finding_ids = ids } };
            return request.IncludeFullReadOverview
                ? Complete(new { sections, overview = Array.Empty<object>() })
                : Complete(new { sections });
        }
        finally
        {
            foreach (var finding in findings) finding.Dispose();
        }
    }

    private static AiCompletion Complete(object value) =>
        new AiCompletion(JsonSerializer.Serialize(value), AiCompletionStatus.Completed, "stop")
        {
            Usage = new AiTokenUsage(100, 20, 120)
        };

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static (ActiveQueryScope Active, FullReadPlanner Planner) Scope(int groups, int messagesPerGroup = 1)
    {
        var ids = Enumerable.Range(1, groups).Select(index => $"group-{index}").ToArray();
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(ids, Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var messages = ids.SelectMany(groupId => Enumerable.Range(1, messagesPerGroup).Select(index =>
        {
            var time = Start.AddMinutes(index);
            return new CanonicalMessage(MessageIdentity.CreateStableNative(groupId, index.ToString()), groupId,
                groupId, "reader", "同学", time, time, time, [new MessageElement(0, MessageElementKind.Text, "合成课程安排")]);
        })).ToArray();
        return (active, new FullReadPlanner(manager, new ArchiveStore(messages)));
    }

    private sealed class ArchiveStore(IReadOnlyList<CanonicalMessage> messages) : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Expected a scoped read.");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => messages;
    }

    private sealed class InlineProgress(Action<FullReadProgress> report) : IProgress<FullReadProgress>
    {
        public void Report(FullReadProgress value) => report(value);
    }

    private sealed class ConcurrentClient(int concurrency, Func<AiRequest, CancellationToken, Task<AiCompletion>> complete,
        bool automaticDispatch = true)
        : ILocalAiClient, IConcurrentLocalAiClient, ILocalAiRequestInputSizer, IReportsFullReadBatchDispatch
    {
        private int _active;
        private int _peak;
        internal ConcurrentQueue<AiRequest> Requests { get; } = new();
        public int MaxConcurrentTurns => concurrency;
        internal int PeakActive => Volatile.Read(ref _peak);

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new("test")]);

        public long GetInputUtf8ByteUpperBound(AiRequest request) => 100;

        public async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            if (automaticDispatch) request.OnFullReadBatchDispatched?.Invoke();
            Requests.Enqueue(request);
            var count = Interlocked.Increment(ref _active);
            var peak = PeakActive;
            while (count > peak)
            {
                var last = Interlocked.CompareExchange(ref _peak, count, peak);
                if (last == peak) break;
                peak = last;
            }
            try { return await complete(request, cancellationToken); }
            finally { Interlocked.Decrement(ref _active); }
        }
    }
}
