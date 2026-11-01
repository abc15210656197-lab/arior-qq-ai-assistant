using System.Net;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.OneBotGateway.Tests;

/// <summary>All source pages are synthesized; no network service or real QQ data is used.</summary>
public sealed class HistoryCursorFallbackTests
{
    private const string Account = "10001000";
    private const string Peer = "123456";
    private const long Time = 1787209200;
    private const string Rejected = """{"status":"failed","retcode":200,"data":null}""";

    [Theory]
    [InlineData(ConversationKind.Group)]
    [InlineData(ConversationKind.Private)]
    public async Task RejectedCandidateDoesNotDiscardOriginalPageOrPreventAnotherUsableAnchor(ConversationKind kind)
    {
        var handler = new Handler(Page(kind, ("10", Time), ("2", Time), ("3", Time), ("90", Time + 1)),
            Rejected, Page(kind, ("3", Time), ("1", Time - 1)), Page(kind, ("3", Time), ("1", Time - 1)));
        using var client = Client(handler);
        var page = await client.GetConversationHistoryPageAsync(Descriptor(kind), "10");
        Assert.Equal("3", page.OlderCursor);
        Assert.Equal(new[] { "10", "2", "3", "90" }, page.Messages.Select(item => item.Observation.ExternalId));
        Assert.Equal(new[] { "10", "2", "3" }, handler.Cursors);
        var next = await client.GetConversationHistoryPageAsync(Descriptor(kind), page.OlderCursor);
        Assert.Equal("1", next.OlderCursor);
        Assert.Equal(new[] { "3", "1" }, next.Messages.Select(item => item.Observation.ExternalId));
    }

    [Theory]
    [InlineData(ConversationKind.Group)]
    [InlineData(ConversationKind.Private)]
    public async Task AllRejectedCandidatesRetainTheValidatedPageAndExplicitRepeatedAnchor(ConversationKind kind)
    {
        var handler = new Handler(Page(kind, ("10", Time), ("2", Time), ("3", Time)), Rejected, Rejected);
        using var client = Client(handler);
        var page = await client.GetConversationHistoryPageAsync(Descriptor(kind), "10");
        Assert.Equal("10", page.OlderCursor);
        Assert.Equal(3, page.Messages.Count);
        Assert.Equal(new[] { "10", "2", "3" }, handler.Cursors);
    }

    [Theory]
    [InlineData(ConversationKind.Group)]
    [InlineData(ConversationKind.Private)]
    public async Task MainPageRejectionIsStillReportedWithoutTryingCandidates(ConversationKind kind)
    {
        var handler = new Handler(Rejected);
        using var client = Client(handler);
        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetConversationHistoryPageAsync(Descriptor(kind), "10"));
        Assert.Equal(OneBotGatewayFailure.ApiRejected, error.Failure);
        Assert.Equal(200, error.ApiReturnCode);
        Assert.Equal(SourceReadPhase.InitialPage, error.ReadPhase);
        Assert.Equal(new[] { "10" }, handler.Cursors);
    }

    [Theory]
    [InlineData(ConversationKind.Group)]
    [InlineData(ConversationKind.Private)]
    public async Task InvalidCandidateIsNotSwallowedAndCarriesItsProbePhase(ConversationKind kind)
    {
        var bad = Page(kind, ("2", long.MaxValue));
        var handler = new Handler(Page(kind, ("10", Time), ("2", Time), ("3", Time)), bad,
            Page(kind, ("3", Time), ("1", Time - 1)));
        using var client = Client(handler);
        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetConversationHistoryPageAsync(Descriptor(kind), "10"));
        Assert.Equal(OneBotGatewayFailure.InvalidMessage, error.Failure);
        Assert.Equal(SourceReadPhase.CursorProbe, error.ReadPhase);
        Assert.Equal(SourceValidationField.Time, error.ValidationField);
        Assert.Equal(SourceValidationReason.OutOfRange, error.ValidationReason);
        Assert.Equal(new[] { "10", "2" }, handler.Cursors);
    }

    [Theory]
    [InlineData(ConversationKind.Group)]
    [InlineData(ConversationKind.Private)]
    public async Task CancellationDuringRejectedProbeIsNeverTurnedIntoARepeatPage(ConversationKind kind)
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new Handler(Page(kind, ("10", Time), ("2", Time)), Rejected)
        { OnRead = count => { if (count == 2) cancellation.Cancel(); } };
        using var client = Client(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetConversationHistoryPageAsync(
            Descriptor(kind), "10", cancellationToken: cancellation.Token));
        Assert.Equal(new[] { "10", "2" }, handler.Cursors);
    }

    [Theory]
    [InlineData(ConversationKind.Group, "transport-fail", OneBotGatewayFailure.Transport)]
    [InlineData(ConversationKind.Private, "transport-fail", OneBotGatewayFailure.Transport)]
    [InlineData(ConversationKind.Group, "http-fail", OneBotGatewayFailure.HttpRejected)]
    [InlineData(ConversationKind.Private, "http-fail", OneBotGatewayFailure.HttpRejected)]
    public async Task ProbeTransportAndHttpErrorsStillStopWithoutTryingMoreCandidates(
        ConversationKind kind, string response, OneBotGatewayFailure expected)
    {
        var handler = new Handler(Page(kind, ("10", Time), ("2", Time), ("3", Time)), response,
            Page(kind, ("3", Time), ("1", Time - 1)));
        using var client = Client(handler);
        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetConversationHistoryPageAsync(Descriptor(kind), "10"));
        Assert.Equal(expected, error.Failure);
        Assert.Equal(SourceReadPhase.CursorProbe, error.ReadPhase);
        Assert.Equal(new[] { "10", "2" }, handler.Cursors);
    }

    [Theory]
    [InlineData(ConversationKind.Group)]
    [InlineData(ConversationKind.Private)]
    public async Task DiagnosticPageUsesExactlyTheSavedAnchorWithoutCandidateProbes(ConversationKind kind)
    {
        var handler = new Handler(Page(kind, ("10", Time), ("2", Time), ("3", Time)));
        using var client = Client(handler);
        var messages = await client.GetConversationHistoryDiagnosticPageAsync(Descriptor(kind), "10");
        Assert.Equal(new[] { "10", "2", "3" }, messages.Select(item => item.Observation.ExternalId));
        Assert.Equal(new[] { "10" }, handler.Cursors);
    }

    [Theory]
    [InlineData(ConversationKind.Group)]
    [InlineData(ConversationKind.Private)]
    public async Task NewestPageKeepsSourceTieOrderRatherThanSortingOpaqueShortIdsAndDoesNotProbe(ConversationKind kind)
    {
        var handler = new Handler(Page(kind, ("2", Time), ("10", Time), ("9", Time)));
        using var client = Client(handler);
        var page = await client.GetConversationHistoryPageAsync(Descriptor(kind));
        Assert.Equal("2", page.OlderCursor); // Lexicographic sorting would incorrectly choose "10".
        Assert.Equal(new[] { "2", "10", "9" }, page.Messages.Select(item => item.Observation.ExternalId));
        Assert.Equal(new[] { "0" }, handler.Cursors);
    }

    [Theory]
    [InlineData(ConversationKind.Group)]
    [InlineData(ConversationKind.Private)]
    public async Task SameSecondAnchorCanUseAnAlternativeOnlyAfterOlderPageEvidenceAndRetainsOriginalPage(ConversationKind kind)
    {
        var current = Page(kind, ("10", Time), ("2", Time), ("90", Time + 1));
        var older = Page(kind, ("2", Time), ("3", Time - 1));
        var handler = new Handler(current, older, older);
        using var client = Client(handler);
        var page = await client.GetConversationHistoryPageAsync(Descriptor(kind), "10");
        Assert.Equal("2", page.OlderCursor);
        Assert.Equal(new[] { "10", "2", "90" }, page.Messages.Select(item => item.Observation.ExternalId));
        Assert.DoesNotContain(page.Messages, item => item.Observation.ExternalId == "3");
        // The probe is not a hidden consumed page. The caller's next normal
        // request reads that same page for its ordinary persistence/checkpoint.
        var next = await client.GetConversationHistoryPageAsync(Descriptor(kind), page.OlderCursor);
        Assert.Equal("3", next.OlderCursor);
        Assert.Equal(new[] { "2", "3" }, next.Messages.Select(item => item.Observation.ExternalId));
        Assert.Equal(new[] { "10", "2", "2" }, handler.Cursors);
    }

    [Theory]
    [InlineData(ConversationKind.Group)]
    [InlineData(ConversationKind.Private)]
    public async Task NewMessageAtTheSameSecondDemonstratesCandidateProgressWithoutAssumingIdOrder(ConversationKind kind)
    {
        var handler = new Handler(Page(kind, ("10", Time), ("2", Time)),
            Page(kind, ("2", Time), ("77", Time)));
        using var client = Client(handler);
        var page = await client.GetConversationHistoryPageAsync(Descriptor(kind), "10");
        Assert.Equal("2", page.OlderCursor);
        Assert.Equal(new[] { "10", "2" }, handler.Cursors);
        Assert.Equal(2, page.Messages.Count);
    }

    [Theory]
    [InlineData(ConversationKind.Group)]
    [InlineData(ConversationKind.Private)]
    public async Task MerelyNewerMessagesDoNotCountAsOlderCursorProgress(ConversationKind kind)
    {
        var handler = new Handler(Page(kind, ("10", Time), ("2", Time)),
            Page(kind, ("2", Time), ("77", Time + 1)));
        using var client = Client(handler);
        var page = await client.GetConversationHistoryPageAsync(Descriptor(kind), "10");
        Assert.Equal("10", page.OlderCursor);
        Assert.Equal(new[] { "10", "2" }, handler.Cursors);
    }

    [Fact]
    public async Task TerminalRepeatTriesAtMostThreeAlternativesAndRemainsExplicitlyIncomplete()
    {
        var same = Page(ConversationKind.Group, ("10", Time), ("2", Time), ("3", Time), ("4", Time), ("5", Time));
        var handler = new Handler(same, same, same, same, same);
        using var client = Client(handler);
        var result = await client.ReadGroupHistoryAsync(Peer, "Synthetic group",
            DateTimeOffset.FromUnixTimeSeconds(Time - 10), DateTimeOffset.FromUnixTimeSeconds(Time + 10));
        Assert.False(result.ReachedRequestedStart);
        Assert.False(result.PageLimitReached);
        Assert.Contains("未前进", result.StopReason, StringComparison.Ordinal);
        Assert.Equal(2, result.PagesRead);
        Assert.Equal(5, result.Messages.Count);
        Assert.Equal(new[] { "0", "10", "2", "3", "4" }, handler.Cursors);
        Assert.DoesNotContain("5", handler.Cursors);
    }

    [Theory]
    [InlineData(ConversationKind.Group)]
    [InlineData(ConversationKind.Private)]
    public async Task AnchorOnlyReplyMarksTheSourcesEarliestRecordInsteadOfAnEmptyPage(ConversationKind kind)
    {
        // Fixed NapCat 4.18.38 contract: an anchored read includes the anchor and
        // throws on an empty list, so the oldest record is echoed alone, never [].
        var handler = new Handler(Page(kind, ("10", Time), ("3", Time - 1)), Page(kind, ("3", Time - 1)));
        using var client = Client(handler);
        var page = await client.GetConversationHistoryPageAsync(Descriptor(kind), "10");
        Assert.False(page.SourceEarliestReached);
        Assert.Equal("3", page.OlderCursor);
        var last = await client.GetConversationHistoryPageAsync(Descriptor(kind), page.OlderCursor);
        Assert.True(last.SourceEarliestReached);
        Assert.Equal("3", last.OlderCursor);
        Assert.Equal(new[] { "3" }, last.Messages.Select(item => item.Observation.ExternalId));
        Assert.Equal(new[] { "10", "3" }, handler.Cursors);
    }

    [Theory]
    [InlineData(ConversationKind.Group)]
    [InlineData(ConversationKind.Private)]
    public async Task ProbedAnchorEchoInTheEarliestSecondAlsoMarksTheSourcesEarliestRecord(ConversationKind kind)
    {
        // "10" and "2" share the earliest second; "2"'s own anchored read echoes only "2",
        // so nothing older than this page exists.
        var handler = new Handler(Page(kind, ("10", Time), ("2", Time)), Page(kind, ("2", Time)));
        using var client = Client(handler);
        var page = await client.GetConversationHistoryPageAsync(Descriptor(kind), "10");
        Assert.True(page.SourceEarliestReached);
        Assert.Equal("10", page.OlderCursor);
        Assert.Equal(new[] { "10", "2" }, handler.Cursors);
    }

    [Theory]
    [InlineData(ConversationKind.Group)]
    [InlineData(ConversationKind.Private)]
    public async Task OnlyTheExactRequestedAnchorAloneMarksTheEarliestRecord(ConversationKind kind)
    {
        var handler = new Handler(Page(kind, ("5", Time)), Page(kind, ("7", Time - 1)),
            Page(kind, ("7", Time - 1), ("6", Time - 2)));
        using var client = Client(handler);
        // A single newest-page message, a single different message and a page
        // with older records are ordinary pages, not the source boundary.
        var newest = await client.GetConversationHistoryPageAsync(Descriptor(kind));
        var other = await client.GetConversationHistoryPageAsync(Descriptor(kind), "5");
        var older = await client.GetConversationHistoryPageAsync(Descriptor(kind), "7");
        Assert.False(newest.SourceEarliestReached);
        Assert.False(other.SourceEarliestReached);
        Assert.False(older.SourceEarliestReached);
        Assert.Equal(new[] { "0", "5", "7" }, handler.Cursors);
    }

    [Theory]
    [InlineData(ConversationKind.Group)]
    [InlineData(ConversationKind.Private)]
    public async Task CandidateRepliesRetainTheSameAccountAndConversationChecks(ConversationKind kind)
    {
        var invalid = kind == ConversationKind.Group
            ? Page(kind, ("3", Time - 1)).Replace("\"group_id\":\"123456\"", "\"group_id\":\"999999\"", StringComparison.Ordinal)
            : Page(kind, ("3", Time - 1)).Replace("\"self_id\":\"10001000\"", "\"self_id\":\"999999\"", StringComparison.Ordinal);
        var handler = new Handler(Page(kind, ("10", Time), ("2", Time)), invalid);
        using var client = Client(handler);
        await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetConversationHistoryPageAsync(Descriptor(kind), "10"));
        Assert.Equal(new[] { "10", "2" }, handler.Cursors);
    }

    private static ConversationDescriptor Descriptor(ConversationKind kind) =>
        new(new ConversationRef(Account, kind, Peer), "Synthetic conversation");
    private static LoopbackOneBotClient Client(Handler handler) => new(LoopbackOneBotClientTests.Options(), handler);
    private static string Page(ConversationKind kind, params (string Id, long Timestamp)[] messages) =>
        JsonSerializer.Serialize(new
        {
            messages = messages.Select(message => new
            {
                post_type = "message", message_type = kind == ConversationKind.Group ? "group" : "private",
                group_id = kind == ConversationKind.Group ? Peer : "0", self_id = Account, user_id = Peer,
                message_id = message.Id, message_seq = "opaque-seq-must-not-be-used", real_seq = "123456789",
                time = message.Timestamp, sender = new { user_id = Peer, nickname = "Synthetic sender" },
                message = new[] { new { type = "text", data = new { text = "Synthetic source" } } }
            }).ToArray()
        });

    private sealed class Handler(params string[] responses) : HttpMessageHandler
    {
        private readonly Queue<string> _responses = new(responses);
        internal List<string> Cursors { get; } = [];
        internal Action<int>? OnRead { get; init; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Contains(request.RequestUri!.AbsolutePath, new[] { "/get_group_msg_history", "/get_friend_msg_history" });
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Cursors.Add(body.RootElement.GetProperty("message_seq").GetString()!);
            Assert.True(body.RootElement.GetProperty("reverse_order").GetBoolean());
            Assert.Equal(50, body.RootElement.GetProperty("count").GetInt32());
            OnRead?.Invoke(Cursors.Count);
            var response = _responses.Dequeue();
            if (response == "transport-fail") throw new HttpRequestException("Synthetic transport failure");
            if (response == "http-fail") return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response == Rejected ? response : "{\"status\":\"ok\",\"retcode\":0,\"data\":" + response + "}",
                    Encoding.UTF8, "application/json")
            };
        }
    }
}
