using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Authorization;
using static QqAiAssistant.App.Services.LocalAi.CodexCliAppServerPool;

namespace QqAiAssistant.App.Tests.Services;

public sealed class CodexCliTransportIsolationTests
{
    [Fact]
    public async Task ScopeRejectionLeavesTheSharedPipeAvailableForOtherTurns()
    {
        using var pipe = new MemoryStream();
        using var writer = new StreamWriter(pipe);
        var rejection = new StaleScopeException("Synthetic scope change");
        var error = await Assert.ThrowsAsync<StaleScopeException>(() =>
            WriteRpcLineAsync(writer, "blocked", default, () => throw rejection));
        Assert.Same(rejection, error);
        Assert.Equal(0L, pipe.Length);

        await WriteRpcLineAsync(writer, "allowed", default, null);
        Assert.Equal("allowed" + writer.NewLine, System.Text.Encoding.UTF8.GetString(pipe.ToArray()));
    }

    [Fact]
    public async Task ActualWriteFailureStillPreventsResubmission()
    {
        var session = new TurnSession(null);
        using var writer = new StreamWriter(new MemoryStream());
        writer.Dispose();
        var error = await Assert.ThrowsAsync<AppServerTransportException>(() =>
            WriteRpcLineAsync(writer, "attempted", default, session.MarkTurnWriteStarted));
        Assert.True(session.ClassifyTransportFailure(error).TurnMayHaveBeenSubmitted);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SynchronousProgressFailureIsConfinedToItsTurn(bool cancelled, bool reused)
    {
        Exception rejection = cancelled
            ? new OperationCanceledException(new CancellationToken(canceled: true))
            : new StaleScopeException("Synthetic scope change");
        var affected = new TurnSession(new RejectingProgress(rejection), awaitTurnId: reused);
        var other = new TurnSession(null);
        affected.MarkTurnWriteStarted();
        other.MarkTurnWriteStarted();
        Feed(affected, "thread/tokenUsage/updated",
            """{"turnId":"a","tokenUsage":{"last":{"inputTokens":12,"outputTokens":3}}}""");
        Feed(other, "thread/tokenUsage/updated",
            """{"turnId":"b","tokenUsage":{"last":{"inputTokens":19,"outputTokens":4}}}""");
        Feed(affected, "item/agentMessage/delta", """{"turnId":"a","delta":"部分"}""");
        if (reused) affected.ConfirmTurn("a");
        Feed(other, "turn/completed",
            """{"turn":{"id":"b","status":"completed","items":[{"type":"agentMessage","text":"正常回复"}]}}""");

        var error = await Record.ExceptionAsync(() =>
            affected.WaitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Same(rejection, error);
        Assert.Equal(new AiTokenUsage(12, 3, 15), affected.ReportedUsage);
        Assert.False(affected.HasTerminalEvent);
        var result = await other.WaitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("正常回复", result.Answer);
        Assert.Equal(new AiTokenUsage(19, 4, 23), result.Usage);
    }

    [Fact]
    public async Task ReusedThreadFiltersPreviousTurnBeforeAndAfterStartAcknowledgement()
    {
        var progress = new ObservedProgress();
        var session = new TurnSession(progress, awaitTurnId: true);
        session.MarkTurnWriteStarted();
        Feed(session, "item/agentMessage/delta", """{"turnId":"old","delta":"旧内容"}""");
        Feed(session, "turn/completed", """{"turn":{"id":"old","status":"failed"}}""");
        Feed(session, "turn/started", """{"turn":{"id":"new"}}""");
        Feed(session, "item/agentMessage/delta", """{"turnId":"new","delta":"新"}""");
        Feed(session, "thread/tokenUsage/updated",
            """{"turnId":"new","tokenUsage":{"last":{"inputTokens":20,"outputTokens":3}}}""");
        Assert.Empty(progress.Updates);
        Assert.False(session.HasTerminalEvent);
        Assert.Null(session.ReportedUsage);

        session.ConfirmTurn("new");
        Feed(session, "item/agentMessage/delta", """{"turnId":"new","delta":"内容"}""");
        Feed(session, "item/completed", """{"turnId":"new","item":{"type":"agentMessage","text":"新内容"}}""");
        Feed(session, "item/completed", """{"turnId":"old","item":{"type":"agentMessage","text":"旧内容"}}""");
        Feed(session, "thread/tokenUsage/updated",
            """{"turnId":"old","tokenUsage":{"last":{"inputTokens":900,"outputTokens":30}}}""");
        Feed(session, "turn/completed", """{"turn":{"id":"old","status":"interrupted"}}""");
        Assert.False(session.HasTerminalEvent);
        Feed(session, "turn/completed", """{"turn":{"id":"new","status":"completed"}}""");

        var result = await session.WaitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("新内容", result.Answer);
        Assert.Equal(new AiTokenUsage(20, 3, 23), result.Usage);
        Assert.Equal([new AiStreamingProgress(1, "新"), new AiStreamingProgress(3, "新内容")], progress.Updates);
        Assert.True(session.HasTerminalEvent);
    }

    [Fact]
    public async Task AcknowledgementCanFollowTheFinalNotificationAndMustNotPermitRetry()
    {
        var session = new TurnSession(null, awaitTurnId: true);
        session.MarkTurnWriteStarted();
        Feed(session, "turn/completed",
            """{"turn":{"id":"new","status":"completed","items":[{"type":"agentMessage","text":"完成"}]}}""");
        Assert.False(session.TryResetAfterSchemaRejection(
            new AppServerTransportException("Invalid outputSchema.") { RpcErrorCode = -32602 }));
        session.ConfirmTurn("new");
        var result = await session.WaitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("完成", result.Answer);
    }

    [Fact]
    public async Task ReusedThreadKeepsCompletedResponseWhenEofBeatsAcknowledgementContinuation()
    {
        var session = new TurnSession(null, awaitTurnId: true);
        session.MarkTurnWriteStarted();
        Feed(session, "thread/tokenUsage/updated",
            """{"turnId":"new","tokenUsage":{"last":{"inputTokens":20,"outputTokens":3}}}""");
        Feed(session, "turn/completed",
            """{"turn":{"id":"new","status":"completed","items":[{"type":"agentMessage","text":"完整回复"}]}}""");
        session.Fail(new AppServerTransportException("EOF"));
        session.ConfirmTurn("new");

        var result = await session.WaitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("完整回复", result.Answer);
        Assert.Equal(new AiTokenUsage(20, 3, 23), result.Usage);
        Assert.True(session.HasTerminalEvent);
    }

    [Fact]
    public async Task ReusedThreadKeepsUsageButFailsAnIncompleteResponseOnEof()
    {
        var session = new TurnSession(null, awaitTurnId: true);
        session.MarkTurnWriteStarted();
        Feed(session, "turn/completed",
            """{"turn":{"id":"old","status":"completed","items":[{"type":"agentMessage","text":"旧回复"}]}}""");
        Feed(session, "thread/tokenUsage/updated",
            """{"turnId":"new","tokenUsage":{"last":{"inputTokens":12,"outputTokens":4}}}""");
        var eof = new AppServerTransportException("EOF");
        session.Fail(eof);
        session.ConfirmTurn("new");

        var error = await Assert.ThrowsAsync<AppServerTransportException>(() =>
            session.WaitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Same(eof, error);
        var failure = session.ClassifyTransportFailure(error);
        Assert.True(failure.TurnMayHaveBeenSubmitted);
        Assert.Equal(new AiTokenUsage(12, 4, 16), failure.Usage);
        Assert.False(session.HasTerminalEvent);
    }

    [Fact]
    public async Task CancelledWaitRetainsKnownTurnAndUsageWithoutPermittingResubmission()
    {
        var session = new TurnSession(null);
        session.MarkTurnWriteStarted();
        Feed(session, "turn/started", """{"turn":{"id":"active"}}""");
        Feed(session, "thread/tokenUsage/updated",
            """{"turnId":"active","tokenUsage":{"last":{"inputTokens":30,"outputTokens":5,"cachedInputTokens":10}}}""");
        using var cancellation = new CancellationTokenSource();
        var wait = session.WaitAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.Equal("active", session.StartedTurnId);
        Assert.False(session.HasTerminalEvent);
        Assert.Equal(new AiTokenUsage(30, 5, 35) { CachedInputTokens = 10, CachedInputReportedRequests = 1 },
            session.ReportedUsage);
        var failure = session.ClassifyTransportFailure(new AppServerTransportException("Disconnected"));
        Assert.True(failure.TurnMayHaveBeenSubmitted);
        Assert.Equal(session.ReportedUsage, failure.Usage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledWrittenStartUsesOnlyItsAcknowledgedTurnForCleanup(bool terminal)
    {
        using var caller = new CancellationTokenSource();
        var progress = new ObservedProgress();
        var session = new TurnSession(progress, awaitTurnId: true, caller: caller.Token);
        session.MarkTurnWriteStarted();
        var pending = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = WaitForWrittenTurnStartAsync(pending.Task, caller.Token, CancellationToken.None);
        Feed(session, "turn/started", """{"turn":{"id":"old"}}""");
        Feed(session, "turn/started", """{"turn":{"id":"new"}}""");
        Feed(session, "item/agentMessage/delta", """{"turnId":"new","delta":"缓存内容"}""");
        Feed(session, "thread/tokenUsage/updated",
            """{"turnId":"new","tokenUsage":{"last":{"inputTokens":30,"outputTokens":5}}}""");
        Feed(session, "thread/tokenUsage/updated",
            """{"turnId":"old","tokenUsage":{"last":{"inputTokens":900,"outputTokens":7}}}""");
        Feed(session, "turn/completed", """{"turn":{"id":"old","status":"interrupted"}}""");
        Feed(session, "turn/completed", """{"turn":{"status":"interrupted"}}""");
        if (terminal)
            Feed(session, "turn/completed",
                """{"turn":{"id":"new","status":"completed","items":[{"type":"agentMessage","text":"晚到回复"}]}}""");
        using var response = JsonDocument.Parse("""{"turn":{"id":"new"}}""");
        caller.Cancel();
        Assert.Null(session.StartedTurnId);
        pending.SetResult(response.RootElement);
        var id = ReadStartedTurnId(await reply.WaitAsync(TimeSpan.FromSeconds(2)), caller.Token);
        var cancellation = Assert.Throws<OperationCanceledException>(() => session.ConfirmTurn(id));
        Feed(session, "item/agentMessage/delta", """{"turnId":"new","delta":"晚到内容"}""");
        Assert.Equal(caller.Token, cancellation.CancellationToken);
        Assert.Empty(progress.Updates);
        Assert.Equal("new", session.StartedTurnId);
        Assert.Equal(terminal, session.HasTerminalEvent);
        Assert.Equal(new AiTokenUsage(30, 5, 35), session.ReportedUsage);
    }

    [Fact]
    public async Task CancelledUnacknowledgedStartExpiresWithoutGuessingTheTurnId()
    {
        using var caller = new CancellationTokenSource();
        var session = new TurnSession(null, awaitTurnId: true, caller: caller.Token);
        session.MarkTurnWriteStarted();
        Feed(session, "turn/started", """{"turn":{"id":"old"}}""");
        var pending = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = WaitForWrittenTurnStartAsync(pending.Task, caller.Token, CancellationToken.None);
        caller.Cancel();
        var cancellation = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            reply.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(caller.Token, cancellation.CancellationToken);
        Assert.Null(session.StartedTurnId);
        Assert.Null(session.ReportedUsage);
        Assert.True(session.ClassifyTransportFailure(new AppServerTransportException("EOF")).TurnMayHaveBeenSubmitted);
    }

    [Fact]
    public async Task WrittenStartStillHonorsTheOriginalRpcDeadline()
    {
        using var deadline = new CancellationTokenSource();
        var pending = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = WaitForWrittenTurnStartAsync(pending.Task, CancellationToken.None, deadline.Token);
        deadline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reply.WaitAsync(TimeSpan.FromSeconds(2)));
        using var malformed = JsonDocument.Parse("""{"turn":{}}""");
        Assert.Throws<AppServerTransportException>(() => ReadStartedTurnId(malformed.RootElement, default));
        Assert.Throws<OperationCanceledException>(() =>
            ReadStartedTurnId(malformed.RootElement, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void InvalidUsageCannotResurrectAnEarlierReadingOnDisconnect()
    {
        var session = new TurnSession(null);
        session.MarkTurnWriteStarted();
        Feed(session, "thread/tokenUsage/updated", """{"tokenUsage":{"last":{"inputTokens":9,"outputTokens":3}}}""");
        Feed(session, "thread/tokenUsage/updated",
            """{"tokenUsage":{"last":{"inputTokens":9,"outputTokens":4,"totalTokens":10}}}""");
        Assert.Null(session.ReportedUsage);
        Assert.Null(session.ClassifyTransportFailure(new AppServerTransportException("Disconnected")).Usage);
    }

    [Fact]
    public async Task ExecRetainsReportedUsageEvenWhenTheAnswerIsRejected()
    {
        using var reader = new StringReader("""
            {"type":"turn.started"}
            {"type":"turn.completed","usage":{"input_tokens":120,"output_tokens":4}}
            """);
        AiTokenUsage? usage = null;
        var error = await Assert.ThrowsAsync<LocalAiException>(() =>
            CodexCliAiClient.ReadTurnAsync(reader, CancellationToken.None, onUsage: observed => usage = observed));
        Assert.Equal("empty_response", error.Code);
        Assert.Equal(new AiTokenUsage(120, 4, 124), usage);
    }

    private static void Feed(TurnSession session, string method, string body)
    {
        using var document = JsonDocument.Parse(body);
        session.HandleNotification(method, document.RootElement, body.Length);
    }

    private sealed class RejectingProgress(Exception error) : IProgress<AiStreamingProgress>
    {
        public void Report(AiStreamingProgress value) => throw error;
    }

    private sealed class ObservedProgress : IProgress<AiStreamingProgress>
    {
        internal List<AiStreamingProgress> Updates { get; } = [];
        public void Report(AiStreamingProgress value) => Updates.Add(value);
    }
}
