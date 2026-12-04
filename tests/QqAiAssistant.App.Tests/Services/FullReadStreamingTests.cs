using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

[CollectionDefinition("Global model activity", DisableParallelization = true)]
public sealed class GlobalModelActivityCollection;

[Collection("Global model activity")]
public sealed class FullReadStreamingTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);
    private static readonly DateTimeOffset Start = new(2026, 10, 8, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ThreeReadLanesSurviveAnAttachmentGapUntilArrangementStarts()
    {
        var (active, planner) = Scope(4);
        var hub = new ModelActivityHub();
        var previousHub = ModelActivityHub.Current;
        var threeStarted = Gate();
        var allowFirstThreeToFinish = Gate();
        var firstThreeCompleted = Gate();
        var allowFourthMaterial = Gate();
        var fourthStarted = Gate();
        var allowFourthToFinish = Gate();
        var startedCount = 0;
        var completedCount = 0;
        using var cancellation = new CancellationTokenSource(Deadline);
        var progress = new InlineProgress(update =>
        {
            if (update.Kind == FullReadProgressKind.BatchCompleted && Interlocked.Increment(ref completedCount) == 3)
                firstThreeCompleted.SetResult();
        });
        var client = new ConcurrentClient(3, async (request, token) =>
        {
            using var call = hub.BeginCall(TokenAuditProvider.CodexCli, request, request.ModelId, null, 100, 0, 0,
                null, false, true, token, out var effectiveToken);
            AiCompletion result;
            if (request.FullReadResponse == FullReadResponseKind.Arrangement)
            {
                var arranging = hub.GetSnapshot();
                Assert.Empty(arranging.ReadLanes);
                Assert.Equal(TokenAuditCallKind.ChatFullReadArrangement, Assert.Single(arranging.ActiveCalls).CallKind);
                result = Arrange(request, out _);
            }
            else
            {
                if (Group(request) == "group-4")
                {
                    fourthStarted.SetResult();
                    await allowFourthToFinish.Task.WaitAsync(effectiveToken);
                }
                else
                {
                    if (Interlocked.Increment(ref startedCount) == 3) threeStarted.SetResult();
                    await allowFirstThreeToFinish.Task.WaitAsync(effectiveToken);
                }
                result = Finding(request);
            }
            call.CompleteSucceeded(result);
            return result;
        });

        ModelActivityHub.Current = hub;
        Task<FullReadAiResult>? reading = null;
        try
        {
            reading = new FullReadAiService(client, planner).AnswerStreamingAsync(active.Generation, "test", "总结",
                progress, cancellation.Token, prepareForMessage: PrepareAsync);
            await threeStarted.Task.WaitAsync(Deadline);
            var original = hub.GetSnapshot().ReadLanes;
            Assert.Equal(new[] { 1, 2, 3 }, original.Select(lane => lane.Number));
            Assert.All(original, lane => Assert.NotNull(lane.CallId));
            Assert.Equal(3, original.Select(lane => lane.CallId).Distinct().Count());

            allowFirstThreeToFinish.SetResult();
            await firstThreeCompleted.Task.WaitAsync(Deadline);
            var gap = hub.GetSnapshot();
            Assert.Empty(gap.ActiveCalls);
            Assert.Equal(original.Select(lane => lane.NodeKey), gap.ReadLanes.Select(lane => lane.NodeKey));
            Assert.All(gap.ReadLanes, lane => Assert.Null(lane.CallId));

            allowFourthMaterial.SetResult();
            await fourthStarted.Task.WaitAsync(Deadline);
            var resumed = hub.GetSnapshot();
            Assert.Equal(original.Select(lane => lane.NodeKey), resumed.ReadLanes.Select(lane => lane.NodeKey));
            var replacement = Assert.Single(resumed.ReadLanes, lane => lane.CallId is not null);
            Assert.Equal(Assert.Single(resumed.ActiveCalls).CallId, replacement.CallId);
            Assert.DoesNotContain(original, lane => lane.CallId == replacement.CallId);

            allowFourthToFinish.SetResult();
            var result = await reading.WaitAsync(Deadline);
            Assert.Equal(4, result.ProcessedMessages);
            Assert.Equal(5, result.RequestCount);
            Assert.Empty(hub.GetSnapshot().ReadLanes);
            Assert.Empty(hub.GetSnapshot().ActiveCalls);
        }
        finally
        {
            ModelActivityHub.Current = previousHub;
            if (reading is { IsCompleted: false })
            {
                cancellation.Cancel();
                try { await reading.WaitAsync(Deadline); }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            }
        }

        async IAsyncEnumerable<AiEvidence> PrepareAsync(AiEvidence message,
            [EnumeratorCancellation] CancellationToken token)
        {
            if (message.Metadata?.GroupId == "group-4")
                await allowFourthMaterial.Task.WaitAsync(token);
            yield break;
        }
    }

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
        var endOfMaterials = Gate();
        var updates = new ConcurrentQueue<FullReadProgress>();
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
            updates.Enqueue(update);
            if (update.Kind == FullReadProgressKind.BatchPrepared && update.BatchIndex == 3)
                thirdSealed.TrySetResult();
            if (update.Kind == FullReadProgressKind.ProducerCompleted)
                endOfMaterials.TrySetResult();
        });
        var reading = new FullReadAiService(client, planner).AnswerStreamingAsync(active.Generation, "test", "总结", progress,
            cancel.Token, prepareForMessage: PrepareAsync);

        await preparingSecond.Task.WaitAsync(Deadline);
        await firstStarted.Task.WaitAsync(Deadline);
        Assert.False(secondStarted.Task.IsCompleted);
        Assert.Equal(4, Assert.Single(updates, update => update.Kind == FullReadProgressKind.ScopeKnown).OriginalMessageTotal);
        allowSecondMaterial.SetResult();
        await secondStarted.Task.WaitAsync(Deadline);
        await thirdSealed.Task.WaitAsync(Deadline);
        Assert.Equal(new[] { 1, 2 }, updates.Where(update => update.Kind == FullReadProgressKind.BatchSent)
            .Select(update => update.DispatchedBatchIndex));
        Assert.False(thirdStarted.Task.IsCompleted);
        await Assert.ThrowsAsync<TimeoutException>(() => preparingFourth.Task.WaitAsync(TimeSpan.FromMilliseconds(100)));

        releaseSecond.SetResult();
        await thirdStarted.Task.WaitAsync(Deadline);
        await preparingFourth.Task.WaitAsync(Deadline);
        await endOfMaterials.Task.WaitAsync(Deadline);
        Assert.Contains(updates, update => update.Kind == FullReadProgressKind.BatchCompleted && update.BatchIndex == 2);
        Assert.DoesNotContain(updates, update => update.Kind == FullReadProgressKind.BatchCompleted && update.BatchIndex == 1);
        Assert.DoesNotContain(updates, update => update.Kind == FullReadProgressKind.ArrangementStarted);
        releaseFirst.SetResult();
        var result = await reading.WaitAsync(Deadline);

        Assert.Equal(new[] { "group-1", "group-2", "group-3", "group-4" }, arranged);
        Assert.Equal(4, result.ProcessedMessages);
        Assert.Equal(4, result.PlannedBatchCount);
        Assert.Equal(5, result.RequestCount);
        Assert.Equal(2, client.PeakActive);
        var dispatched = updates.Where(update => update.Kind == FullReadProgressKind.BatchSent).ToArray();
        Assert.Equal(new[] { 1, 2, 3, 4 }, dispatched.Select(update => update.DispatchedBatchIndex));
        Assert.Equal(new[] { 1, 2, 3, 4 }, dispatched.Select(update => update.SentOriginalMessageCount));
        Assert.All(dispatched, update => Assert.True(update.EstimatedInputTokens > 0));
        var typed = updates.Where(update => update.Kind != FullReadProgressKind.Unspecified).ToArray();
        Assert.Equal(FullReadProgressKind.ScopeKnown, typed[0].Kind);
        Assert.Equal(FullReadProgressKind.ArrangementStarted, typed[^1].Kind);
        var completions = typed.Where(update => update.Kind == FullReadProgressKind.BatchCompleted).ToArray();
        Assert.Equal(new[] { 1, 2, 3, 4 }, completions.Select(update => update.BatchIndex).Order());
        Assert.All(completions, update => Assert.Equal(100, update.ReportedInputTokens));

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

    [Theory]
    [InlineData(true, 200L)]
    [InlineData(false, null)]
    public async Task UndispatchedOversizeReleasesBudgetBeforeChildReads(bool allUsageReported, long? expectedUsage)
    {
        var (active, planner) = Scope(1, messagesPerGroup: 3);
        var original = 0;
        var updates = new List<FullReadProgress>();
        var client = new ConcurrentClient(2, (request, token) =>
        {
            if (request.FullReadResponse == FullReadResponseKind.Arrangement)
            {
                request.OnFullReadBatchDispatched?.Invoke();
                return Task.FromResult(Arrange(request, out _));
            }
            var attempt = Interlocked.Increment(ref original);
            if (attempt == 1)
                throw new LocalAiException("input_too_large", "test request size rejection")
                    { RejectedBeforeDispatch = true };
            request.OnFullReadBatchDispatched?.Invoke();
            request.OnFullReadBatchDispatched?.Invoke(); // One service request may try two transport paths.
            var finding = Finding(request);
            return Task.FromResult(allUsageReported || attempt == 2 ? finding : finding with { Usage = null });
        }, automaticDispatch: false);
        var progress = new InlineProgress(updates.Add);
        var result = await new FullReadAiService(client, planner).AnswerStreamingAsync(active.Generation, "test", "总结",
            progress, CancellationToken.None,
            budgetSettings: allUsageReported ? new(maximumOutputTokens: 128) : null).WaitAsync(Deadline);
        Assert.Equal(3, original);
        var dispatched = updates.Where(update => update.Kind == FullReadProgressKind.BatchSent).ToArray();
        Assert.Equal(new[] { 1, 1 }, dispatched.Select(update => update.DispatchedBatchIndex));
        Assert.InRange(dispatched[0].SentOriginalMessageCount, 1, 2);
        Assert.Equal(3, dispatched[1].SentOriginalMessageCount);
        var completed = Assert.Single(updates, update => update.Kind == FullReadProgressKind.BatchCompleted);
        Assert.Equal(expectedUsage, completed.ReportedInputTokens);
        Assert.Equal(1, completed.BatchIndex);
        Assert.Equal(2, result.OriginalReadParts);
        Assert.Equal(3, result.RequestCount);
        if (allUsageReported)
        {
            Assert.Equal(3, result.BudgetStatus?.StartedRequests);
            Assert.Equal(0, result.BudgetStatus?.UncertainReservedTokens);
        }
    }

    [Fact]
    public async Task PendingBudgetReservationPreventsLaterDispatchAndCancelsTheRun()
    {
        var (active, planner) = Scope(3);
        var firstStarted = Gate();
        var canceled = Gate();
        var never = Gate();
        var updates = new ConcurrentQueue<FullReadProgress>();
        using var tokenSource = new CancellationTokenSource(Deadline);
        var client = new ConcurrentClient(2, async (request, token) =>
        {
            firstStarted.TrySetResult();
            try { await never.Task.WaitAsync(token); }
            finally { canceled.TrySetResult(); }
            return Finding(request);
        });
        var reading = new FullReadAiService(client, planner).AnswerStreamingAsync(active.Generation, "test", "总结",
            new InlineProgress(updates.Enqueue), tokenSource.Token, budgetSettings: new(12_000, 128));
        await firstStarted.Task.WaitAsync(Deadline);
        var rejected = await Assert.ThrowsAsync<AiQuestionBudgetException>(() => reading.WaitAsync(Deadline));
        Assert.Equal("full_read_token_budget_exceeded", rejected.Code);
        Assert.Equal(1, rejected.BudgetStatus.StartedRequests);
        Assert.Equal(0, rejected.BudgetStatus.PendingReservationTokens);
        Assert.True(rejected.BudgetStatus.HasUncertainUsage);
        Assert.True(canceled.Task.IsCompleted);
        Assert.Single(client.Requests);
        Assert.Equal(2, Assert.Single(updates, update => update.Kind == FullReadProgressKind.BatchFailed).BatchIndex);
        Assert.DoesNotContain(updates, update => update.Kind is FullReadProgressKind.BatchCompleted or FullReadProgressKind.ArrangementStarted);
    }

    [Fact]
    public async Task FullyReadArchiveKeepsVerifiedSourcesAndSkipsOptionalArrangementWhenFinalUsageIsMissing()
    {
        var (active, planner) = Scope(2);
        var client = new ConcurrentClient(1, (request, _) => Task.FromResult(Group(request) == "group-2"
            ? Finding(request) with { Usage = null } : Finding(request)));

        var result = await new FullReadAiService(client, planner).AnswerStreamingAsync(active.Generation, "test", "总结",
            null, CancellationToken.None, budgetSettings: new(0)).WaitAsync(Deadline);

        Assert.Equal(AiCompletionStatus.Completed, result.Completion.Status);
        Assert.Equal(2, result.ProcessedMessages);
        Assert.Equal(2, result.SourceEvidence.Count);
        Assert.Equal(2, client.Requests.Count);
        Assert.All(client.Requests, request => Assert.Equal(FullReadResponseKind.Findings, request.FullReadResponse));
        Assert.Equal(1, result.UsageReportedRequests);
        Assert.Equal(120, result.TokenUsage!.TotalTokens);
        Assert.True(result.BudgetStatus!.HasUncertainUsage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingUsageStopsReservedButUnsentBatchesAndPreservesReceiptsForInFlightBatches(bool secondAlreadySent)
    {
        var (active, planner) = Scope(3);
        var secondReady = Gate();
        var firstCompleted = Gate();
        var wire = new ConcurrentQueue<string>();
        using var cancellation = new CancellationTokenSource(Deadline);
        var client = new ConcurrentClient(2, async (request, token) =>
        {
            var group = Group(request);
            if (group == "group-1")
            {
                request.OnFullReadBatchDispatched!.Invoke();
                wire.Enqueue(group);
                await secondReady.Task.WaitAsync(token);
                return Finding(request) with { Usage = null };
            }
            Assert.Equal("group-2", group);
            if (secondAlreadySent)
            {
                request.OnFullReadBatchDispatched!.Invoke();
                wire.Enqueue(group);
            }
            secondReady.SetResult();
            await firstCompleted.Task.WaitAsync(token);
            if (!secondAlreadySent)
            {
                request.OnFullReadBatchDispatched!.Invoke();
                wire.Enqueue(group);
            }
            return Finding(request);
        }, automaticDispatch: false);
        var progress = new InlineProgress(update =>
        {
            if (update.Kind == FullReadProgressKind.BatchCompleted && update.BatchIndex == 1) firstCompleted.TrySetResult();
        });

        var failure = await Assert.ThrowsAsync<AiQuestionBudgetException>(() =>
            new FullReadAiService(client, planner).AnswerStreamingAsync(active.Generation, "test", "总结",
                progress, cancellation.Token, budgetSettings: new(0)).WaitAsync(Deadline));

        Assert.Equal("full_read_token_usage_unknown", failure.Code);
        Assert.Equal(secondAlreadySent ? ["group-1", "group-2"] : new[] { "group-1" }, wire.ToArray());
        Assert.Equal(secondAlreadySent ? 2 : 1, failure.BudgetStatus.StartedRequests);
        Assert.Equal(secondAlreadySent ? 1 : 0, failure.BudgetStatus.UsageReportedRequests);
        Assert.Equal(secondAlreadySent ? 120 : 0, failure.BudgetStatus.ActualTotalTokens);
        Assert.Equal(0, failure.BudgetStatus.PendingReservationTokens);
    }

    [Fact]
    public async Task AttachmentUnitsDoNotIncreaseTheOriginalMessageTotalOrSentCount()
    {
        var (active, planner) = Scope(1);
        var attachmentId = "attachment_" + new string('a', 64) + "_1";
        var updates = new ConcurrentQueue<FullReadProgress>();
        var client = new ConcurrentClient(1, (_, _) => Task.FromResult(Complete(new { findings = Array.Empty<object>() })));
        var service = new FullReadAiService(client, planner);
        var result = await service.AnswerAsync(active.Generation, "test", "总结", new InlineProgress(updates.Enqueue),
            attachmentEvidence: [new(attachmentId, "合成附件正文", "本机附件")]).WaitAsync(Deadline);

        Assert.Equal(2, result.ProcessedMessages);
        Assert.Equal(1, Assert.Single(updates, update => update.Kind == FullReadProgressKind.ScopeKnown).OriginalMessageTotal);
        Assert.Equal(1, updates.Where(update => update.Kind == FullReadProgressKind.BatchSent).Max(update => update.SentOriginalMessageCount));
        Assert.Contains(client.Requests, request => request.Evidence.Any(item => item.MessageId == attachmentId));
        Assert.All(updates.Where(update => update.Kind == FullReadProgressKind.BatchSent), update => Assert.Equal(1, update.OriginalMessageTotal));
        Assert.Single(updates, update => update.Kind == FullReadProgressKind.ProducerCompleted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FinalNoFindingsAnswerShowsArrangementOnlyWhenDispatched(bool sendFinalAnswer)
    {
        var (active, planner) = Scope(2);
        var updates = new List<FullReadProgress>();
        var client = new ConcurrentClient(1, (request, _) =>
        {
            if (request.IsNoFindingsAnswer)
            {
                Assert.Single(updates, update => update.Kind == FullReadProgressKind.ProducerCompleted);
                Assert.Equal(2, updates.Count(update => update.Kind == FullReadProgressKind.BatchCompleted));
                Assert.DoesNotContain(updates, update => update.Kind == FullReadProgressKind.ArrangementStarted);
                if (!sendFinalAnswer)
                    throw new LocalAiException("timeout", "Synthetic failure before dispatch.") { RejectedBeforeDispatch = true };
                request.OnFullReadBatchDispatched?.Invoke();
                Assert.Single(updates, update => update.Kind == FullReadProgressKind.ArrangementStarted);
                return Task.FromResult(Complete(new { answer = "所选聊天记录中没有找到日期。" }));
            }
            request.OnFullReadBatchDispatched?.Invoke();
            return Task.FromResult(Complete(new { findings = Array.Empty<object>() }));
        }, automaticDispatch: false);

        var result = await new FullReadAiService(client, planner).AnswerStreamingAsync(active.Generation, "test",
            "课程截止日期", new InlineProgress(updates.Add), CancellationToken.None).WaitAsync(Deadline);

        Assert.Equal(sendFinalAnswer ? 1 : 0, updates.Count(update => update.Kind == FullReadProgressKind.ArrangementStarted));
        Assert.Equal(2, updates.Count(update => update.Kind == FullReadProgressKind.BatchSent));
        Assert.Equal(sendFinalAnswer ? 1 : 0, result.StageTimings!.NoFindingsAnswerRequests);
    }

    private static string Group(AiRequest request) => Assert.Single(request.Evidence
        .Where(item => !item.IsReadOnlyOverlapContext).Select(item =>
            item.Metadata?.GroupId ?? throw new InvalidOperationException("Expected original group metadata.")).Distinct());

    private static AiCompletion Finding(AiRequest request)
    {
        var source = request.Evidence.First(item => !item.IsReadOnlyOverlapContext);
        return Complete(new
        {
            findings = new[] { new { text = Group(request), sources = new[] { new { message_id = source.MessageId, quote = "合成课程安排" } } } },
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
        // The multi-batch race fixtures seal on the wire budget as soon as the next
        // conversation's original arrives, before its asynchronous media starts.
        var text = groups > 1 ? "合成课程安排" + new string('x', 13_000) : "合成课程安排";
        var messages = ids.SelectMany(groupId => Enumerable.Range(1, messagesPerGroup).Select(index =>
        {
            var time = Start.AddMinutes(index);
            return new CanonicalMessage(MessageIdentity.CreateStableNative(groupId, index.ToString()), groupId,
                groupId, "reader", "同学", time, time, time, [new MessageElement(0, MessageElementKind.Text, text)]);
        })).ToArray();
        return (active, new FullReadPlanner(manager, new ArchiveStore(messages), 40_000));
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
