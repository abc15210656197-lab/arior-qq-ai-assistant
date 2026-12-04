using System.Diagnostics;
using static QqAiAssistant.App.Services.LocalAi.CodexCliAppServerPool;

namespace QqAiAssistant.App.Tests.Services;

public sealed class CodexCliAppServerPoolIdleTests
{
    private static readonly ThreadLaneKey Lane = new("model", false, 500_000);

    [Fact]
    public void SweepExpiresBatchAndScopeOnTheirOwnSchedules()
    {
        var state = new IdlePoolState(0);
        Assert.Empty(state.ParkSession("scope:chat", Lane, "chat-thread", 0));
        Assert.Empty(state.ParkSession("batch:review", Lane, "review-thread", 0));

        Assert.Empty(state.RemoveExpiredSessions(At(4, 59)));
        Assert.Equal(["review-thread"], state.RemoveExpiredSessions(At(5)));
        Assert.Empty(state.RemoveExpiredSessions(At(9, 59)));
        Assert.False(state.CanStopServer(At(9, 59)));

        Assert.Equal(["chat-thread"], state.RemoveExpiredSessions(At(10)));
        Assert.Empty(state.RemoveExpiredSessions(At(11)));
        Assert.True(state.CanStopServer(At(10)));
    }

    [Fact]
    public void LateFollowUpCannotTakeExpiredScopeBeforeSweepRuns()
    {
        var state = new IdlePoolState(0);
        state.ParkSession("scope:chat", Lane, "chat-thread", 0);

        Assert.Null(state.TakeSession("scope:chat", Lane, At(10), out var stale));
        Assert.Equal("chat-thread", stale);
        Assert.Empty(state.RemoveExpiredSessions(At(10)));
    }

    [Fact]
    public void CheckedOutThreadIsExclusiveAndIdleLifetimeStartsAgainAfterTurn()
    {
        var state = new IdlePoolState(0);
        state.ParkSession("scope:chat", Lane, "chat-thread", 0);

        state.StartOperation();
        Assert.Equal("chat-thread", state.TakeSession("scope:chat", Lane, At(9, 59), out var stale));
        Assert.Null(stale);
        Assert.Null(state.TakeSession("scope:chat", Lane, At(10), out stale));
        Assert.Null(stale);
        Assert.Empty(state.RemoveExpiredSessions(At(12)));
        Assert.False(state.CanStopServer(At(12)));

        Assert.Empty(state.ParkSession("scope:chat", Lane, "chat-thread", At(12)));
        state.FinishOperation(At(12));
        Assert.Empty(state.RemoveExpiredSessions(At(21, 59)));
        Assert.Equal(["chat-thread"], state.RemoveExpiredSessions(At(22)));
    }

    [Fact]
    public void ServerWaitsThreeMinutesAfterLastConcurrentOperationFinishes()
    {
        var state = new IdlePoolState(0);
        state.StartOperation();
        state.StartOperation();
        state.FinishOperation(At(1));

        Assert.False(state.CanStopServer(At(4)));
        state.FinishOperation(At(4));
        Assert.False(state.CanStopServer(At(6, 59)));
        Assert.True(state.CanStopServer(At(7)));
    }

    [Fact]
    public void ReviewBatchesRecycleTheirSlotsWhileScopeStaysWarm()
    {
        var state = new IdlePoolState(0);
        state.ParkSession("scope:chat", Lane, "chat-thread", 0);
        state.ParkSession("batch:first", Lane, "first-thread", At(0, 1));
        state.ParkSession("batch:second", Lane, "second-thread", At(0, 2));
        state.ParkSession("batch:third", Lane, "third-thread", At(0, 3));

        Assert.Equal(["first-thread"], state.ParkSession("batch:fourth", Lane, "fourth-thread", At(0, 4)));
        Assert.Equal("fourth-thread", state.TakeSession("batch:fourth", Lane, At(1), out _));
        Assert.Equal("chat-thread", state.TakeSession("scope:chat", Lane, At(1), out _));
    }

    [Fact]
    public void ScopeWithDifferentLaneIsReleasedAndCannotBeReused()
    {
        var state = new IdlePoolState(0);
        state.ParkSession("scope:chat", Lane, "chat-thread", 0);

        Assert.Null(state.TakeSession("scope:chat", Lane with { ConfiguredContextWindow = 1_000_000 },
            At(1), out var stale));
        Assert.Equal("chat-thread", stale);
        Assert.Null(state.RemoveSession("scope:chat"));
    }

    private static long At(int minutes, int seconds = 0) => (minutes * 60L + seconds) * Stopwatch.Frequency;
}
