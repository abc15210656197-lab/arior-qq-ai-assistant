using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Synthetic attachment text only; no files, parser, network, QQ or model service.</summary>
public sealed class AttachmentFullReadTests
{
    private const string Model = "gpt-6.1-sol";
    private static readonly DateTimeOffset Start = new(2026, 10, 26, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task MixedMessagesAndAttachmentUnitsKeepTheirDistinctOriginsAndCounts()
    {
        var message = Message("notice", "课程材料见附件");
        var attachment = Attachment("page_2", "第二页：周五下午提交材料。", "用户附件 · 合成讲义.pdf · 第2页");
        var fixture = Create([message]);
        var plan = fixture.Planner.Build(fixture.Active.Generation, "总结", attachmentEvidence: [attachment]);

        Assert.Equal(1, plan.MessageCount);
        Assert.Equal(1, plan.TextMessageCount);
        Assert.Equal(1, plan.AttachmentUnitCount);
        Assert.Equal(2, plan.EvidenceUnitCount);
        Assert.Equal(new[] { message.MessageId, attachment.MessageId }, plan.Sources.Keys);
        Assert.Equal(attachment.SourceLabel, plan.Sources[attachment.MessageId].SourceLabel);

        var client = new Client();
        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "总结", attachmentEvidence: [attachment]);

        Assert.Equal(2, result.TotalMessages);
        Assert.Equal(2, result.ProcessedMessages);
        var original = Assert.Single(client.Requests);
        Assert.True(FullReadReviewTestReply.IsExtraction(original));
        Assert.Equal(new[] { message.MessageId, attachment.MessageId }, original.Evidence.Select(item => item.MessageId));
        Assert.Contains("1个附加材料单元", result.Notice, StringComparison.Ordinal);
        Assert.Contains(attachment.SourceLabel!, result.Citations, StringComparison.Ordinal);

        var reviewed = await Assert.IsType<FullReadReviewSnapshot>(result.ReviewSnapshot).ReviewAsync();
        var review = Assert.Single(client.Requests, request => request.IsEvidenceReview);
        FullReadReviewTestReply.AssertSameOriginals(original.Evidence, review.Evidence);
        Assert.Equal(result.SourceEvidence, reviewed.SourceEvidence);
        Assert.Equal(result.Completion.Answer, reviewed.Completion.Answer);
    }

    [Fact]
    public void MediaPlaceholdersCountAsSupplementalMaterialsWithoutClaimingTextWasRead()
    {
        var fixture = Create([Message("notice", "请看群聊图片")]);
        var photo = Attachment("visual_1", "[此 QQ 图片以画面提供；请从附带图像读取内容。]", "QQ 图片 · 合成群聊");
        var plan = fixture.Planner.Build(fixture.Active.Generation, "总结", attachmentEvidence: [photo]);

        Assert.Equal(1, plan.AttachmentUnitCount);
        Assert.Contains("本次另含1个附加材料单元", plan.Notice, StringComparison.Ordinal);
        Assert.Contains("媒体发送情况见“本轮材料”回执", plan.Notice, StringComparison.Ordinal);
        Assert.DoesNotContain("附件文字单元", plan.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AttachmentOnlyQuestionWorksWithAnActiveScopeAndZeroArchivedMessages()
    {
        var fixture = Create([]);
        var client = new Client();
        var updates = new List<FullReadProgress>();
        var attachment = Attachment("paragraph_1", "合成资料正文");

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "这份文件说了什么？", new ProgressSink(updates.Add),
            attachmentEvidence: [attachment]);

        Assert.True(FullReadReviewTestReply.IsExtraction(Assert.Single(client.Requests)));
        Assert.Equal(1, result.RequestCount);
        Assert.Equal(1, result.TotalMessages);
        Assert.Equal(1, result.ProcessedMessages);
        Assert.Equal("stop", result.Completion.FinishReason);
        Assert.Equal("complete", updates[^1].Stage);
        Assert.Equal(1, updates[^1].TotalMessages);
        Assert.Equal(1, updates[^1].ProcessedMessages);
        Assert.Equal(0, fixture.Store.UnscopedReads);
        Assert.Equal(attachment, Assert.Single(result.SourceEvidence));
    }

    [Fact]
    public async Task FilePlaceholderDoesNotSuppressSeparatelySelectedAttachmentText()
    {
        var fixture = Create([Message("file", "[文件 合成资料.pdf]", MessageElementKind.File)]);
        var client = new Client();
        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "总结", attachmentEvidence: [Attachment("p1", "文件中的合成正文")]);

        Assert.Equal(2, result.TotalMessages);
        Assert.Equal(2, result.ProcessedMessages);
        Assert.Equal(1, result.RequestCount);
        var request = Assert.Single(client.Requests);
        Assert.True(FullReadReviewTestReply.IsExtraction(request));
        Assert.Contains(request.Evidence, item => item.Text == "文件中的合成正文");
    }

    [Fact]
    public async Task PreparationCapturesSelectionAndEveryFragmentIsReadBeforeTheUnitCompletes()
    {
        var fixture = Create([], 26_000);
        var original = Attachment("large_page", string.Concat(Enumerable.Repeat("甲😀乙", 4000)));
        var selected = new[] { original };
        var client = new Client();
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "总结",
            reasoningEffort: "high", attachmentEvidence: selected);
        selected[0] = Attachment("replacement", "不应出现在已准备请求中的新选项");
        var updates = new List<FullReadProgress>();

        var result = await service.ExecutePreparedAsync(prepared, new ProgressSink(updates.Add));

        var originals = client.Requests.Where(FullReadReviewTestReply.IsExtraction).ToArray();
        Assert.True(originals.Length > 1);
        Assert.Equal(original.Text, string.Concat(originals.SelectMany(item => item.Evidence).Select(item => item.Text)));
        Assert.All(originals, request =>
        {
            var fragment = Assert.Single(request.Evidence);
            Assert.Equal(original.MessageId, fragment.MessageId);
            Assert.Equal(original.SourceLabel, fragment.SourceLabel);
            Assert.False(char.IsLowSurrogate(fragment.Text[0]));
            Assert.False(char.IsHighSurrogate(fragment.Text[^1]));
        });
        Assert.All(originals, item => Assert.Equal("high", item.ReasoningEffort));
        Assert.Equal(0, result.ReviewRequestCount);
        Assert.NotNull(result.ReviewSnapshot);
        Assert.All(updates.Where(item => item.Stage == "reading" && item.BatchIndex < originals.Length),
            item => Assert.Equal(0, item.ProcessedMessages));
        Assert.Equal(1, result.ProcessedMessages);
        Assert.Equal(original, Assert.Single(result.SourceEvidence));
        Assert.DoesNotContain(client.Requests.SelectMany(item => item.Evidence), item => item.MessageId == selected[0].MessageId);
    }

    [Fact]
    public async Task EveryAttachmentBlockSurvivesBatchingAndMergingWithoutSampling()
    {
        var attachments = Enumerable.Range(1, 12).Select(index => Attachment("unit_" + index,
            $"合成第{index}页：" + new string('x', 3000), $"用户附件 · 合成讲义.pdf · 第{index}页")).ToArray();
        var fixture = Create([], 26_000);
        var client = new Client();

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "总结全部页", attachmentEvidence: attachments);

        var originals = client.Requests.Where(FullReadReviewTestReply.IsExtraction).ToArray();
        Assert.True(originals.Length > 1);
        Assert.Contains(client.Requests, item => item.EvidenceKind == AiEvidenceKind.DerivedSummary);
        Assert.Equal(attachments.Select(item => item.MessageId), originals.SelectMany(item => item.Evidence).Select(item => item.MessageId));
        Assert.Equal(attachments.Select(item => item.Text), originals.SelectMany(item => item.Evidence).Select(item => item.Text));
        Assert.All(client.Requests, request => Assert.InRange(LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request), 1,
            26_000));
        Assert.DoesNotContain(client.Requests, request => request.IsEvidenceReview);
        Assert.Equal(client.Requests.Count, result.UsageReportedRequests);
        Assert.Equal(client.Requests.Count * 15L, result.TokenUsage!.TotalTokens);
        Assert.Equal(attachments.Length, result.ProcessedMessages);
        Assert.Equal(attachments.Length, result.SourceEvidence.Count);
        Assert.All(attachments, item => Assert.Contains(item.SourceLabel!, result.Citations, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnOriginalBatchCannotCiteAnAttachmentFromAnotherBatch()
    {
        var attachments = Enumerable.Range(1, 4).Select(index => Attachment("unit_" + index, new string('x', 7000))).ToArray();
        var fixture = Create([], 26_000);
        var client = new Client(request => request.Evidence.Any(item => item.MessageId == attachments[^1].MessageId)
            ? Complete("""{"findings":[]}""") : Findings(attachments[^1]));
        var updates = new List<FullReadProgress>();

        var result = await new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", new ProgressSink(updates.Add), attachmentEvidence: attachments);

        // A real selected attachment is still invalid as a source before this batch has read it.
        var first = client.Requests[0];
        Assert.True(FullReadReviewTestReply.IsExtraction(first));
        Assert.DoesNotContain(first.Evidence, item => item.MessageId == attachments[^1].MessageId);
        Assert.Empty(result.SourceEvidence);
        Assert.Contains("缺少可确认的原文依据", result.Completion.Answer);
        Assert.Contains(updates, update => update.Stage == "complete");
    }

    [Fact]
    public async Task HistorySourcesContainOnlyActuallyCitedAttachmentChunks()
    {
        var attachments = new[] { Attachment("p1", "合成第一页"), Attachment("p2", "合成第二页") };
        var fixture = Create([]);
        var client = new Client(_ => Findings(attachments[1]));

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "第二页说了什么？", attachmentEvidence: attachments);

        var request = Assert.Single(client.Requests);
        Assert.True(FullReadReviewTestReply.IsExtraction(request));
        Assert.Equal(2, request.Evidence.Count);
        Assert.Equal(attachments[1], Assert.Single(result.SourceEvidence));
        Assert.DoesNotContain(attachments[0].SourceLabel!, result.Citations, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AttachmentAnswerAndManualReviewKeepTheOutputCapAndAccountForUsageSeparately()
    {
        var fixture = Create([]);
        var client = new Client();
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "总结",
            budgetSettings: new(25_000, 128), attachmentEvidence: [Attachment("p1", "合成正文")]);
        Assert.Equal(1, prepared.Preview.OriginalBatchCount);
        Assert.Equal(1, prepared.Preview.KnownOriginalRequests);
        Assert.Equal(128, prepared.Preview.OutputReservationTokens);
        Assert.Empty(client.Requests);

        var result = await service.ExecutePreparedAsync(prepared);

        Assert.True(FullReadReviewTestReply.IsExtraction(Assert.Single(client.Requests)));
        Assert.Equal(1, result.BudgetStatus!.StartedRequests);
        Assert.Equal(1, result.BudgetStatus.UsageReportedRequests);
        Assert.Equal(15, result.BudgetStatus.ActualTotalTokens);
        Assert.Equal(0, result.BudgetStatus.PendingReservationTokens);

        var reviewed = await Assert.IsType<FullReadReviewSnapshot>(result.ReviewSnapshot).ReviewAsync();
        Assert.Equal(2, client.Requests.Count);
        Assert.All(client.Requests, request => Assert.Equal(128, request.MaximumOutputTokens));
        Assert.Single(client.Requests, request => request.IsEvidenceReview);
        Assert.Equal(1, reviewed.BudgetStatus!.StartedRequests);
        Assert.Equal(1, reviewed.BudgetStatus.UsageReportedRequests);
        Assert.Equal(15, reviewed.BudgetStatus.ActualTotalTokens);
        Assert.Equal(0, reviewed.BudgetStatus.PendingReservationTokens);
    }

    [Fact]
    public async Task InsufficientBudgetAndRevokedScopesNeverSendAttachmentText()
    {
        var fixture = Create([]);
        var client = new Client();
        var service = new FullReadAiService(client, fixture.Planner);
        var limited = await service.PrepareAsync(fixture.Active.Generation, Model, "总结", budgetSettings: new(5000, 1),
            attachmentEvidence: [Attachment("p1", "合成正文")]);

        var budgetError = await Assert.ThrowsAsync<AiQuestionBudgetException>(() => service.ExecutePreparedAsync(limited));
        Assert.Equal("full_read_token_budget_exceeded", budgetError.Code);
        Assert.Empty(client.Requests);

        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "总结",
            attachmentEvidence: [Attachment("p2", "合成第二页")]);
        fixture.Manager.Revoke();
        await Assert.ThrowsAsync<NoActiveScopeException>(() => service.ExecutePreparedAsync(prepared));
        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task StreamedAttachmentUnitsBeyondTheArchiveMessageLimitReachEveryBatchInOrder()
    {
        var fixture = Create([]);
        const int unitCount = FullReadPlanner.MaximumFullReadMessages + 1;
        var processed = 0;
        var plan = await fixture.Planner.BuildStreamingAsync(fixture.Active.Generation, "总结",
            (_, _) => throw new InvalidOperationException("No archive messages should be read."),
            (_, batch, _) =>
            {
                foreach (var item in batch.Evidence.Where(item => !item.IsReadOnlyOverlapContext))
                {
                    Assert.Equal(AttachmentId("unit_" + ++processed), item.MessageId);
                    Assert.Equal("合成正文", item.Text);
                }
                return ValueTask.CompletedTask;
            }, prepareIndependentAttachments: ReadUnits);

        Assert.Equal(unitCount, processed);
        Assert.Equal(unitCount, plan.AttachmentUnitCount);
        Assert.Equal(0, plan.MessageCount);

        static async IAsyncEnumerable<AiEvidence> ReadUnits([EnumeratorCancellation] CancellationToken token)
        {
            await Task.Yield();
            for (var index = 1; index <= unitCount; index++)
            {
                token.ThrowIfCancellationRequested();
                yield return Attachment("unit_" + index, "合成正文");
            }
        }
    }

    [Fact]
    public async Task CompleteArchivedAndAttachmentTextAboveFormerSharedLimitReachesTheReadingRequests()
    {
        var shared = new string('a', 64 * 1024);
        var at = Start.AddMinutes(1);
        var largeMessage = new CanonicalMessage(MessageIdentity.CreateStableNative("group-a", "large"),
            "group-a", "合成课程群", "student", "合成同学", at, at, at,
            Enumerable.Range(0, 30).Select(index => new MessageElement(index, MessageElementKind.Text, shared)).ToArray());
        var outsideTime = at.AddDays(1);
        var outside = new CanonicalMessage(MessageIdentity.CreateStableNative("group-a", "outside"),
            "group-a", "合成课程群", "student", "合成同学", outsideTime, outsideTime, outsideTime,
            [new MessageElement(0, MessageElementKind.Text, "范围外消息")]);
        var fixture = Create([largeMessage, outside]);
        var attachments = Enumerable.Range(0, 1025).Select(index => Attachment("unit_" + index, shared)).ToArray();
        var expected = new[] { new AiEvidence(largeMessage.MessageId, largeMessage.VisibleText) }.Concat(attachments).ToArray();
        Assert.True(expected.Sum(item => (long)Encoding.UTF8.GetByteCount(item.Text)) > FullReadPlanner.MaximumFullReadTextBytes);
        var client = new Client(request =>
        {
            var first = request.Evidence.First(item => !item.IsReadOnlyOverlapContext);
            return Findings(first with { Text = first.Text[..Math.Min(10, first.Text.Length)] });
        });

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "总结", attachmentEvidence: attachments);

        var requests = client.Requests.Where(FullReadReviewTestReply.IsExtraction).ToArray();
        Assert.True(requests.Length > 1);
        var index = 0;
        var offset = 0;
        foreach (var item in requests.SelectMany(request => request.Evidence).Where(item => !item.IsReadOnlyOverlapContext))
        {
            Assert.InRange(index, 0, expected.Length - 1);
            var source = expected[index];
            Assert.Equal(source.MessageId, item.MessageId);
            Assert.True(source.Text.AsSpan(offset).StartsWith(item.Text.AsSpan(), StringComparison.Ordinal));
            offset += item.Text.Length;
            if (offset != source.Text.Length) continue;
            index++;
            offset = 0;
        }
        Assert.Equal(expected.Length, index);
        Assert.Equal(0, fixture.Store.UnscopedReads);
        Assert.Equal(expected.Length, result.ProcessedMessages);
    }

    [Theory]
    [InlineData("not-an-attachment-id", "正文", "用户附件 · 合成资料 · 第1页")]
    [InlineData(null, "正文", "用户附件 · 合成资料 · 第1页")]
    [InlineData("valid", "", "用户附件 · 合成资料 · 第1页")]
    [InlineData("valid", " ", "用户附件 · 合成资料 · 第1页")]
    [InlineData("valid", "正文\0内容", "用户附件 · 合成资料 · 第1页")]
    [InlineData("valid", "正文", null)]
    [InlineData("valid", "正文", "")]
    [InlineData("valid", "正文", "标签\n越界")]
    public void InvalidAttachmentIdentifiersContentOrLabelsAreRejected(string? id, string text, string? label)
    {
        var fixture = Create([]);
        var evidence = new AiEvidence(id == "valid" ? AttachmentId("unit_1") : id!, text, label);

        var error = Assert.Throws<LocalAiException>(() => fixture.Planner.Build(
            fixture.Active.Generation, "总结", attachmentEvidence: [evidence]));

        Assert.Equal("full_read_invalid_attachment", error.Code);
    }

    [Fact]
    public void DuplicateIdsNullEntriesAndOversizedLabelsAreRejected()
    {
        var fixture = Create([]);
        var one = Attachment("p1", "正文");
        foreach (var evidence in new[] { new[] { one, one }, new AiEvidence[] { null! }, new[] { one with { SourceLabel = new string('x', 1025) } } })
            Assert.Equal("full_read_invalid_attachment", Assert.Throws<LocalAiException>(() => fixture.Planner.Build(
                fixture.Active.Generation, "总结", attachmentEvidence: evidence)).Code);
    }

    [Fact]
    public void OmittedOrEmptyAttachmentsKeepTheLegacyPlanExactlyTheSame()
    {
        var fixture = Create([Message("notice", "合成课程通知")]);
        var omitted = fixture.Planner.Build(fixture.Active.Generation, "总结");
        var empty = fixture.Planner.Build(fixture.Active.Generation, "总结", attachmentEvidence: []);

        Assert.Equal(0, omitted.AttachmentUnitCount);
        Assert.Equal(omitted.MessageCount, omitted.EvidenceUnitCount);
        Assert.Equal(omitted.Notice, empty.Notice);
        Assert.Equal(omitted.Sources.Keys, empty.Sources.Keys);
        Assert.Equal(omitted.Sources.Values.Select(item => (item.MessageId, item.Text, item.SourceLabel)),
            empty.Sources.Values.Select(item => (item.MessageId, item.Text, item.SourceLabel)));
        Assert.Equal(omitted.Batches.SelectMany(item => item.Evidence).Select(item => (item.MessageId, item.Text, item.SourceLabel)),
            empty.Batches.SelectMany(item => item.Evidence).Select(item => (item.MessageId, item.Text, item.SourceLabel)));
    }

    private static Fixture Create(IReadOnlyList<CanonicalMessage> messages, int byteBudget = 760_000)
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group-a"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var store = new Store(messages);
        return new(manager, active, new FullReadPlanner(manager, store, byteBudget, timeProvider: new FixedTestClock(Start.AddDays(2))), store);
    }

    private static CanonicalMessage Message(string id, string text, MessageElementKind kind = MessageElementKind.Text)
    {
        var at = Start.AddMinutes(1);
        return new(MessageIdentity.CreateStableNative("group-a", id), "group-a", "合成课程群", "student", "合成同学",
            at, at, at, [new MessageElement(0, kind, text)]);
    }

    private static string AttachmentId(string unit) => "attachment_" + new string('a', 64) + "_" + unit;
    private static AiEvidence Attachment(string unit, string text, string? label = null) =>
        new(AttachmentId(unit), text, label ?? "用户附件 · 合成资料.pdf · " + unit);
    private static AiCompletion Findings(params AiEvidence[] sources) => Complete(JsonSerializer.Serialize(new
    {
        findings = sources.Select(source => new
        {
            text = "合成发现。", sources = new[] { new { message_id = source.MessageId, quote = source.Text } }
        }).ToArray()
    }));
    private static AiCompletion Complete(string answer) => new(answer, AiCompletionStatus.Completed, "stop")
        { Usage = new(10, 5, 15) };

    private sealed record Fixture(ActiveQueryScopeManager Manager, ActiveQueryScope Active, FullReadPlanner Planner, Store Store);
    private sealed class Store(IReadOnlyList<CanonicalMessage> messages) : IMessageQueryStore
    {
        public int UnscopedReads { get; private set; }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages()
        { UnscopedReads++; throw new InvalidOperationException("Unscoped reads are forbidden."); }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => messages;
    }

    private sealed class Client(Func<AiRequest, AiCompletion>? complete = null) : ILocalAiClient
    {
        public List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new(Model)]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (request.IsEvidenceReview)
                return Task.FromResult(FullReadReviewTestReply.NoChanges(request, new(10, 5, 15)));
            if (request.FullReadResponse == FullReadResponseKind.Arrangement)
                return Task.FromResult(Complete(JsonSerializer.Serialize(new
                {
                    sections = new[] { new { title = "合成主题", finding_ids = request.Evidence.Select(item =>
                    {
                        using var document = JsonDocument.Parse(item.Text);
                        return document.RootElement.GetProperty("finding_id").GetString();
                    }).ToArray() } }
                })));
            return Task.FromResult(complete?.Invoke(request) ?? Findings(request.Evidence.ToArray()));
        }
    }

    private sealed class ProgressSink(Action<FullReadProgress> report) : IProgress<FullReadProgress>
    {
        public void Report(FullReadProgress value) => report(value);
    }
}
