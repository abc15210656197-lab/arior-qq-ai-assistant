using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.OneBotGateway.Tests;

public sealed class GroupMemberCardTests
{
    private const string AccountId = "10001";
    private const string GroupId = "20002";
    private const string TargetId = "30003";
    private const string Card = "11111111 合成群名片";

    [Fact]
    public async Task ReadsOnlyTheRequestedStructuredGroupMentionAndReturnsOnlyItsCard()
    {
        using var handler = new MemberHandler();
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var message = CreateMessage();

        Assert.Equal(Card, await client.GetGroupMemberCardAsync(message, TargetId));

        Assert.Equal(new[] { "/get_login_info", "/get_group_member_info", "/get_login_info" }, handler.Paths);
        var request = Assert.Single(handler.MemberRequests);
        Assert.Equal(GroupId, request.GetProperty("group_id").GetString());
        Assert.Equal(TargetId, request.GetProperty("user_id").GetString());
        Assert.False(request.GetProperty("no_cache").GetBoolean());
        Assert.Equal(3, request.EnumerateObject().Count());
        Assert.Equal("@30003", message.Elements[0].Text);
        Assert.Null(message.Elements[0].QqMentionDisplayName);
    }

    [Theory]
    [InlineData("private")]
    [InlineData("plain-text")]
    [InlineData("all")]
    public async Task ExcludesPrivatePlainTextAndEveryoneBeforeSendingAnyRequest(string change)
    {
        using var handler = new MemberHandler();
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var message = CreateMessage(change);

        await Assert.ThrowsAsync<ArgumentException>(() => client.GetGroupMemberCardAsync(message,
            change == "all" ? "all" : TargetId));
        Assert.Empty(handler.Paths);
    }

    [Theory]
    [InlineData("initial-account", 1)]
    [InlineData("final-account", 3)]
    [InlineData("response-account", 2)]
    [InlineData("group", 2)]
    [InlineData("target", 2)]
    public async Task RejectsAnAccountGroupOrTargetMismatch(string change, int expectedRequests)
    {
        using var handler = new MemberHandler(change);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);

        var failure = await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.GetGroupMemberCardAsync(CreateMessage(), TargetId));

        Assert.Equal(OneBotGatewayFailure.IdentityMismatch, failure.Failure);
        Assert.Equal(expectedRequests, handler.Paths.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("群名片\n控制字符")]
    public async Task UnavailableGroupCardDoesNotBecomeAGlobalNickname(string? card)
    {
        using var handler = new MemberHandler { ReturnedCard = card };
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);

        Assert.Null(await client.GetGroupMemberCardAsync(CreateMessage(), TargetId));
        Assert.Single(handler.MemberRequests);
    }

    private static CanonicalMessage CreateMessage(string? change = null)
    {
        var conversation = new ConversationRef(AccountId,
            change == "private" ? ConversationKind.Private : ConversationKind.Group, GroupId);
        var stamp = DateTimeOffset.UnixEpoch.AddDays(1);
        var element = change == "plain-text"
            ? new MessageElement(0, MessageElementKind.Text, "@" + TargetId)
            : new MessageElement(0, MessageElementKind.Mention, change == "all" ? "@全体成员" : "@" + TargetId,
                new Dictionary<string, string> { ["target_id"] = change == "all" ? "all" : TargetId });
        return new CanonicalMessage(MessageIdentity.CreateStableNative(conversation.ScopeKey, "example"),
            conversation.ScopeKey, "合成会话", "40004", "发送者", stamp, stamp, stamp,
            [element, new(1, MessageElementKind.Mention, "@30004",
                new Dictionary<string, string> { ["target_id"] = "30004" })], conversation);
    }

    private sealed class MemberHandler(string? change = null) : HttpMessageHandler
    {
        private int _logins;
        internal List<string> Paths { get; } = [];
        internal List<JsonElement> MemberRequests { get; } = [];
        internal string? ReturnedCard { get; init; } = Card;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            JsonObject data;
            if (path == "/get_login_info")
            {
                _logins++;
                var changed = (_logins == 1 && change == "initial-account") || (_logins == 2 && change == "final-account");
                data = new JsonObject { ["user_id"] = changed ? "10009" : AccountId };
            }
            else
            {
                Assert.Equal("/get_group_member_info", path);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                MemberRequests.Add(body.RootElement.Clone());
                data = new JsonObject
                {
                    ["group_id"] = change == "group" ? "20009" : GroupId,
                    ["user_id"] = change == "target" ? "30009" : TargetId,
                    ["card"] = ReturnedCard,
                    ["nickname"] = "QQ昵称"
                };
                if (change == "response-account") data["self_id"] = "10009";
            }
            var response = "{\"status\":\"ok\",\"retcode\":0,\"data\":" + data.ToJsonString() + "}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json")
            };
        }
    }
}
