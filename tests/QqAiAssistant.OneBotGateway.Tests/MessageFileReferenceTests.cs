using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.OneBotGateway.Tests;

public sealed class MessageFileReferenceTests
{
    private const string NativeId = "-48132";
    private const string FileId = "synthetic-stable-file-uuid";
    private static readonly DateTimeOffset Observed = DateTimeOffset.Parse("2026-10-28T00:00:00Z");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactGroupOrPrivateFileRefreshesOnlyItsBoundedGetMessageReference(bool isPrivate)
    {
        var retained = Payload(isPrivate, "D:/private-synthetic-cache/file.pdf");
        var fresh = Payload(isPrivate, "https://gzc-download.ftn.qq.com/synthetic-file");
        var expected = Normalize(retained, isPrivate);
        using var handler = new Handler(fresh);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);

        var reference = await client.GetMessageFileReferenceAsync(expected, NativeId, 1);

        Assert.Equal(FileId, reference.FileId);
        Assert.Equal("https://gzc-download.ftn.qq.com/synthetic-file", reference.Url!.AbsoluteUri);
        Assert.Equal("/get_msg", Assert.Single(handler.Paths));
        using var request = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.Equal(NativeId, request.RootElement.GetProperty("message_id").GetString());
        Assert.Single(request.RootElement.EnumerateObject());
        Assert.DoesNotContain("private-synthetic", handler.Bodies[0], StringComparison.Ordinal);
        Assert.Equal("D:/private-synthetic-cache/file.pdf", expected.Elements[1].Attributes["url"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("D:/private-synthetic-cache/file.pdf")]
    [InlineData("file:///D:/private-synthetic-cache/file.pdf")]
    [InlineData("data:application/pdf;base64,AAAA")]
    [InlineData("https://user:secret@gzc-download.ftn.qq.com/file")]
    [InlineData("https://gzc-download.ftn.qq.com/file#private-fragment")]
    public async Task MissingOrUnsafeUrlReturnsOnlyTheVerifiedFileReference(string? url)
    {
        using var handler = new Handler(Payload(url: url));
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);

        var reference = await client.GetMessageFileReferenceAsync(Normalize(Payload(), false), NativeId, 1);

        Assert.Equal(FileId, reference.FileId);
        Assert.Null(reference.Url);
        Assert.Single(handler.Paths);
    }

    [Theory]
    [InlineData("native")]
    [InlineData("account")]
    [InlineData("conversation")]
    [InlineData("sender")]
    [InlineData("time")]
    [InlineData("kind")]
    [InlineData("position")]
    [InlineData("file_id")]
    [InlineData("filename")]
    [InlineData("size")]
    [InlineData("busid")]
    [InlineData("text")]
    [InlineData("count")]
    [InlineData("type")]
    public async Task AnyRetainedMessageOrNonvolatileFileChangeFailsClosed(string change)
    {
        var expected = Normalize(Payload(), false); var fresh = Payload();
        switch (change)
        {
            case "native": fresh["message_id"] = "-48133"; break;
            case "account": fresh["self_id"] = "10002"; break;
            case "conversation": fresh["group_id"] = "20003"; break;
            case "sender": fresh["user_id"] = "30004"; fresh["sender"]!["user_id"] = "30004"; break;
            case "time": fresh["time"] = 1787209201; break;
            case "kind": fresh["message"]![1] = JsonNode.Parse("""{"type":"text","data":{"text":"synthetic replacement"}}"""); break;
            case "position":
                var selected = fresh["message"]![1]!.DeepClone();
                fresh["message"]![1] = fresh["message"]![0]!.DeepClone(); fresh["message"]![0] = selected; break;
            case "file_id": fresh["message"]![1]!["data"]!["file_id"] = "different-synthetic-uuid"; break;
            case "filename": fresh["message"]![1]!["data"]!["file"] = "different-synthetic.pdf"; break;
            case "size": fresh["message"]![1]!["data"]!["file_size"] = "1235"; break;
            case "busid": fresh["message"]![1]!["data"]!["busid"] = "103"; break;
            case "text": fresh["message"]![0]!["data"]!["text"] = "changed synthetic source"; break;
            case "count": fresh["message"]!.AsArray().Add(JsonNode.Parse("""{"type":"text","data":{"text":"extra"}}""")); break;
            case "type": fresh["message_type"] = "private"; break;
        }
        using var handler = new Handler(fresh);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);

        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetMessageFileReferenceAsync(expected, NativeId, 1));

        Assert.Equal(OneBotGatewayFailure.IdentityMismatch, error.Failure);
        Assert.DoesNotContain("synthetic source", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(FileId, error.Message, StringComparison.Ordinal);
        Assert.Single(handler.Paths);
    }

    [Theory]
    [InlineData("peer")]
    [InlineData("target")]
    [InlineData("account")]
    public async Task PrivateReferenceCannotMoveToAnotherPeerOrAccount(string change)
    {
        var expected = Normalize(Payload(isPrivate: true), true); var fresh = Payload(isPrivate: true);
        if (change == "account") fresh["self_id"] = "10002";
        else if (change == "target") fresh["target_id"] = "30004";
        else { fresh["user_id"] = "30004"; fresh["sender"]!["user_id"] = "30004"; }
        using var handler = new Handler(fresh);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);

        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetMessageFileReferenceAsync(expected, NativeId, 1));

        Assert.Equal(OneBotGatewayFailure.IdentityMismatch, error.Failure);
    }

    [Fact]
    public async Task OptionalSelfIdMayBeAbsentButSelfSentPrivateFileStillBindsItsPeer()
    {
        var retained = Payload(isPrivate: true); retained["user_id"] = "10001"; retained["sender"]!["user_id"] = "10001";
        var fresh = retained.DeepClone().AsObject(); fresh.Remove("self_id");
        using var handler = new Handler(fresh);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);

        Assert.Equal(FileId, (await client.GetMessageFileReferenceAsync(Normalize(retained, true), NativeId, 1)).FileId);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-0")]
    [InlineData("0048132")]
    [InlineData("synthetic-opaque")]
    [InlineData("9223372036854775808")]
    public async Task MatchingHashCannotAuthorizeNoncanonicalNativeMessageId(string native)
    {
        var original = Normalize(Payload(), false);
        var expected = new CanonicalMessage(MessageIdentity.CreateStableNative(original.GroupId, "napcat:" + native),
            original.GroupId, original.GroupDisplayName, original.SenderId, original.SenderDisplayName,
            original.ServerTimestampUtc, original.FirstObservedAtUtc, original.LastObservedAtUtc, original.Elements, original.Conversation);
        using var handler = new Handler(Payload());
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);

        await Assert.ThrowsAsync<ArgumentException>(() => client.GetMessageFileReferenceAsync(expected, native, 1));
        Assert.Empty(handler.Paths);
    }

    [Fact]
    public async Task WrongNativeReferenceOrNonFilePositionIsRejectedBeforeRequest()
    {
        using var handler = new Handler(Payload());
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var expected = Normalize(Payload(), false);

        await Assert.ThrowsAsync<ArgumentException>(() => client.GetMessageFileReferenceAsync(expected, "-48133", 1));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetMessageFileReferenceAsync(expected, NativeId, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetMessageFileReferenceAsync(expected, NativeId, 9));
        Assert.Empty(handler.Paths);
    }

    [Fact]
    public async Task CancellationPropagatesBeforeAndAfterMetadataRequest()
    {
        var expected = Normalize(Payload(), false);
        using var handler = new Handler(Payload());
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        using var before = new CancellationTokenSource(); before.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetMessageFileReferenceAsync(expected, NativeId, 1, before.Token));
        Assert.Empty(handler.Paths);
        using var during = new CancellationTokenSource(); handler.BeforeReply = during.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetMessageFileReferenceAsync(expected, NativeId, 1, during.Token));
        Assert.Single(handler.Paths);
    }

    private static JsonObject Payload(bool isPrivate = false, string? url = "https://gzc-download.ftn.qq.com/synthetic-file")
    {
        var data = JsonNode.Parse("""
            {"message_type":"group","self_id":"10001","group_id":"20002","user_id":"30003",
             "message_id":"-48132","time":1787209200,"sender":{"user_id":"30003","nickname":"synthetic sender"},
             "message":[{"type":"text","data":{"text":"synthetic source"}},
                        {"type":"file","data":{"file":"synthetic.pdf","file_id":"synthetic-stable-file-uuid","file_size":"1234","busid":"102"}}]}
            """)!.AsObject();
        if (url is not null) data["message"]![1]!["data"]!["url"] = url;
        if (isPrivate) { data["message_type"] = "private"; data.Remove("group_id"); data["target_id"] = "30003"; }
        return data;
    }

    private static CanonicalMessage Normalize(JsonObject data, bool isPrivate)
    {
        using var doc = JsonDocument.Parse(data.ToJsonString());
        var identity = new ConversationRef("10001", isPrivate ? ConversationKind.Private : ConversationKind.Group,
            isPrivate ? "30003" : "20002");
        return isPrivate
            ? OneBotMessageNormalizer.NormalizePrivateMessage(doc.RootElement, new(identity, "synthetic conversation"), Observed,
                MessageSourceType.NapCatBackfill, "synthetic_file_test").Message
            : OneBotMessageNormalizer.NormalizeGroupMessage(doc.RootElement, "synthetic conversation", Observed,
                MessageSourceType.NapCatBackfill, "synthetic_file_test", identity).Message;
    }

    private sealed class Handler(JsonObject response) : HttpMessageHandler
    {
        internal List<string> Paths { get; } = [];
        internal List<string> Bodies { get; } = [];
        internal Action? BeforeReply;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            Bodies.Add(await request.Content!.ReadAsStringAsync(token));
            BeforeReply?.Invoke();
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"status\":\"ok\",\"retcode\":0,\"data\":" + response.ToJsonString() + "}", Encoding.UTF8, "application/json") };
        }
    }
}
