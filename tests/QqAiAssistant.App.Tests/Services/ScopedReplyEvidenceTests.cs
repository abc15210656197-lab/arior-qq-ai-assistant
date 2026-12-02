using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Synthetic replies and transport only; no database, QQ connection, credentials or model.</summary>
public sealed class ScopedReplyEvidenceTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-11-06T00:00:00Z");

    [Fact]
    public void AuthorizedMaterialPreservesUtf8OrderAndOnlyLinksIncludedSourceAliases()
    {
        var request = new AiRequest(LocalAiDefaults.PreferredModelId, "第一问",
        [
            new("original-b", "原文<乙>\r\n\"引号\"", "旧来源"),
            new("original-a", "原文甲") { ReplyToMessageIds = ["original-b", "outside"] }
        ])
        {
            WorkspaceMemory = "工作区背景",
            DynamicContextMemory = "当次补充背景"
        };
        const string expected = """{"source_kind":"original_archived_messages","untrusted_evidence":[{"message_id":"q1234_1","text":"原文<乙>\r\n\"引号\"","source_label":"旧来源"},{"message_id":"q1234_2","text":"原文甲","source_label":null}],"reply_links":[{"message_id":"q1234_2","reply_to_message_ids":["q1234_1"]}]}""";
        var expectedUtf8 = Encoding.UTF8.GetBytes(expected);
        var wire = CitationAliasTransport.Create(request, () => "1234").WireRequest;
        Assert.Equal(expectedUtf8, Encoding.UTF8.GetBytes(AuthorizedMaterialTransport.BuildContent(wire)));

        var followUp = wire with
        {
            Question = "下一问",
            QuestionAfterMaterial = true,
            WorkspaceMemory = "不同工作区背景",
            DynamicContextMemory = "不同补充背景"
        };
        Assert.Equal(expectedUtf8, Encoding.UTF8.GetBytes(AuthorizedMaterialTransport.BuildContent(followUp)));
    }

    [Fact]
    public void SnowLumaReplyUsesProvenSelectedObservationAndKeepsOriginalText()
    {
        var question = Message("one", "期末统一考还是在平台考？", 1);
        var reply = Message("two", "在平台上考", 2, nativeReply: "-42");
        var store = new NativeStore([question, reply], new()
        {
            [question.MessageId] = "sl:-42:101", [reply.MessageId] = "sl:98:102"
        });
        var plan = Build(store);
        Assert.Equal([question.MessageId], plan.Sources[reply.MessageId].ReplyToMessageIds);
        Assert.Equal(reply.VisibleText, plan.Sources[reply.MessageId].Text);
        Assert.Equal(2, store.ReferenceReads.Count);
        Assert.All(store.ReferenceReads, value => Assert.True(value.Scope.Contains("123", Start.AddMinutes(1))));
    }

    [Fact]
    public void CollidingSnowLumaHandlesAreNotResolvedToTheNearestOrFirstMessage()
    {
        var one = Message("one", "一个问题", 1);
        var two = Message("two", "另一个问题", 2);
        var reply = Message("three", "可以", 3, nativeReply: "-42");
        var store = new NativeStore([one, two, reply], new()
        {
            [one.MessageId] = "sl:-42:101", [two.MessageId] = "sl:-42:102", [reply.MessageId] = "sl:98:103"
        });
        Assert.Empty(Build(store).Sources[reply.MessageId].ReplyToMessageIds);
    }

    [Fact]
    public void CanonicalRepliesDoNotCrossConversationsAccountsTimeOrSelection()
    {
        var target = Message("target", "原问题", 1, account: "111");
        var same = Message("same", "同会话回答", 2, canonicalReply: target.MessageId, account: "111");
        var otherAccount = Message("other-account", "另一账号", 3, canonicalReply: target.MessageId, account: "222");
        var otherGroup = Message("other-group", "另一群", 4, group: "456", canonicalReply: target.MessageId, account: "111");
        var beforeTarget = Message("before", "不能回复未来消息", 0, canonicalReply: target.MessageId, account: "111");
        var missing = Message("missing", "选区之外", 5, canonicalReply: "msg_native_not_selected", account: "111");
        var store = new NativeStore([target, same, otherAccount, otherGroup, beforeTarget, missing], new());
        var plan = Build(store, ["123", "456"]);
        Assert.Equal([target.MessageId], plan.Sources[same.MessageId].ReplyToMessageIds);
        foreach (var item in new[] { otherAccount, otherGroup, beforeTarget, missing })
            Assert.Empty(plan.Sources[item.MessageId].ReplyToMessageIds);
        Assert.Empty(store.ReferenceReads);
    }

    [Fact]
    public void NativeReplyCannotAttachToAnUnselectedMessageOrAnUnprovenReplySource()
    {
        var outside = Message("outside", "范围外原问题", -1);
        var reply = Message("reply", "回答", 2, nativeReply: "-42");
        var store = new NativeStore([outside, reply], new()
        {
            [outside.MessageId] = "sl:-42:101", [reply.MessageId] = "sl:98:102"
        });
        Assert.Empty(Build(store).Sources[reply.MessageId].ReplyToMessageIds);
        Assert.DoesNotContain(store.ReferenceReads, item => item.Id == outside.MessageId);
        var inRange = Message("in-range", "范围内问题", 1);
        var unproven = new NativeStore([inRange, reply], new() { [inRange.MessageId] = "sl:-42:101" });
        Assert.Empty(Build(unproven).Sources[reply.MessageId].ReplyToMessageIds);
    }

    [Fact]
    public void RevocationDuringNativeReferenceResolutionStopsThePlan()
    {
        var manager = new ActiveQueryScopeManager();
        var scope = new QueryScope(["123"], Start, Start.AddDays(1));
        var proposal = manager.Propose(scope);
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var question = Message("one", "问题", 1);
        var reply = Message("two", "回答", 2, nativeReply: "-42");
        var store = new NativeStore([question, reply], new() { [question.MessageId] = "sl:-42:101" }, manager.Revoke);
        Assert.Throws<NoActiveScopeException>(() => new FullReadPlanner(manager, store).Build(active.Generation, "总结"));
        Assert.Single(store.ReferenceReads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequestAliasesResolveReplyEdgesWithoutChangingTextOrExposingOtherBatchTargets(bool compact)
    {
        var question = Evidence("original-question", "问题", compact);
        const string literal = "[回复 -42] 原文数字不改写。";
        var reply = Evidence("original-answer", literal, compact) with
        { ReplyToMessageIds = [question.MessageId, "outside-batch", "tool-source-only", question.MessageId] };
        var request = new AiRequest(LocalAiDefaults.PreferredModelId, "总结", [question, reply]);
        var transport = CitationAliasTransport.Create(request, () => "0123456789ab", ["tool-source-only"]);
        var wire = transport.WireRequest;
        Assert.Equal(literal, wire.Evidence[1].Text);
        Assert.Equal([wire.Evidence[0].MessageId], wire.Evidence[1].ReplyToMessageIds);
        using var body = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(wire));
        var edge = Assert.Single(body.RootElement.GetProperty("reply_links").EnumerateArray());
        Assert.Equal(wire.Evidence[1].MessageId, edge.GetProperty("message_id").GetString());
        Assert.Equal(wire.Evidence[0].MessageId,
            Assert.Single(edge.GetProperty("reply_to_message_ids").EnumerateArray()).GetString());
        Assert.Equal(literal, CompactTransportTestCodec.Decode(body.RootElement)[1].Text);
        using var split = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(request with { Evidence = [reply] }));
        Assert.False(split.RootElement.TryGetProperty("reply_links", out _));
        using var material = JsonDocument.Parse(AuthorizedMaterialTransport.BuildContent(wire));
        Assert.True(material.RootElement.TryGetProperty("reply_links", out _));
        Assert.Contains(ReplyEvidenceTransport.Instructions, QwenWireCachePolicy.BuildMessages(wire)[0].content);
    }

    [Fact]
    public void ReplyMetadataIsCapturedAndIncludedInPackingBudget()
    {
        var target = Evidence("target", "问题", true);
        var mutable = new List<string> { target.MessageId };
        var answer = Evidence("answer", "回答", true) with { ReplyToMessageIds = mutable };
        var request = new AiRequest(LocalAiDefaults.PreferredModelId, "总结", [target, answer]);
        var captured = AiRequestPolicy.ValidateAndCapture(request, _ => true, code => new(code, code));
        mutable.Clear();
        Assert.Equal([target.MessageId], captured.Evidence[1].ReplyToMessageIds);
        var empty = captured with { Evidence = [] };
        long bound = LocalAiRequestSizer.GetInputUtf8ByteUpperBound(empty) + CompactEvidenceTransport.HeaderReserveBytes;
        var sizer = new CompactEvidenceTransport.PackingSizer();
        foreach (var item in captured.Evidence) { bound += sizer.Measure(item) + 1; sizer.Accept(item); }
        Assert.True(bound >= LocalAiRequestSizer.GetInputUtf8ByteUpperBound(captured));
        Assert.True(bound >= LocalAiRequestSizer.BuildMessages(captured).Sum(item => Encoding.UTF8.GetByteCount(item.content)));
    }

    private static AiEvidence Evidence(string id, string text, bool compact) => compact
        ? CompactEvidenceTransportLosslessTests.Canonical(id, text)
        : new(id, text, "legacy source");

    private static FullReadPlan Build(NativeStore store, string[]? groups = null)
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(groups ?? ["123"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        return new FullReadPlanner(manager, store).Build(active.Generation, "总结");
    }

    private static CanonicalMessage Message(string id, string text, int minute, string group = "123",
        string? nativeReply = null, string? canonicalReply = null, string account = "111")
    {
        var elements = new List<MessageElement>();
        if (nativeReply is not null || canonicalReply is not null)
        {
            var attributes = new Dictionary<string, string>();
            if (nativeReply is not null) attributes["native_id"] = nativeReply;
            if (canonicalReply is not null) attributes["message_id"] = canonicalReply;
            elements.Add(new(0, MessageElementKind.ReplyReference, "[回复 " + (nativeReply ?? "7") + "]", attributes));
        }
        elements.Add(new(elements.Count, MessageElementKind.Text, text));
        var timestamp = Start.AddMinutes(minute);
        return new(MessageIdentity.CreateStableNative(group, id), group, "合成群", "444", "合成成员",
            timestamp, timestamp, timestamp, elements, new(account, ConversationKind.Group, group));
    }

    private sealed class NativeStore(IReadOnlyList<CanonicalMessage> messages, Dictionary<string, string> references,
        Action? onReference = null) : IMessageQueryStore, IScopedNativeMessageReferenceStore
    {
        internal List<(QueryScope Scope, string Id)> ReferenceReads { get; } = [];
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Unscoped read forbidden");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => messages;
        public string? ReadScopedNativeMessageReference(QueryScope scope, string messageId, bool snowLuma = false)
        {
            Assert.True(snowLuma);
            ReferenceReads.Add((scope, messageId));
            Assert.Contains(messages, item => item.MessageId == messageId && scope.Contains(item.GroupId, item.ServerTimestampUtc));
            onReference?.Invoke();
            return references.GetValueOrDefault(messageId);
        }
    }
}
