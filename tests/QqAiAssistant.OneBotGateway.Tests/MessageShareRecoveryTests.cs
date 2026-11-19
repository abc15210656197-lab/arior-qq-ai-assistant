using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.OneBotGateway.Tests;

public sealed class MessageShareRecoveryTests
{
    private const string NativeId = "-48132";
    private const string Url = "https://mp.weixin.qq.com/s/synthetic-notice#rd";
    private static readonly DateTimeOffset Observed = DateTimeOffset.Parse("2026-11-01T00:00:00Z");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyARecoveredCardInTheExactMessageYieldsItsUrl(bool snowLuma)
    {
        var expected = Normalize(Payload(false, snowLuma), snowLuma);
        var fresh = Payload(true, snowLuma);
        fresh.Remove("self_id"); // The verified local login binds this common get_msg response.
        using var handler = new Handler(fresh);
        using var client = new LoopbackOneBotClient(Options(snowLuma), handler);

        var urls = await client.RecoverMessageShareUrlsAsync(expected, snowLuma ? "sl:" + NativeId + ":42" : NativeId);

        Assert.Equal(Url, Assert.Single(urls));
        Assert.Equal(new[] { "/get_login_info", "/get_msg" }, handler.Paths);
        Assert.Equal(MessageElementKind.Unknown, expected.Elements[1].Kind);
        Assert.DoesNotContain("url", expected.Elements[1].Attributes.Keys);
    }

    [Theory]
    [InlineData("login")]
    [InlineData("account")]
    [InlineData("group")]
    [InlineData("sender")]
    [InlineData("time")]
    [InlineData("other text")]
    [InlineData("not a card")]
    public async Task AChangedSourceCannotSupplyALink(string change)
    {
        var expected = Normalize(Payload(false), false);
        var fresh = Payload(true);
        switch (change)
        {
            case "account": fresh["self_id"] = "10007"; break;
            case "group": fresh["group_id"] = "20007"; break;
            case "sender": fresh["user_id"] = "30007"; break;
            case "time": fresh["time"] = 1787209201; break;
            case "other text": fresh["message"]![0]!["data"]!["text"] = "changed"; break;
            case "not a card":
                fresh["message"]![1] = JsonNode.Parse("""
                    {"type":"share","data":{"title":"replacement","url":"https://example.org/article"}}
                    """);
                break;
        }
        using var handler = new Handler(fresh) { Account = change == "login" ? "10007" : "10001" };
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var failure = await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.RecoverMessageShareUrlsAsync(expected, NativeId));
        Assert.Equal(OneBotGatewayFailure.IdentityMismatch, failure.Failure);
        Assert.Equal(change == "login" ? 1 : 2, handler.Paths.Count);
    }

    [Fact]
    public async Task RejectedSnowLumaSequenceCannotPromoteASameSecondShareCard()
    {
        var expected = Normalize(Payload(false, snowLuma: true), true);
        var fresh = Payload(true, snowLuma: true);
        fresh["message_seq"] = "43";
        using var handler = new Handler(fresh);
        using var client = new LoopbackOneBotClient(Options(snowLuma: true), handler);
        var failure = await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.RecoverMessageShareUrlsAsync(expected, "sl:" + NativeId + ":42"));
        Assert.Equal(OneBotGatewayFailure.IdentityMismatch, failure.Failure);
    }

    [Fact]
    public async Task AnUnrecognizedCardRemainsUnavailable()
    {
        var retained = Normalize(Payload(false), false);
        using var handler = new Handler(Payload(false));
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        Assert.Empty(await client.RecoverMessageShareUrlsAsync(retained, NativeId));
    }

    private static LoopbackOneBotOptions Options(bool snowLuma) => snowLuma
        ? new(new Uri("http://127.0.0.1:3000/"), new Uri("ws://127.0.0.1:3001/"),
            "synthetic-token", dialect: OneBotSourceDialect.SnowLuma)
        : LoopbackOneBotClientTests.Options();

    private static CanonicalMessage Normalize(JsonObject data, bool snowLuma)
    {
        using var document = JsonDocument.Parse(data.ToJsonString());
        return OneBotMessageNormalizer.NormalizeGroupMessage(document.RootElement, "synthetic group", Observed,
            snowLuma ? MessageSourceType.SnowLumaBackfill : MessageSourceType.NapCatBackfill, "share_card_test",
            new ConversationRef("10001", ConversationKind.Group, "20002")).Message;
    }

    private static JsonObject Payload(bool hasShare, bool snowLuma = false)
    {
        var data = JsonNode.Parse("""
            {"message_type":"group","self_id":"10001","group_id":"20002","user_id":"30003",
             "message_id":"-48132","time":1787209200,"sender":{"user_id":"30003","nickname":"synthetic sender"},
             "message":[{"type":"text","data":{"text":"same text"}},{"type":"json","data":{"data":"opaque card"}}]}
            """)!.AsObject();
        if (snowLuma) data["message_seq"] = "42";
        if (hasShare)
            data["message"]![1]!["data"]!["data"] = JsonSerializer.Serialize(new
            {
                app = "com.tencent.structmsg",
                meta = new { news = new { title = "synthetic article", jumpUrl = Url } }
            });
        return data;
    }

    private sealed class Handler(JsonObject message) : HttpMessageHandler
    {
        internal List<string> Paths { get; } = [];
        internal string Account { get; init; } = "10001";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            var data = path switch
            {
                "/get_login_info" => new JsonObject { ["user_id"] = Account },
                "/get_msg" => message,
                _ => throw new InvalidOperationException("Unexpected route.")
            };
            var response = "{\"status\":\"ok\",\"retcode\":0,\"data\":" + data.ToJsonString() + "}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json")
            });
        }
    }
}
