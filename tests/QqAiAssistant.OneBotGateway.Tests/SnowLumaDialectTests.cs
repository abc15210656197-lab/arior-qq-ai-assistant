using System.Net;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.OneBotGateway.Tests;

/// <summary>Synthetic SnowLuma 2.3.2 shapes (measured on 2026-11-01); no network or real QQ data.</summary>
public sealed class SnowLumaDialectTests
{
    private const string Account = "10001000";
    private const string Peer = "123456";
    private const long Time = 1787209200;
    private static readonly DateTimeOffset ObservedAt = DateTimeOffset.Parse("2026-11-01T05:00:00Z");

    [Fact]
    public void ExternalIdsRoundTripAndOnlyGroupSequencesBecomeGroupIdentities()
    {
        var group = SourceNativeIdentity.SnowLumaExternalId("-511866213", "120288");
        Assert.Equal("sl:-511866213:120288", group);
        Assert.True(SourceNativeIdentity.TryParseSnowLuma(group, out var id, out var sequence));
        Assert.Equal(("-511866213", "120288"), (id, sequence));
        Assert.True(SourceNativeIdentity.TryGetApiMessageId(MessageSourceType.SnowLumaBackfill, group, out var api));
        Assert.Equal("-511866213", api);

        var groupIdentity = SourceNativeIdentity.TryCreate(MessageSourceType.SnowLumaRealtime, Peer, group, isGroup: true);
        // Same QQ sequence, different 32-bit message_id: still the same message.
        Assert.Equal(groupIdentity, SourceNativeIdentity.TryCreate(MessageSourceType.SnowLumaBackfill, Peer, "sl:42:120288", isGroup: true));
        Assert.Null(SourceNativeIdentity.TryCreate(MessageSourceType.SnowLumaBackfill, Peer, "sl:42", isGroup: true));
        Assert.Null(SourceNativeIdentity.TryCreate(MessageSourceType.SnowLumaBackfill, Peer, "42", isGroup: false));
        Assert.Equal(MessageIdentity.CreateStableNative(Peer, "napcat:-7"),
            SourceNativeIdentity.TryCreate(MessageSourceType.NapCatBackfill, Peer, "-7", isGroup: true));
        Assert.False(SourceNativeIdentity.TryParseSnowLuma("sl:12:x", out _, out _));
        Assert.False(SourceNativeIdentity.TryParseSnowLuma("sl:", out _, out _));
    }

    [Fact]
    public void GroupMessageUsesTheQqSequenceAndDoesNotLinkKernelSpecificReplyIds()
    {
        using var doc = JsonDocument.Parse(GroupEvent("-511866213", "120288", reply: true));
        var envelope = OneBotMessageNormalizer.NormalizeGroupMessage(doc.RootElement, "合成群", ObservedAt,
            MessageSourceType.SnowLumaBackfill, "batch_snow");
        Assert.Equal("sl:-511866213:120288", envelope.Observation.ExternalId);
        Assert.Equal(MessageIdentity.CreateStableNative(Peer, "qqseq:120288").MessageId, envelope.Message.MessageId);
        Assert.Equal("onebot11-snowluma/v1", envelope.Observation.SchemaVersion);
        var reply = Assert.Single(envelope.Message.Elements, element => element.Kind == MessageElementKind.ReplyReference);
        Assert.False(reply.Attributes.ContainsKey("message_id"));
        Assert.Equal("777", reply.Attributes["native_id"]);
    }

    [Fact]
    public void RawProtobufRichCardFallsBackToTheNicknameOnlyForSnowLuma()
    {
        // Byte layout measured on 2026-11-01 (text replaced): SnowLuma 2.3.2 passes a rich card through undecoded.
        const string rawCard = "\n\v\u0012\t合成A\n\u0005\n\u0003合成\u0010\0";
        using var doc = JsonDocument.Parse(GroupEvent("-511866213", "120288", card: rawCard));
        var envelope = OneBotMessageNormalizer.NormalizeGroupMessage(doc.RootElement, "合成群", ObservedAt,
            MessageSourceType.SnowLumaBackfill, "batch_snow");
        Assert.Equal("合成同学", envelope.Message.SenderDisplayName);
        // A readable SnowLuma card is still preferred.
        using var plain = JsonDocument.Parse(GroupEvent("-511866213", "120289", card: "合成名片"));
        Assert.Equal("合成名片", OneBotMessageNormalizer.NormalizeGroupMessage(plain.RootElement, "合成群", ObservedAt,
            MessageSourceType.SnowLumaBackfill, "batch_snow").Message.SenderDisplayName);
        // NapCat keeps the strict rejection of control characters.
        var error = Assert.Throws<OneBotGatewayException>(() => OneBotMessageNormalizer.NormalizeGroupMessage(doc.RootElement, "合成群",
            ObservedAt, MessageSourceType.NapCatBackfill, "batch_napcat"));
        Assert.Equal(SourceValidationReason.UnsupportedControl, error.ValidationReason);
    }

    [Theory]
    // Received: SnowLuma leaves target_id empty; user_id is the peer.
    [InlineData(Peer, null)]
    // Sent: user_id is this account and target_id the peer.
    [InlineData(Account, Peer)]
    // A received message addressed to this account still belongs to the peer conversation.
    [InlineData(Peer, Account)]
    public void PrivateMessagesAcceptSnowLumaAddressing(string userId, string? targetId)
    {
        using var doc = JsonDocument.Parse(PrivateEvent("451689350", userId, targetId));
        var envelope = OneBotMessageNormalizer.NormalizePrivateMessage(doc.RootElement, Descriptor(ConversationKind.Private),
            ObservedAt, MessageSourceType.SnowLumaRealtime, "batch_snow");
        Assert.Equal("sl:451689350", envelope.Observation.ExternalId);
        Assert.Equal(MessageIdentity.CreateStableNative(Descriptor(ConversationKind.Private).Identity.ScopeKey, "slp:451689350").MessageId,
            envelope.Message.MessageId);
    }

    [Fact]
    public void PrivateMessageForAnotherPeerIsStillRejected()
    {
        using var doc = JsonDocument.Parse(PrivateEvent("1", Account, "999999"));
        Assert.Throws<OneBotGatewayException>(() => OneBotMessageNormalizer.NormalizePrivateMessage(doc.RootElement,
            Descriptor(ConversationKind.Private), ObservedAt, MessageSourceType.SnowLumaRealtime, "batch_snow"));
    }

    [Fact]
    public async Task PrivateFileHashComesFromTheExactRawSegmentAndReachesThePrivateUrlRequest()
    {
        var message = PrivateFileEvent("451689350", "synthetic-file-uuid", "0a1b2c3d4e5f");
        using var doc = JsonDocument.Parse(message);
        var envelope = OneBotMessageNormalizer.NormalizePrivateMessage(doc.RootElement, Descriptor(ConversationKind.Private),
            ObservedAt, MessageSourceType.SnowLumaBackfill, "batch_snow");
        // The hash is not stored on the element, so it cannot change the archived content hash.
        Assert.False(envelope.Message.Elements[0].Attributes.ContainsKey("file_hash"));
        var handler = new MediaHandler(message, "{\"url\":\"https://gzc-download.ftn.qq.com/synthetic\"}");
        using var client = new LoopbackOneBotClient(new LoopbackOneBotOptions(new Uri("http://127.0.0.1:3000/"),
            new Uri("ws://127.0.0.1:3001/"), "synthetic-token", dialect: OneBotSourceDialect.SnowLuma), handler);

        var reference = await client.GetMessageFileReferenceAsync(envelope.Message, envelope.Observation.ExternalId!, 0);
        Assert.Equal("0a1b2c3d4e5f", reference.FileHash);
        var url = await client.GetPrivateFileUrlAsync(reference.FileId, reference.FileHash, Peer);

        Assert.Equal("https://gzc-download.ftn.qq.com/synthetic", url.AbsoluteUri);
        Assert.Equal(new[] { "/get_msg", "/get_private_file_url" }, handler.Paths);
        var body = handler.Bodies[1];
        Assert.Equal("synthetic-file-uuid", body.GetProperty("file_id").GetString());
        Assert.Equal("0a1b2c3d4e5f", body.GetProperty("file_hash").GetString());
        Assert.Equal(Peer, body.GetProperty("user_id").GetString());
    }

    [Fact]
    public async Task ServerBoundRequestsAreSpacedButKernelLocalReadsAreNot()
    {
        var friends = "[{\"user_id\":20002000,\"nickname\":\"合成好友\",\"remark\":\"\"}]";
        var handler = new MediaHandler(friends, friends, "{\"user_id\":10001000,\"nickname\":\"合成\"}");
        using var client = new LoopbackOneBotClient(new LoopbackOneBotOptions(new Uri("http://127.0.0.1:3000/"),
            new Uri("ws://127.0.0.1:3001/"), "synthetic-token", dialect: OneBotSourceDialect.SnowLuma)
            { ServerRequestSpacing = TimeSpan.FromMilliseconds(800) }, handler);
        Assert.Equal(30, client.PreferredHistoryPageSize);

        await client.GetFriendsAsync();
        await client.GetFriendsAsync();
        // Spacing is between request starts (the first request's own duration counts toward it).
        var gap = System.Diagnostics.Stopwatch.GetElapsedTime(handler.Starts[0], handler.Starts[1]).TotalMilliseconds;
        Assert.True(gap >= 500, $"second friend-list request started {gap} ms after the first");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await client.GetLoginInfoAsync();
        Assert.True(watch.ElapsedMilliseconds < 500, $"kernel-local read waited {watch.ElapsedMilliseconds} ms");
        Assert.Equal(new[] { "/get_friend_list", "/get_friend_list", "/get_login_info" }, handler.Paths);
    }

    [Fact]
    public void ServerRequestSpacingCanBeUpdatedDynamicallyWithinBounds()
    {
        var handler = new MediaHandler("[]");
        using var client = new LoopbackOneBotClient(new LoopbackOneBotOptions(new Uri("http://127.0.0.1:3000/"),
            new Uri("ws://127.0.0.1:3001/"), "synthetic-token", dialect: OneBotSourceDialect.SnowLuma)
            { ServerRequestSpacing = TimeSpan.FromMilliseconds(1500) }, handler);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), client.CurrentServerRequestSpacing);

        client.SetServerRequestSpacing(TimeSpan.FromMilliseconds(400));
        Assert.Equal(TimeSpan.FromMilliseconds(400), client.CurrentServerRequestSpacing);

        Assert.Throws<ArgumentOutOfRangeException>(() => client.SetServerRequestSpacing(TimeSpan.FromMilliseconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => client.SetServerRequestSpacing(TimeSpan.FromSeconds(31)));
    }

    [Fact]
    public async Task UnanchoredEmptyGroupPageIsMissingAnchorNotASourceEnd()
    {
        var handler = new Handler(Messages());
        using var client = Client(handler);
        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.GetConversationHistoryPageAsync(Descriptor(ConversationKind.Group)));
        Assert.Equal(OneBotGatewayFailure.HistoryAnchorUnavailable, error.Failure);
        Assert.Equal("0", Assert.Single(handler.Anchors));
    }

    [Fact]
    public async Task GroupPagingAnchorsByMessageIdAndContinuesFromTheLowestSequence()
    {
        var handler = new Handler(
            Messages(GroupEvent("30", "103"), GroupEvent("10", "101"), GroupEvent("20", "102")),
            Messages(GroupEvent("30", "103")),
            Messages(GroupEvent("10", "101"), GroupEvent("9", "100")),
            Messages(GroupEvent("9", "100")));
        using var client = Client(handler);
        var first = await client.GetConversationHistoryPageAsync(Descriptor(ConversationKind.Group));
        Assert.Equal("sl:10:101", first.OlderCursor);
        Assert.False(first.SourceEarliestReached);
        var second = await client.GetConversationHistoryPageAsync(Descriptor(ConversationKind.Group), first.OlderCursor);
        Assert.Equal("sl:9:100", second.OlderCursor);
        // The anchored read echoing only its anchor is the source's earliest record.
        var last = await client.GetConversationHistoryPageAsync(Descriptor(ConversationKind.Group), second.OlderCursor);
        Assert.True(last.SourceEarliestReached);
        Assert.Equal(new[] { "0", "30", "10", "9" }, handler.Anchors);
        Assert.Equal(new[] { true, false, true, true }, handler.ReverseOrders);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public async Task NewestGroupPageRecoversMessagesPastTheLocalAnchor(int count, bool newerMessagesMayRemain)
    {
        var handler = new Handler(
            Messages(GroupEvent("10", "101"), GroupEvent("20", "102")),
            Messages(GroupEvent("20", "102"), GroupEvent("30", "103")));
        using var client = Client(handler);
        var page = await client.GetConversationHistoryPageAsync(Descriptor(ConversationKind.Group), count: count);
        Assert.Equal(new[] { "sl:10:101", "sl:20:102", "sl:30:103" },
            page.Messages.Select(message => message.Observation.ExternalId));
        Assert.Equal("sl:10:101", page.OlderCursor);
        Assert.Equal(new[] { "0", "20" }, handler.Anchors);
        Assert.Equal(new[] { true, false }, handler.ReverseOrders);
        Assert.Equal(newerMessagesMayRemain, page.ForwardContinuationCursor is not null);
    }

    [Fact]
    public async Task SlowForwardGroupHistoryCanFinishWithoutRepeatingTheFirstPage()
    {
        var handler = new Handler(Messages(GroupEvent("10", "101")),
            Messages(GroupEvent("10", "101"), GroupEvent("20", "102")))
        {
            ForwardDelay = TimeSpan.FromSeconds(16)
        };
        using var client = Client(handler);
        var page = await client.GetConversationHistoryPageAsync(Descriptor(ConversationKind.Group));

        Assert.Equal(new[] { "sl:10:101", "sl:20:102" }, page.Messages.Select(message => message.Observation.ExternalId));
        Assert.Equal(new[] { "0", "10" }, handler.Anchors);
    }

    [Fact]
    public async Task ExplicitForwardDeadlineReturnsTheValidatedOlderPageAndResumesFromItsSingleAnchor()
    {
        var anchor = Messages(GroupEvent("10", "101"));
        var handler = new Handler(anchor, anchor, anchor)
        {
            ForwardDelay = TimeSpan.FromSeconds(5)
        };
        using var client = new LoopbackOneBotClient(new LoopbackOneBotOptions(
            new Uri("http://127.0.0.1:3000/"), new Uri("ws://127.0.0.1:3001/"), "synthetic-token",
            requestTimeout: TimeSpan.FromMilliseconds(200), dialect: OneBotSourceDialect.SnowLuma), handler);

        var group = Descriptor(ConversationKind.Group);
        var page = await client.GetConversationHistoryPageAsync(group);
        Assert.Equal("sl:10:101", Assert.Single(page.Messages).Observation.ExternalId);
        Assert.Equal("sl:10:101", page.OlderCursor);
        Assert.Equal("sl:forward:sl:10:101|sl:10:101", page.ForwardContinuationCursor);
        Assert.Equal(OneBotGatewayFailure.Timeout, page.ForwardReadFailure?.Failure);
        Assert.False(page.SourceEarliestReached);
        Assert.Equal(new[] { "0", "10" }, handler.Anchors);

        Assert.True(client.AcceptsHistoryCursor(page.ForwardContinuationCursor!));
        Assert.False(client.AcceptsHistoryCursor("sl:forward:sl:20:101|sl:10:101"));
        Assert.False(client.AcceptsHistoryCursor("sl:forward:sl:10:101|sl:20:102"));
        handler.ForwardDelay = TimeSpan.Zero;
        var resumed = await client.GetConversationHistoryPageAsync(group, page.ForwardContinuationCursor);
        Assert.Empty(resumed.Messages);
        Assert.Null(resumed.ForwardReadFailure);
        Assert.Null(resumed.ForwardContinuationCursor);
        Assert.Equal(page.OlderCursor, resumed.OlderCursor);

        var earliest = await client.GetConversationHistoryPageAsync(group, resumed.OlderCursor);
        Assert.True(earliest.SourceEarliestReached);
        Assert.Equal(new[] { "0", "10", "10", "10" }, handler.Anchors);
        Assert.Equal(new[] { true, false, false, true }, handler.ReverseOrders);
    }

    [Fact]
    public async Task CallerCancellationDuringForwardReadDoesNotReturnAPartialPage()
    {
        using var cancel = new CancellationTokenSource();
        var handler = new Handler(Messages(GroupEvent("10", "101")), Messages(GroupEvent("10", "101")))
        {
            OnForwardRequest = cancel.Cancel
        };
        using var client = Client(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.GetConversationHistoryPageAsync(Descriptor(ConversationKind.Group), cancellationToken: cancel.Token));
        Assert.Equal(new[] { "0", "10" }, handler.Anchors);
    }

    [Fact]
    public async Task AFullForwardPageContinuesFromTheLastRecoveredMessageWithoutRereadingTheLocalNewest()
    {
        var handler = new Handler(
            Messages(GroupEvent("10", "101"), GroupEvent("20", "102")),
            Messages(GroupEvent("20", "102"), GroupEvent("30", "103")),
            Messages(GroupEvent("40", "104"), GroupEvent("30", "103")),
            Messages(GroupEvent("40", "104")),
            Messages(GroupEvent("10", "101"), GroupEvent("9", "100")));
        using var client = Client(handler);
        var group = Descriptor(ConversationKind.Group);
        var first = await client.GetConversationHistoryPageAsync(group, count: 2);
        Assert.True(client.AcceptsHistoryCursor(first.ForwardContinuationCursor!));
        using var napCat = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), new Handler());
        Assert.False(napCat.AcceptsHistoryCursor(first.ForwardContinuationCursor!));

        var second = await client.GetConversationHistoryPageAsync(group, first.ForwardContinuationCursor, 2);
        Assert.Equal("sl:40:104", Assert.Single(second.Messages).Observation.ExternalId);
        Assert.NotEqual(first.ForwardContinuationCursor, second.ForwardContinuationCursor);
        var tail = await client.GetConversationHistoryPageAsync(group, second.ForwardContinuationCursor, 2);
        Assert.Empty(tail.Messages);
        Assert.Null(tail.ForwardContinuationCursor);
        Assert.Equal(first.OlderCursor, tail.OlderCursor);
        var earlier = await client.GetConversationHistoryPageAsync(group, tail.OlderCursor, 2);
        Assert.Equal("sl:9:100", earlier.OlderCursor);
        Assert.Equal(new[] { "0", "20", "30", "40", "10" }, handler.Anchors);
        Assert.Equal(new[] { true, false, false, false, true }, handler.ReverseOrders);
    }

    [Theory]
    [InlineData(ConversationKind.Group)]
    [InlineData(ConversationKind.Private)]
    public async Task AnchoredEmptyPageMeansTheKernelLostTheAnchor(ConversationKind kind)
    {
        using var client = Client(new Handler(Messages()));
        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() =>
            client.GetConversationHistoryPageAsync(Descriptor(kind), "sl:10" + (kind == ConversationKind.Group ? ":101" : string.Empty)));
        Assert.Equal(OneBotGatewayFailure.HistoryAnchorUnavailable, error.Failure);
    }

    [Fact]
    public async Task RecentContactsAreUnknownAndNapCatCursorsAreNotResumed()
    {
        using var client = Client(new Handler());
        var error = await Assert.ThrowsAsync<OneBotGatewayException>(() => client.GetRecentContactsAsync());
        Assert.Equal(OneBotGatewayFailure.UnsupportedOperation, error.Failure);
        Assert.False(client.AcceptsHistoryCursor("-511866213"));
        Assert.True(client.AcceptsHistoryCursor("sl:-511866213:120288"));
        using var napCat = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), new Handler());
        Assert.True(napCat.AcceptsHistoryCursor("-511866213"));
        Assert.False(napCat.AcceptsHistoryCursor("sl:1:2"));
    }

    private static ConversationDescriptor Descriptor(ConversationKind kind) =>
        new(new ConversationRef(Account, kind, Peer), "合成会话");

    private static LoopbackOneBotClient Client(Handler handler) => new(new LoopbackOneBotOptions(
        new Uri("http://127.0.0.1:3000/"), new Uri("ws://127.0.0.1:3001/"), "synthetic-token",
        dialect: OneBotSourceDialect.SnowLuma), handler);

    private static string GroupEvent(string messageId, string sequence, bool reply = false, string card = "") => JsonSerializer.Serialize(new
    {
        time = Time, message_type = "group", sub_type = "normal", message_id = long.Parse(messageId), message_seq = long.Parse(sequence),
        real_id = long.Parse(messageId), user_id = 20002000, group_id = long.Parse(Peer), target_id = (long?)null,
        sender = new { user_id = 20002000, nickname = "合成同学", card },
        message = reply
            ? new object[] { new { type = "reply", data = new { id = "777" } }, new { type = "text", data = new { text = "合成回复" } } }
            : new object[] { new { type = "text", data = new { text = "合成内容" } } }
    });

    private static string PrivateEvent(string messageId, string userId, string? targetId) => JsonSerializer.Serialize(new
    {
        time = Time, message_type = "private", sub_type = "friend", message_id = long.Parse(messageId), message_seq = 34031,
        user_id = long.Parse(userId), target_id = targetId is null ? (long?)null : long.Parse(targetId),
        sender = new { user_id = long.Parse(userId), nickname = "合成好友" },
        message = new[] { new { type = "text", data = new { text = "合成私聊" } } }
    });

    private static string PrivateFileEvent(string messageId, string fileId, string fileHash) => JsonSerializer.Serialize(new
    {
        time = Time, message_type = "private", sub_type = "friend", message_id = long.Parse(messageId), message_seq = 34031,
        user_id = long.Parse(Peer), target_id = (long?)null, sender = new { user_id = long.Parse(Peer), nickname = "合成好友" },
        message = new[] { new { type = "file", data = new { file = "合成.pdf", file_id = fileId, file_size = "1234", name = "合成.pdf", url = "", file_hash = fileHash } } }
    });

    private sealed class MediaHandler(params string[] responses) : HttpMessageHandler
    {
        private readonly Queue<string> _responses = new(responses);
        internal List<string> Paths { get; } = [];
        internal List<JsonElement> Bodies { get; } = [];
        internal List<long> Starts { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Starts.Add(System.Diagnostics.Stopwatch.GetTimestamp());
            Paths.Add(request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Bodies.Add(body.RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":\"ok\",\"retcode\":0,\"data\":" + _responses.Dequeue() + "}", Encoding.UTF8, "application/json")
            };
        }
    }

    private static string Messages(params string[] events) => "{\"messages\":[" + string.Join(',', events) + "]}";

    private sealed class Handler(params string[] responses) : HttpMessageHandler
    {
        private readonly Queue<string> _responses = new(responses);
        internal TimeSpan ForwardDelay { get; set; }
        internal Action? OnForwardRequest { get; init; }
        internal List<string> Anchors { get; } = [];
        internal List<bool> ReverseOrders { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Contains(request.RequestUri!.AbsolutePath, new[] { "/get_group_msg_history", "/get_friend_msg_history" });
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            // SnowLuma anchors by message_id; NapCat's message_seq parameter must not be sent.
            Assert.False(body.RootElement.TryGetProperty("message_seq", out _));
            Anchors.Add(body.RootElement.GetProperty("message_id").GetString()!);
            ReverseOrders.Add(body.RootElement.GetProperty("reverse_order").GetBoolean());
            if (!ReverseOrders[^1])
            {
                OnForwardRequest?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                if (ForwardDelay > TimeSpan.Zero) await Task.Delay(ForwardDelay, cancellationToken);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"status\":\"ok\",\"retcode\":0,\"data\":" + _responses.Dequeue() + "}", Encoding.UTF8, "application/json")
            };
        }
    }
}
