using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadEvidenceReviewServiceTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2027-02-01T00:00:00Z");
    private const string Model = "gpt-6.1-terra";

    [Fact]
    public async Task TurningReviewOffSendsOnlyTheDraftRequestAndThePreviewSaysSo()
    {
        var fixture = Create();
        var client = new Client(request => request.IsEvidenceReview
            ? Completed(Review(request, add: true), new(60, 30, 90))
            : Completed(Draft(request), new(100, 20, 120)));
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "总结",
            budgetSettings: new AiQuestionBudgetSettings(), reasoningEffort: "medium", workspaceMemory: "用户背景");
        Assert.Equal(1, prepared.Preview.KnownReviewRequests);
        prepared.EvidenceReview = false;
        Assert.Equal(0, prepared.Preview.KnownReviewRequests);
        Assert.DoesNotContain("文字复核", prepared.Preview.Summary, StringComparison.Ordinal);

        var result = await service.ExecutePreparedAsync(prepared, new ProgressSink(_ => { }));

        Assert.Equal(1, result.RequestCount);
        Assert.Equal(0, result.ReviewRequestCount);
        Assert.DoesNotContain(client.Requests, request => request.IsEvidenceReview);
        Assert.Contains("保留的原有事实", result.Completion.Answer);
    }

    [Fact]
    public async Task ReviewUsesSameOriginalsPreservesUnchangedFactAddsOmissionAndSharesUsage()
    {
        var fixture = Create();
        var client = new Client(request => request.IsEvidenceReview
            ? Completed(Review(request, add: true), new(60, 30, 90))
            : Completed(Draft(request), new(100, 20, 120)));
        var progress = new List<FullReadProgress>();
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "总结",
            budgetSettings: new AiQuestionBudgetSettings(), reasoningEffort: "medium", workspaceMemory: "用户背景");
        Assert.Equal(1, prepared.Preview.KnownOriginalRequests);
        Assert.Equal(1, prepared.Preview.KnownReviewRequests);

        var result = await service.ExecutePreparedAsync(prepared, new ProgressSink(progress.Add));

        Assert.Equal(2, result.RequestCount);
        Assert.Equal(1, result.ReviewRequestCount);
        Assert.Equal(1, result.ReviewAddedFindings);
        Assert.Equal(0, result.ReviewReplacedFindings);
        Assert.Equal(0, result.ReviewExcludedFindings);
        Assert.Equal(new AiTokenUsage(160, 50, 210), result.TokenUsage);
        Assert.Equal(210, result.BudgetStatus!.ActualTotalTokens);
        Assert.Equal(2, result.BudgetStatus.StartedRequests);
        Assert.Equal(2, result.BudgetStatus.UsageReportedRequests);
        Assert.Equal(0, result.BudgetStatus.PendingReservationTokens);
        Assert.Equal(2, result.FindingCount);
        Assert.Contains("保留的原有事实", result.Completion.Answer);
        Assert.Contains("补回第二条独立事实", result.Completion.Answer);
        var original = client.Requests[0];
        var review = client.Requests[1];
        Assert.True(review.IsEvidenceReview);
        Assert.True(review.IsTextOnlyVerification);
        Assert.Equal(AiEvidenceKind.Original, review.EvidenceKind);
        Assert.Equal(original.Evidence.ToArray(), review.Evidence.ToArray());
        Assert.Equal(original.WorkspaceMemory, review.WorkspaceMemory);
        Assert.Equal(original.ReasoningEffort, review.ReasoningEffort);
        Assert.Empty(review.QuoteRepairTargets);
        Assert.Equal("保留的原有事实", Assert.Single(review.ReviewFindings).Text);
        Assert.Contains(progress, value => value.Stage == "waiting_review");
        Assert.Equal("complete", progress[^1].Stage);
        Assert.Equal(1, fixture.Store.Reads);
    }

    [Theory]
    [InlineData("malformed", "full_read_invalid_evidence_review")]
    [InlineData("quote", "full_read_invalid_findings")]
    [InlineData("length", "full_read_output_limit")]
    [InlineData("incomplete", "full_read_incomplete")]
    public async Task ReviewFailureStopsWithoutReturningDraftSplittingOrRetrying(string kind, string code)
    {
        var fixture = Create();
        var client = new Client(request => !request.IsEvidenceReview ? Completed(Draft(request)) : kind switch
        {
            "malformed" => Completed("{\"findings\":[],\"exclude\":[],\"placements\":[]}"),
            "quote" => Completed(Review(request, add: true, invalidQuote: true)),
            "length" => new("{}", AiCompletionStatus.Incomplete, "length") { Usage = new(20, 10, 30) },
            "incomplete" => new("{}", AiCompletionStatus.Incomplete, "error") { Usage = new(20, 10, 30) },
            _ => throw new InvalidOperationException()
        });
        var progress = new List<FullReadProgress>();

        var error = await Assert.ThrowsAsync<AiQuestionBudgetException>(() =>
            new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model,
                "总结", new ProgressSink(progress.Add), budgetSettings: new AiQuestionBudgetSettings()));

        Assert.Equal(code, error.Code);
        Assert.Equal(2, client.Requests.Count);
        Assert.DoesNotContain(client.Requests, request => request.IsQuoteRepair);
        Assert.DoesNotContain(progress, value => value.Stage == "complete");
        Assert.All(progress, value => Assert.Equal(0, value.ProcessedMessages));
    }

    [Fact]
    public async Task ScopeRevocationBeforeReviewPreventsSecondTransmission()
    {
        var fixture = Create();
        var client = new Client(request => Completed(Draft(request)));
        var callbacks = 0;
        var service = new FullReadAiService(client, fixture.Planner, _ =>
        {
            if (++callbacks == 2) fixture.Manager.Revoke();
            return Task.CompletedTask;
        });
        var error = await Record.ExceptionAsync(() => service.AnswerAsync(fixture.Active.Generation, Model, "总结"));
        Assert.NotNull(error);
        Assert.Single(client.Requests);
        Assert.Equal(2, callbacks);
    }

    [Fact]
    public async Task CancellationAfterReviewIgnoresLateProviderResponse()
    {
        var fixture = Create();
        using var cancellation = new CancellationTokenSource();
        var client = new Client(request =>
        {
            if (!request.IsEvidenceReview) return Completed(Draft(request));
            cancellation.Cancel();
            return Completed(Review(request));
        });
        var progress = new List<FullReadProgress>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model,
                "总结", new ProgressSink(progress.Add), cancellation.Token));
        Assert.Equal(2, client.Requests.Count);
        Assert.DoesNotContain(progress, value => value.Stage == "complete");
    }

    [Fact]
    public async Task ReviewInputOverProviderLimitResplitsTheBatchInsteadOfFailingAndNeverTruncates()
    {
        // The review request (batch plus draft) is always over the client's limit here. Since 11-17 the batch is
        // re-read as halves instead of failing the question; a single message that still does not fit keeps its
        // checked draft, is reported as not reviewed, and nothing is truncated.
        var fixture = Create();
        var client = new Client(request => Completed(Draft(request)))
        { Size = request => request.IsEvidenceReview ? 2_000_000 : 100, Limit = 900_000 };
        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");
        Assert.DoesNotContain(client.Requests, request => request.IsEvidenceReview);
        var extractions = client.Requests.Where(FullReadReviewTestReply.IsExtraction).ToArray();
        Assert.Equal(3, extractions.Length);
        Assert.Equal(2, extractions[0].Evidence.Count);
        Assert.Equal([1, 1], extractions.Skip(1).Select(request => request.Evidence.Count));
        Assert.Equal(extractions[0].Evidence.Select(item => item.Text), extractions.Skip(1).SelectMany(request => request.Evidence).Select(item => item.Text));
        Assert.Contains("另有 2 段", result.Notice, StringComparison.Ordinal);
        Assert.Equal(1, fixture.Store.Reads);
    }

    [Fact]
    public async Task ReviewAllowanceIsReservedBeforeSendingAndInsufficientBudgetStops()
    {
        var fixture = Create();
        var client = new Client(request => Completed(Draft(request), new(1_000, 1_000, 2_000)))
        { Size = _ => 100 };
        var error = await Assert.ThrowsAsync<AiQuestionBudgetException>(() =>
            new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结",
                budgetSettings: new AiQuestionBudgetSettings(10_000, 1)));
        Assert.Single(client.Requests);
        Assert.Equal(1, error.BudgetStatus.StartedRequests);
        Assert.Equal(2_000, error.BudgetStatus.ActualTotalTokens);
        Assert.Equal(0, error.BudgetStatus.PendingReservationTokens);
        Assert.True(error.BudgetStatus.LastRequestedReservationTokens > error.BudgetStatus.RemainingTokens);
    }

    private static string Draft(AiRequest request) => JsonSerializer.Serialize(new
    {
        findings = new[] { new { text = "保留的原有事实", sources = new[] {
            new { message_id = request.Evidence[0].MessageId, quote = request.Evidence[0].Text } } } },
        sections = Array.Empty<object>()
    });
    private static string Review(AiRequest request, bool add = false, bool invalidQuote = false) => JsonSerializer.Serialize(new
    {
        findings = add ? new[] { new { key = "a1", text = "补回第二条独立事实", sources = new[] {
            new { message_id = request.Evidence[1].MessageId, quote = invalidQuote ? "不存在于原文" : request.Evidence[1].Text } } } } : [],
        exclude = Array.Empty<object>(),
        placements = request.ReviewFindings.Select(item => new { key = item.Key, topic = "合成主题" })
            .Concat(add ? [new { key = "a1", topic = "合成主题" }] : []).ToArray()
    });
    private static AiCompletion Completed(string json, AiTokenUsage? usage = null) =>
        new(json, AiCompletionStatus.Completed, "stop") { Usage = usage ?? new(10, 5, 15) };

    private static Fixture Create()
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["synthetic-group"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var messages = Enumerable.Range(1, 2).Select(index =>
        {
            var at = Start.AddMinutes(index);
            return new CanonicalMessage(MessageIdentity.CreateStableNative("synthetic-group", index.ToString()),
                "synthetic-group", "合成群", "synthetic-author", "合成发送者", at, at, at,
                [new MessageElement(0, MessageElementKind.Text, $"第{index}条独立原文。")]);
        }).ToArray();
        var store = new Store(messages);
        return new(manager, active, new FullReadPlanner(manager, store), store);
    }
    private sealed record Fixture(ActiveQueryScopeManager Manager, ActiveQueryScope Active, FullReadPlanner Planner, Store Store);
    private sealed class Store(IReadOnlyList<CanonicalMessage> messages) : IFullScopeMessageQueryStore
    {
        public int Reads { get; private set; }
        public IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope, CancellationToken cancellationToken = default)
        { Reads++; return messages; }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException();
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => throw new InvalidOperationException();
    }
    private sealed class ProgressSink(Action<FullReadProgress> report) : IProgress<FullReadProgress>
    { public void Report(FullReadProgress value) => report(value); }
    private sealed class Client(Func<AiRequest, AiCompletion> complete) : ILocalAiClient,
        ILocalAiRequestInputSizer, ILocalAiRequestInputLimit
    {
        public List<AiRequest> Requests { get; } = [];
        public Func<AiRequest, long> Size { get; init; } = request => LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request);
        public long Limit { get; init; } = long.MaxValue;
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new(Model)]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        { Requests.Add(request); return Task.FromResult(complete(request)); }
        public long GetInputUtf8ByteUpperBound(AiRequest request) => Size(request);
        public long GetInputUtf8ByteLimit(AiRequest request) => Limit;
        public int GetPlanningInputByteBudget(int requestedBudget) => requestedBudget;
    }
}
