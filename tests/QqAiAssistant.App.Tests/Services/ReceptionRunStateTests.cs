using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Services;

public sealed class ReceptionRunStateTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-23T04:00:00Z");

    [Fact]
    public void RejectedRealtimeMessageMarksAGapWithoutCountingADisconnect()
    {
        var run = new ReceptionRunState();
        run.Connected();
        var health = run.RejectedInvalidMessage();
        Assert.Equal(ReceptionHealthState.Receiving, health.State);
        Assert.True(health.HasPotentialGap);
        Assert.Equal(0, health.RetryAttempt);
    }

    [Fact]
    public void StartingIsNotReceivingUntilTransportActuallyConnects()
    {
        var run = new ReceptionRunState();
        Assert.Equal(ReceptionHealthState.Starting, run.Health.State);
        Assert.Null(run.Health.LastReceiptUtc);
        Assert.Equal(ReceptionHealthState.Receiving, run.Connected().State);
        Assert.Null(run.Health.LastReceiptUtc);
        Assert.Equal(Now, run.Received(Now).LastReceiptUtc);
    }

    [Fact]
    public void FiveRetriesAreBoundedAndAConnectionWithoutMessagesDoesNotResetFailures()
    {
        var run = new ReceptionRunState();
        for (var retry = 1; retry <= 5; retry++)
        {
            run.Connected();
            var health = run.Disconnected();
            Assert.Equal(ReceptionHealthState.Reconnecting, health.State);
            Assert.Equal(retry, health.RetryAttempt);
            Assert.True(health.HasPotentialGap);
        }
        var stopped = run.Disconnected();
        Assert.Equal(ReceptionHealthState.Paused, stopped.State);
        Assert.Equal(5, stopped.RetryAttempt);
        Assert.Equal(stopped, run.Connected());
        Assert.Equal(stopped, run.Received(Now));
    }

    [Fact]
    public void DurableReceiptResetsRetryBudgetButDoesNotEraseGapWarning()
    {
        var run = new ReceptionRunState();
        run.Disconnected();
        var received = run.Received(Now);
        Assert.Equal(0, received.RetryAttempt);
        Assert.True(received.HasPotentialGap);
        Assert.Equal(1, run.Disconnected().RetryAttempt);
    }

    [Fact]
    public void StorageFailureCannotBeSilentlyRecoveredByTransportRetry()
    {
        var run = new ReceptionRunState();
        var failure = run.StorageFailed();
        Assert.Equal(ReceptionHealthState.Failed, failure.State);
        Assert.True(failure.HasPotentialGap);
        Assert.Equal(failure, run.Disconnected());
        Assert.Equal(failure, run.Connected());
        Assert.False(run.ObserveUnknownConversation(Now));
    }

    [Fact]
    public void UnknownConversationRefreshIsRateLimitedEvenAcrossReceiverRestarts()
    {
        var gate = new UnknownConversationRefreshGate();
        var first = new ReceptionRunState(gate);
        Assert.True(first.ObserveUnknownConversation(Now));
        Assert.True(first.Health.HasPotentialGap);
        for (var index = 0; index < 1000; index++)
            Assert.False(first.ObserveUnknownConversation(Now.AddSeconds(1)));
        var restarted = new ReceptionRunState(gate);
        Assert.False(restarted.ObserveUnknownConversation(Now.AddSeconds(599)));
        Assert.True(restarted.Health.HasPotentialGap);
        Assert.True(restarted.ObserveUnknownConversation(Now.AddMinutes(10)));
        Assert.False(restarted.ObserveUnknownConversation(Now.AddSeconds(-1)));
    }

    [Fact]
    public void RestartingReceiverDoesNotClaimAnEarlierGapWasBackfilled()
    {
        var restarted = new ReceptionRunState(initialPotentialGap: true);
        Assert.True(restarted.Health.HasPotentialGap);
        Assert.True(restarted.Connected().HasPotentialGap);
        Assert.True(restarted.Received(Now).HasPotentialGap);
    }
}
