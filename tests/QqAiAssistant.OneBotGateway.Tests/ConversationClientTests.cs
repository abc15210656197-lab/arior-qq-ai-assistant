using System.Net;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.OneBotGateway.Tests;

public sealed class ConversationClientTests
{
    private const string Account = "10001000";
    private const string Peer = "20002000";
    private static readonly DateTimeOffset Observed = DateTimeOffset.Parse("2026-10-19T00:00:00Z");
    private static readonly ConversationDescriptor Friend = new(
        new ConversationRef(Account, ConversationKind.Private, Peer), "课程同学");

    [Fact]
    public async Task CatalogUsesPinnedFriendAndRecentContactShapesAndOnlyFixedReadRoutes()
    {
        var handler = new Handler(_ => """
            [{"user_id":20002000,"nickname":"课程同学","remark":"同桌"},
             {"user_id":30003000,"nickname":"另一位同学","remark":""}]
            """, _ => """
            [{"chatType":1,"peerUin":"20002000","peerName":"课程同学","remark":"同桌","msgTime":"1787209200"},
             {"chatType":2,"peerUin":"20002000","peerName":"课程群","remark":"","msgTime":"1787209300"},
             {"chatType":100,"peerUin":"99999999","peerName":"未知会话","msgTime":"1787209300"}]
            """);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var friends = await client.GetFriendsAsync();
        var recent = await client.GetRecentContactsAsync();
        Assert.Equal("同桌", friends[0].Remark);
        Assert.Equal(string.Empty, friends[1].Remark);
        Assert.Equal(2, recent.Count);
        Assert.Equal(ConversationKind.Private, recent[0].Kind);
        Assert.Equal(ConversationKind.Group, recent[1].Kind);
        Assert.Equal(Peer, recent[0].PeerId);
        Assert.Equal(Peer, recent[1].PeerId);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1787209200), recent[0].LastActivityUtc);
        Assert.Equal(new[] { "/get_friend_list", "/get_recent_contact" }, handler.Requests.Select(request => request.Path));
        Assert.All(handler.Requests, request => Assert.Equal("Bearer local-test-token", request.Authorization));
        Assert.DoesNotContain(typeof(IReadOnlyOneBotClient).GetMethods(), method =>
            method.Name.Contains("Send", StringComparison.Ordinal) || method.Name.Contains("Invoke", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Requests, request => request.Body.Contains("local-test-token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FriendHistoryUsesKnownPeerForBothDirectionsAndPreservesQualifiedReplyIdentity()
    {
        var handler = new Handler(_ => "{\"messages\":[" + PrivateMessage() + "," +
            PrivateMessage(Account, "22", 1787209100) + "]}");
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var page = await client.GetConversationHistoryPageAsync(Friend, "prior-cursor");
        Assert.Equal(2, page.Messages.Count);
        Assert.Equal("22", page.OlderCursor);
        Assert.All(page.Messages, envelope =>
        {
            Assert.Equal("qqdm:10001000:20002000", envelope.Message.GroupId);
            Assert.Equal(Friend.Identity, envelope.Message.Conversation);
            Assert.Equal(MessageSourceType.NapCatBackfill, envelope.Observation.SourceType);
            Assert.Equal(MessageIdentity.CreateStableNative(Friend.Identity.ScopeKey, "napcat:11").MessageId,
                envelope.Message.Elements[0].Attributes["message_id"]);
        });
        Assert.Equal(Peer, page.Messages[0].Message.SenderId);
        Assert.Equal(Account, page.Messages[1].Message.SenderId);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/get_friend_msg_history", request.Path);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Equal(Peer, body.RootElement.GetProperty("user_id").GetString());
        Assert.Equal("prior-cursor", body.RootElement.GetProperty("message_seq").GetString());
        Assert.True(body.RootElement.GetProperty("reverse_order").GetBoolean());
        Assert.True(body.RootElement.GetProperty("disable_get_url").GetBoolean());
        Assert.False(body.RootElement.GetProperty("parse_mult_msg").GetBoolean());
        Assert.False(body.RootElement.GetProperty("quick_reply").GetBoolean());
    }

    [Theory]
    [InlineData("\"user_id\":\"20002000\"", "\"user_id\":\"99999999\"")]
    [InlineData("\"self_id\":\"10001000\"", "\"self_id\":\"99999999\"")]
    [InlineData("\"message_type\":\"private\"", "\"message_type\":\"group\"")]
    public async Task FriendHistoryRejectsCrossPeerAccountOrKindBeforeArchiving(string oldValue, string newValue)
    {
        var message = PrivateMessage().Replace(oldValue, newValue, StringComparison.Ordinal);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(),
            new Handler(_ => "{\"messages\":[" + message + "]}"));
        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetConversationHistoryPageAsync(Friend));
        Assert.DoesNotContain("原文", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GroupConversationHistoryKeepsExistingNativeIdentityAndAttachesAccountMetadata()
    {
        using var original = JsonDocument.Parse(OneBotMessageNormalizerTests.GroupMessage);
        var expected = OneBotMessageNormalizer.NormalizeGroupMessage(original.RootElement, "课程群", Observed,
            MessageSourceType.NapCatBackfill, "batch_test");
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(),
            new Handler(_ => "{\"messages\":[" + OneBotMessageNormalizerTests.GroupMessage + "]}"));
        var descriptor = new ConversationDescriptor(new ConversationRef(Account, ConversationKind.Group, "123456"), "课程群");
        var result = Assert.Single((await client.GetConversationHistoryPageAsync(descriptor)).Messages);
        Assert.Equal(expected.Message.MessageId, result.Message.MessageId);
        Assert.Equal(descriptor.Identity, result.Message.Conversation);
    }

    [Fact]
    public async Task SinglePageContractCanBeCheckpointedBeyondOneThousandWithoutGlobalAccumulationCap()
    {
        var factories = Enumerable.Range(0, 11).Select<int, Func<string, string>>(page => _ =>
            "{\"messages\":[" + string.Join(',', Enumerable.Range(page * 100 + 1, page == 10 ? 1 : 100)
                .Select(id => PrivateMessage(Peer, id.ToString(), 1787209300 - id))) + "]}").ToArray();
        var handler = new Handler(factories);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(maximumHistoryPages: 1), handler);
        string? cursor = null;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 0; page < 11; page++)
        {
            var result = await client.GetConversationHistoryPageAsync(Friend, cursor, 100);
            foreach (var envelope in result.Messages) Assert.True(ids.Add(envelope.Message.MessageId));
            cursor = result.OlderCursor;
        }
        Assert.Equal(1001, ids.Count);
        Assert.Equal("1001", cursor);
        Assert.Equal(11, handler.Requests.Count);
        using var finalBody = JsonDocument.Parse(handler.Requests[^1].Body);
        Assert.Equal("1000", finalBody.RootElement.GetProperty("message_seq").GetString());
    }

    [Fact]
    public void RealtimeRoutesIncomingAndSelfSentPrivateWithoutCollidingWithSameNumberGroup()
    {
        var group = new ConversationDescriptor(new ConversationRef(Account, ConversationKind.Group, Peer), "同号课程群");
        var selected = new Dictionary<string, ConversationDescriptor>
        { [Friend.Identity.ScopeKey] = Friend, [group.Identity.ScopeKey] = group };
        // NapCat 4.18.38 realtime shape: target_id is the peer in both directions.
        using var incoming = JsonDocument.Parse(PrivateMessage(targetId: Peer));
        using var outgoing = JsonDocument.Parse(PrivateMessage(Account, "22", postType: "message_sent", targetId: Peer));
        using var groupEvent = JsonDocument.Parse(OneBotMessageNormalizerTests.GroupMessage
            .Replace("\"group_id\":123456", "\"self_id\":10001000,\"group_id\":20002000", StringComparison.Ordinal));
        var inbound = LoopbackOneBotClient.NormalizeSelectedConversationEvent(incoming.RootElement, Account, selected, Observed, "batch_in");
        var outbound = LoopbackOneBotClient.NormalizeSelectedConversationEvent(outgoing.RootElement, Account, selected, Observed, "batch_out");
        var grouped = LoopbackOneBotClient.NormalizeSelectedConversationEvent(groupEvent.RootElement, Account, selected, Observed, "batch_group");
        Assert.Equal(Friend.Identity, inbound!.Message.Conversation);
        Assert.Equal(Friend.Identity, outbound!.Message.Conversation);
        Assert.Equal(Account, outbound.Message.SenderId);
        Assert.Equal(group.Identity, grouped!.Message.Conversation);
        Assert.NotEqual(inbound.Message.GroupId, grouped.Message.GroupId);
    }

    [Fact]
    public void ReceivedPrivateMessageTargetingAnotherPeerIsStillRejected()
    {
        using var value = JsonDocument.Parse(PrivateMessage(targetId: "99999999"));
        var error = Assert.Throws<OneBotGatewayException>(() => OneBotMessageNormalizer.NormalizePrivateMessage(
            value.RootElement, Friend, Observed, MessageSourceType.NapCatRealtime, "batch_test"));
        Assert.Equal(OneBotGatewayFailure.IdentityMismatch, error.Failure);
    }

    [Theory]
    [InlineData("message", "99999999", "20002000", null)]
    [InlineData("message", "10001000", "99999999", null)]
    [InlineData("message_sent", "10001000", "10001000", null)]
    [InlineData("message_sent", "10001000", "10001000", "99999999")]
    [InlineData("message_sent", "10001000", "20002000", "20002000")]
    public void RealtimeIgnoresMismatchedAccountUnknownPeerAndMissingOutgoingTarget(
        string postType, string selfId, string senderId, string? targetId)
    {
        using var value = JsonDocument.Parse(PrivateMessage(senderId, postType: postType, targetId: targetId)
            .Replace("\"self_id\":\"10001000\"", "\"self_id\":\"" + selfId + "\"", StringComparison.Ordinal));
        var selected = new Dictionary<string, ConversationDescriptor> { [Friend.Identity.ScopeKey] = Friend };
        Assert.Null(LoopbackOneBotClient.NormalizeSelectedConversationEvent(value.RootElement, Account, selected, Observed, "batch_test"));
    }

    [Fact]
    public void NativePrivateIdentityIsSeparateFromGroupAndOtherAccounts()
    {
        using var value = JsonDocument.Parse(PrivateMessage(Peer, "-123456"));
        var first = OneBotMessageNormalizer.NormalizePrivateMessage(value.RootElement, Friend, Observed,
            MessageSourceType.NapCatBackfill, "batch_a");
        using var otherValue = JsonDocument.Parse(PrivateMessage(Peer, "-123456")
            .Replace("\"self_id\":\"10001000\"", "\"self_id\":\"30003000\"", StringComparison.Ordinal));
        var other = new ConversationDescriptor(new ConversationRef("30003000", ConversationKind.Private, Peer), "另一个账号的同学");
        var second = OneBotMessageNormalizer.NormalizePrivateMessage(otherValue.RootElement, other, Observed,
            MessageSourceType.NapCatBackfill, "batch_b");
        Assert.NotEqual(MessageIdentity.CreateStableNative(Peer, "napcat:-123456").MessageId, first.Message.MessageId);
        Assert.NotEqual(first.Message.MessageId, second.Message.MessageId);
        Assert.Equal("  原文保留  ", first.Message.Elements[1].Text);
    }

    [Theory]
    [InlineData("private", "user_id", "99999999")]
    [InlineData("group", "group_id", "88888888")]
    public void UnknownPeerEmitsOnlyAnEmptyMetadataSignalAndNeverParsesOrAddsItsBody(string kind, string idField, string peer)
    {
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), new Handler());
        var observed = 0;
        client.UnknownConversationObserved += () => observed++;
        var selected = new Dictionary<string, ConversationDescriptor> { [Friend.Identity.ScopeKey] = Friend };
        using var value = JsonDocument.Parse("{\"post_type\":\"message\",\"message_type\":\"" + kind +
            "\",\"self_id\":10001000,\"" + idField + "\":\"" + peer + "\",\"message\":{\"invalid\":\"must-not-parse\"}}");
        Assert.Null(client.ObserveSelectedConversationEvent(value.RootElement, Account, selected, Observed, "batch_unknown"));
        Assert.Equal(1, observed);
        Assert.Single(selected);
    }

    [Theory]
    [InlineData("{\"post_type\":\"message\",\"message_type\":\"private\",\"self_id\":99999999,\"user_id\":33333333}")]
    [InlineData("{\"post_type\":\"meta_event\",\"meta_event_type\":\"heartbeat\",\"self_id\":10001000}")]
    [InlineData("{\"post_type\":\"message_sent\",\"message_type\":\"private\",\"self_id\":10001000,\"user_id\":10001000}")]
    public void ForeignAccountHeartbeatAndIncompleteOutgoingIdentityCannotTriggerUnknownPeerRefresh(string payload)
    {
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), new Handler());
        var observed = 0;
        client.UnknownConversationObserved += () => observed++;
        using var value = JsonDocument.Parse(payload);
        var selected = new Dictionary<string, ConversationDescriptor> { [Friend.Identity.ScopeKey] = Friend };
        Assert.Null(client.ObserveSelectedConversationEvent(value.RootElement, Account, selected, Observed, "batch_ignored"));
        Assert.Equal(0, observed);
    }

    [Fact]
    public void KnownPeerStillUsesTheOriginalNormalizerAndDoesNotTriggerUnknownRefresh()
    {
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), new Handler());
        var observed = 0;
        client.UnknownConversationObserved += () => observed++;
        using var value = JsonDocument.Parse(PrivateMessage());
        var selected = new Dictionary<string, ConversationDescriptor> { [Friend.Identity.ScopeKey] = Friend };
        var envelope = client.ObserveSelectedConversationEvent(value.RootElement, Account, selected, Observed, "batch_known");
        Assert.NotNull(envelope);
        Assert.Equal(Friend.Identity, envelope.Message.Conversation);
        Assert.Equal(0, observed);
    }

    [Theory]
    [InlineData("10001000", "20002000", "group_name", "新群名", 1)]
    [InlineData("99999999", "20002000", "group_name", "新群名", 0)]
    [InlineData("10001000", "99999999", "group_name", "陌生会话", 0)]
    [InlineData("10001000", "20002000", "title", "群头衔", 0)]
    [InlineData("10001000", "20002000", "group_name", "", 0)]
    public void VerifiedRenameNoticeWakesCatalogWithoutProducingAMessage(
        string selfId, string groupId, string noticeKind, string name, int expectedSignals)
    {
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), new Handler());
        var observed = 0;
        client.GroupNameChangeObserved += () => observed++;
        var group = new ConversationDescriptor(new ConversationRef(Account, ConversationKind.Group, Peer), "原群名");
        var selected = new Dictionary<string, ConversationDescriptor> { [group.Identity.ScopeKey] = group };
        using var value = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            post_type = "notice", notice_type = "notify", sub_type = noticeKind,
            self_id = long.Parse(selfId, System.Globalization.CultureInfo.InvariantCulture),
            group_id = groupId, name_new = name
        }));

        Assert.Null(client.ObserveSelectedConversationEvent(value.RootElement, Account, selected, Observed, "batch_rename"));
        Assert.Equal(expectedSignals, observed);
        Assert.Equal("原群名", selected[Peer].DisplayName);
    }

    [Fact]
    public void VerifiedDirectoryNameUpdatesRealtimeNormalizationWithoutChangingSubscription()
    {
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), new Handler());
        var group = new ConversationDescriptor(new ConversationRef(Account, ConversationKind.Group, "123456"), "原群名");
        var selected = new Dictionary<string, ConversationDescriptor> { [group.Identity.ScopeKey] = group };
        using var value = JsonDocument.Parse(OneBotMessageNormalizerTests.GroupMessage.Replace(
            "\"post_type\":\"message\"", "\"post_type\":\"message\",\"self_id\":10001000", StringComparison.Ordinal));
        var envelope = client.ObserveSelectedConversationEvent(value.RootElement, Account, selected, Observed, "batch_known",
            id => id == group.Identity.ScopeKey ? "新群名" : null);

        Assert.NotNull(envelope);
        Assert.Equal(group.Identity, envelope.Message.Conversation);
        Assert.Equal("新群名", envelope.Message.GroupDisplayName);
    }

    [Fact]
    public void RealtimeRequiresSelfAccountBeforeParsingSelectedMessageContents()
    {
        using var missing = JsonDocument.Parse("""{"post_type":"message","message_type":"private","user_id":20002000}""");
        using var foreign = JsonDocument.Parse("""{"post_type":"message","message_type":"group","self_id":99999999,"group_id":20002000}""");
        var group = new ConversationDescriptor(new ConversationRef(Account, ConversationKind.Group, Peer), "群");
        var selected = new Dictionary<string, ConversationDescriptor>
        { [Friend.Identity.ScopeKey] = Friend, [group.Identity.ScopeKey] = group };
        Assert.Null(LoopbackOneBotClient.NormalizeSelectedConversationEvent(missing.RootElement, Account, selected, Observed, "batch_test"));
        Assert.Null(LoopbackOneBotClient.NormalizeSelectedConversationEvent(foreign.RootElement, Account, selected, Observed, "batch_test"));
    }

    [Fact]
    public async Task GroupHistoryChecksOptionalSelfIdAgainstRequestedAccount()
    {
        var value = OneBotMessageNormalizerTests.GroupMessage.Replace("\"post_type\":\"message\"",
            "\"post_type\":\"message\",\"self_id\":99999999", StringComparison.Ordinal);
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(),
            new Handler(_ => "{\"messages\":[" + value + "]}"));
        var group = new ConversationDescriptor(new ConversationRef(Account, ConversationKind.Group, "123456"), "群");
        await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetConversationHistoryPageAsync(group));
    }

    [Fact]
    public async Task SelectionBoundsAndForeignAccountFailBeforeOpeningAConnection()
    {
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), new Handler());
        var other = new ConversationDescriptor(new ConversationRef("99999999", ConversationKind.Private, Peer), "其他账号");
        var invalid = new Dictionary<string, ConversationDescriptor> { [other.Identity.ScopeKey] = other };
        await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await foreach (var _ in client.ReadConversationEventsAsync(Account, invalid)) { }
        });
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetRecentContactsAsync(ConversationLimits.MaximumSelected + 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetConversationHistoryPageAsync(Friend, count: 101));
    }

    [Fact]
    public async Task DuplicateFriendCatalogAndOversizedPayloadAreRejected()
    {
        using var duplicate = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), new Handler(_ => """
            [{"user_id":20002000,"nickname":"甲"},{"user_id":20002000,"nickname":"乙"}]
            """));
        await Assert.ThrowsAsync<OneBotGatewayException>(() => duplicate.GetFriendsAsync());
        using var oversized = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(maximumPayloadBytes: 1024),
            new Handler(_ => JsonSerializer.Serialize(new string('x', 2048))));
        await Assert.ThrowsAsync<OneBotGatewayException>(() => oversized.GetFriendsAsync());
    }

    private static string PrivateMessage(string senderId = Peer, string id = "21", long timestamp = 1787209200,
        string postType = "message", string? targetId = null) =>
        "{\"post_type\":\"" + postType + "\",\"message_type\":\"private\",\"self_id\":\"10001000\",\"user_id\":\"" + senderId +
        "\",\"message_id\":\"" + id + "\",\"time\":" + timestamp +
        (targetId is null ? "" : ",\"target_id\":\"" + targetId + "\"") +
        ",\"sender\":{\"nickname\":\"同学\",\"user_id\":\"" + senderId +
        "\"},\"message\":[{\"type\":\"reply\",\"data\":{\"id\":\"11\"}},{\"type\":\"text\",\"data\":{\"text\":\"  原文保留  \"}}]}";

    private sealed record Request(string Path, string Body, string? Authorization);
    private sealed class Handler(params Func<string, string>[] responses) : HttpMessageHandler
    {
        private readonly Queue<Func<string, string>> _responses = new(responses);
        public List<Request> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Requests.Add(new Request(request.RequestUri!.AbsolutePath, body, request.Headers.Authorization?.ToString()));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":\"ok\",\"retcode\":0,\"data\":" + _responses.Dequeue()(body) + "}",
                    Encoding.UTF8, "application/json")
            };
        }
    }
}
