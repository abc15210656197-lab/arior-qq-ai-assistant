using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AnswerSourceIntegrationTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");
    private const string Model = "gpt-6.1-sol";

    [Fact]
    public void FactoryPreservesGroupSenderTimeAndOrderedFileLinkImageDescriptors()
    {
        var message = Message("resources",
            new MessageElement(0, MessageElementKind.Text, "请核对以下资源："),
            Element(1, MessageElementKind.File, "[文件 开学安排（修订版）.pdf]", "https://files.example.test/schedule.pdf"),
            Element(2, MessageElementKind.Link, "学校通知", "https://campus.example.test/notice"),
            Element(3, MessageElementKind.Image, "[图片]", "https://images.example.test/notice.jpg"),
            new MessageElement(4, MessageElementKind.Mention, "@合成同学"));

        var metadata = AiSourceMetadataFactory.Create(message);

        Assert.Equal(message.GroupDisplayName, metadata.GroupDisplayName);
        Assert.Equal(message.SenderDisplayName, metadata.SenderDisplayName);
        Assert.Equal(message.ServerTimestampUtc, metadata.ServerTimestampUtc);
        Assert.Collection(metadata.Resources,
            file => Assert.Equal(new AiSourceResource("开学安排（修订版）.pdf",
                "https://files.example.test/schedule.pdf", "群文件", 1), file),
            link => Assert.Equal(new AiSourceResource("学校通知",
                "https://campus.example.test/notice", "网页"), link),
            image => Assert.Equal(new AiSourceResource("[图片]",
                "https://images.example.test/notice.jpg", "图片", 3), image));
    }

    [Theory]
    [InlineData("[文件 选课指南.xlsx]", "选课指南.xlsx")]
    [InlineData("[文件 多 个 空格.docx]", "多 个 空格.docx")]
    [InlineData("直接文件名.pdf", "直接文件名.pdf")]
    [InlineData("[文件 未闭合.pdf", "[文件 未闭合.pdf")]
    public void FactoryExtractsOnlyCompleteCanonicalFilePlaceholder(string text, string expectedTitle)
    {
        var metadata = AiSourceMetadataFactory.Create(Message("filename",
            new MessageElement(0, MessageElementKind.File, text)));

        var resource = Assert.Single(metadata.Resources);
        Assert.Equal(expectedTitle, resource.Title);
        Assert.Equal("群文件", resource.Kind);
        Assert.Null(resource.Url);
    }

    [Theory]
    [InlineData(MessageElementKind.File, "[文件 无下载地址.pdf]", "无下载地址.pdf", "群文件")]
    [InlineData(MessageElementKind.Link, "未保存地址的网页", "未保存地址的网页", "网页")]
    [InlineData(MessageElementKind.Image, "[图片]", "[图片]", "图片")]
    public void FactoryKeepsResourceWithMissingUrlWithoutInventingOne(MessageElementKind kind,
        string text, string expectedTitle, string expectedKind)
    {
        var metadata = AiSourceMetadataFactory.Create(Message("missing-url",
            new MessageElement(0, kind, text, new Dictionary<string, string> { ["file_id"] = "synthetic-id" })));

        Assert.Equal(new AiSourceResource(expectedTitle, null, expectedKind, kind == MessageElementKind.Link ? null : 0), Assert.Single(metadata.Resources));
    }

    [Fact]
    public void AnswerAttachmentMatchesAnExactPositionAndRejectsAmbiguousLegacyTitles()
    {
        var first = Element(0, MessageElementKind.File, "[文件 讲义.pdf]", "https://files.example.test/first");
        var second = Element(1, MessageElementKind.File, "[文件 讲义.pdf]", "https://files.example.test/second");
        var source = Message("repeated-filename", first, second);
        var attachment = new PresentationAttachment(source.MessageId, 1, "讲义.pdf", false);

        Assert.Same(second, LiveDesktopSession.MatchAnswerAttachment(source, attachment));
        Assert.Null(LiveDesktopSession.MatchAnswerAttachment(source, attachment with { ElementPosition = null }));
        Assert.Null(LiveDesktopSession.MatchAnswerAttachment(source, attachment with { MessageId = "other-message" }));
        Assert.Null(LiveDesktopSession.MatchAnswerAttachment(source, attachment with { IsImage = true }));
        Assert.Null(LiveDesktopSession.MatchAnswerAttachment(source, attachment with { Title = "另一份讲义.pdf" }));
    }

    [Fact]
    public void FactoryDoesNotTreatMessageTextMentionOrReplyAsDownloadableResources()
    {
        var message = Message("plain-text",
            new MessageElement(0, MessageElementKind.Text, "https://campus.example.test/in-plain-text"),
            new MessageElement(1, MessageElementKind.Mention, "@合成同学"),
            new MessageElement(2, MessageElementKind.ReplyReference, "[回复]"));

        Assert.Empty(AiSourceMetadataFactory.Create(message).Resources);
    }

    [Fact]
    public async Task FullServicePublishesOnlyActuallyCitedSourcesWithTheirLocalMetadata()
    {
        var first = Message("cited-file",
            new MessageElement(0, MessageElementKind.Text, "请查看通知。"),
            Element(1, MessageElementKind.File, "[文件 课程安排.pdf]", "https://files.example.test/course.pdf"));
        var unreferenced = Message("not-cited",
            new MessageElement(0, MessageElementKind.Text, "这条没有被回答引用。"));
        var second = Message("cited-link",
            new MessageElement(0, MessageElementKind.Text, "活动时间以网页为准。"),
            Element(1, MessageElementKind.Link, "活动通知", "https://campus.example.test/event"));
        var fixture = Create([first, unreferenced, second]);
        var client = new SyntheticClient(_ => Findings(
            Finding("先看活动网页。", second.MessageId, "活动时间以网页为准。"),
            Finding("再看课程文件。", first.MessageId, "请查看通知。"),
            Finding("重复核对活动网页。", second.MessageId, "活动时间以网页为准。")));

        var result = await new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Generation, Model, "课程文件和活动通知在哪里？");

        var extraction = Assert.Single(client.Requests);
        Assert.True(FullReadReviewTestReply.IsExtraction(extraction));
        Assert.Equal(3, extraction.Evidence.Count);
        Assert.Equal(3, result.ProcessedMessages);
        Assert.Equal(1, result.RequestCount);
        Assert.Equal(new[] { second.MessageId, first.MessageId },
            result.SourceEvidence.Select(source => source.MessageId));
        Assert.DoesNotContain(result.SourceEvidence, source => source.MessageId == unreferenced.MessageId);
        Assert.Collection(result.SourceEvidence,
            source => AssertSource(source, second, "活动通知", "https://campus.example.test/event", "网页"),
            source => AssertSource(source, first, "课程安排.pdf", "https://files.example.test/course.pdf", "群文件"));

        var reviewed = await Assert.IsType<FullReadReviewSnapshot>(result.ReviewSnapshot).ReviewAsync();
        Assert.Single(client.Requests, request => request.IsEvidenceReview);
        Assert.Equal(result.SourceEvidence, reviewed.SourceEvidence);
        Assert.Equal(result.Citations, reviewed.Citations);
    }

    [Theory]
    [InlineData("通知是什么？", false)]
    [InlineData("改到哪天了？", true)]
    public async Task FullServiceNoFindingsUsesTheSearchContextWithoutPublishingSources(
        string question, bool hasAuthorizedPreviousTurn)
    {
        var answer = hasAuthorizedPreviousTurn
            ? "这段聊天没有确认说明会改到哪天，可以核对群公告。"
            : "选定的聊天记录里没有通知，可以核对群公告。";
        const string text = "合成闲聊";
        const string attachmentText = "合成附件正文";
        const string previousQuestion = "实习说明会的改期通知发了吗？";
        const string previousAnswer = "先前回答中的独立内容";
        const string workspaceMemory = "合成工作区记忆";
        const string dynamicMemory = "合成群聊记忆";
        var fixture = Create([Message("not-relevant", new MessageElement(0, MessageElementKind.Text, text),
            Element(1, MessageElementKind.Image, "[合成图片]", "https://images.example.test/uncited.jpg"))]);
        var attachmentId = "attachment_" + new string('a', 64) + "_p1";
        AiConversationTurn[] turns = hasAuthorizedPreviousTurn ? [new(previousQuestion, previousAnswer)] : [];
        var client = new SyntheticClient(request => request.FullReadResponse == FullReadResponseKind.NoFindingsAnswer
            ? Completed(JsonSerializer.Serialize(new { answer }))
            : Findings());

        var result = await new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Generation, Model, question,
                conversationTurns: turns, workspaceMemory: workspaceMemory,
                dynamicContextMemory: dynamicMemory,
                attachmentEvidence: [new(attachmentId, attachmentText, "用户附件 · 合成资料.pdf · 第 1 页")]);

        var extraction = Assert.Single(client.Requests, FullReadReviewTestReply.IsExtraction);
        Assert.Contains(extraction.Evidence, item => item.Text.Contains(text, StringComparison.Ordinal));
        Assert.Contains(extraction.Evidence, item => item.Text == attachmentText);
        Assert.Equal(turns, extraction.ConversationTurns);
        Assert.DoesNotContain(client.Requests, request => request.IsEvidenceReview);
        Assert.Null(result.ReviewSnapshot);
        var finalRequest = Assert.Single(client.Requests, request => request.FullReadResponse == FullReadResponseKind.NoFindingsAnswer);
        Assert.Same(finalRequest, client.Requests[^1]);
        using var context = JsonDocument.Parse(finalRequest.Question);
        Assert.Equal(question, context.RootElement.GetProperty("user_question").GetString());
        Assert.Equal(hasAuthorizedPreviousTurn ? previousQuestion : null,
            context.RootElement.GetProperty("previous_user_question").GetString());
        var scope = context.RootElement.GetProperty("reading_scope").GetString();
        Assert.Contains("2026年10月12日", scope, StringComparison.Ordinal);
        Assert.Contains("2026年10月13日", scope, StringComparison.Ordinal);
        Assert.Contains("合成课程群", scope, StringComparison.Ordinal);
        var coverage = context.RootElement.GetProperty("coverage");
        Assert.Equal(1, coverage.GetProperty("archived_messages").GetInt32());
        Assert.Equal(1, coverage.GetProperty("archived_messages_with_text").GetInt32());
        Assert.Equal(1, coverage.GetProperty("extra_material_units").GetInt32());
        Assert.Equal(0, coverage.GetProperty("delivered_visual_sources").GetInt32());
        Assert.Equal(0, coverage.GetProperty("read_file_text_sources").GetInt32());
        Assert.Empty(finalRequest.Evidence);
        Assert.Empty(finalRequest.SourceMessageIds ?? []);
        Assert.Empty(finalRequest.ConversationTurns);
        Assert.Null(finalRequest.WorkspaceMemory);
        Assert.Null(finalRequest.DynamicContextMemory);
        Assert.Null(finalRequest.AppendSession);
        Assert.False(finalRequest.EnablePublicWeb);
        Assert.False(finalRequest.AllowPublicWebRoute);
        var input = LocalAiRequestSizer.BuildUserContent(finalRequest);
        Assert.DoesNotContain(text, input, StringComparison.Ordinal);
        Assert.DoesNotContain(attachmentText, input, StringComparison.Ordinal);
        Assert.DoesNotContain("uncited.jpg", input, StringComparison.Ordinal);
        Assert.DoesNotContain(previousAnswer, input, StringComparison.Ordinal);
        Assert.DoesNotContain(workspaceMemory, input, StringComparison.Ordinal);
        Assert.DoesNotContain(dynamicMemory, input, StringComparison.Ordinal);
        Assert.Equal(2, result.RequestCount);
        Assert.Equal(2, result.ProcessedMessages);
        Assert.Equal(answer, result.Completion.Answer);
        Assert.Empty(result.SourceEvidence);
        Assert.Empty(result.Citations);
    }

    [Fact]
    public async Task ArrangementCannotDropCitedSourcesOrTheirLocalMetadata()
    {
        var messages = Enumerable.Range(0, 15).Select(index => Message($"merge-{index}",
            new MessageElement(0, MessageElementKind.Text, new string('a', 1800)),
            Element(1, MessageElementKind.Link, $"合成通知{index}", $"https://campus.example.test/{index}"))).ToArray();
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group-a"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var planner = new FullReadPlanner(manager, new SyntheticStore(messages), 26_000);
        var client = new SyntheticClient(request =>
        {
            if (FullReadReviewTestReply.IsExtraction(request))
                return Findings(request.Evidence.Where(source => !source.IsReadOnlyOverlapContext).Select(source =>
                    Finding("合成通知", source.MessageId, new string('a', 32))).ToArray());

            Assert.Equal(FullReadResponseKind.Arrangement, request.FullReadResponse);
            Assert.Empty(request.SourceMessageIds!);
            using var firstFinding = JsonDocument.Parse(request.Evidence[0].Text);
            return Completed(JsonSerializer.Serialize(new
            {
                sections = new[] { new
                {
                    title = "只编排第一项",
                    finding_ids = new[] { firstFinding.RootElement.GetProperty("finding_id").GetString()! }
                } }
            }));
        });

        var result = await new FullReadAiService(client, planner)
            .AnswerAsync(active.Generation, Model, "总结通知");

        var extractionCount = client.Requests.Count(FullReadReviewTestReply.IsExtraction);
        Assert.True(extractionCount > 1);
        Assert.DoesNotContain(client.Requests, request => request.IsEvidenceReview);
        Assert.Contains(client.Requests, request => request.FullReadResponse == FullReadResponseKind.Arrangement);
        Assert.Equal(messages.Select(message => message.MessageId).Order(),
            result.SourceEvidence.Select(source => source.MessageId).Order());
        Assert.Equal(messages.Length, result.FindingCount);
        Assert.Equal(result.FindingCount, result.PresentedFindingCount);
        foreach (var source in result.SourceEvidence)
        {
            var original = Assert.Single(messages, message => message.MessageId == source.MessageId);
            AssertSource(source, original, original.Elements[1].Text!, original.Elements[1].Attributes["url"], "网页");
        }
        Assert.Equal(messages.Length, result.ProcessedMessages);
    }

    [Fact]
    public async Task FullServiceEmptyScopeResultHasNoSourcesAndDoesNotCallModel()
    {
        var fixture = Create([]);
        var client = new SyntheticClient(_ => throw new InvalidOperationException("Must not call model."));

        var result = await new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Generation, Model, "总结");

        Assert.Empty(client.Requests);
        Assert.Empty(result.SourceEvidence);
        Assert.Empty(result.Citations);
        Assert.Equal(0, result.RequestCount);
    }

    [Fact]
    public async Task FullServiceUnparsedFileOnlyResultDoesNotPublishUncitedResourceCards()
    {
        var fixture = Create([Message("file-only", Element(0, MessageElementKind.File,
            "[文件 尚未解析.pdf]", "https://files.example.test/unparsed.pdf"))]);
        var client = new SyntheticClient(_ => throw new InvalidOperationException("Must not call model."));

        var result = await new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Generation, Model, "总结文件正文");

        Assert.Empty(client.Requests);
        Assert.Empty(result.SourceEvidence);
        Assert.Empty(result.Citations);
        Assert.Equal("local_no_text", result.Completion.FinishReason);
    }

    [Fact]
    public void LocalDisplayMetadataDoesNotChangeSerializedModelInputSize()
    {
        var original = new AiEvidence("synthetic-message", "只允许发送这段正文", "相同出处标签");
        var metadata = new AiSourceMetadata("本机专用群名" + new string('群', 100), "本机专用发送者",
            Start, [new AiSourceResource(new string('附', 1000) + ".pdf",
                "https://local-display.example.test/never-send-this-resource", "群文件")]);
        var request = new AiRequest(Model, "合成问题", [original]);
        var withLocalMetadata = request with { Evidence = [original with { Metadata = metadata }] };

        Assert.Equal(LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request),
            LocalAiRequestSizer.GetInputUtf8ByteUpperBound(withLocalMetadata));
    }

    private static void AssertSource(AiEvidence source, CanonicalMessage message,
        string title, string url, string kind)
    {
        Assert.Equal(message.MessageId, source.MessageId);
        Assert.Equal(message.VisibleText, source.Text);
        Assert.Contains(message.MessageId, source.SourceLabel!, StringComparison.Ordinal);
        var metadata = Assert.IsType<AiSourceMetadata>(source.Metadata);
        Assert.Equal(message.GroupDisplayName, metadata.GroupDisplayName);
        Assert.Equal(message.SenderDisplayName, metadata.SenderDisplayName);
        Assert.Equal(message.ServerTimestampUtc, metadata.ServerTimestampUtc);
        Assert.Equal(new AiSourceResource(title, url, kind, kind == "群文件" ? 1 : null), Assert.Single(metadata.Resources));
    }

    private static MessageElement Element(int position, MessageElementKind kind, string text, string url) =>
        new(position, kind, text, new Dictionary<string, string> { ["url"] = url });

    private static CanonicalMessage Message(string id, params MessageElement[] elements) =>
        new(MessageIdentity.CreateStableNative("group-a", id), "group-a", "合成课程群", "synthetic-student",
            "合成同学", Start.AddMinutes(1), Start.AddMinutes(1), Start.AddMinutes(1), elements);

    private static FullReadFinding Finding(string text, string messageId, string quote) =>
        new("fixture", text, [new FullReadFindingSource(messageId, quote)]);

    private static AiCompletion Findings(params FullReadFinding[] findings) => Completed(JsonSerializer.Serialize(new
    {
        findings = findings.Select(finding => new
        {
            text = finding.Text,
            sources = finding.Sources.Select(source => new { message_id = source.MessageId, quote = source.Quote })
        }),
        sections = Array.Empty<object>()
    }));

    private static AiCompletion Completed(string answer) => new(answer, AiCompletionStatus.Completed, "stop");

    private static (FullReadPlanner Planner, Guid Generation) Create(IReadOnlyList<CanonicalMessage> messages)
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group-a"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        return (new FullReadPlanner(manager, new SyntheticStore(messages)), active.Generation);
    }

    private sealed class SyntheticStore(IReadOnlyList<CanonicalMessage> messages) : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() =>
            throw new InvalidOperationException("Unscoped reads are forbidden.");

        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => messages;
    }

    private sealed class SyntheticClient(Func<AiRequest, AiCompletion> complete) : ILocalAiClient
    {
        public List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new AiModel(Model)]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (request.IsEvidenceReview) return Task.FromResult(FullReadReviewTestReply.NoChanges(request));
            return Task.FromResult(complete(request));
        }
    }
}
