using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Retry metadata and synthetic source delegates only; no QQ, credentials or live archive.</summary>
public sealed class HistoryRetryCircuitTests
{
    [Fact]
    public async Task ThreeFailedAttemptsPersistAcrossRestartAndCoolingNeverBecomesSuccessfulCoverage()
    {
        var state = new State(); var clock = new Clock(); var circuit = Circuit(state, clock);
        var calls = 0;
        Task<ArchiveRangeReadiness> Fail(IReadOnlyList<string> keys, CancellationToken token)
        { calls++; Assert.Equal(["private-a"], keys); return Task.FromResult(new ArchiveRangeReadiness(false, [new("private-a", HistoryFailureCode.SourceTransport)])); }
        for (var attempt = 0; attempt < 3; attempt++) Assert.False((await circuit.RunAsync(["private-a"], Fail, CancellationToken.None)).RequestsFinished);
        Assert.NotNull(circuit.CoolingIssue("private-a")); Assert.Equal(3, calls); Assert.NotNull(state.Json);
        var restarted = Circuit(state, clock);
        var blocked = await restarted.RunAsync(["private-a"], Fail, CancellationToken.None);
        Assert.False(blocked.RequestsFinished); Assert.True(Assert.Single(blocked.Issues).IsCoolingDown); Assert.Equal(3, calls);
        Assert.Empty(blocked.Warnings); Assert.False(blocked.NothingRequested);
    }

    [Theory]
    [InlineData(HistoryFailureCode.SourceApiRejected)]
    [InlineData(HistoryFailureCode.CursorRepeated)]
    public void TheSameStableFailureTwiceOpensACooldown(HistoryFailureCode code)
    {
        var circuit = Circuit(new(), new()); circuit.ObserveFailure("private-a", code); Assert.Null(circuit.CoolingIssue("private-a"));
        circuit.ObserveFailure("private-a", code); Assert.Equal(code, circuit.CoolingIssue("private-a")!.ErrorCode);
    }

    [Fact]
    public void UnsupportedSourceStopsImmediatelyAndStorageErrorsDoNotPoisonSourceRetryState()
    {
        var state = new State(); var circuit = Circuit(state, new()); circuit.ObserveFailure("unsupported", HistoryFailureCode.SourceUnsupported);
        Assert.NotNull(circuit.CoolingIssue("unsupported"));
        foreach (var code in new[] { HistoryFailureCode.StorageWriteDenied, HistoryFailureCode.StorageIo, HistoryFailureCode.AccessDenied })
            for (var count = 0; count < 5; count++) circuit.ObserveFailure("storage", code);
        Assert.Null(circuit.CoolingIssue("storage"));
    }

    [Fact]
    public async Task CoolingOnlyOneConversationNeverPreventsAnAuthorizedHealthyConversationFromProceeding()
    {
        var circuit = Circuit(new(), new()); circuit.ObserveFailure("private-a", HistoryFailureCode.SourceUnsupported);
        var warning = new ArchiveSyncIssue("group-b", HistoryFailureCode.MessageIdentityConflict);
        var result = await circuit.RunAsync(["private-a", "group-b"], (keys, _) =>
        { Assert.Equal(["group-b"], keys); return Task.FromResult(new ArchiveRangeReadiness(true, []) { Warnings = [warning] }); }, CancellationToken.None);
        Assert.False(result.RequestsFinished); Assert.Equal("private-a", Assert.Single(result.Issues).ScopeKey); Assert.True(result.Issues[0].IsCoolingDown);
        Assert.Equal(warning, Assert.Single(result.Warnings));
    }

    [Fact]
    public void ExplicitManualRetryClearsOnlyItsCapturedConversationsAndPersistsTheReset()
    {
        var state = new State(); var circuit = Circuit(state, new());
        circuit.ObserveFailure("private-a", HistoryFailureCode.SourceUnsupported); circuit.ObserveFailure("private-b", HistoryFailureCode.SourceUnsupported);
        circuit.Reset(["private-a"]); var restarted = Circuit(state, new());
        Assert.Null(restarted.CoolingIssue("private-a")); Assert.NotNull(restarted.CoolingIssue("private-b"));
    }

    [Fact]
    public void ActualProgressRestoresRetriesAndStartsTheFailureCounterAgain()
    {
        var state = new State(); var circuit = Circuit(state, new());
        circuit.ObserveFailure("private-a", HistoryFailureCode.SourceApiRejected); circuit.ObserveFailure("private-a", HistoryFailureCode.SourceApiRejected);
        circuit.ObserveProgress("private-a"); Assert.Null(Circuit(state, new()).CoolingIssue("private-a"));
        circuit.ObserveFailure("private-a", HistoryFailureCode.SourceApiRejected); Assert.Null(circuit.CoolingIssue("private-a"));
    }

    [Fact]
    public async Task AClockExpiredCooldownAllowsOneProbeAndARealSuccessClearsPersistedFailure()
    {
        var clock = new Clock(); var state = new State(); var circuit = Circuit(state, clock);
        circuit.ObserveFailure("private-a", HistoryFailureCode.SourceUnsupported); clock.Now += HistoryRetryCircuit.Cooldown;
        Assert.Null(circuit.CoolingIssue("private-a"));
        var result = await circuit.RunAsync(["private-a"], (_, _) => Task.FromResult(ArchiveRangeReadiness.Ready), CancellationToken.None);
        Assert.True(result.RequestsFinished); Assert.Null(Circuit(state, clock).CoolingIssue("private-a"));
    }

    [Fact]
    public void RetryMetadataIsIsolatedByAccountAndCorruptOptionalMetadataDoesNotInventCoverage()
    {
        var state = new State(); var first = Circuit(state, new()); first.ObserveFailure("private-a", HistoryFailureCode.SourceUnsupported);
        var other = new HistoryRetryCircuit("other-account", () => state.Json, value => state.Json = value, new Clock());
        Assert.Null(other.CoolingIssue("private-a")); state.Json = "invalid json"; Assert.Null(Circuit(state, new()).CoolingIssue("private-a"));
    }

    [Fact]
    public async Task CancellationNeverCountsAsFailureOrInvokesASecondSourceRequest()
    {
        var circuit = Circuit(new(), new()); using var token = new CancellationTokenSource(); var calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => circuit.RunAsync(["private-a"], (_, _) =>
        { calls++; token.Cancel(); return Task.FromResult(new ArchiveRangeReadiness(false, [new("private-a", HistoryFailureCode.SourceApiRejected)])); }, token.Token));
        Assert.Equal(1, calls); Assert.Null(circuit.CoolingIssue("private-a"));
    }

    [Fact]
    public async Task AResultForAnotherConversationCannotMutateItsRetryState()
    {
        var circuit = Circuit(new(), new());
        await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => circuit.RunAsync(["group-a"], (_, _) =>
            Task.FromResult(new ArchiveRangeReadiness(false, [new("private-b", HistoryFailureCode.SourceUnsupported)])), CancellationToken.None));
        Assert.Null(circuit.CoolingIssue("private-b"));
    }

    [Fact]
    public void OptionalPersistenceFailureStillKeepsAnInMemoryCooldownAndNeverStoresSourceText()
    {
        string? payload = null; var circuit = new HistoryRetryCircuit("synthetic-account", () => null,
            value => { payload = value; throw new System.IO.IOException("synthetic optional state write refused"); }, new Clock());
        circuit.ObserveFailure("private-a", HistoryFailureCode.SourceUnsupported); Assert.NotNull(circuit.CoolingIssue("private-a"));
        Assert.NotNull(payload); Assert.DoesNotContain("olderCursor", payload); Assert.DoesNotContain("message", payload);
        Assert.DoesNotContain("http", payload); Assert.DoesNotContain("token", payload);
    }

    [Fact]
    public void CustomCooldownAndDynamicShorteningApplyImmediately()
    {
        var clock = new Clock();
        var state = new State();
        var circuit = new HistoryRetryCircuit("synthetic-account", () => state.Json, value => state.Json = value,
            clock, cooldown: TimeSpan.FromMinutes(10));
        circuit.ObserveFailure("group-a", HistoryFailureCode.SourceUnsupported);
        Assert.NotNull(circuit.CoolingIssue("group-a"));

        // Lowering cooldown immediately trims active entries so a faster intensity slider takes effect right away.
        circuit.SetCooldown(TimeSpan.FromMinutes(3));
        clock.Now += TimeSpan.FromMinutes(3);
        Assert.Null(circuit.CoolingIssue("group-a"));

        // Subsequent failures use the new 3-minute cooldown.
        circuit.ObserveFailure("group-b", HistoryFailureCode.SourceUnsupported);
        clock.Now += TimeSpan.FromMinutes(2);
        Assert.NotNull(circuit.CoolingIssue("group-b"));
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Null(circuit.CoolingIssue("group-b"));
    }

    private static HistoryRetryCircuit Circuit(State state, Clock clock) => new("synthetic-account", () => state.Json, value => state.Json = value, clock);
    private sealed class State { public string? Json; }
    private sealed class Clock : TimeProvider
    { internal DateTimeOffset Now = DateTimeOffset.Parse("2026-10-29T00:00:00Z"); public override DateTimeOffset GetUtcNow() => Now; }
}
