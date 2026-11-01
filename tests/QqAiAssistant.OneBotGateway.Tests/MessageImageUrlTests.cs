using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.OneBotGateway.Tests;

public sealed class MessageImageUrlTests
{
    private const string NativeId = "-48132";
    private static readonly DateTimeOffset Observed = DateTimeOffset.Parse("2026-10-28T00:00:00Z");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactRetainedGroupOrPrivateImageUsesOnlyTheBoundedGetMessageRoute(bool isPrivate)
    {
        var retained = Payload(isPrivate, "D:/private-synthetic-cache/image.jpg");
        var fresh = Payload(isPrivate, "https://multimedia.nt.qq.com.cn/synthetic-image");
        var expected = Normalize(retained, isPrivate);
        using var handler = new Handler(fresh);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var url = await client.GetMessageImageUrlAsync(expected, NativeId, 1);
        Assert.Equal("https://multimedia.nt.qq.com.cn/synthetic-image", url.AbsoluteUri);
        Assert.Equal("/get_msg", Assert.Single(handler.Paths));
        using var request = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.Equal(NativeId, request.RootElement.GetProperty("message_id").GetString());
        Assert.Single(request.RootElement.EnumerateObject());
        Assert.DoesNotContain("private-synthetic", handler.Bodies[0], StringComparison.Ordinal);
        Assert.Equal("D:/private-synthetic-cache/image.jpg", expected.Elements[1].Attributes["url"]);
    }

    [Theory]
    [InlineData("native")]
    [InlineData("account")]
    [InlineData("conversation")]
    [InlineData("sender")]
    [InlineData("time")]
    [InlineData("kind")]
    [InlineData("position")]
    [InlineData("file")]
    [InlineData("text")]
    [InlineData("count")]
    [InlineData("type")]
    public async Task ChangedMessageCannotRefreshTheRetainedImage(string change)
    {
        var expected = Normalize(Payload(), false);
        var fresh = Payload();
        switch (change)
        {
            case "native": fresh["message_id"] = "-48133"; break;
            case "account": fresh["self_id"] = "10002"; break;
            case "conversation": fresh["group_id"] = "20003"; break;
            case "sender": fresh["user_id"] = "30004"; fresh["sender"]!["user_id"] = "30004"; break;
            case "time": fresh["time"] = 1787209201; break;
            case "kind": fresh["message"]![1] = JsonNode.Parse("""{"type":"text","data":{"text":"synthetic replacement"}}"""); break;
            case "position":
                var second = fresh["message"]![1]!.DeepClone();
                fresh["message"]![1] = fresh["message"]![0]!.DeepClone(); fresh["message"]![0] = second; break;
            case "file": fresh["message"]![1]!["data"]!["file"] = "fedcba9876543210fedcba9876543210.jpg"; break;
            case "text": fresh["message"]![0]!["data"]!["text"] = "changed synthetic source"; break;
            case "count": fresh["message"]!.AsArray().Add(JsonNode.Parse("""{"type":"text","data":{"text":"extra"}}""")); break;
            case "type": fresh["message_type"] = "private"; break;
        }
        using var handler = new Handler(fresh);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var failure = await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetMessageImageUrlAsync(expected, NativeId, 1));
        Assert.Equal(OneBotGatewayFailure.IdentityMismatch, failure.Failure);
        Assert.DoesNotContain("synthetic source", failure.Message, StringComparison.Ordinal);
        Assert.Single(handler.Paths);
    }

    [Theory]
    [InlineData("peer")]
    [InlineData("target")]
    [InlineData("account")]
    public async Task PrivateIdentityChangesAreRejected(string change)
    {
        var expected = Normalize(Payload(isPrivate: true), true);
        var fresh = Payload(isPrivate: true);
        if (change == "account") fresh["self_id"] = "10002";
        else if (change == "target") fresh["target_id"] = "30004";
        else { fresh["user_id"] = "30004"; fresh["sender"]!["user_id"] = "30004"; }
        using var handler = new Handler(fresh);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var failure = await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetMessageImageUrlAsync(expected, NativeId, 1));
        Assert.Equal(OneBotGatewayFailure.IdentityMismatch, failure.Failure);
    }

    [Fact]
    public async Task AVerifiedConversationStillBindsTheMessageWhenOptionalSelfIdIsAbsent()
    {
        var fresh = Payload(); fresh.Remove("self_id");
        using var handler = new Handler(fresh);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var url = await client.GetMessageImageUrlAsync(Normalize(Payload(), false), NativeId, 1);
        Assert.Equal("https", url.Scheme);
    }

    [Fact]
    public async Task SelfSentPrivateImageRemainsBoundToItsPeerAndVerifiedAccount()
    {
        var retained = Payload(isPrivate: true); retained["user_id"] = "10001"; retained["sender"]!["user_id"] = "10001";
        var fresh = retained.DeepClone().AsObject(); fresh["message"]![1]!["data"]!["url"] = "https://multimedia.nt.qq.com.cn/synthetic-image";
        using var handler = new Handler(fresh);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        Assert.Equal("multimedia.nt.qq.com.cn", (await client.GetMessageImageUrlAsync(Normalize(retained, true), NativeId, 1)).Host);
    }

    [Theory]
    [InlineData("file:///D:/private-synthetic-cache/image.jpg")]
    [InlineData("data:image/png;base64,AAAA")]
    [InlineData("https://user:secret@gchat.qpic.cn/image")]
    public async Task AReturnedNonWebCapabilityIsNeverReadOrReturned(string url)
    {
        using var handler = new Handler(Payload(url: url));
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var failure = await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.GetMessageImageUrlAsync(Normalize(Payload(), false), NativeId, 1));
        Assert.Equal(OneBotGatewayFailure.InvalidShape, failure.Failure);
        Assert.DoesNotContain(url, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnrelatedNativeReferenceOrNonImagePositionIsRejectedBeforeAnyRequest()
    {
        using var handler = new Handler(Payload());
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var expected = Normalize(Payload(), false);
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetMessageImageUrlAsync(expected, "-48133", 1));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetMessageImageUrlAsync(expected, NativeId, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetMessageImageUrlAsync(expected, NativeId, 9));
        Assert.Empty(handler.Paths);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-0")]
    [InlineData("0048132")]
    [InlineData("synthetic-opaque")]
    [InlineData("9223372036854775808")]
    public async Task EvenAMatchingHashCannotAuthorizeANoncanonicalSignedDecimalNativeId(string native)
    {
        var original = Normalize(Payload(), false);
        var expected = new CanonicalMessage(MessageIdentity.CreateStableNative(original.GroupId, "napcat:" + native),
            original.GroupId, original.GroupDisplayName, original.SenderId, original.SenderDisplayName,
            original.ServerTimestampUtc, original.FirstObservedAtUtc, original.LastObservedAtUtc, original.Elements, original.Conversation);
        using var handler = new Handler(Payload());
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetMessageImageUrlAsync(expected, native, 1));
        Assert.Empty(handler.Paths);
    }

    [Fact]
    public async Task ALeadingPlusNativeReferenceIsRejectedBeforeAnyRequest()
    {
        using var handler = new Handler(Payload());
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetMessageImageUrlAsync(Normalize(Payload(), false), "+48132", 1));
        Assert.Empty(handler.Paths);
    }

    [Fact]
    public async Task CallerCancellationStopsBeforeAndAfterTheMetadataRequest()
    {
        var expected = Normalize(Payload(), false);
        using var before = new CancellationTokenSource(); before.Cancel();
        using var handler = new Handler(Payload());
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetMessageImageUrlAsync(expected, NativeId, 1, before.Token));
        Assert.Empty(handler.Paths);
        using var during = new CancellationTokenSource();
        handler.BeforeReply = during.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetMessageImageUrlAsync(expected, NativeId, 1, during.Token));
        Assert.Single(handler.Paths);
    }

    private static JsonObject Payload(bool isPrivate = false, string url = "https://gchat.qpic.cn/synthetic-image")
    {
        var data = JsonNode.Parse("""
            {"message_type":"group","self_id":"10001","group_id":"20002","user_id":"30003",
             "message_id":"-48132","time":1787209200,"sender":{"user_id":"30003","nickname":"synthetic sender"},
             "message":[{"type":"text","data":{"text":"synthetic source"}},
                        {"type":"image","data":{"file":"0123456789abcdef0123456789abcdef.jpg","url":"https://gchat.qpic.cn/synthetic-image"}}]}
            """)!.AsObject();
        data["message"]![1]!["data"]!["url"] = url;
        if (isPrivate) { data["message_type"] = "private"; data.Remove("group_id"); data["target_id"] = "30003"; }
        return data;
    }

    private static CanonicalMessage Normalize(JsonObject data, bool isPrivate)
    {
        using var doc = JsonDocument.Parse(data.ToJsonString());
        var identity = new ConversationRef("10001", isPrivate ? ConversationKind.Private : ConversationKind.Group, isPrivate ? "30003" : "20002");
        return isPrivate
            ? OneBotMessageNormalizer.NormalizePrivateMessage(doc.RootElement, new(identity, "synthetic conversation"), Observed,
                MessageSourceType.NapCatBackfill, "synthetic_image_test").Message
            : OneBotMessageNormalizer.NormalizeGroupMessage(doc.RootElement, "synthetic conversation", Observed,
                MessageSourceType.NapCatBackfill, "synthetic_image_test", identity).Message;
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
