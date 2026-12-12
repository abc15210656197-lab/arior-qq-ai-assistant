using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadDispatchAuthorizationTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamingRechecksScopeBeforeEachTransportAttempt(bool retry)
    {
        var (manager, generation, planner) = Create();
        var client = new Transport(manager.Revoke, retry);
        var progress = new DispatchProgress();
        var service = new FullReadAiService(client, planner);

        var failure = await Assert.ThrowsAsync<AiQuestionBudgetException>(() => service.AnswerStreamingAsync(
            generation, "test", "总结", progress, CancellationToken.None, budgetSettings: new()));

        Assert.IsType<NoActiveScopeException>(failure.InnerException);
        var expectedWrites = retry ? 1 : 0;
        Assert.Equal(expectedWrites, client.Writes);
        Assert.Equal(expectedWrites, progress.Sent);
        Assert.Equal(expectedWrites, failure.BudgetStatus.StartedRequests);
        Assert.Equal(0, failure.BudgetStatus.PendingReservationTokens);
        Assert.Equal(retry, failure.BudgetStatus.HasUncertainUsage);
    }

    [Fact]
    public async Task ScopeReplacementBlocksPreparedWriteEvenWithoutProgressOrBudget()
    {
        var (manager, generation, planner) = Create();
        var client = new Transport(() =>
            manager.Apply(manager.Propose(new QueryScope(["group"], Start, Start.AddHours(12))), null));
        var service = new FullReadAiService(client, planner);

        await Assert.ThrowsAsync<StaleScopeException>(() => service.AnswerAsync(generation, "test", "总结"));

        Assert.Equal(0, client.Writes);
    }

    [Fact]
    public async Task CancellationDuringPreflightReleasesTheUnsentReservation()
    {
        var (_, generation, planner) = Create();
        using var stop = new CancellationTokenSource();
        var client = new Transport(stop.Cancel);
        var service = new FullReadAiService(client, planner);

        var failure = await Assert.ThrowsAsync<AiQuestionBudgetCanceledException>(() => service.AnswerStreamingAsync(
            generation, "test", "总结", null, stop.Token, budgetSettings: new()));

        Assert.Equal(0, client.Writes);
        Assert.Equal(0, failure.BudgetStatus.StartedRequests);
        Assert.Equal(0, failure.BudgetStatus.PendingReservationTokens);
        Assert.False(failure.BudgetStatus.HasUncertainUsage);
    }

    private static (ActiveQueryScopeManager Manager, Guid Generation, FullReadPlanner Planner) Create()
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        return (manager, active.Generation, new FullReadPlanner(manager, new Archive()));
    }

    private sealed class Archive : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException();
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) =>
            [new(MessageIdentity.CreateStableNative("group", "1"), "group", "群", "user", "同学",
                Start, Start, Start, [new MessageElement(0, MessageElementKind.Text, "合成课程安排")])];
    }

    private sealed class DispatchProgress : IProgress<FullReadProgress>
    {
        public int Sent { get; private set; }
        public void Report(FullReadProgress value)
        {
            if (value.Kind == FullReadProgressKind.BatchSent) Sent++;
        }
    }

    private sealed class Transport(Action invalidate, bool retry = false) : ILocalAiClient, IReportsFullReadBatchDispatch
    {
        public int Writes { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException();

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            if (retry) Write();
            invalidate();
            Write();
            return Task.FromResult(new AiCompletion("{}", AiCompletionStatus.Completed, "stop"));

            void Write()
            {
                request.OnFullReadBatchDispatched?.Invoke();
                Writes++;
            }
        }
    }
}
