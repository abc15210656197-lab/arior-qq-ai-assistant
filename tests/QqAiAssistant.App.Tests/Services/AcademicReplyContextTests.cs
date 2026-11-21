using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicReplyContextTests
{
    private static readonly DateTimeOffset Sent = DateTimeOffset.Parse("2026-11-12T09:52:33Z");

    [Fact]
    public void NativeReplyResolvesToTheQuestionWithoutChangingOriginalText()
    {
        var question = Message("question", "考试什么时候出分呢？", Sent.AddMinutes(-2));
        var answer = Message("answer", "没有，下周出", Sent, nativeReply: "1343142132");
        var unrelated = Message("other", "面试下周举行", Sent.AddSeconds(-2));
        var store = new NativeStore(new()
        {
            [question.MessageId] = "sl:1343142132:101",
            [answer.MessageId] = "sl:98:102",
            [unrelated.MessageId] = "sl:99:103"
        });

        var context = Select(answer, [question, unrelated], store);
        var linked = Assert.Single(context, item => item.IsExplicitReplyContext);
        Assert.Equal(question.MessageId, linked.Source.MessageId);
        Assert.False(linked.IsBackgroundOnlyContext);
        Assert.Equal(question.VisibleText, linked.Text);
        Assert.Equal("没有，下周出", AcademicNoticeContextSelector.PlainText(answer));
        Assert.False(answer.Elements[0].Attributes.ContainsKey("message_id"));
        Assert.DoesNotContain(context, item => item.Source.MessageId == unrelated.MessageId);
    }

    [Fact]
    public void CollidingHandlesDoNotTurnNearbyQuestionsIntoProvenReplies()
    {
        var one = Message("one", "考试成绩什么时候出？", Sent.AddMinutes(-2));
        var two = Message("two", "面试结果什么时候出？", Sent.AddMinutes(-1));
        var answer = Message("answer", "下周", Sent, nativeReply: "7");
        var store = new NativeStore(new()
        {
            [one.MessageId] = "sl:7:101", [two.MessageId] = "sl:7:102", [answer.MessageId] = "sl:98:103"
        });
        Assert.All(Select(answer, [one, two], store), item => Assert.False(item.IsExplicitReplyContext));
    }

    [Fact]
    public void FollowsTheQuotedParentOutsideNeighborsAndKeepsItsOwnParentAsBackground()
    {
        var anchor = Message("anchor", "请尽快入场", Sent, nativeReply: "88");
        var parent = Message("parent", "来参加读书分享会", Sent.AddHours(-28), nativeReply: "71");
        var earlier = Message("earlier", "报名安排在周一", Sent.AddDays(-3), nativeReply: "61");
        var store = new ReplyArchive(new() { [anchor.MessageId] = parent, [parent.MessageId] = earlier });
        var scope = new QueryScope([anchor.GroupId], Sent.AddDays(-5), Sent.AddDays(1), true);
        var context = AcademicReplyContext.Select(anchor, "兴趣群", [], scope, store, 8_000, () => { });
        var direct = Assert.Single(context, row => row.IsExplicitReplyContext);
        Assert.Equal(parent.MessageId, direct.Source.MessageId);
        Assert.Equal([earlier.MessageId], direct.ArchiveReplyIds);
        var ancestor = Assert.Single(context, row => row.IsReplyAncestorContext);
        Assert.Equal(earlier.MessageId, ancestor.Source.MessageId);
        Assert.True(ancestor.IsBackgroundOnlyContext);
        Assert.Equal(anchor.MessageId, ancestor.LinkedMaterialAnchorId);
        Assert.Equal([anchor.MessageId, parent.MessageId], store.Reads);
    }

    [Fact]
    public void TextlessQuotedShareRetainsItsSourceWithoutSupplyingInventedEvidence()
    {
        var anchor = Message("anchor", "请进场", Sent, nativeReply: "31");
        var parent = Message("parent", "参加无障碍工作坊", Sent.AddHours(-26), nativeReply: "27");
        var share = Share("article");
        var unrelated = Share("other-article");
        var store = new ReplyArchive(new() { [anchor.MessageId] = parent, [parent.MessageId] = share });
        var scope = new QueryScope([anchor.GroupId], Sent.AddDays(-7), Sent.AddDays(1), true);
        var context = AcademicReplyContext.Select(anchor, "通知群", [unrelated], scope, store, 8_000, () => { });
        var carrier = Assert.Single(context, row => row.IsReplyAncestorContext);
        Assert.Equal(share.MessageId, carrier.Source.MessageId);
        Assert.Empty(carrier.Text);
        Assert.Equal(anchor.MessageId, carrier.LinkedMaterialAnchorId);
        Assert.DoesNotContain(context, row => row.Source.MessageId == unrelated.MessageId);

        CanonicalMessage Share(string id)
        {
            var row = Message(id, "卡片", Sent.AddDays(-3));
            return new(row.Identity, row.GroupId, row.GroupDisplayName, row.SenderId, row.SenderDisplayName,
                row.ServerTimestampUtc, row.FirstObservedAtUtc, row.LastObservedAtUtc,
                [new(0, MessageElementKind.Unknown, "[未解析消息段]", new Dictionary<string, string> { ["segment_type"] = "json" })],
                row.Conversation);
        }
    }

    [Fact]
    public void AResolvedQuestionAlsoGuidesHistoricalContextInsteadOfACloserUnrelatedQuestion()
    {
        var question = Message("question", "这周末还有英语口语角吗？", Sent.AddHours(-4));
        var otherQuestion = Message("other-question", "理事面试是什么时候？", Sent.AddHours(-1));
        var history = Message("history", "英语口语角时间19:00，地点在活动室。", Sent.AddDays(-2));
        var answer = Message("answer", "有的，和之前安排一样，周六晚上在仙林。", Sent, nativeReply: "7");
        var store = new NativeStore(new()
        {
            [question.MessageId] = "sl:7:101", [answer.MessageId] = "sl:98:102",
            [otherQuestion.MessageId] = "sl:99:103", [history.MessageId] = "sl:100:104"
        });
        var context = AcademicReplyContext.Select(answer, "英语社团群", [question, otherQuestion, history],
            new QueryScope(["123"], Sent.AddDays(-3), Sent.AddDays(1), allowContext: true), store, 8_000, () => { });
        Assert.True(Assert.Single(context, item => item.Source.MessageId == question.MessageId).IsExplicitReplyContext);
        Assert.True(Assert.Single(context, item => item.Source.MessageId == history.MessageId).IsHistoricalReferenceContext);
        Assert.False(Assert.Single(context, item => item.Source.MessageId == history.MessageId).IsBackgroundOnlyContext);
    }

    [Fact]
    public async Task AdjacentQuestionWithoutAnExplicitReplyCanSupplyTheSubjectButNotAnExactDate()
    {
        var question = Message("question", "信物出成绩了吗", DateTimeOffset.Parse("2026-11-12T08:40:20Z"));
        var answer = Message("answer", "没有，下周出", Sent);
        var context = Select(answer, [question], new NativeStore(new()));
        var preceding = Assert.Single(context);
        Assert.True(preceding.IsBackgroundOnlyContext);
        Assert.False(preceding.IsExplicitReplyContext);
        var notice = new AcademicNotice(new(answer.MessageId, answer.GroupId, "2026级信物群", Sent),
            "没有，下周出", Context: context);
        const string response = """
            [{"source":"m1","items":[{"title":"下周出","display_title":"信物成绩公布",
            "display_title_sources":[{"source":"m1","quote":"没有，下周出"},{"source":"m2","quote":"信物出成绩了吗"}],
            "summary":"信物成绩尚未公布，原答复为下周公布，具体日期未定。",
            "kind":"event","evidence":"没有，下周出","change":"create","group_course":"信物",
            "needs_review":true,"review_reason":"具体公布日期未说明。"}]}]
            """;
        var result = Assert.Single((await new AcademicNoticeExtractor(new Client(response)).ExtractAsync([notice]))[answer.MessageId]);
        Assert.Equal("信物成绩公布", result.DisplayTitle);
        Assert.Contains("下周", result.Details);
        Assert.Null(result.Date);
        Assert.Null(result.Time);
        Assert.Null(result.ScheduleEvidence);
    }

    [Theory]
    [InlineData("信物成绩预计下周公布，具体日期未定。", true)]
    [InlineData("信物成绩预计下月公布，具体日期未定。", false)]
    [InlineData("信物成绩预计下周三公布。", false)]
    [InlineData("信物成绩预计明天公布。", false)]
    public async Task SummaryIsPreservedWhileUnverifiedDateLanguageIsFlagged(string summary, bool supported)
    {
        const string text = "信物成绩下周出。";
        var response = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { new
        { title = "信物成绩", kind = "event", evidence = text, change = "create", summary } } } });
        var notice = new AcademicNotice(new("answer", "123", "课程群", Sent), text);
        var result = Assert.Single((await new AcademicNoticeExtractor(new Client(response)).ExtractAsync([notice]))["answer"]);
        Assert.Equal(summary, result.Details);
        if (!supported)
        {
            Assert.True(result.NeedsReview);
            Assert.Contains("摘要", result.ReviewReason);
        }
        else Assert.DoesNotContain("摘要", result.ReviewReason ?? string.Empty);
        Assert.Null(result.Date);
        Assert.Null(result.Time);
        Assert.Null(result.ScheduleEvidence);
    }

    [Fact]
    public void ReplyResolutionCannotReadOutsideTheAuthorizedTimeGroupOrAccount()
    {
        var outside = Message("outside", "时间范围外", Sent.AddDays(-2));
        var otherGroup = Message("other-group", "其他群", Sent.AddMinutes(-1), group: "456");
        var otherAccount = Message("other-account", "其他账号", Sent.AddMinutes(-1), account: "222");
        var answer = Message("answer", "可以", Sent, nativeReply: "7");
        var store = new NativeStore(new()
        {
            [outside.MessageId] = "sl:7:101", [otherGroup.MessageId] = "sl:7:102",
            [otherAccount.MessageId] = "sl:7:103", [answer.MessageId] = "sl:98:104"
        });
        Assert.Empty(Select(answer, [outside, otherGroup, otherAccount], store));
        Assert.Equal([answer.MessageId], store.Reads);
    }

    [Fact]
    public void CancellationDuringReferenceReadDoesNotReturnAResolvedContext()
    {
        var question = Message("question", "什么时候公布结果？", Sent.AddMinutes(-1));
        var answer = Message("answer", "下周", Sent, nativeReply: "7");
        using var cancellation = new CancellationTokenSource();
        var store = new NativeStore(new() { [question.MessageId] = "sl:7:101" }, cancellation.Cancel);
        Assert.Throws<OperationCanceledException>(() => AcademicReplyContext.Select(answer, "课程群", [question],
            Scope(), store, 8_000, cancellation.Token.ThrowIfCancellationRequested));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothExtractionModesTransportTheProvenReplyAndPreserveTheAnsweredSubject(bool community)
    {
        var question = Message("question", "考试什么时候出分呢？", Sent.AddMinutes(-2));
        var answer = Message("answer", "没有，下周出", Sent, nativeReply: "7");
        var store = new NativeStore(new()
        { [question.MessageId] = "sl:7:101", [answer.MessageId] = "sl:98:102" });
        var context = Select(answer, [question], store);
        var source = new AcademicSource(answer.MessageId, answer.GroupId, "信息物理课程群", Sent, IsCommunity: community);
        var notice = new AcademicNotice(source, AcademicNoticeContextSelector.PlainText(answer), Context: context);
        var client = new Client();
        var extractor = new AcademicNoticeExtractor(client);
        var results = community ? await extractor.ExtractCommunityAsync([notice]) : await extractor.ExtractAsync([notice]);

        var result = Assert.Single(results[answer.MessageId]);
        Assert.Equal("信息物理考试成绩公布", result.DisplayTitle);
        Assert.Equal("没有，下周出", result.Evidence);
        Assert.Null(result.Date); // A week is not one invented calendar date.
        var request = Assert.IsType<AiRequest>(client.Request);
        var evidence = Assert.Single(request.Evidence, item => item.AcademicContextFor is not null);
        Assert.True(evidence.AcademicExplicitReplyContext);
        Assert.Equal("m1", evidence.AcademicContextFor);
        Assert.True(AcademicExtractionWire.IsValid(request, request.Evidence, []));
        using var body = JsonDocument.Parse(AcademicExtractionWire.BuildUserContent(request, new JsonSerializerOptions()));
        var wire = body.RootElement.GetProperty("untrusted_evidence")[1];
        Assert.True(wire.GetProperty("explicit_reply").GetBoolean());
        Assert.False(wire.GetProperty("background_only").GetBoolean());
        Assert.Equal("考试什么时候出分呢？", wire.GetProperty("text").GetString());
        Assert.False(AcademicExtractionWire.IsValid(request, [request.Evidence[0],
            evidence with { AcademicBackgroundOnly = true }], []));
    }

    private static IReadOnlyList<AcademicNotice> Select(CanonicalMessage anchor,
        IReadOnlyList<CanonicalMessage> candidates, NativeStore store) =>
        AcademicReplyContext.Select(anchor, "信息物理课程群", candidates, Scope(), store, 8_000, () => { });

    private static QueryScope Scope() => new(["123"], Sent.AddDays(-1), Sent.AddDays(1), allowContext: true);

    private static CanonicalMessage Message(string id, string text, DateTimeOffset at, string? nativeReply = null,
        string group = "123", string account = "111")
    {
        var elements = new List<MessageElement>();
        if (nativeReply is not null)
            elements.Add(new(0, MessageElementKind.ReplyReference, "[回复 " + nativeReply + "]",
                new Dictionary<string, string> { ["native_id"] = nativeReply }));
        elements.Add(new(elements.Count, MessageElementKind.Text, text));
        return new(MessageIdentity.CreateStableNative(group, id), group, "合成群", "444", "合成成员", at, at, at,
            elements, new(account, ConversationKind.Group, group));
    }

    private sealed class ReplyArchive(Dictionary<string, CanonicalMessage> targets) : IMessageQueryStore, IAcademicReplyArchive
    {
        internal List<string> Reads { get; } = [];
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Unscoped read forbidden");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => throw new InvalidOperationException("No broad read");
        public IReadOnlyList<CanonicalMessage> ReadAcademicReplyTargets(QueryScope scope, CanonicalMessage anchor)
        {
            Reads.Add(anchor.MessageId);
            return targets.TryGetValue(anchor.MessageId, out var target) ? [target] : [];
        }
    }

    private sealed class NativeStore(Dictionary<string, string> references, Action? onRead = null)
        : IMessageQueryStore, IScopedNativeMessageReferenceStore
    {
        internal List<string> Reads { get; } = [];
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Unscoped read forbidden");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => throw new InvalidOperationException("No extra message read");
        public string? ReadScopedNativeMessageReference(QueryScope scope, string messageId, bool snowLuma = false)
        {
            Assert.True(snowLuma);
            Reads.Add(messageId);
            onRead?.Invoke();
            return references.GetValueOrDefault(messageId);
        }
    }

    private sealed class Client(string? response = null) : ILocalAiClient
    {
        internal AiRequest? Request { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            const string reply = """
                [{"source":"m1","items":[{"title":"下周出","display_title":"信息物理考试成绩公布",
                "display_title_sources":[{"source":"m1","quote":"没有，下周出"},{"source":"m2","quote":"考试什么时候出分呢？"}],
                "kind":"event","evidence":"没有，下周出","change":"create","group_course":"信息物理",
                "needs_review":true,"review_reason":"具体公布日期未说明。"}]}]
                """;
            return Task.FromResult(new AiCompletion(response ?? reply, AiCompletionStatus.Completed, "stop"));
        }
    }
}
