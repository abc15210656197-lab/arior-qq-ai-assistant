using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadQuoteRepairServiceTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");
    private const string Model = "gpt-6.1-sol";
    private static readonly AiTokenUsage OriginalUsage = new(100, 20, 120);
    private static readonly AiTokenUsage RepairUsage = new(70, 30, 100);
    private static readonly AiTokenUsage ReviewUsage = new(50, 10, 60);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RepairedDuplicateInFinding24FollowsQuestionPolicy(bool streaming, bool strict)
    {
        const string original = "下午三点集合。";
        var source = Message("notice", original);
        var fixture = Create([source]);
        var findings = Findings(Enumerable.Range(1, 25).Select(index => index == 24
            ? Finding("第24条安排", (source.MessageId, original), (source.MessageId, "改写的引文"))
            : Finding($"第{index}条安排", (source.MessageId, original))).ToArray());
        var client = new RecordingClient(request => request.IsQuoteRepair
            ? Completed(RepairReply(request), RepairUsage)
            : Completed(findings, OriginalUsage));
        var service = new FullReadAiService(client, fixture.Planner);

        Task<FullReadAiResult> Run() => streaming
            ? service.AnswerStreamingAsync(fixture.Active.Generation, Model, "总结", null, CancellationToken.None,
                rejectDuplicateCitations: strict)
            : service.AnswerAsync(fixture.Active.Generation, Model, "总结", rejectDuplicateCitations: strict);

        if (strict)
        {
            var failure = await Assert.ThrowsAsync<LocalAiException>(Run);
            Assert.Equal("full_read_invalid_findings", failure.Code);
            Assert.Contains("24", failure.Message);
            Assert.Contains("重复", failure.Message);
        }
        else
        {
            var result = await Run();
            Assert.Equal(25, result.PresentedFindingCount);
            Assert.Contains("第24条安排 " + Cite(source.MessageId), result.Completion.Answer);
            Assert.Contains("第25条安排 " + Cite(source.MessageId), result.Completion.Answer);
            Assert.Equal(2, result.UsageReportedRequests);
            Assert.Equal(220, result.TokenUsage!.TotalTokens);
        }
        Assert.Equal(2, client.Requests.Count);
        Assert.True(client.Requests[1].IsQuoteRepair);
    }

    [Theory]
    [InlineData(Model, "low")]
    [InlineData("gpt-6.1-terra", "none")]
    public async Task OneCorrectionPreservesFindingsAndSuppliesTheRepairedDraftToManualReview(string model, string repairEffort)
    {
        var one = Message("one", "第一条原话。第一条补充条件。");
        var two = Message("two", "第二条原话。第二条补充条件。", 2);
        var three = Message("three", "第三条原话。", 3);
        var fixture = Create([one, two, three]);
        const string first = "第一项保持原样。";
        const string second = "**第二项**\n正文与条件必须保留。";
        const string third = "第三项不能丢失。";
        const string fourth = "第四项也需修正。";
        var original = Findings(
            Finding(first, (one.MessageId, "第一条原话。")),
            Finding(second, (one.MessageId, "第一条补充条件。"), (two.MessageId, "改写的第二条概括")),
            Finding(third, (three.MessageId, "第三条原话。")),
            Finding(fourth, (one.MessageId, "改写的第一条概括")));
        var client = new RecordingClient(request => request.IsQuoteRepair
            ? Completed(RepairReply(request, reverse: true), RepairUsage)
            : Completed(original, OriginalUsage));
        var progress = new List<FullReadProgress>();
        var previous = new AiConversationTurn("OLD_QUESTION", "OLD_ANSWER");
        const string memory = "OLD_WORKSPACE_MEMORY";
        const string learned = "OLD_DYNAMIC_MEMORY";

        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(
            fixture.Active.Generation, model, "总结", new InlineProgress(progress.Add), reasoningEffort: "high",
            conversationTurns: [previous], budgetSettings: new AiQuestionBudgetSettings(),
            workspaceMemory: memory, dynamicContextMemory: learned);

        Assert.Equal(2, client.Requests.Count);
        Assert.Equal("high", client.Requests[0].ReasoningEffort);
        Assert.Equal(repairEffort, client.Requests[1].ReasoningEffort);
        Assert.Equal(2, result.RequestCount);
        Assert.Equal(2, result.UsageReportedRequests);
        Assert.Equal(new AiTokenUsage(170, 50, 220), result.TokenUsage);
        Assert.Equal(0, result.ReviewRequestCount);
        Assert.Equal(result.TokenUsage, result.Completion.Usage);
        var budget = Assert.IsType<AiQuestionBudgetStatus>(result.BudgetStatus);
        Assert.Equal(2, budget.StartedRequests);
        Assert.Equal(2, budget.UsageReportedRequests);
        Assert.Equal(220, budget.ActualTotalTokens);
        Assert.Equal(0, budget.PendingReservationTokens);
        Assert.False(budget.HasUncertainUsage);
        Assert.Equal(4, result.FindingCount);
        Assert.Equal(4, result.PresentedFindingCount);
        Assert.Equal(3, result.ProcessedMessages);
        Assert.Equal(result.TotalMessages, result.ProcessedMessages);
        Assert.Equal(new[] { one.MessageId, two.MessageId, three.MessageId }.Order(),
            result.SourceEvidence.Select(source => source.MessageId).Order());
        var answer = result.Completion.Answer;
        var contentWithoutCitationMarkers = System.Text.RegularExpressions.Regex.Replace(answer,
            @" \[message_id:[^\]]+\]", string.Empty);
        var previousPosition = -1;
        foreach (var text in new[] { first, second, third, fourth })
        {
            var position = contentWithoutCitationMarkers.IndexOf(text, StringComparison.Ordinal);
            Assert.True(position > previousPosition, "Original findings must remain verbatim and in order.");
            previousPosition = position;
        }
        var secondParagraph = answer[answer.IndexOf(second.Split('\n')[0], StringComparison.Ordinal)..answer.IndexOf(third, StringComparison.Ordinal)];
        Assert.Contains(Cite(one.MessageId), secondParagraph, StringComparison.Ordinal);
        Assert.Contains(Cite(two.MessageId), secondParagraph, StringComparison.Ordinal);
        Assert.DoesNotContain("改写的第二条概括", answer, StringComparison.Ordinal);
        Assert.Equal("complete", progress[^1].Stage);
        Assert.Equal(1, fixture.Store.FullReads);

        var initial = client.Requests[0];
        Assert.Empty(initial.QuoteRepairTargets);
        Assert.Equal(previous, Assert.Single(initial.ConversationTurns));
        Assert.Equal(memory, initial.WorkspaceMemory);
        Assert.Equal(learned, initial.DynamicContextMemory);
        var repair = client.Requests[1];
        Assert.Equal(FullReadResponseKind.Findings, repair.FullReadResponse);
        Assert.Equal(AiEvidenceKind.Original, repair.EvidenceKind);
        Assert.Equal(new[] { one.MessageId, two.MessageId }.Order(),
            repair.Evidence.Select(item => item.MessageId).Order());
        Assert.Null(repair.AppendSession);
        Assert.Equal(2, repair.QuoteRepairTargets.Count);
        Assert.Equal(new[] { second, fourth }, repair.QuoteRepairTargets.Select(target => target.FindingText));
        Assert.Equal(new[] { two.MessageId, one.MessageId }, repair.QuoteRepairTargets.Select(target => target.MessageId));
        Assert.Equal(new[] { "改写的第二条概括", "改写的第一条概括" },
            repair.QuoteRepairTargets.Select(target => target.InvalidQuote));
        Assert.Equal(2, repair.QuoteRepairTargets.Select(target => target.Key).Distinct(StringComparer.Ordinal).Count());
        Assert.Empty(repair.ConversationTurns);
        Assert.Null(repair.WorkspaceMemory);
        Assert.Null(repair.DynamicContextMemory);
        Assert.All(new[] { previous.Question, previous.Answer, memory, learned },
            old => Assert.DoesNotContain(old, repair.Question, StringComparison.Ordinal));
        var reviewed = await Assert.IsType<FullReadReviewSnapshot>(result.ReviewSnapshot).ReviewAsync();
        var review = Assert.Single(client.Requests, request => request.IsEvidenceReview);
        Assert.Empty(review.QuoteRepairTargets);
        FullReadReviewTestReply.AssertSameOriginals(initial.Evidence, review.Evidence);
        Assert.Equal(new[] { first, second, third, fourth }, review.ReviewFindings.Select(item => item.Text));
        Assert.All(review.ReviewFindings, item => Assert.True(item.Editable));
        Assert.DoesNotContain(review.ReviewFindings.SelectMany(item => item.Sources),
            source => source.Quote.StartsWith("改写的", StringComparison.Ordinal));
        Assert.Equal(3, client.Requests.Count);
        Assert.Equal(1, reviewed.ReviewRequestCount);
        Assert.Equal(1, reviewed.UsageReportedRequests);
        Assert.Equal(ReviewUsage, reviewed.TokenUsage);
        Assert.Equal(ReviewUsage, reviewed.BudgetStatus!.ActualUsage);
        Assert.Equal(answer, reviewed.Completion.Answer);
        Assert.Equal(1, fixture.Store.FullReads);
    }

    [Fact]
    public async Task OmittedCorrectionTargetsMarkPartiallyVerifiedFindingsAndOmitUnsupportedFindings()
    {
        var one = Message("one", "第一条原话。");
        var two = Message("two", "第二条原话。", 2);
        var three = Message("three", "第三条原话。", 3);
        var four = Message("four", "未被引用的材料。", 4);
        var fixture = Create([one, two, three, four]);
        var original = Findings(
            Finding("修好了的发现。", (one.MessageId, "概括文字一")),
            Finding("缺少一部分证据的发现。", (two.MessageId, two.VisibleText), (three.MessageId, "概括文字三")),
            Finding("没有核实来源的发现。", (three.MessageId, "另一处非连续原话")),
            Finding("原本就核实的发现。", (two.MessageId, two.VisibleText)));
        var client = new RecordingClient(request => request.IsQuoteRepair
            ? Completed(Findings(
                Finding(request.QuoteRepairTargets[0].Key, (one.MessageId, one.VisibleText)),
                Finding("模型额外返回的未知目标", (three.MessageId, three.VisibleText))), RepairUsage)
            : Completed(original, OriginalUsage));
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "总结");

        var result = await service.ExecutePreparedAsync(prepared);

        Assert.Equal(2, result.RequestCount);
        Assert.Equal(4, result.ProcessedMessages);
        Assert.Equal(3, result.FindingCount);
        Assert.Equal(new[] { one.MessageId, three.MessageId }.Order(),
            client.Requests[1].Evidence.Select(item => item.MessageId).Order());
        Assert.Contains("修好了的发现。 " + Cite(one.MessageId), result.Completion.Answer);
        Assert.Contains("**待核对 · 部分引文未核实**\n缺少一部分证据的发现。 " + Cite(two.MessageId), result.Completion.Answer);
        Assert.Contains("原本就核实的发现。 " + Cite(two.MessageId), result.Completion.Answer);
        Assert.DoesNotContain("没有核实来源的发现。", result.Completion.Answer);
        Assert.DoesNotContain(Cite(three.MessageId), result.Completion.Answer);
        Assert.DoesNotContain("模型额外返回的未知目标", result.Completion.Answer);
        Assert.Contains("其中 1 处摘录", result.Notice);
    }

    [Fact]
    public async Task ASecondInvalidQuoteStopsAfterExactlyOneCorrectionWithoutPublishingOrLooping()
    {
        var source = Message("one", "本条连续原文。");
        var fixture = Create([source, Message("two", "其他原文。", 2)]);
        var client = new RecordingClient(request => request.IsQuoteRepair
            ? Completed(Findings(request.QuoteRepairTargets.Select(target =>
                Finding(target.Key, (target.MessageId, "第二次仍不是原话"))).ToArray()), RepairUsage)
            : Completed(InvalidOriginal(source), OriginalUsage));
        var progress = new List<FullReadProgress>();

        var error = await Assert.ThrowsAsync<AiQuestionBudgetException>(() =>
            new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation,
                Model, "总结", new InlineProgress(progress.Add), budgetSettings: new AiQuestionBudgetSettings()));

        Assert.Equal("full_read_invalid_findings", error.Code);
        Assert.Equal(2, client.Requests.Count);
        Assert.False(client.Requests[0].IsQuoteRepair);
        Assert.True(client.Requests[1].IsQuoteRepair);
        Assert.Equal(2, error.BudgetStatus.StartedRequests);
        Assert.Equal(2, error.BudgetStatus.UsageReportedRequests);
        Assert.Equal(new AiTokenUsage(170, 50, 220), error.BudgetStatus.ActualUsage);
        Assert.False(error.BudgetStatus.HasUncertainUsage);
        AssertFailedWithoutPublishing(progress);
        Assert.Equal(1, fixture.Store.FullReads);
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("unknown-source")]
    [InlineData("unread-media")]
    public async Task ANonQuotationFailureAfterAnEarlierBadQuoteNeverStartsCorrection(string failure)
    {
        var source = Message("one", "本条连续原文。");
        var media = Message("image", "[图片]", 2, MessageElementKind.Image);
        var fixture = Create([source, media]);
        var disallowed = failure switch
        {
            "schema" => (object)new { text = "多余字段", sources = new[] {
                new { message_id = source.MessageId, quote = source.VisibleText } }, extra = true },
            "unknown-source" => Finding("越界来源", ("outside-scope", "不可读取的原话")),
            "unread-media" => Finding("未读图片内容", (media.MessageId, null)),
            _ => throw new ArgumentOutOfRangeException(nameof(failure))
        };
        var original = Findings(Finding("前一项坏引文", (source.MessageId, "不是连续原话")), disallowed);
        var client = new RecordingClient(_ => Completed(original, OriginalUsage));
        var progress = new List<FullReadProgress>();

        var error = await Assert.ThrowsAsync<LocalAiException>(() =>
            new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation,
                Model, "总结", new InlineProgress(progress.Add)));

        Assert.Equal("full_read_invalid_findings", error.Code);
        Assert.False(Assert.Single(client.Requests).IsQuoteRepair);
        AssertFailedWithoutPublishing(progress);
        Assert.Equal(1, fixture.Store.FullReads);
    }

    [Fact]
    public async Task RevocationInTheSecondRuntimeCallbackPreventsSendingCorrection()
    {
        var source = Message("one", "本条连续原文。");
        var fixture = Create([source]);
        var client = new RecordingClient(_ => Completed(InvalidOriginal(source), OriginalUsage));
        var runtimeCalls = 0;
        var service = new FullReadAiService(client, fixture.Planner, _ =>
        {
            if (++runtimeCalls == 2) fixture.Manager.Revoke();
            return Task.CompletedTask;
        });
        var progress = new List<FullReadProgress>();

        await Assert.ThrowsAsync<NoActiveScopeException>(() => service.AnswerAsync(
            fixture.Active.Generation, Model, "总结", new InlineProgress(progress.Add)));

        Assert.Equal(2, runtimeCalls);
        Assert.False(Assert.Single(client.Requests).IsQuoteRepair);
        AssertFailedWithoutPublishing(progress);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevocationWhileCorrectionIsInFlightRejectsItsLateResponseAndRetainsReservation(bool stream)
    {
        var source = Message("one", "本条连续原文。");
        var fixture = Create([source]);
        var client = new RecordingClient(request =>
        {
            if (!request.IsQuoteRepair) return Completed(InvalidOriginal(source), OriginalUsage);
            fixture.Manager.Revoke();
            return Completed(RepairReply(request), RepairUsage);
        });
        var progress = new List<FullReadProgress>();
        var service = new FullReadAiService(client, fixture.Planner);
        var reports = new InlineProgress(progress.Add);
        var settings = new AiQuestionBudgetSettings();

        var error = await Assert.ThrowsAsync<AiQuestionBudgetException>(() => stream
            ? service.AnswerStreamingAsync(fixture.Active.Generation, Model, "总结", reports, CancellationToken.None,
                budgetSettings: settings)
            : service.AnswerAsync(fixture.Active.Generation, Model, "总结", reports, budgetSettings: settings));

        Assert.IsType<NoActiveScopeException>(error.InnerException);
        Assert.Equal(2, client.Requests.Count);
        Assert.Equal(2, error.BudgetStatus.StartedRequests);
        Assert.Equal(1, error.BudgetStatus.UsageReportedRequests);
        Assert.Equal(OriginalUsage, error.BudgetStatus.ActualUsage);
        Assert.True(error.BudgetStatus.HasUncertainUsage);
        Assert.True(error.BudgetStatus.UncertainReservedTokens > 0);
        Assert.Equal(0, error.BudgetStatus.PendingReservationTokens);
        AssertFailedWithoutPublishing(progress);
    }

    [Fact]
    public async Task TheSameQuestionBudgetCanBlockCorrectionBeforeItsClientCall()
    {
        var source = Message("one", "本条连续原文。");
        var fixture = Create([source, Message("two", "其他原文。", 2)]);
        var firstUsage = new AiTokenUsage(19_000, 0, 19_000);
        var client = new RecordingClient(_ => Completed(InvalidOriginal(source), firstUsage))
        {
            InputSize = _ => 100
        };
        var progress = new List<FullReadProgress>();

        var error = await Assert.ThrowsAsync<AiQuestionBudgetException>(() =>
            new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation,
                Model, "总结", new InlineProgress(progress.Add),
                budgetSettings: new AiQuestionBudgetSettings(tokenLimit: 20_000, maximumOutputTokens: 100)));

        Assert.Equal("full_read_token_budget_exceeded", error.Code);
        Assert.False(Assert.Single(client.Requests).IsQuoteRepair);
        Assert.Equal(1, error.BudgetStatus.StartedRequests);
        Assert.Equal(1, error.BudgetStatus.UsageReportedRequests);
        Assert.Equal(firstUsage, error.BudgetStatus.ActualUsage);
        Assert.Equal(1_000, error.BudgetStatus.RemainingTokens);
        Assert.True(error.BudgetStatus.LastRequestedReservationTokens > error.BudgetStatus.RemainingTokens);
        Assert.Equal(0, error.BudgetStatus.PendingReservationTokens);
        Assert.False(error.BudgetStatus.HasUncertainUsage);
        AssertFailedWithoutPublishing(progress);
        Assert.Equal(1, fixture.Store.FullReads);
    }

    [Theory]
    [InlineData(AiCompletionStatus.Incomplete)]
    [InlineData(AiCompletionStatus.Completed)]
    public async Task CorrectionOutputLengthStopsWithoutSplittingOrRereadingAnyOriginal(AiCompletionStatus status)
    {
        var messages = Enumerable.Range(0, 4).Select(index => Message(index.ToString(), "合成原话。", index)).ToArray();
        var fixture = Create(messages);
        var client = new RecordingClient(request => request.IsQuoteRepair
            ? new AiCompletion("{\"findings\":[", status, "length") { Usage = RepairUsage }
            : Completed(InvalidOriginal(messages[0]), OriginalUsage));
        var progress = new List<FullReadProgress>();

        var error = await Assert.ThrowsAsync<AiQuestionBudgetException>(() =>
            new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation,
                Model, "总结", new InlineProgress(progress.Add), budgetSettings: new AiQuestionBudgetSettings()));

        Assert.Equal("full_read_output_limit", error.Code);
        Assert.Equal(2, client.Requests.Count);
        Assert.False(client.Requests[0].IsQuoteRepair);
        Assert.True(client.Requests[1].IsQuoteRepair);
        Assert.Equal(4, client.Requests[0].Evidence.Count);
        Assert.Equal(messages[0].MessageId, Assert.Single(client.Requests[1].Evidence).MessageId);
        Assert.Equal(2, error.BudgetStatus.StartedRequests);
        Assert.Equal(2, error.BudgetStatus.UsageReportedRequests);
        Assert.Equal(new AiTokenUsage(170, 50, 220), error.BudgetStatus.ActualUsage);
        Assert.False(error.BudgetStatus.HasUncertainUsage);
        AssertFailedWithoutPublishing(progress);
        Assert.Equal(1, fixture.Store.FullReads);
    }

    [Fact]
    public async Task CorrectionInputLimitStopsBeforeSendingWithoutSplittingOrRereadingOriginals()
    {
        var messages = Enumerable.Range(0, 4).Select(index => Message(index.ToString(), "合成原话。", index)).ToArray();
        var fixture = Create(messages);
        var measuredRepair = false;
        var client = new RecordingClient(_ => Completed(InvalidOriginal(messages[0]), OriginalUsage))
        {
            InputSize = request =>
            {
                if (!request.IsQuoteRepair) return 100;
                measuredRepair = true;
                return 101;
            },
            InputLimit = 100
        };
        var progress = new List<FullReadProgress>();

        var error = await Assert.ThrowsAsync<LocalAiException>(() =>
            new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation,
                Model, "总结", new InlineProgress(progress.Add)));

        Assert.Equal("full_read_input_too_large", error.Code);
        Assert.True(measuredRepair);
        Assert.False(Assert.Single(client.Requests).IsQuoteRepair);
        Assert.Equal(4, client.Requests[0].Evidence.Count);
        AssertFailedWithoutPublishing(progress);
        Assert.Equal(1, fixture.Store.FullReads);
    }

    private static string InvalidOriginal(CanonicalMessage source) =>
        Findings(Finding("不可接受的原发现。", (source.MessageId, "这不是原文的连续引文")));

    private static string RepairReply(AiRequest request, bool reverse = false)
    {
        var targets = reverse ? request.QuoteRepairTargets.Reverse() : request.QuoteRepairTargets;
        return Findings(targets.Select(target => Finding(target.Key,
            (target.MessageId, request.Evidence.First(source => source.MessageId == target.MessageId).Text))).ToArray());
    }

    private static object Finding(string text, params (string MessageId, string? Quote)[] sources) => new
    {
        text,
        sources = sources.Select(source => new { message_id = source.MessageId, quote = source.Quote }).ToArray()
    };

    private static string Findings(params object[] findings) => JsonSerializer.Serialize(new { findings, sections = Array.Empty<object>() });
    private static AiCompletion Completed(string answer, AiTokenUsage usage) => new(answer, AiCompletionStatus.Completed, "stop") { Usage = usage };
    private static string Cite(string id) => $"[message_id:{id}]";

    private static void AssertFailedWithoutPublishing(IReadOnlyList<FullReadProgress> progress)
    {
        Assert.DoesNotContain(progress, update => update.Stage == "complete");
        Assert.All(progress, update => Assert.Equal(0, update.ProcessedMessages));
    }

    private static Fixture Create(IReadOnlyList<CanonicalMessage> messages)
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group-a"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var store = new SyntheticStore(messages);
        return new(manager, active, new FullReadPlanner(manager, store), store);
    }

    private static CanonicalMessage Message(string id, string text, int minute = 1,
        MessageElementKind kind = MessageElementKind.Text)
    {
        var at = Start.AddMinutes(minute);
        return new(MessageIdentity.CreateStableNative("group-a", id), "group-a", "合成课程群", "synthetic-student",
            "合成同学", at, at, at, [new MessageElement(0, kind, text)]);
    }

    private sealed record Fixture(ActiveQueryScopeManager Manager, ActiveQueryScope Active,
        FullReadPlanner Planner, SyntheticStore Store);

    private sealed class SyntheticStore(IReadOnlyList<CanonicalMessage> messages) : IFullScopeMessageQueryStore
    {
        public int FullReads { get; private set; }
        public IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FullReads++;
            return messages;
        }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Unscoped reads are forbidden.");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => throw new InvalidOperationException("Use the complete scoped read.");
    }

    private sealed class InlineProgress(Action<FullReadProgress> report) : IProgress<FullReadProgress>
    {
        public void Report(FullReadProgress value) => report(value);
    }

    private sealed class RecordingClient(Func<AiRequest, AiCompletion> complete)
        : ILocalAiClient, ILocalAiRequestInputSizer, ILocalAiRequestInputLimit
    {
        public List<AiRequest> Requests { get; } = [];
        public Func<AiRequest, long> InputSize { get; init; } = request => LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request);
        public long InputLimit { get; init; } = long.MaxValue;
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new(Model)]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (request.IsEvidenceReview)
                return Task.FromResult(FullReadReviewTestReply.NoChanges(request, ReviewUsage));
            return Task.FromResult(complete(request));
        }
        public long GetInputUtf8ByteUpperBound(AiRequest request) => InputSize(request);
        public long GetInputUtf8ByteLimit(AiRequest request) => InputLimit;
        public int GetPlanningInputByteBudget(int requestedBudget) => requestedBudget;
    }
}
