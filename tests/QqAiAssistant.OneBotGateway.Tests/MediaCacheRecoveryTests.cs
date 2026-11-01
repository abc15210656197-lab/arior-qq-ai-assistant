using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.OneBotGateway.Tests;

public sealed class MediaCacheRecoveryTests
{
    private const string Native = "48132";
    private const long Sent = 1787209200;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task MissingShortIdIsRebuiltOnlyFromTheExactSamePeerMessage(bool privateChat, bool image)
    {
        var expected = Normalize(Payload(privateChat, image), privateChat);
        using var handler = new RecoveryHandler(privateChat, image);
        handler.Pages.Enqueue([Payload(privateChat, image, "48133", Sent + 60)]);
        handler.Pages.Enqueue([Payload(privateChat, image)]);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);

        if (image)
            Assert.Equal("multimedia.nt.qq.com.cn", (await client.GetMessageImageUrlAsync(expected, Native, 0)).Host);
        else
            Assert.Equal("synthetic-file-uuid", (await client.GetMessageFileReferenceAsync(expected, Native, 0)).FileId);

        Assert.Equal(2, handler.HistoryRequests);
        Assert.Equal(3, handler.MessageRequests);
        Assert.Equal(new[] { "0", "48133" }, handler.Cursors);
        Assert.All(handler.Peers, peer => Assert.Equal(privateChat ? "30003" : "20002", peer));
        Assert.All(handler.Counts, count => Assert.Equal(100, count));
    }

    [Fact]
    public async Task ARejectedCursorStillTriesAnotherVerifiedCandidateFromTheSameSecond()
    {
        using var handler = new RecoveryHandler(false, false) { RejectedCursor = "48133" };
        handler.Pages.Enqueue([Payload(native: "48133", sent: Sent + 60), Payload(native: "48134", sent: Sent + 60)]);
        handler.Pages.Enqueue([Payload()]);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        Assert.Equal("synthetic-file-uuid", (await client.GetMessageFileReferenceAsync(Normalize(Payload(), false), Native, 0)).FileId);
        Assert.Equal(new[] { "0", "48133", "48134" }, handler.Cursors);
        Assert.Equal(3, handler.HistoryRequests);
    }

    [Fact]
    public async Task AnotherLoggedInAccountCannotStartRecovery()
    {
        using var handler = new RecoveryHandler(false, false) { LoginId = "10002" };
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var failure = await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.GetMessageFileReferenceAsync(Normalize(Payload(), false), Native, 0));
        Assert.Equal(OneBotGatewayFailure.IdentityMismatch, failure.Failure);
        Assert.Equal(0, handler.HistoryRequests);
    }

    [Theory]
    [InlineData("sender")]
    [InlineData("file")]
    [InlineData("time")]
    [InlineData("peer")]
    public async Task AMatchingShortIdNeverAuthorizesChangedContentOrAnotherPeer(string change)
    {
        var incoming = Payload();
        switch (change)
        {
            case "sender": incoming["user_id"] = "30004"; incoming["sender"]!["user_id"] = "30004"; break;
            case "file": incoming["message"]![0]!["data"]!["file_id"] = "changed-file-uuid"; break;
            case "time": incoming["time"] = Sent + 1; break;
            case "peer": incoming["group_id"] = "20004"; break;
        }
        using var handler = new RecoveryHandler(false, false);
        handler.Pages.Enqueue([incoming]);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var failure = await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.GetMessageFileReferenceAsync(Normalize(Payload(), false), Native, 0));
        Assert.Equal(OneBotGatewayFailure.IdentityMismatch, failure.Failure);
        Assert.Equal(2, handler.MessageRequests); // Initial plus the serialized cache recheck, no download refresh.
    }

    [Fact]
    public async Task RecoveryStopsWhenItPassesTheRetainedTimeWithoutFindingTheMessage()
    {
        using var handler = new RecoveryHandler(false, false);
        handler.Pages.Enqueue([Payload(native: "48133", sent: Sent - 1)]);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var failure = await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.GetMessageFileReferenceAsync(Normalize(Payload(), false), Native, 0));
        Assert.Equal(OneBotGatewayFailure.ApiRejected, failure.Failure);
        Assert.Equal(1, handler.HistoryRequests);
    }

    [Fact]
    public async Task RepeatedCursorStopsRatherThanTraversingIndefinitely()
    {
        using var handler = new RecoveryHandler(false, false);
        handler.Pages.Enqueue([Payload(native: "48133", sent: Sent + 60)]);
        handler.Pages.Enqueue([Payload(native: "48133", sent: Sent + 60)]);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.GetMessageFileReferenceAsync(Normalize(Payload(), false), Native, 0));
        Assert.Equal(2, handler.HistoryRequests);
    }

    [Fact]
    public async Task RecoveryHasAStrictPageCeilingAndPropagatesCallerCancellation()
    {
        using var handler = new RecoveryHandler(false, false);
        for (var index = 0; index < LoopbackOneBotClient.MaximumMediaRecoveryPages + 1; index++)
            handler.Pages.Enqueue([Payload(native: (50000 + index).ToString(), sent: Sent + 1000 - index)]);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.GetMessageFileReferenceAsync(Normalize(Payload(), false), Native, 0));
        Assert.Equal(LoopbackOneBotClient.MaximumMediaRecoveryPages, handler.HistoryRequests);

        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.GetMessageFileReferenceAsync(Normalize(Payload(), false), Native, 0, cancelled.Token));
        Assert.Equal(LoopbackOneBotClient.MaximumMediaRecoveryPages, handler.HistoryRequests);
    }

    private static JsonObject Payload(bool privateChat = false, bool image = false, string native = Native, long sent = Sent)
    {
        var message = new JsonObject
        {
            ["message_type"] = privateChat ? "private" : "group", ["self_id"] = "10001", ["user_id"] = "30003",
            ["message_id"] = native, ["time"] = sent,
            ["sender"] = new JsonObject { ["user_id"] = "30003", ["nickname"] = "synthetic sender" },
            ["message"] = new JsonArray(new JsonObject
            {
                ["type"] = image ? "image" : "file",
                ["data"] = image
                    ? new JsonObject { ["file"] = "0123456789abcdef0123456789abcdef.jpg", ["url"] = "https://multimedia.nt.qq.com.cn/synthetic-image" }
                    : new JsonObject { ["file"] = "synthetic.pdf", ["file_id"] = "synthetic-file-uuid", ["file_size"] = "1234", ["url"] = "https://gzc-download.ftn.qq.com/synthetic-file" }
            })
        };
        if (privateChat) message["target_id"] = "30003"; else message["group_id"] = "20002";
        return message;
    }

    private static CanonicalMessage Normalize(JsonObject payload, bool privateChat)
    {
        using var json = JsonDocument.Parse(payload.ToJsonString());
        var conversation = new ConversationRef("10001", privateChat ? ConversationKind.Private : ConversationKind.Group,
            privateChat ? "30003" : "20002");
        return privateChat
            ? OneBotMessageNormalizer.NormalizePrivateMessage(json.RootElement, new(conversation, "synthetic"),
                DateTimeOffset.UtcNow, MessageSourceType.NapCatBackfill, "synthetic_recovery").Message
            : OneBotMessageNormalizer.NormalizeGroupMessage(json.RootElement, "synthetic", DateTimeOffset.UtcNow,
                MessageSourceType.NapCatBackfill, "synthetic_recovery", conversation).Message;
    }

    private sealed class RecoveryHandler(bool privateChat, bool image) : HttpMessageHandler
    {
        internal string LoginId { get; init; } = "10001";
        internal string? RejectedCursor { get; init; }
        internal Queue<JsonObject[]> Pages { get; } = new();
        internal List<string> Cursors { get; } = [];
        internal List<string> Peers { get; } = [];
        internal List<int> Counts { get; } = [];
        internal int MessageRequests;
        internal int HistoryRequests;
        private bool _found;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            object? data;
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/get_msg":
                    MessageRequests++;
                    if (!_found) return Reply("{\"status\":\"failed\",\"retcode\":200,\"data\":null}");
                    data = Payload(privateChat, image); break;
                case "/get_login_info": data = new { user_id = LoginId, nickname = "synthetic account" }; break;
                case "/get_group_msg_history":
                case "/get_friend_msg_history":
                    HistoryRequests++;
                    Cursors.Add(body.RootElement.GetProperty("message_seq").GetString()!);
                    Peers.Add(body.RootElement.GetProperty(privateChat ? "user_id" : "group_id").GetString()!);
                    Counts.Add(body.RootElement.GetProperty("count").GetInt32());
                    if (Cursors[^1] == RejectedCursor) return Reply("{\"status\":\"failed\",\"retcode\":200,\"data\":null}");
                    var page = Pages.Dequeue();
                    _found = page.Any(item => item["message_id"]!.GetValue<string>() == Native);
                    data = new { messages = page }; break;
                default: throw new InvalidOperationException("Unexpected synthetic recovery route.");
            }
            return Reply(JsonSerializer.Serialize(new { status = "ok", retcode = 0, data }));
        }
        private static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK)
        { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
