using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadAiServiceTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");
    private const string Model = "gpt-6.1-sol";

    [Theory]
    [InlineData("gpt-6-luna")]
    [InlineData("gpt-6.1-terra")]
    public async Task SummarySchedulesOneCompleteReadWhenContextFits(string model)
    {
        var messages = Enumerable.Range(0, 140).Select(index => Message(
            index.ToString(), $"第{index}条记录。{new string('文', 740)}", index)).ToArray();
        var fixture = Create(messages);
        var service = new FullReadAiService(new CodexCliAiClient(), fixture.Planner);
        var prepared = await service.PrepareWithBudgetAsync(fixture.Active.Generation, model, "总结内容",
            reasoningEffort: "low");

        var batch = Assert.Single(prepared.Plan.Batches);
        Assert.Equal("low", prepared.ReasoningEffort);
        Assert.Equal(messages.Select(message => message.MessageId).Order(),
            batch.Evidence.Select(evidence => evidence.MessageId).Order());
    }

    [Theory]
    [InlineData("总结内容")]
    [InlineData("请帮我梳理一下全部消息")]
    public async Task EmptyStandaloneSummaryReportsTheResultWithoutSplittingOrAnotherCall(string question)
    {
        var arrivals = Message("arrival", "班车改到南门上车。");
        var schedule = Message("schedule", "今晚读书会照常进行。", 1);
        var fixture = Create([arrivals, schedule]);
        var client = new RecordingClient(_ => Findings());
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareWithBudgetAsync(fixture.Active.Generation, Model, question);
        var result = await service.ExecutePreparedAsync(prepared);
        var request = Assert.Single(client.Requests);
        Assert.True(FullReadReviewTestReply.IsExtraction(request));
        Assert.Equal(2, request.Evidence.Count);
        Assert.Equal(2, result.ProcessedMessages);
        Assert.Equal(0, result.FindingCount);
        Assert.False(string.IsNullOrWhiteSpace(result.Completion.Answer));
        Assert.Empty(result.SourceEvidence);
    }

    [Fact]
    public async Task ExamScheduleKeepsTheAnswerAndSourcesWhenAnExamDateNeedsChecking()
    {
        var review = Message("review", "线性代数：本周四的课我们讲历年试卷");
        var hearsay = Message("hearsay", "下周上课，时长最后一节，范围到第六章");
        var otherCourse = Message("other", "微积分期中考试安排在11月5日，仙林设有同步考场");
        var prep = Message("prep", "线性代数期中考试考前辅导：10月31日15:00–17:00");
        var fixture = Create([review, hearsay, otherCourse, prep]);
        var client = new RecordingClient(_ => Findings(
            Finding("线代考试是11月5日。", review, otherCourse),
            Finding("同学提到下周上课。", hearsay),
            Finding("考前辅导是10月31日。", prep)));
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "线性代数考试什么时候");
        var result = await service.ExecutePreparedAsync(prepared);

        Assert.True(FullReadReviewTestReply.IsExtraction(Assert.Single(client.Requests)));
        Assert.Equal(1, result.RequestCount);
        Assert.Contains("线代考试是11月5日。", result.Completion.Answer);
        Assert.Contains("同学提到下周上课", result.Completion.Answer);
        Assert.Contains("考前辅导是10月31日", result.Completion.Answer);
        Assert.DoesNotContain("同步考场", result.Completion.Answer);
        Assert.Equal(new[] { review.MessageId, hearsay.MessageId, otherCourse.MessageId, prep.MessageId }.Order(),
            result.SourceEvidence.Select(source => source.MessageId).Order());
        Assert.Equal(result.FindingCount, result.PresentedFindingCount);
        Assert.Contains(ExamScheduleEvidence.UnverifiedDateNotice, result.Notice);
        var turn = new ChatTurnViewModel("线性代数考试什么时候", result.Completion.Answer,
            result.Citations, result.Notice, Model, result.SourceEvidence);
        Assert.Equal(ExamScheduleEvidence.UnverifiedDateNotice, turn.SourceWarning);
    }

    [Fact]
    public async Task ExamScheduleQuotesCourseNoticeWithItsOwnDateAndCitation()
    {
        var notice = Message("notice", "线性代数（第一层次）期中考试通知\n考试时间：11月7日 09:00");
        var otherSession = Message("final", "线性代数期末考试安排在11月9日");
        var mixed = Message("mixed", "线性代数期中考试尚无通知，微积分考试安排在11月5日");
        var fixture = Create([notice, otherSession, mixed]);
        var client = new RecordingClient(_ => Findings(
            Finding("期中考试时间：11月7日 09:00。", notice),
            Finding("期中考试安排在11月9日。", otherSession),
            Finding("期中考试安排在11月5日。", mixed)));
        var result = await new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "线代期中考试时间");

        Assert.True(FullReadReviewTestReply.IsExtraction(Assert.Single(client.Requests)));
        Assert.Contains("考试时间：11月7日 09:00", result.Completion.Answer);
        Assert.Contains(Cite(notice.MessageId), result.Completion.Answer);
        Assert.Contains("11月9日", result.Completion.Answer);
        Assert.Contains("11月5日", result.Completion.Answer);
        Assert.Equal(new[] { notice.MessageId, otherSession.MessageId, mixed.MessageId }.Order(),
            result.SourceEvidence.Select(source => source.MessageId).Order());
        Assert.Contains(ExamScheduleEvidence.UnverifiedDateNotice, result.Notice);
    }

    [Fact]
    public async Task MoreThan1000MessagesAndNonmatchingWordsFitOneExtractionAndCanBeReviewedOnDemand()
    {
        var messages = Enumerable.Range(0, 1005).Select(index => Message(index.ToString(), $"闲聊 {index}", index)).ToArray();
        var fixture = Create(messages);
        var client = new RecordingClient(request => Findings(Finding("首尾材料均已读取。",
            request.Evidence[0], request.Evidence[^1])));
        var progress = new List<FullReadProgress>();

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "押金退款的截止日期是什么？", new InlineProgress(progress.Add));

        var request = Assert.Single(client.Requests);
        Assert.True(FullReadReviewTestReply.IsExtraction(request));
        Assert.Equal(1005, request.Evidence.Count);
        Assert.Equal(messages.Select(message => message.MessageId), request.Evidence.Select(item => item.MessageId));
        Assert.All(request.Evidence, item => Assert.StartsWith("闲聊", item.Text, StringComparison.Ordinal));
        Assert.Equal(AiEvidenceKind.Original, request.EvidenceKind);
        Assert.Null(request.SourceMessageIds);
        Assert.Contains("押金退款", request.Question, StringComparison.Ordinal);
        Assert.Equal(1005, result.ProcessedMessages);
        Assert.Equal(result.TotalMessages, result.ProcessedMessages);
        Assert.Equal(1, result.RequestCount);
        Assert.Equal("complete", progress[^1].Stage);
        Assert.Equal(1, fixture.Store.ScopedReads);
        Assert.Equal(0, fixture.Store.UnscopedReads);
        Assert.Contains(messages[0].MessageId, result.Citations, StringComparison.Ordinal);
        Assert.Contains(messages[^1].MessageId, result.Citations, StringComparison.Ordinal);
        Assert.NotNull(result.ReviewSnapshot);
        var reviewed = await result.ReviewSnapshot.ReviewAsync();
        var review = Assert.Single(client.Requests, item => item.IsEvidenceReview);
        Assert.Equal(request.Evidence.Select(item => (item.MessageId, item.Text)),
            review.Evidence.Select(item => (item.MessageId, item.Text)));
        Assert.Equal(1, fixture.Store.ScopedReads);
        Assert.Equal(1, reviewed.ReviewRequestCount);
        Assert.Equal(result.Completion.Answer, reviewed.Completion.Answer);
    }

    [Fact]
    public async Task PreparedInputReservationCountsDynamicMemorySeparatelyAndMatchesSentRequest()
    {
        var fixture = Create([Message("one", "本次授权的合成通知")]);
        var client = new RecordingClient(request => ForRequest(request, "合成答复"));
        var service = new FullReadAiService(client, fixture.Planner);
        const string authored = "用户手写资料保持独立";
        var learned = "待核实的学习背景：" + new string('课', 1000);
        var without = await service.PrepareAsync(fixture.Active.Generation, Model, "查看课程",
            workspaceMemory: authored);
        var withMemory = await service.PrepareAsync(fixture.Active.Generation, Model, "查看课程",
            workspaceMemory: authored, dynamicContextMemory: learned);

        Assert.Empty(client.Requests);
        await service.ExecutePreparedAsync(withMemory);
        var sent = Assert.Single(client.Requests, FullReadReviewTestReply.IsExtraction);
        Assert.Equal(authored, sent.WorkspaceMemory);
        Assert.Equal(learned, sent.DynamicContextMemory);
        Assert.Equal(LocalAiRequestSizer.GetInputUtf8ByteUpperBound(sent) + AiQuestionBudgetSettings.InputFramingReserve,
            withMemory.Preview.InputReservationTokens);
        Assert.Equal(LocalAiRequestSizer.GetInputUtf8ByteUpperBound(sent) -
            LocalAiRequestSizer.GetInputUtf8ByteUpperBound(sent with { DynamicContextMemory = null }),
            withMemory.Preview.InputReservationTokens - without.Preview.InputReservationTokens);
        Assert.True(withMemory.Preview.InputReservationTokens > without.Preview.InputReservationTokens);
        Assert.Single(sent.Evidence);
    }

    [Fact]
    public async Task ManyBatchesPreserveEveryFindingWhileArrangementIsPackedWithinBudget()
    {
        const int budget = 26_000;
        const string workspaceMemory = "术语背景：用项目名区分课程。";
        const string dynamicMemory = "学习背景：合成项目名称与课程有关；仍需当前原文印证。";
        var messages = Enumerable.Range(0, 40).Select(index => Message(index.ToString(),
            $"第{index}条：" + new string('a', 1800), index)).ToArray();
        var fixture = Create(messages, budget);
        var extracted = new List<string>();
        var client = new RecordingClient(request =>
        {
            if (request.FullReadResponse == FullReadResponseKind.Arrangement) return Arrangement(request, includeOverview: true);
            return Findings(OwnedEvidence(request).Select(item =>
            {
                var text = $"独立发现 {extracted.Count + 1}：" + new string('x', 6000);
                extracted.Add(text);
                return Finding(text, item);
            }).ToArray());
        });
        var progress = new List<FullReadProgress>();

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "总结全部通知", new InlineProgress(progress.Add), workspaceMemory: workspaceMemory,
            dynamicContextMemory: dynamicMemory);

        var originals = client.Requests.Where(FullReadReviewTestReply.IsExtraction).ToArray();
        var arrangements = client.Requests.Where(request => request.FullReadResponse == FullReadResponseKind.Arrangement).ToArray();
        Assert.True(originals.Length > 2);
        Assert.True(arrangements.Length > 1);
        var fragments = originals.SelectMany(OwnedEvidence).ToArray();
        Assert.Equal(messages.Select(message => message.MessageId), fragments.Select(item => item.MessageId).Distinct());
        Assert.All(messages, message => Assert.Equal(message.VisibleText,
            string.Concat(fragments.Where(item => item.MessageId == message.MessageId).Select(item => item.Text))));
        Assert.All(client.Requests, request => Assert.InRange(
            LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request), 1, budget));
        Assert.DoesNotContain(client.Requests, request => request.IsEvidenceReview);
        Assert.All(client.Requests, request => Assert.Equal(workspaceMemory, request.WorkspaceMemory));
        Assert.All(originals, request => Assert.Equal(dynamicMemory, request.DynamicContextMemory));
        Assert.All(arrangements, request => Assert.Null(request.DynamicContextMemory));
        Assert.All(client.Requests, request => Assert.DoesNotContain(request.Evidence,
            evidence => evidence.Text.Contains(dynamicMemory, StringComparison.Ordinal)));
        Assert.All(arrangements, request =>
        {
            Assert.True(request.IncludeFullReadOverview);
            Assert.Empty(request.SourceMessageIds!);
            Assert.All(request.Evidence, item => Assert.StartsWith("full_read_finding_", item.MessageId, StringComparison.Ordinal));
        });
        var arrangedIds = arrangements.SelectMany(request => ArrangementIds(request)).ToArray();
        Assert.Equal(extracted.Count, arrangedIds.Length);
        Assert.Equal(extracted.Count, arrangedIds.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(40, result.TotalMessages);
        Assert.Equal(40, result.ProcessedMessages);
        Assert.Equal(extracted.Count, result.FindingCount);
        Assert.Equal(extracted.Count, result.PresentedFindingCount);
        Assert.NotNull(result.AnswerDraft);
        Assert.Equal(extracted.Order(), result.AnswerDraft.Findings.Select(finding => finding.Text).Order());
        Assert.Equal(arrangedIds.Order(), result.AnswerDraft.Overview.SelectMany(item => item.FindingIds).Order());
        Assert.Equal(client.Requests.Count, result.RequestCount);
        Assert.All(extracted, text => Assert.Contains(text, result.Completion.Answer, StringComparison.Ordinal));
        Assert.All(messages, message => Assert.Contains(message.MessageId, result.Completion.Answer, StringComparison.Ordinal));
        Assert.Contains(progress, item => item.Stage == "reducing");
        Assert.Equal("complete", progress[^1].Stage);
        Assert.All(progress.Where(item => item.TotalMessages > 0), item =>
            Assert.InRange(item.ProcessedMessages, 0, item.TotalMessages));
    }

    [Fact]
    public async Task SplitOriginalIsNotCountedCompleteUntilItsLastFragmentWasRead()
    {
        var original = Message("long", string.Concat(Enumerable.Repeat("甲😀乙", 8000)));
        var fixture = Create([original], 26_000);
        var client = new RecordingClient(request => ForRequest(request));
        var progress = new List<FullReadProgress>();

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "总结", new InlineProgress(progress.Add));

        var originals = client.Requests.Where(FullReadReviewTestReply.IsExtraction).ToArray();
        Assert.True(originals.Length > 1);
        Assert.Equal(original.VisibleText, string.Concat(originals.SelectMany(OwnedEvidence).Select(item => item.Text)));
        Assert.All(originals, request =>
        {
            var evidence = Assert.Single(OwnedEvidence(request));
            Assert.Equal(original.MessageId, evidence.MessageId);
            Assert.False(char.IsLowSurrogate(evidence.Text[0]));
            Assert.False(char.IsHighSurrogate(evidence.Text[^1]));
        });
        Assert.All(progress.Where(item => item.Stage == "reading" && item.BatchIndex < originals.Length),
            item => Assert.Equal(0, item.ProcessedMessages));
        Assert.Equal(1, result.ProcessedMessages);
    }

    [Fact]
    public async Task EmptyScopeDoesNotStartRuntimeOrCallModel()
    {
        var fixture = Create([]);
        var client = new RecordingClient(_ => throw new InvalidOperationException("Should not call model."));
        var starts = 0;

        var result = await new FullReadAiService(client, fixture.Planner, _ =>
        {
            starts++;
            return Task.CompletedTask;
        }).AnswerAsync(fixture.Active.Generation, Model, "总结全部消息");

        Assert.Empty(client.Requests);
        Assert.Equal(0, starts);
        Assert.Equal(0, result.RequestCount);
        Assert.Equal(0, result.ProcessedMessages);
        Assert.Equal("local_empty_scope", result.Completion.FinishReason);
        Assert.Contains("没有已归档消息", result.Completion.Answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImageAndFileOnlyScopeExplainsUnparsedContentsWithoutModelCall()
    {
        var fixture = Create([Message("image", "[图片]", kind: MessageElementKind.Image),
            Message("file", "[群文件]", kind: MessageElementKind.File)]);
        var client = new RecordingClient(_ => throw new InvalidOperationException("Must stay local."));

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "总结里面的内容");

        Assert.Empty(client.Requests);
        Assert.Equal(2, result.TotalMessages);
        Assert.Equal(2, result.ProcessedMessages);
        Assert.Equal("local_no_text", result.Completion.FinishReason);
        Assert.Contains("本题没有可读取的QQ图片或文件", result.Completion.Answer, StringComparison.Ordinal);
        Assert.Empty(result.Citations);
    }

    [Fact]
    public async Task EmptyFindingsAcrossAllBatchesLeadToOneFinalAnswerWithoutArrangementOrReview()
    {
        const string answer = "所选聊天记录里没找到课程的截止日期，可以再看看课程平台的作业栏。";
        var readingUsage = new AiTokenUsage(10, 2, 12);
        var finalUsage = new AiTokenUsage(5, 2, 7);
        var fixture = Create(Enumerable.Range(0, 30).Select(index => Message(index.ToString(), new string('a', 1800), index)).ToArray(), 26_000);
        var client = new RecordingClient(request =>
        {
            if (request.IsNoFindingsAnswer)
                return Completed(JsonSerializer.Serialize(new { answer })) with { Usage = finalUsage };
            return Findings() with { Usage = readingUsage };
        });

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "课程截止日期", reasoningEffort: "high");

        var extractionCount = client.Requests.Count(FullReadReviewTestReply.IsExtraction);
        Assert.True(extractionCount > 1);
        Assert.DoesNotContain(client.Requests, request => request.IsEvidenceReview);
        var finalRequest = Assert.Single(client.Requests, request => request.FullReadResponse == FullReadResponseKind.NoFindingsAnswer);
        Assert.Same(finalRequest, client.Requests[^1]);
        Assert.Equal("low", finalRequest.ReasoningEffort);
        Assert.All(client.Requests.Where(FullReadReviewTestReply.IsExtraction),
            request => Assert.Equal("high", request.ReasoningEffort));
        using var context = JsonDocument.Parse(finalRequest.Question);
        var coverage = context.RootElement.GetProperty("coverage");
        Assert.Equal(extractionCount, coverage.GetProperty("completed_read_parts").GetInt32());
        Assert.Equal(0, coverage.GetProperty("review_requests").GetInt32());
        Assert.Equal(extractionCount + 1, result.RequestCount);
        Assert.Equal(client.Requests.Count, result.RequestCount);
        Assert.Equal(result.RequestCount, result.UsageReportedRequests);
        Assert.Equal(extractionCount * readingUsage.TotalTokens + finalUsage.TotalTokens, result.TokenUsage!.TotalTokens);
        Assert.Equal(30, result.ProcessedMessages);
        Assert.Equal(0, result.FindingCount);
        Assert.Null(result.ReviewSnapshot);
        Assert.Empty(result.Citations);
        Assert.Equal(answer, result.Completion.Answer);
    }

    [Fact]
    public async Task ManualReviewMayExcludeEveryFindingWithoutRerunningExtraction()
    {
        var fixture = Create(Enumerable.Range(0, 30).Select(index =>
            Message(index.ToString(), new string('a', 1800), index)).ToArray(), 26_000);
        var client = new RecordingClient(request => !request.IsEvidenceReview ? ForRequest(request) :
            Completed(JsonSerializer.Serialize(new
            {
                findings = Array.Empty<object>(),
                exclude = request.ReviewFindings.Select(finding => new { key = finding.Key, reason = "outside_question" }),
                placements = Array.Empty<object>()
            }))) { SupplyDefaultReview = false };
        var initial = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "课程截止日期");
        var initialRequests = client.Requests.Count;
        Assert.True(initial.FindingCount > 1);
        Assert.DoesNotContain(client.Requests, request => request.IsEvidenceReview);

        Assert.NotNull(initial.ReviewSnapshot);
        var reviewed = await initial.ReviewSnapshot.ReviewAsync();

        Assert.Equal(initial.FindingCount, reviewed.ReviewExcludedFindings);
        Assert.Equal(0, reviewed.FindingCount);
        Assert.Empty(reviewed.SourceEvidence);
        Assert.Empty(reviewed.Citations);
        Assert.Equal(initial.ProcessedMessages, reviewed.ProcessedMessages);
        Assert.All(client.Requests.Skip(initialRequests), request => Assert.True(request.IsEvidenceReview));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalAnswerBudgetFailureCountsOnlyStartedGatewayCalls(bool finalCallSent)
    {
        var fixture = Create([Message("one", "今晚读书会照常进行。")]);
        await using var session = new FinalAnswerBudgetSession(finalCallSent);
        var service = new FullReadAiService(session, fixture.Planner);
        var prepared = await service.PrepareWithBudgetAsync(fixture.Active.Generation, Model, "研讨室什么时候开放？");

        var result = await service.ExecutePreparedAsync(prepared);

        Assert.Equal(finalCallSent ? 2 : 1, session.BudgetStatus.StartedRequests);
        Assert.Equal(session.BudgetStatus.StartedRequests, result.RequestCount);
        Assert.Equal(finalCallSent ? 1 : 0, result.StageTimings!.NoFindingsAnswerRequests);
        Assert.Contains($"共 {result.RequestCount} 次模型请求", result.Notice, StringComparison.Ordinal);
        Assert.Contains("预算限制", result.Notice, StringComparison.Ordinal);
    }

    private sealed class FinalAnswerBudgetSession(bool finalCallSent) : IHarnessQuestionSession
    {
        public HarnessQuestionBudgetStatus BudgetStatus { get; private set; } =
            new(HarnessBudgetState.Open, 20_000, null, 0, 0, 0, 0, 0);
        public string? DerivedConversationMemory => null;
        public long GetInputUtf8ByteUpperBound(AiRequest request) => LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request);
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new(Model)]);
        public Task<string?> CompactHistoryAsync(IReadOnlyList<AiConversationTurn> olderHistory,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            CompleteStreamingAsync(request, null, cancellationToken);
        public Task<AiCompletion> CompleteStreamingAsync(AiRequest request, IProgress<AiStreamingProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (FullReadReviewTestReply.IsExtraction(request))
            {
                var usage = new AiTokenUsage(10_000, 1_000, 11_000);
                BudgetStatus = BudgetStatus with { StartedRequests = 1, ActualUsage = usage, UsageReportedRequests = 1 };
                return Task.FromResult(Findings() with { Usage = usage });
            }
            Assert.True(request.IsNoFindingsAnswer);
            BudgetStatus = BudgetStatus with { State = HarnessBudgetState.BudgetExceeded, StartedRequests = finalCallSent ? 2 : 1 };
            throw new LocalAiException("harness_budget_exceeded", "本题模型用量受到限制。");
        }
    }

    [Theory]
    [InlineData("provider")]
    [InlineData("citation")]
    [InlineData("link")]
    public async Task AnUnavailableOrUngroundedFinalAnswerPreservesTheVerifiedZeroFindings(string failure)
    {
        const string unvalidatedText = "研讨室每天早上八点开放";
        var fixture = Create([Message("one", "今晚读书会照常进行。")]);
        var client = new RecordingClient(request =>
        {
            if (FullReadReviewTestReply.IsExtraction(request)) return Findings();
            Assert.Equal(FullReadResponseKind.NoFindingsAnswer, request.FullReadResponse);
            if (failure == "provider") throw new LocalAiException("timeout", unvalidatedText);
            var unvalidatedSource = failure == "citation" ? Cite("invented") : " https://example.test/invented";
            return Completed(JsonSerializer.Serialize(new { answer = unvalidatedText + unvalidatedSource }));
        });
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareWithBudgetAsync(fixture.Active.Generation, Model,
            "研讨室什么时候开放？");

        var result = await service.ExecutePreparedAsync(prepared);

        Assert.Equal(2, client.Requests.Count);
        Assert.Equal(2, result.RequestCount);
        Assert.Equal(1, result.ProcessedMessages);
        Assert.Equal(0, result.FindingCount);
        Assert.False(string.IsNullOrWhiteSpace(result.Completion.Answer));
        Assert.DoesNotContain(unvalidatedText, result.Completion.Answer, StringComparison.Ordinal);
        Assert.Contains("显示本地结论", result.Notice, StringComparison.Ordinal);
        Assert.Empty(result.SourceEvidence);
        Assert.Empty(result.Citations);
    }

    [Fact]
    public async Task EmptyFindingsAnswerRespectsTheRemainingQuestionBudgetBeforeSending()
    {
        var fixture = Create([Message("one", "今晚读书会照常进行。")]);
        var extractionUsage = new AiTokenUsage(19_000, 0, 19_000);
        var client = new RecordingClient(request =>
        {
            Assert.True(FullReadReviewTestReply.IsExtraction(request));
            return Findings() with { Usage = extractionUsage };
        });
        var service = new FullReadAiService(client, fixture.Planner);
        var ledger = new AiQuestionBudgetLedger(new(20_000, 100), _ => 100);
        var prepared = await service.PrepareWithBudgetAsync(fixture.Active.Generation, Model,
            "研讨室什么时候开放？", questionBudget: ledger);

        var result = await service.ExecutePreparedAsync(prepared);

        Assert.Single(client.Requests);
        Assert.Equal(1, result.RequestCount);
        Assert.Equal(1, result.ProcessedMessages);
        Assert.Equal(0, result.FindingCount);
        Assert.False(string.IsNullOrWhiteSpace(result.Completion.Answer));
        var budget = Assert.IsType<AiQuestionBudgetStatus>(result.BudgetStatus);
        Assert.Equal(1, budget.StartedRequests);
        Assert.Equal(extractionUsage, budget.ActualUsage);
        Assert.Equal(0, budget.PendingReservationTokens);
        Assert.False(budget.HasUncertainUsage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationOrRevocationDuringTheFinalAnswerPreventsPublishing(bool revokeScope)
    {
        var fixture = Create([Message("one", "今晚读书会照常进行。")]);
        using var cancellation = new CancellationTokenSource();
        var client = new RecordingClient(request =>
        {
            if (FullReadReviewTestReply.IsExtraction(request)) return Findings();
            Assert.Equal(FullReadResponseKind.NoFindingsAnswer, request.FullReadResponse);
            if (revokeScope) fixture.Manager.Revoke();
            else cancellation.Cancel();
            return Completed("""{"answer":"没有在所选聊天里找到研讨室的开放时间。"}""");
        });
        var progress = new List<FullReadProgress>();
        var service = new FullReadAiService(client, fixture.Planner);
        var task = service.AnswerAsync(fixture.Active.Generation, Model, "研讨室什么时候开放？",
            new InlineProgress(progress.Add), cancellation.Token);

        if (revokeScope) await Assert.ThrowsAsync<NoActiveScopeException>(() => task);
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Single(client.Requests, request => request.FullReadResponse == FullReadResponseKind.NoFindingsAnswer);
        Assert.DoesNotContain(progress, update => update.Stage == "complete");
    }

    [Theory]
    [InlineData(AiCompletionStatus.Incomplete, "length", "full_read_output_limit")]
    [InlineData(AiCompletionStatus.Completed, "length", "full_read_output_limit")]
    [InlineData(AiCompletionStatus.Refused, "content_filter", "full_read_refused")]
    public async Task PartialOrRefusedBatchStopsBeforeClaimingCompletion(AiCompletionStatus status,
        string finishReason, string expectedCode)
    {
        var fixture = Create(Enumerable.Range(0, 30).Select(index => Message(index.ToString(), new string('a', 6000), index)).ToArray(), 26_000);
        var calls = 0;
        var client = new RecordingClient(request => ++calls == 1 ? ForRequest(request) :
            new AiCompletion("部分输出", status, finishReason));
        var progress = new List<FullReadProgress>();

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", new InlineProgress(progress.Add)));

        Assert.Equal(expectedCode, error.Code);
        // Output-limited batches can split; refusals are never retried.
        Assert.InRange(client.Requests.Count, 2, 4);
        if (status == AiCompletionStatus.Refused) Assert.Equal(2, client.Requests.Count);
        Assert.All(client.Requests, request => Assert.Equal(FullReadResponseKind.Findings, request.FullReadResponse));
        Assert.DoesNotContain(progress, item => item.Stage == "complete");
        Assert.Contains("全量阅读未完成", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AiCompletionStatus.Incomplete, "length", "full_read_output_limit")]
    [InlineData(AiCompletionStatus.Completed, "length", "full_read_output_limit")]
    [InlineData(AiCompletionStatus.Refused, "length", "full_read_refused")]
    [InlineData(AiCompletionStatus.Refused, "content_filter", "full_read_refused")]
    [InlineData(AiCompletionStatus.Incomplete, "stop", "full_read_incomplete")]
    [InlineData(AiCompletionStatus.Completed, "stop", "full_read_invalid_response")]
    public async Task AnEmptyBodyKeepsItsFinishClassificationAndReportedUsageWithoutRetrying(
        AiCompletionStatus status, string finishReason, string expectedCode)
    {
        var fixture = Create(Enumerable.Range(0, 30).Select(index =>
            Message(index.ToString(), new string('a', 6000), index)).ToArray(), 26_000);
        var reported = new AiTokenUsage(139_570, 8_192, 147_762);
        var client = new RecordingClient(_ => new AiCompletion(string.Empty, status, finishReason) { Usage = reported });
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "合成问题",
            budgetSettings: new AiQuestionBudgetSettings());
        Assert.True(prepared.Preview.OriginalBatchCount > 1);
        var progress = new List<FullReadProgress>();

        var error = await Assert.ThrowsAsync<AiQuestionBudgetException>(() =>
            service.ExecutePreparedAsync(prepared, new InlineProgress(progress.Add)));

        Assert.Equal(expectedCode, error.Code);
        Assert.Equal(reported, error.BudgetStatus.ActualUsage);
        Assert.Equal(147_762, error.BudgetStatus.ActualTotalTokens);
        Assert.Equal(1, error.BudgetStatus.StartedRequests);
        Assert.Equal(1, error.BudgetStatus.UsageReportedRequests);
        Assert.False(error.BudgetStatus.HasUncertainUsage);
        Assert.Equal(0, error.BudgetStatus.PendingReservationTokens);
        Assert.Single(client.Requests);
        Assert.DoesNotContain(progress, update => update.Stage == "complete");
        Assert.All(progress, update => Assert.Equal(0, update.ProcessedMessages));
        if (expectedCode == "full_read_output_limit")
        {
            Assert.Contains("本次输出空间不足（含思考）", error.Message, StringComparison.Ordinal);
            Assert.Contains("不等同于上下文超限", error.Message, StringComparison.Ordinal);
            // Splitting is automatic now; the text says so rather than claiming no retry happened.
            Assert.Contains("自动拆小重读", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task FailedBatchIsSanitizedAndDoesNotPublishPartialSummary()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ => throw new InvalidOperationException("secret provider detail"));
        var progress = new List<FullReadProgress>();

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "研讨室什么时候开放？", new InlineProgress(progress.Add)));

        Assert.Equal("full_read_request_failed", error.Code);
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
        Assert.True(FullReadReviewTestReply.IsExtraction(Assert.Single(client.Requests)));
        Assert.DoesNotContain(progress, item => item.Stage == "complete");
    }

    [Theory]
    [InlineData("rate_limited", "请求频率")]
    [InlineData("authentication_failed", "授权凭据")]
    [InlineData("model_not_listed", "模型列表")]
    [InlineData("timeout", "超时")]
    [InlineData("connection_failed", "无法连接")]
    [InlineData("citation_unknown", "允许来源以外")]
    [InlineData("citation_format_invalid", "编号格式无效")]
    [InlineData("citation_input_invalid", "来源白名单")]
    public async Task ClosedProviderErrorCodesKeepFixedActionableWordingWithoutEchoingTheirMessages(
        string code, string expectedWording)
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ => throw new LocalAiException(code, "secret provider payload"));
        var progress = new List<FullReadProgress>();

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", new InlineProgress(progress.Add)));

        Assert.Equal("full_read_" + code, error.Code);
        Assert.Contains(expectedWording, error.Message, StringComparison.Ordinal);
        Assert.Contains("全量阅读未完成", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("payload", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(progress, item => item.Stage == "complete");
    }

    [Fact]
    public async Task UnknownProviderErrorCodeAndBodyRemainGeneric()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ => throw new LocalAiException("secret-code", "secret provider payload"));

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结"));

        Assert.Equal("full_read_request_failed", error.Code);
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("payload", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellationTakesPriorityOverAProviderQuotaFailure()
    {
        var fixture = Create([Message("one", "课程")]);
        using var cancellation = new CancellationTokenSource();
        var client = new RecordingClient(_ =>
        {
            cancellation.Cancel();
            throw new LocalAiException("rate_limited", "secret provider payload");
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task ScopeRevocationTakesPriorityOverAProviderQuotaFailure()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ =>
        {
            fixture.Manager.Revoke();
            throw new LocalAiException("rate_limited", "secret provider payload");
        });

        await Assert.ThrowsAsync<NoActiveScopeException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结"));
    }

    [Theory]
    [InlineData("invented")]
    [InlineData(" full_read_summary_000001")]
    [InlineData("full_read_summary_000001")]
    public async Task InventedSourceIdRejectsTheEntireBatch(string sourceId)
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ => Findings(new FindingSpec("结论。", [(sourceId, "课程")])));
        var progress = new List<FullReadProgress>();

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", new InlineProgress(progress.Add)));

        Assert.Equal("full_read_invalid_findings", error.Code);
        Assert.Single(client.Requests);
        Assert.DoesNotContain(progress, item => item.Stage == "complete");
    }

    [Fact]
    public async Task ASourceLessFindingRejectsTheBatchEvenWhenAnotherFindingHasAnOriginalCitation()
    {
        var notice = Message("one", "周五开放");
        var fixture = Create([notice]);
        var usage = new AiTokenUsage(20, 10, 30);
        var client = new RecordingClient(_ => Findings(new FindingSpec("开放对象可能需预约。", []),
            Finding("周五开放。", notice)) with { Usage = usage });

        var progress = new List<FullReadProgress>();
        var error = await Assert.ThrowsAsync<AiQuestionBudgetException>(() =>
            new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "总结",
            new InlineProgress(progress.Add), budgetSettings: new AiQuestionBudgetSettings()));

        Assert.Equal("full_read_invalid_findings", error.Code);
        Assert.Equal(1, error.BudgetStatus.StartedRequests);
        Assert.Equal(usage, error.BudgetStatus.ActualUsage);
        Assert.True(FullReadReviewTestReply.IsExtraction(Assert.Single(client.Requests)));
        Assert.DoesNotContain(progress, item => item.Stage == "complete");
    }

    [Fact]
    public async Task ManualReviewMayAddACitedFindingWithoutLosingTheOriginal()
    {
        var original = Message("one", "周五开放");
        var addition = Message("two", "需要预约");
        var fixture = Create([original, addition]);
        var client = new RecordingClient(request => !request.IsEvidenceReview ? ForRequest(request, "周五开放。") :
            Completed(JsonSerializer.Serialize(new
            {
                findings = new[] { new { key = "a1", text = "开放需要预约。",
                    sources = new[] { new { message_id = addition.MessageId, quote = addition.VisibleText } } } },
                exclude = Array.Empty<object>(),
                placements = new[] { new { key = Assert.Single(request.ReviewFindings).Key, topic = "开放" },
                    new { key = "a1", topic = "开放" } }
            }))) { SupplyDefaultReview = false };

        var initial = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");
        Assert.Single(client.Requests);
        Assert.DoesNotContain("开放需要预约", initial.Completion.Answer, StringComparison.Ordinal);
        Assert.NotNull(initial.ReviewSnapshot);
        var result = await initial.ReviewSnapshot.ReviewAsync();

        Assert.Contains("周五开放", result.Completion.Answer, StringComparison.Ordinal);
        Assert.Contains($"开放需要预约。 {Cite(addition.MessageId)}", result.Completion.Answer, StringComparison.Ordinal);
        Assert.Equal(2, client.Requests.Count);
        Assert.True(client.Requests[1].IsTextOnlyVerification);
        Assert.Equal(1, result.ReviewAddedFindings);
    }

    [Fact]
    public async Task AnEmptySourceDoesNotAllowRetryingAnOtherwiseInvalidBatch()
    {
        var fixture = Create([Message("one", "周五开放")]);
        var client = new RecordingClient(_ => Findings(new FindingSpec("缺少原文", []),
            new FindingSpec("不在范围内的来源", [("outside-scope", "周五开放")])));

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结"));

        Assert.Equal("full_read_invalid_findings", error.Code);
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task EmbeddedCitationOnlyFindingIsRejectedInsteadOfBecomingNoFindings()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(request => Findings(Finding("[message_id:invented]", OwnedEvidence(request).First())));

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结"));

        // The model never said "nothing found"; presenting that as a complete read would be a fabricated conclusion.
        Assert.Equal("full_read_invalid_findings", error.Code);
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task UnbracketedTextIsNotMisidentifiedAsAStandardCitation()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(request => ForRequest(request, "原文提到 message_id:invented，不是引用。"));

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "总结");

        Assert.Contains("message_id:invented", result.Completion.Answer, StringComparison.Ordinal);
        Assert.Equal(1, result.ProcessedMessages);
    }

    [Fact]
    public async Task ARealIdFromAnotherUnreadBatchIsNeverAccepted()
    {
        var messages = Enumerable.Range(0, 30).Select(index => Message(index.ToString(), new string('a', 1800), index)).ToArray();
        var fixture = Create(messages, 26_000);
        var client = new RecordingClient(_ => Findings(Finding("发现。", messages[^1])));
        var progress = new List<FullReadProgress>();

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", new InlineProgress(progress.Add)));

        // A source in the full selection is still unavailable until its own batch is actually read.
        var firstBatch = Assert.Single(client.Requests);
        Assert.DoesNotContain(firstBatch.Evidence, item => item.MessageId == messages[^1].MessageId);
        Assert.Equal("full_read_invalid_findings", error.Code);
        Assert.DoesNotContain(progress, item => item.Stage == "complete");
    }

    [Fact]
    public async Task ArrangementReceivesOnlyFindingIdsWhileOriginalCitationsStayLocal()
    {
        var messages = Enumerable.Range(0, 30).Select(index => Message(index.ToString(), new string('a', 1800), index)).ToArray();
        var fixture = Create(messages, 34_000);
        var client = new RecordingClient(request => ForRequest(request));

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");

        var citedOriginals = client.Requests.Where(FullReadReviewTestReply.IsExtraction)
            .Select(request => OwnedEvidence(request).First().MessageId).ToHashSet(StringComparer.Ordinal);
        Assert.True(citedOriginals.Count < messages.Length);
        var arrangements = client.Requests.Where(request => request.FullReadResponse == FullReadResponseKind.Arrangement).ToArray();
        Assert.NotEmpty(arrangements);
        Assert.All(arrangements, request =>
        {
            Assert.Empty(request.SourceMessageIds!);
            Assert.All(request.Evidence, item =>
            {
                using var input = JsonDocument.Parse(item.Text);
                Assert.StartsWith("f", input.RootElement.GetProperty("finding_id").GetString()!, StringComparison.Ordinal);
                Assert.False(input.RootElement.TryGetProperty("sources", out _));
                Assert.All(messages, message => Assert.DoesNotContain(message.MessageId, item.Text, StringComparison.Ordinal));
            });
        });
        Assert.Equal(citedOriginals.Order(), result.SourceEvidence.Select(item => item.MessageId).Order());
    }

    [Fact]
    public async Task InvalidArrangementCannotReintroduceARealButUncitedSourceId()
    {
        var messages = Enumerable.Range(0, 30).Select(index => Message(index.ToString(), new string('a', 1800), index)).ToArray();
        var fixture = Create(messages, 34_000);
        var citedOriginals = new HashSet<string>(StringComparer.Ordinal);
        var client = new RecordingClient(request =>
        {
            if (request.FullReadResponse == FullReadResponseKind.Findings)
            {
                citedOriginals.Add(OwnedEvidence(request).First().MessageId);
                return ForRequest(request);
            }
            return Findings(Finding("试图增加的错误结论。", messages.First(message => !citedOriginals.Contains(message.MessageId))));
        });

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");

        // A malformed arrangement falls back to local grouping without changing any finding or source.
        Assert.True(citedOriginals.Count < messages.Length);
        Assert.Equal(citedOriginals.Order(), result.SourceEvidence.Select(item => item.MessageId).Order());
        Assert.Equal(citedOriginals.Count, result.FindingCount);
        Assert.Equal(result.FindingCount, result.PresentedFindingCount);
        Assert.DoesNotContain("试图增加的错误结论", result.Completion.Answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OversizedFindingSkipsOptionalArrangementAndPreservesEveryOriginalBatch()
    {
        var messages = Enumerable.Range(0, 30).Select(index => Message(index.ToString(), new string('a', 1800), index)).ToArray();
        var fixture = Create(messages, 26_000);
        var client = new RecordingClient(request => ForRequest(request, new string('x', 30_000)));

        var result = await new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结");

        Assert.All(client.Requests, request => Assert.Equal(AiEvidenceKind.Original, request.EvidenceKind));
        var originals = client.Requests.Where(FullReadReviewTestReply.IsExtraction).ToArray();
        Assert.Equal(originals.Length, client.Requests.Count);
        Assert.Equal(messages.Select(message => message.MessageId), originals.SelectMany(OwnedEvidence)
            .Select(item => item.MessageId));
        Assert.Equal(30, result.ProcessedMessages);
        Assert.Equal(originals.Length, result.FindingCount);
        Assert.Equal(result.FindingCount, result.PresentedFindingCount);
        Assert.Equal(result.FindingCount * 30_000, result.Completion.Answer.Count(character => character == 'x'));
    }

    [Fact]
    public async Task PartialArrangementCannotDropOrDuplicateFindingsAndIsNotRecursivelySummarized()
    {
        var fixture = Create(Enumerable.Range(0, 30).Select(index => Message(index.ToString(), new string('a', 1800), index)).ToArray(), 24_000);
        var client = new RecordingClient(request => request.FullReadResponse == FullReadResponseKind.Findings
            ? ForRequest(request)
            : Completed(JsonSerializer.Serialize(new
            {
                sections = new[] { new { title = "只返回部分编号", finding_ids = new[] { ArrangementIds(request)[0], ArrangementIds(request)[0] } } }
            })));

        var result = await new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结");

        var originals = client.Requests.Where(request => request.FullReadResponse == FullReadResponseKind.Findings).ToArray();
        var arrangements = client.Requests.Where(request => request.FullReadResponse == FullReadResponseKind.Arrangement).ToArray();
        Assert.NotEmpty(arrangements);
        Assert.Equal(originals.Length, arrangements.Sum(request => request.Evidence.Count));
        Assert.Equal(originals.Length, arrangements.SelectMany(ArrangementIds).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(originals.Length, result.FindingCount);
        Assert.Equal(result.FindingCount, result.PresentedFindingCount);
        Assert.Equal(originals.Select(request => OwnedEvidence(request).First().MessageId).Distinct().Order(),
            result.SourceEvidence.Select(item => item.MessageId).Order());
    }

    [Fact]
    public async Task AlreadyCancelledRequestDoesNotReadArchiveOrStartRuntime()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ => Completed("不应到达"));
        var starts = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new FullReadAiService(client, fixture.Planner, _ =>
        {
            starts++;
            return Task.CompletedTask;
        }).AnswerAsync(fixture.Active.Generation, Model, "总结", cancellationToken: new CancellationToken(true)));

        Assert.Equal(0, fixture.Store.ScopedReads);
        Assert.Empty(client.Requests);
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task RevocationDuringRuntimeCallbackPreventsSending()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ => Completed("不应到达"));

        await Assert.ThrowsAsync<NoActiveScopeException>(() => new FullReadAiService(client, fixture.Planner, _ =>
        {
            fixture.Manager.Revoke();
            return Task.CompletedTask;
        }).AnswerAsync(fixture.Active.Generation, Model, "总结"));

        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task ReadingProgressRevocationPreventsTheNextModelRequest()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ => Completed("不应到达"));
        var progress = new InlineProgress(item =>
        {
            if (item.Stage == "reading") fixture.Manager.Revoke();
        });

        await Assert.ThrowsAsync<NoActiveScopeException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", progress));

        Assert.Empty(client.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateResponseFromProviderIgnoringCancellationCannotComplete(bool replaceScope)
    {
        var fixture = Create([Message("one", "课程")]);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RecordingClient(async (_, _) =>
        {
            started.SetResult();
            return await release.Task;
        });
        using var cancellation = new CancellationTokenSource();
        var progress = new List<FullReadProgress>();
        var task = new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation,
            Model, "总结", new InlineProgress(progress.Add), cancellation.Token);
        await started.Task;
        if (replaceScope)
        {
            var proposal = fixture.Manager.Propose(new QueryScope(["group-a"], Start, Start.AddHours(12)));
            fixture.Manager.Apply(proposal, null);
        }
        else cancellation.Cancel();
        release.SetResult(Findings(Finding("合成发现", Message("one", "课程"))));

        if (replaceScope) await Assert.ThrowsAsync<StaleScopeException>(() => task);
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.DoesNotContain(progress, item => item.Stage == "complete");
    }

    [Fact]
    public async Task RevocationTriggeredByCompleteProgressStillPreventsPublishing()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(request => ForRequest(request));
        var progress = new InlineProgress(item =>
        {
            if (item.Stage == "complete") fixture.Manager.Revoke();
        });

        await Assert.ThrowsAsync<NoActiveScopeException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", progress));
    }

    private static string Cite(string id) => $"[message_id:{id}]";

    [Fact]
    public async Task StreamingSingleSegmentReportsProgressWithoutExposingUnvalidatedJson()
    {
        var fixture = Create([Message("one", "合成课程")]);
        var client = new StreamingClient();
        var updates = new List<FullReadProgress>();
        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "总结", new InlineProgress(updates.Add));
        Assert.Equal(1, client.StreamingCalls);
        Assert.Contains(updates, item => item.Stage == "streaming" && item.ReceivedCharacters > 0);
        Assert.DoesNotContain(updates, item => item.Stage == "review_streaming");
        Assert.All(updates.Where(item => item.Stage == "streaming"),
            item => Assert.Empty(item.PreviewText));
        Assert.Equal(1, result.ProcessedMessages);
        Assert.Contains("生成中的合成发现", result.Completion.Answer, StringComparison.Ordinal);
        Assert.DoesNotContain("\"findings\"", result.Completion.Answer, StringComparison.Ordinal);
        var count = updates.Count;
        client.LastProgress!.Report(new(4, "迟到草稿"));
        Assert.Equal(count, updates.Count);
    }

    [Fact]
    public async Task MultipleSegmentsNeverExposeExtractionOrArrangementJsonAsAnAnswerDraft()
    {
        var fixture = Create(Enumerable.Range(0, 30).Select(i => Message(i.ToString(), new string('x', 2000), i)).ToArray(), 26000);
        var client = new StreamingClient();
        var updates = new List<FullReadProgress>();
        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model,
            "总结", new InlineProgress(updates.Add));
        Assert.True(client.StreamingCalls > 1);
        Assert.Contains(updates, update => update.Stage == "streaming" && string.IsNullOrEmpty(update.PreviewText));
        Assert.DoesNotContain(updates, update => update.Stage == "review_streaming");
        Assert.All(updates.Where(update => update.Stage == "streaming"),
            update => Assert.Empty(update.PreviewText));
        Assert.True(result.FindingCount > 1);
        Assert.Equal(result.FindingCount, result.PresentedFindingCount);
    }

    [Fact]
    public async Task RevokingDuringStreamRejectsDraftAndNeverPublishesComplete()
    {
        var fixture = Create([Message("one", "课程")]);
        var updates = new List<FullReadProgress>();
        var progress = new InlineProgress(update =>
        {
            updates.Add(update);
            if (update.Stage == "streaming") fixture.Manager.Revoke();
        });
        await Assert.ThrowsAsync<NoActiveScopeException>(() => new FullReadAiService(new StreamingClient(), fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", progress));
        Assert.DoesNotContain(updates, update => update.Stage == "complete");
    }

    [Fact]
    public async Task ProviderReportedUsageIsTrackedSeparatelyForTheAnswerAndManualReview()
    {
        var fixture = Create(Enumerable.Range(0, 30).Select(i => Message(i.ToString(), new string('x', 2000), i)).ToArray(), 26000);
        var client = new RecordingClient(request => ForRequest(request) with { Usage = new(100, 20, 120) });
        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");
        Assert.True(result.RequestCount > 1);
        Assert.Equal(result.RequestCount, result.UsageReportedRequests);
        Assert.Equal(result.RequestCount * 120L, result.TokenUsage!.TotalTokens);
        Assert.DoesNotContain(client.Requests, request => request.IsEvidenceReview);

        Assert.NotNull(result.ReviewSnapshot);
        var reviewed = await result.ReviewSnapshot.ReviewAsync();
        Assert.Equal(result.OriginalReadParts, reviewed.RequestCount);
        Assert.Equal(reviewed.RequestCount, reviewed.UsageReportedRequests);
        Assert.Equal(reviewed.RequestCount * 120L, reviewed.TokenUsage!.TotalTokens);
    }

    [Fact]
    public async Task WaitingStageDoesNotPretendMessagesAreCompletedAndRevocationPreventsSend()
    {
        var fixture = Create([Message("one", "通知")]);
        var client = new RecordingClient(request => ForRequest(request));
        var progress = new InlineProgress(update =>
        {
            if (update.Stage != "waiting_model") return;
            Assert.Equal(0, update.ProcessedMessages);
            fixture.Manager.Revoke();
        });
        await Assert.ThrowsAsync<NoActiveScopeException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", progress));
        Assert.Empty(client.Requests);
    }
    private static AiCompletion Completed(string answer) => new(answer, AiCompletionStatus.Completed, "stop");

    [Fact]
    public async Task OutputOverflowSplitsTheBatchIntoHalvesAndArrangesWithoutLosingFindings()
    {
        var messages = Enumerable.Range(0, 40).Select(index => Message(index.ToString(), $"闲聊 {index}", index)).ToArray();
        var fixture = Create(messages);
        // The whole batch overflows the output allowance (reasoning included); each half fits.
        var client = new RecordingClient(request => request.EvidenceKind == AiEvidenceKind.Original && OwnedEvidence(request).Count() > 20
            ? new AiCompletion("截断", AiCompletionStatus.Incomplete, "length")
            : ForRequest(request));

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");

        Assert.Equal(AiCompletionStatus.Completed, result.Completion.Status);
        Assert.Equal(40, result.ProcessedMessages);
        Assert.Equal(4, client.Requests.Count);
        var originals = client.Requests.Where(FullReadReviewTestReply.IsExtraction).ToArray();
        Assert.Equal(new[] { 40, 20, 20 }, originals.Select(request => OwnedEvidence(request).Count()));
        Assert.DoesNotContain(originals[1].Evidence, item => item.IsReadOnlyOverlapContext);
        Assert.Contains(originals[2].Evidence, item => item.IsReadOnlyOverlapContext);
        Assert.DoesNotContain(client.Requests, request => request.IsEvidenceReview);
        Assert.Equal(AiEvidenceKind.DerivedSummary, client.Requests[^1].EvidenceKind);
        Assert.Equal(FullReadResponseKind.Arrangement, client.Requests[^1].FullReadResponse);
        // The halves retain partial-range instructions and every input message remains covered.
        Assert.All(originals.Skip(1), request =>
            Assert.Contains("本次原文只是选择的一部分", request.Question, StringComparison.Ordinal));
        Assert.Equal(messages.Select(message => message.MessageId),
            originals.Skip(1).SelectMany(OwnedEvidence).Select(item => item.MessageId));
    }

    [Fact]
    public async Task ARunThatCannotFinishWithinTheRequestCapIsRejectedBeforeItsFirstRequest()
    {
        // A 40 KB request can hold only one of these originals after framing, independently of manual review.
        var fixture = Create(Enumerable.Range(0, FullReadAiService.MaximumModelRequests + 1).Select(index =>
            Message(index.ToString(), new string('a', 12_000), index)).ToArray(), 40_000);
        var client = new RecordingClient(request => ForRequest(request));
        var service = new FullReadAiService(client, fixture.Planner);
        var error = await Assert.ThrowsAsync<LocalAiException>(() =>
            service.PrepareAsync(fixture.Active.Generation, Model, "总结"));

        Assert.Equal("full_read_resource_limit", error.Code);
        Assert.Empty(client.Requests);
    }

    [Theory]
    [InlineData("response_too_large")]
    [InlineData("input_too_large")]
    public async Task AClientSizeErrorSplitsTheBatchLikeTheHostsOwnLimits(string clientCode)
    {
        var messages = Enumerable.Range(0, 40).Select(index => Message(index.ToString(), $"闲聊 {index}", index)).ToArray();
        var fixture = Create(messages);
        // Codex CLI rejects an oversized request or reply itself; that must not end the question as a generic failure.
        var client = new RecordingClient(request => request.EvidenceKind == AiEvidenceKind.Original && OwnedEvidence(request).Count() > 20
            ? throw new LocalAiException(clientCode, "Fixture")
            : ForRequest(request));

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");

        Assert.Equal(AiCompletionStatus.Completed, result.Completion.Status);
        Assert.Equal(40, result.ProcessedMessages);
        Assert.Equal(new[] { 40, 20, 20 }, client.Requests.Where(FullReadReviewTestReply.IsExtraction)
            .Select(request => OwnedEvidence(request).Count()));
    }

    [Theory]
    [InlineData("provider_rate_limited", "full_read_rate_limited", "请求频率")]
    [InlineData("provider_unavailable", "full_read_provider_unavailable", "暂时不可用")]
    [InlineData("provider_transport_failed", "full_read_provider_transport_failed", "网络连接中断")]
    [InlineData("cli_unavailable", "full_read_cli_unavailable", "Codex CLI")]
    [InlineData("empty_response", "full_read_invalid_response", "没有返回可用正文")]
    public async Task CodexCliFailureCodesKeepTheirMeaningInsteadOfAGenericFailure(
        string clientCode, string expectedCode, string expectedWording)
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ => throw new LocalAiException(clientCode, "secret provider payload"));

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结"));

        Assert.Equal(expectedCode, error.Code);
        Assert.Contains(expectedWording, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", error.Message, StringComparison.Ordinal);
        Assert.NotEqual(QqAiAssistant.Platform.Windows.Storage.DiagnosticFailure.Unexpected, DiagnosticEvents.ForAskAi(error));
    }

    [Fact]
    public async Task OutputOverflowSplitsDownToASingleMessageThenReportsTheOutputLimit()
    {
        var messages = Enumerable.Range(0, 40).Select(index => Message(index.ToString(), $"闲聊 {index}", index)).ToArray();
        var fixture = Create(messages);
        var client = new RecordingClient(_ => new AiCompletion("截断", AiCompletionStatus.Incomplete, "length"));

        var error = await Assert.ThrowsAsync<LocalAiException>(() =>
            new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结"));

        Assert.Equal("full_read_output_limit", error.Code);
        // No depth limit: only a single message, which cannot be split, stops the question.
        Assert.Equal(new[] { 40, 20, 10, 5, 2, 1 }, client.Requests.Select(request => OwnedEvidence(request).Count()));
        Assert.DoesNotContain("最多两层", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExtractionSeparatesTaskRulesFromClientBackgroundAndUserWords()
    {
        var fixture = Create([Message("1", "下周三交作业")]);
        var client = new RecordingClient(request => ForRequest(request));
        await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "作业什么时候交");
        var question = Assert.Single(client.Requests, FullReadReviewTestReply.IsExtraction).Question;
        Assert.StartsWith("【任务规则：完整抽取当前原文的独立发现】", question, StringComparison.Ordinal);
        var dataStart = question.IndexOf("【输入数据：客户端背景与用户问题】", StringComparison.Ordinal);
        Assert.True(dataStart > question.IndexOf("【输出格式】", StringComparison.Ordinal));
        using var data = JsonDocument.Parse(question[(question.IndexOf('\n', dataStart) + 1)..]);
        Assert.Equal("作业什么时候交", data.RootElement.GetProperty("user_question").GetString());
        var background = data.RootElement.GetProperty("background").GetString()!;
        Assert.Contains("提问时间：", background, StringComparison.Ordinal);
        Assert.Contains("日历（换算", background, StringComparison.Ordinal);
        Assert.Contains("在客户端背景日历中查出具体日期", question, StringComparison.Ordinal);
        Assert.Contains("用 sections 按主题组织发现", question, StringComparison.Ordinal);
        Assert.Contains("不改成“没有安排”“没有通知”", question, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABatchOverTheClientsOwnLimitIsSplitBeforeSendingNotRejectedByTheProvider()
    {
        var messages = Enumerable.Range(0, 40).Select(index => Message(index.ToString(), $"闲聊 {index}", index)).ToArray();
        var fixture = Create(messages);
        var client = new InputLimitedClient(limit: 20);

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");

        Assert.Equal(40, result.ProcessedMessages);
        // The client limit applies to everything sent, including the read-only context on right-hand splits.
        var originals = client.Requests.Where(FullReadReviewTestReply.IsExtraction).ToArray();
        Assert.True(originals.Length > 1);
        Assert.All(originals, request => Assert.InRange(request.Evidence.Count, 1, 20));
        Assert.Equal(messages.Select(message => message.MessageId), originals.SelectMany(OwnedEvidence).Select(item => item.MessageId));
        Assert.Equal(AiEvidenceKind.DerivedSummary, client.Requests[^1].EvidenceKind);
    }

    [Fact]
    public async Task TheClientsPlanningBudgetPacksSmallerBatchesFromTheStart()
    {
        var messages = Enumerable.Range(0, 30).Select(i => Message(i.ToString(), new string('x', 2000), i)).ToArray();
        var fixture = Create(messages);
        var client = new InputLimitedClient(limit: int.MaxValue, planningBudget: 30_000);

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");

        var originals = client.Requests.Where(FullReadReviewTestReply.IsExtraction).ToArray();
        Assert.True(originals.Length > 1);
        Assert.All(originals, request => Assert.True(request.Evidence.Count < 30));
        Assert.Equal(30, result.ProcessedMessages);
    }

    [Fact]
    public void APlanningBudgetIsClampedToWhatPackingNeedsAndNeverRaised()
    {
        var planner = Create([Message("1", "正文")]).Planner;

        Assert.Equal(FullReadPlanner.InstructionReserveBytes + 1, planner.WithInputByteBudget(0).InputByteBudget);
        Assert.Equal(300_000, planner.WithInputByteBudget(300_000).InputByteBudget);
        Assert.Same(planner, planner.WithInputByteBudget(int.MaxValue));
    }

    [Fact]
    public async Task OnlyWholeRangeExtractionMayConcludeAbsenceWhileArrangementCannotAddConclusions()
    {
        var fixture = Create(Enumerable.Range(0, 30).Select(i => Message(i.ToString(), new string('x', 2000), i)).ToArray(), 26000);
        var client = new RecordingClient(request => ForRequest(request));

        await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");

        var segments = client.Requests.Where(FullReadReviewTestReply.IsExtraction).ToArray();
        Assert.True(segments.Length > 1);
        Assert.All(segments, request =>
        {
            Assert.Contains("本次原文只是选择的一部分", request.Question, StringComparison.Ordinal);
            Assert.DoesNotContain("所选范围内未见", request.Question, StringComparison.Ordinal);
            // Each segment keeps fact rules; later arrangement cannot repair or rewrite its interpretation.
            Assert.Contains("询问考试安排时逐项核对", request.Question, StringComparison.Ordinal);
            Assert.Contains("不编造地址或访问链接", request.Question, StringComparison.Ordinal);
            Assert.Contains("不为写章节而压缩或漏掉独立信息", request.Question, StringComparison.Ordinal);
        });
        var arrangement = client.Requests[^1];
        Assert.Equal(FullReadResponseKind.Arrangement, arrangement.FullReadResponse);
        Assert.Contains("不改写底稿的 text", arrangement.Question, StringComparison.Ordinal);
        if (arrangement.IncludeFullReadOverview)
            Assert.Contains("不能因当前编排组里没有某项发现，就判断所选范围内没有该事项", arrangement.Question, StringComparison.Ordinal);
        else
            Assert.Contains("不另写摘要、过渡句、结论、缺失说明或建议", arrangement.Question, StringComparison.Ordinal);
        Assert.Contains("不重新解释日期", arrangement.Question, StringComparison.Ordinal);
        Assert.DoesNotContain("所选范围内未见", arrangement.Question, StringComparison.Ordinal);

        var wholeFixture = Create([Message("one", "通知")]);
        var wholeClient = new RecordingClient(request => ForRequest(request));
        await new FullReadAiService(wholeClient, wholeFixture.Planner)
            .AnswerAsync(wholeFixture.Active.Generation, Model, "总结");
        var wholeQuestion = Assert.Single(wholeClient.Requests, FullReadReviewTestReply.IsExtraction).Question;
        Assert.Contains("所选范围内未见", wholeQuestion, StringComparison.Ordinal);
        Assert.Contains("不带“本周、这周、下周”的“周X、星期X”", wholeQuestion, StringComparison.Ordinal);
        Assert.Contains("询问考试安排时逐项核对", wholeQuestion, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnswerInstructionsKeepInternalProcessingOutOfTheUserFacingAnswer()
    {
        var fixture = Create([Message("1", "考试安排见群文件")]);
        var client = new RecordingClient(request => ForRequest(request));
        await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结群里的考试通知");
        var question = Assert.Single(client.Requests, FullReadReviewTestReply.IsExtraction).Question;
        Assert.Contains("不要要求用户提供分段", question, StringComparison.Ordinal);
        Assert.Contains("不单列消息编号", question, StringComparison.Ordinal);
        Assert.Contains("输出正文不讨论分段、批次", question, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Model, "high", "low")]
    [InlineData("gpt-6.1-terra", "none", "none")]
    public async Task PreparedReasoningStaysWithExtractionAndReviewAndCapsArrangement(
        string model, string effort, string arrangementEffort)
    {
        var fixture = Create(Enumerable.Range(0, 30).Select(i => Message(i.ToString(), new string('x', 2000), i)).ToArray(), 26000);
        var client = new RecordingClient(request => ForRequest(request));
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, model, "总结", reasoningEffort: effort);
        var result = await service.ExecutePreparedAsync(prepared);
        Assert.Equal(effort, prepared.ReasoningEffort);
        Assert.True(result.RequestCount > 1);
        Assert.Contains(client.Requests, item => item.EvidenceKind == AiEvidenceKind.DerivedSummary);
        Assert.DoesNotContain(client.Requests, request => request.IsEvidenceReview);
        Assert.NotNull(result.ReviewSnapshot);
        await result.ReviewSnapshot.ReviewAsync();
        Assert.Contains(client.Requests, request => request.IsEvidenceReview);
        Assert.All(client.Requests, request => Assert.Equal(
            request.FullReadResponse == FullReadResponseKind.Arrangement ? arrangementEffort : effort, request.ReasoningEffort));
    }

    private sealed record FindingSpec(string Text, IReadOnlyList<(string MessageId, string Quote)> Sources);

    private static FindingSpec Finding(string text, params CanonicalMessage[] sources) =>
        new(text, sources.Select(source => (source.MessageId, Quote(source.VisibleText))).ToArray());

    private static FindingSpec Finding(string text, params AiEvidence[] sources) =>
        new(text, sources.Select(source => (source.MessageId, Quote(source.Text))).ToArray());

    private static string Quote(string text)
    {
        var end = Math.Min(text.Length, 80);
        if (end < text.Length && char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end];
    }

    private static IEnumerable<AiEvidence> OwnedEvidence(AiRequest request) =>
        request.Evidence.Where(item => !item.IsReadOnlyOverlapContext);

    private static AiCompletion Findings(params FindingSpec[] findings) => Completed(JsonSerializer.Serialize(new
    {
        findings = findings.Select(finding => new
        {
            text = finding.Text,
            sources = finding.Sources.Select(source => new { message_id = source.MessageId, quote = source.Quote })
        }),
        sections = Array.Empty<object>()
    }));

    private static AiCompletion ForRequest(AiRequest request, string text = "合成发现")
    {
        if (request.IsEvidenceReview) return FullReadReviewTestReply.NoChanges(request);
        if (request.FullReadResponse == FullReadResponseKind.Arrangement) return Arrangement(request);
        Assert.Equal(FullReadResponseKind.Findings, request.FullReadResponse);
        return Findings(Finding(text, OwnedEvidence(request).First()));
    }

    private static string[] ArrangementIds(AiRequest request) => request.Evidence.Select(item =>
    {
        using var document = JsonDocument.Parse(item.Text);
        return document.RootElement.GetProperty("finding_id").GetString()!;
    }).ToArray();

    private static AiCompletion Arrangement(AiRequest request, bool includeOverview = false)
    {
        var ids = ArrangementIds(request);
        var sections = new[] { new { title = "合成主题", finding_ids = ids } };
        return includeOverview && request.IncludeFullReadOverview
            ? Completed(JsonSerializer.Serialize(new { sections, overview = new[] { new { text = "综合结论", finding_ids = ids } } }))
            : Completed(JsonSerializer.Serialize(new { sections }));
    }

    private static Fixture Create(IReadOnlyList<CanonicalMessage> messages, int budget = 760_000)
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group-a"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var store = new SyntheticStore(messages);
        return new Fixture(manager, active, new FullReadPlanner(manager, store, budget, timeProvider: new FixedTestClock(Start.AddDays(2))), store);
    }

    private static CanonicalMessage Message(string id, string text, int minute = 1,
        MessageElementKind kind = MessageElementKind.Text)
    {
        var time = Start.AddMinutes(minute);
        return new CanonicalMessage(MessageIdentity.CreateStableNative("group-a", id), "group-a", "合成课程群",
            "synthetic-student", "合成同学", time, time, time, [new MessageElement(0, kind, text)]);
    }

    private sealed record Fixture(ActiveQueryScopeManager Manager, ActiveQueryScope Active,
        FullReadPlanner Planner, SyntheticStore Store);

    private sealed class SyntheticStore(IReadOnlyList<CanonicalMessage> messages) : IMessageQueryStore
    {
        public int ScopedReads { get; private set; }
        public int UnscopedReads { get; private set; }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages()
        {
            UnscopedReads++;
            throw new InvalidOperationException("Unscoped reads are forbidden.");
        }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope)
        {
            ScopedReads++;
            return messages;
        }
    }

    private sealed class InlineProgress(Action<FullReadProgress> report) : IProgress<FullReadProgress>
    {
        public void Report(FullReadProgress value) => report(value);
    }

    private sealed class StreamingClient : IStreamingLocalAiClient
    {
        public int StreamingCalls { get; private set; }
        public IProgress<AiStreamingProgress>? LastProgress { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new(Model)]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Legacy completion must not be retried.");
        public Task<AiCompletion> CompleteStreamingAsync(AiRequest request, IProgress<AiStreamingProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            StreamingCalls++;
            LastProgress = progress;
            var completion = ForRequest(request, "生成中的合成发现");
            progress?.Report(new(completion.Answer.Length, completion.Answer));
            return Task.FromResult(completion);
        }
    }

    // One unit per original message stands in for a client's exact count of what it sends.
    private sealed class InputLimitedClient(int limit, int planningBudget = int.MaxValue)
        : ILocalAiClient, ILocalAiRequestInputSizer, ILocalAiRequestInputLimit
    {
        public List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new AiModel(Model)]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(ForRequest(request));
        }
        public long GetInputUtf8ByteUpperBound(AiRequest request) =>
            request.EvidenceKind == AiEvidenceKind.Original ? request.Evidence.Count : 0;
        public long GetInputUtf8ByteLimit(AiRequest request) => limit;
        public int GetPlanningInputByteBudget(int requestedBudget) => Math.Min(requestedBudget, planningBudget);
    }

    private sealed class RecordingClient : ILocalAiClient
    {
        private readonly Func<AiRequest, CancellationToken, Task<AiCompletion>> _complete;
        private AiTokenUsage? _lastUsage;
        public RecordingClient(Func<AiRequest, AiCompletion> complete) : this((request, _) => Task.FromResult(complete(request))) { }
        public RecordingClient(Func<AiRequest, CancellationToken, Task<AiCompletion>> complete) => _complete = complete;
        public bool SupplyDefaultReview { get; init; } = true;
        public List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new AiModel(Model)]);
        public async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (request.IsEvidenceReview && SupplyDefaultReview) return FullReadReviewTestReply.NoChanges(request, _lastUsage);
            var completion = await _complete(request, cancellationToken);
            _lastUsage = completion.Usage;
            return completion;
        }
    }

    [Fact]
    public async Task ConcurrentClientRunsMultiBatchReadsInParallelWhilePreservingOrderAndBudget()
    {
        const int budget = 26_000;
        var messages = Enumerable.Range(0, 18).Select(index => Message(index.ToString("D2"),
            $"第{index:D2}条：" + new string('a', 1800), index)).ToArray();
        var fixture = Create(messages, budget);
        var client = new ConcurrentRecordingClient(maxConcurrency: 3);

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, Model, "总结全部通知",
            budgetSettings: new AiQuestionBudgetSettings(tokenLimit: 1_000_000));

        Assert.True(client.MaxInFlight >= 2, $"Expected parallel batches, saw maxInFlight={client.MaxInFlight}.");
        Assert.Equal(messages.Length, result.ProcessedMessages);
        Assert.Equal(messages.Length, result.FindingCount);
        Assert.Equal(0, result.BudgetStatus!.PendingReservationTokens);
        Assert.False(result.BudgetStatus.HasUncertainUsage);
        var answer = result.Completion.Answer;
        var previous = -1;
        for (var index = 0; index < messages.Length; index++)
        {
            var marker = $"批次发现-{index:D2}";
            var position = answer.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(position > previous, $"Finding {marker} out of order in concurrent result.");
            previous = position;
        }
    }

    private sealed class ConcurrentRecordingClient(int maxConcurrency) : ILocalAiClient, IConcurrentLocalAiClient
    {
        private int _inFlight;
        private int _maxInFlight;
        public int MaxConcurrentTurns => maxConcurrency;
        public int MaxInFlight => Volatile.Read(ref _maxInFlight);
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new AiModel(Model)]);

        public async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            var active = Interlocked.Increment(ref _inFlight);
            while (true)
            {
                var seen = Volatile.Read(ref _maxInFlight);
                if (active <= seen || Interlocked.CompareExchange(ref _maxInFlight, active, seen) == seen) break;
            }
            try
            {
                await Task.Delay(35, cancellationToken).ConfigureAwait(false);
                var usage = new AiTokenUsage(120, 30, 150) { CachedInputTokens = 40, CachedInputReportedRequests = 1 };
                if (request.FullReadResponse == FullReadResponseKind.Arrangement) return Arrangement(request) with { Usage = usage };
                if (request.IsEvidenceReview) return FullReadReviewTestReply.NoChanges(request, usage);
                var findings = OwnedEvidence(request).Select(item =>
                {
                    var label = item.Text[1..3];
                    return Finding($"批次发现-{label}。", item);
                }).ToArray();
                return Findings(findings) with { Usage = usage };
            }
            finally { Interlocked.Decrement(ref _inFlight); }
        }
    }

    [Fact]
    public async Task ImageAwarePackingKeepsTextAndPicturesTogetherPastFormerFiveMiBCeiling()
    {
        var messages = Enumerable.Range(0, 10).Select(index => Message($"t{index:D2}", $"正文消息 {index:D2}：周五交作业。", index)).ToArray();
        var imageAttachments = Enumerable.Range(0, 6).Select(index =>
        {
            var id = $"attachment_{new string((char)('a' + index), 64)}_1";
            return new AiEvidence(id, "[此 QQ 图片以画面提供；请从附带图像读取内容。]", $"11-23 · 合成群 · QQ 图片 {index + 1}");
        }).ToArray();
        var fixture = Create(messages);
        var client = new VisualBudgetTestClient(imageAttachments.Select(item => item.MessageId).ToArray(),
            bytesPerImage: 2_400_000, maxRequestImageBytes: 5 * 1024 * 1024);

        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "总结",
            attachmentEvidence: imageAttachments);
        Assert.Equal(1, prepared.Preview.OriginalBatchCount);
        Assert.Equal(14_400_000L, Assert.Single(prepared.Plan.Batches).ImageBytes);

        var result = await service.ExecutePreparedAsync(prepared);
        Assert.Equal(1, result.PlannedBatchCount);
        Assert.Equal(1, result.OriginalReadParts);
        Assert.Equal(0, result.ReviewRequestCount);
        Assert.NotNull(result.StageTimings);
        Assert.False(result.StageTimings!.UsedParallelBatches);
        Assert.Equal(1, result.StageTimings.ExtractionRequests);
        Assert.Equal(0, result.StageTimings.ReviewRequests);
        Assert.Equal(0, result.StageTimings.ArrangementRequests);
        var extraction = Assert.Single(client.Requests, FullReadReviewTestReply.IsExtraction);
        Assert.Equal(messages.Select(item => item.MessageId).Concat(imageAttachments.Select(item => item.MessageId)),
            extraction.Evidence.Select(item => item.MessageId));
        Assert.DoesNotContain(client.Requests, request => request.IsEvidenceReview);
        Assert.All(messages, message => Assert.Contains($"文字结论-{message.MessageId}", result.Completion.Answer, StringComparison.Ordinal));
        Assert.NotNull(result.ReviewSnapshot);
        var reviewed = await result.ReviewSnapshot.ReviewAsync();
        var reviewRequest = Assert.Single(client.Requests, request => request.IsEvidenceReview);
        Assert.Equal(extraction.Evidence.Select(item => item.MessageId), reviewRequest.Evidence.Select(item => item.MessageId));
        Assert.Equal(1, reviewed.ReviewRequestCount);
        Assert.Equal(1, reviewed.StageTimings!.ReviewRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultipleConversationsShareOneReadAndKeepTheirOwnTextAndPictures(bool streaming)
    {
        var groups = new[] { "group-a", "group-b", "group-c", "group-d", "group-e", "group-f" };
        var messages = groups.SelectMany((group, groupIndex) =>
            Enumerable.Range(0, 6).Select(index =>
            {
                var at = Start.AddMinutes(groupIndex * 10 + index);
                return new CanonicalMessage(MessageIdentity.CreateStableNative(group, $"m{index}"), group, $"群{groupIndex + 1}",
                    "sender", "同学", at, at, at,
                    [new MessageElement(0, MessageElementKind.Text, $"[{group}-m{index}] " + new string('通', 350))]);
            })).ToArray();
        var imageAttachments = Enumerable.Range(0, 2).Select(index =>
        {
            var id = $"attachment_{new string((char)('a' + index), 64)}_1";
            return new AiEvidence(id, "[此 QQ 图片以画面提供；请从附带图像读取内容。]", $"11-23 · 群1 · QQ 图片 {index + 1}")
                { FullReadAnchorMessageId = messages[index].MessageId };
        }).ToArray();

        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(groups, Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var planner = new FullReadPlanner(manager, new SyntheticStore(messages), stableMaterialPacking: true);
        var client = new VisualBudgetTestClient(imageAttachments.Select(item => item.MessageId).ToArray(),
            bytesPerImage: 1_000_000, maxRequestImageBytes: 5 * 1024 * 1024);

        var service = new FullReadAiService(client, planner);
        FullReadAiResult result;
        if (streaming)
        {
            var appendDecisions = new List<bool>();
            result = await service.AnswerStreamingAsync(active.Generation, Model, "总结", null, CancellationToken.None,
                attachmentEvidence: imageAttachments, prepareScopeAppendSession: (_, wholeRange, _) =>
                {
                    appendDecisions.Add(wholeRange);
                    return null;
                });
            Assert.True(Assert.Single(appendDecisions));
        }
        else
        {
            var prepared = await service.PrepareAsync(active.Generation, Model, "总结", attachmentEvidence: imageAttachments);
            Assert.Equal(1, prepared.Preview.OriginalBatchCount);
            result = await service.ExecutePreparedAsync(prepared);
        }
        Assert.Equal(1, result.PlannedBatchCount);
        Assert.Equal(1, result.OriginalReadParts);
        Assert.Equal(1, result.RequestCount);
        Assert.Equal(0, result.ReviewRequestCount);
        Assert.NotNull(result.StageTimings);
        Assert.False(result.StageTimings!.UsedParallelBatches);
        Assert.Equal(1, result.StageTimings.ExtractionRequests);
        Assert.Equal(0, result.StageTimings.ReviewRequests);
        Assert.Equal(0, result.StageTimings.ArrangementRequests);

        var visualIds = imageAttachments.Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal);
        var extraction = Assert.Single(client.Requests, FullReadReviewTestReply.IsExtraction);
        Assert.Contains("本次一次提供全部所选范围", extraction.Question, StringComparison.Ordinal);
        var originals = extraction.Evidence.Where(item => !visualIds.Contains(item.MessageId)).ToArray();
        Assert.Equal(messages.Select(item => item.MessageId), originals.Select(item => item.MessageId));
        Assert.Equal(messages.Select(item => item.GroupId), originals.Select(item => item.Metadata?.GroupId));
        for (var index = 0; index < imageAttachments.Length; index++)
        {
            var source = Assert.Single(extraction.Evidence, item => item.MessageId == imageAttachments[index].MessageId);
            Assert.Equal(messages[index].MessageId, source.FullReadAnchorMessageId);
            Assert.Equal(messages[index].GroupId, source.Metadata?.GroupId);
        }
        Assert.All(messages, message => Assert.Contains($"文字结论-{message.MessageId}", result.Completion.Answer, StringComparison.Ordinal));
    }

    [Fact]
    public async Task SmallConversationFillsTheRemainingBudgetAfterAMuchLargerConversation()
    {
        var groups = new[] { "group-big", "group-tiny" };
        var skewed = Enumerable.Range(0, 30).Select(index =>
        {
            var at = Start.AddMinutes(index);
            return new CanonicalMessage(MessageIdentity.CreateStableNative("group-big", $"b{index}"), "group-big", "大群",
                "sender", "同学", at, at, at,
                [new MessageElement(0, MessageElementKind.Text, $"big-{index} " + new string('字', 350))]);
        }).Append(new CanonicalMessage(MessageIdentity.CreateStableNative("group-tiny", "t0"), "group-tiny", "小群",
            "sender", "同学", Start.AddMinutes(1), Start.AddMinutes(1), Start.AddMinutes(1),
            [new MessageElement(0, MessageElementKind.Text, "小群一条短通知")])).ToArray();

        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(groups, Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var planner = new FullReadPlanner(manager, new SyntheticStore(skewed), stableMaterialPacking: true);
        var client = new VisualBudgetTestClient([], bytesPerImage: 0, maxRequestImageBytes: 5 * 1024 * 1024);

        var service = new FullReadAiService(client, planner);
        var prepared = await service.PrepareAsync(active.Generation, Model, "总结");
        var batch = Assert.Single(prepared.Plan.Batches);
        Assert.Equal(skewed.Length, batch.MessageCount);
        Assert.Equal(skewed[^1].MessageId, batch.Evidence[^1].MessageId);
    }

    [Theory]
    [InlineData("citation_unknown")]
    [InlineData("citation_format_invalid")]
    public async Task TransientCitationRejectionRetriesThatSingleSegmentOnceWithoutFailingParallelSiblings(string transientCode)
    {
        var messages = Enumerable.Range(0, 12)
            .Select(index => Message($"m{index}", $"notice-{index}:" + new string('a', 1800), index))
            .ToArray();
        var fixture = Create(messages, 26_000);
        var failedSegmentOnce = 0;
        var targetCalls = 0;
        var siblingCalls = 0;
        var retriedBatchTargetId = messages[^1].MessageId;
        var client = new CitationRetryConcurrentClient(request =>
        {
            if (request.FullReadResponse == FullReadResponseKind.Arrangement) return Arrangement(request);
            if (request.IsEvidenceReview) return FullReadReviewTestReply.NoChanges(request);
            if (request.Evidence.Any(item => item.MessageId == retriedBatchTargetId))
            {
                Interlocked.Increment(ref targetCalls);
                if (Interlocked.Exchange(ref failedSegmentOnce, 1) == 0)
                    throw new LocalAiException(transientCode, "transient model citation hiccup");
            }
            else
            {
                Interlocked.Increment(ref siblingCalls);
            }
            return Findings(OwnedEvidence(request).Select(item => Finding($"要点-{item.MessageId}。", item)).ToArray());
        });
        var progress = new List<FullReadProgress>();

        var result = await new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结", new InlineProgress(progress.Add));

        Assert.Equal(1, failedSegmentOnce);
        Assert.Equal(2, targetCalls);
        Assert.True(result.PlannedBatchCount >= 2, $"Expected multiple batches, got {result.PlannedBatchCount}.");
        Assert.Equal(result.PlannedBatchCount - 1, siblingCalls);
        Assert.Contains(progress, item => item.Stage == "retrying_citation");
        Assert.Contains($"要点-{retriedBatchTargetId}。", result.Completion.Answer, StringComparison.Ordinal);
        Assert.Equal(messages.Length, result.ProcessedMessages);
    }

    [Fact]
    public async Task RepeatedCitationRejectionStopsAfterExactlyOneSegmentRetry()
    {
        var fixture = Create([Message("one", "课程")]);
        var client = new RecordingClient(_ => throw new LocalAiException("citation_format_invalid", "bad format"));

        var error = await Assert.ThrowsAsync<LocalAiException>(() => new FullReadAiService(client, fixture.Planner)
            .AnswerAsync(fixture.Active.Generation, Model, "总结"));

        Assert.Equal("full_read_citation_format_invalid", error.Code);
        Assert.Equal(2, client.Requests.Count);
    }

    private sealed class CitationRetryConcurrentClient(Func<AiRequest, AiCompletion> handler)
        : ILocalAiClient, IConcurrentLocalAiClient
    {
        private readonly Lock _gate = new();
        public List<AiRequest> Requests { get; } = [];
        public int MaxConcurrentTurns => 3;

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new AiModel(Model)]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate) Requests.Add(request);
            return Task.FromResult(handler(request));
        }
    }

    private sealed class VisualBudgetTestClient : ILocalAiClient, ILocalAiVisualBudget, IConcurrentLocalAiClient
    {
        private readonly HashSet<string> _visualIds;
        private readonly long _bytesPerImage;
        private readonly Lock _gate = new();
        public List<AiRequest> Requests { get; } = [];
        public long MaximumRequestImageBytes { get; }
        public int MaxConcurrentTurns => 3;

        public VisualBudgetTestClient(IEnumerable<string> visualIds, long bytesPerImage, long maxRequestImageBytes)
        {
            _visualIds = visualIds.ToHashSet(StringComparer.Ordinal);
            _bytesPerImage = bytesPerImage;
            MaximumRequestImageBytes = maxRequestImageBytes;
        }

        public bool TryGetVisualWeight(string evidenceId, out long encodedBytes, out long inputTokenUpperBound, string? modelId = null)
        {
            if (_visualIds.Contains(evidenceId))
            {
                encodedBytes = _bytesPerImage;
                inputTokenUpperBound = 1024;
                return true;
            }
            encodedBytes = 0;
            inputTokenUpperBound = 0;
            return false;
        }

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new AiModel(Model)]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            lock (_gate) Requests.Add(request);
            if (request.FullReadResponse == FullReadResponseKind.Arrangement) return Task.FromResult(Arrangement(request));
            if (request.IsEvidenceReview) return Task.FromResult(FullReadReviewTestReply.NoChanges(request));
            var findings = OwnedEvidence(request)
                .Where(item => !_visualIds.Contains(item.MessageId))
                .Select(item => Finding($"文字结论-{item.MessageId}。", item))
                .ToArray();
            return Task.FromResult(Findings(findings));
        }
    }
}
