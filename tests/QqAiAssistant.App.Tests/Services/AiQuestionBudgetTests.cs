using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AiQuestionBudgetTests
{
    private const string Model = "synthetic-model";
    private static readonly DateTimeOffset Start = new(2026, 10, 25, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SettingsHaveABoundedDefaultAndAllowExplicitUnlimitedUse()
    {
        var settings = new AiQuestionBudgetSettings();
        Assert.Equal(5_000_000, settings.TokenLimit);
        Assert.Equal(0, new AiQuestionBudgetSettings(0).TokenLimit);
        Assert.Equal(65_536, settings.MaximumOutputTokens);
        Assert.Throws<ArgumentOutOfRangeException>(() => new AiQuestionBudgetSettings(4999));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AiQuestionBudgetSettings(10_000_001));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AiQuestionBudgetSettings(maximumOutputTokens: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AiQuestionBudgetSettings(maximumOutputTokens: 65_537));
        Assert.Equal(1, new AiQuestionBudgetSettings(5000, 1).MaximumOutputTokens);
    }

    [Fact]
    public void EachRequestReservesFullInputPlusFramingAndOutputThenSettlesReportedActualUsage()
    {
        var ledger = new AiQuestionBudgetLedger(new(25_000, 128), _ => 10_000);
        var request = Request();
        ledger.Reserve(request);
        Assert.Equal(18_320, ledger.Snapshot.PendingReservationTokens);
        Assert.Equal(6_680, ledger.Snapshot.RemainingTokens);
        ledger.Complete(new(17_900, 100, 18_000));
        Assert.Equal(new AiTokenUsage(17_900, 100, 18_000), ledger.Snapshot.ActualUsage);
        Assert.Equal(0, ledger.Snapshot.PendingReservationTokens);
        Assert.Equal(7_000, ledger.Snapshot.RemainingTokens);

        var error = Assert.Throws<AiQuestionBudgetException>(() => ledger.Reserve(request));

        Assert.Equal("full_read_token_budget_exceeded", error.Code);
        Assert.Equal(1, error.BudgetStatus.StartedRequests);
        Assert.Equal(18_320, error.BudgetStatus.LastRequestedReservationTokens);
        Assert.Contains("18,000", error.Message, StringComparison.Ordinal);
        Assert.Contains("7,000", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SiblingUsageAboveItsReservationCanBlockARequestWaitingToDispatch()
    {
        var ledger = new AiQuestionBudgetLedger(new(40_000, 128), _ => 10_000);
        var sent = ledger.ReserveHandle(Request());
        var waiting = ledger.ReserveHandle(Request());
        ledger.EnsureCanDispatch();

        ledger.CompleteResponse(sent, new AiCompletion("答复", AiCompletionStatus.Completed, "stop")
        {
            Usage = new(21_900, 100, 22_000)
        });

        var failure = Assert.Throws<AiQuestionBudgetException>(ledger.EnsureCanDispatch);
        Assert.Equal("full_read_token_budget_exceeded", failure.Code);
        Assert.Equal(22_000, failure.BudgetStatus.ActualTotalTokens);
        Assert.Equal(18_320, failure.BudgetStatus.PendingReservationTokens);
        ledger.ReleaseUndispatched(waiting);
        Assert.False(ledger.Snapshot.HasUncertainUsage);
        Assert.Equal(18_000, ledger.Snapshot.RemainingTokens);
    }

    [Fact]
    public void VerifiedDirectUsageReducesTheNextHarnessAllowanceAndZeroRemainingCannotResetIt()
    {
        var ledger = new AiQuestionBudgetLedger(new(20_000, 1), _ => 10_000);
        ledger.Reserve(Request());
        ledger.Complete(new(16_000, 600, 16_600));
        Assert.Equal(3_400, ledger.Snapshot.RemainingTokens);
        var blocked = Assert.Throws<AiQuestionBudgetException>(() => ledger.NextHarnessLimit());
        Assert.Equal("full_read_token_budget_exceeded", blocked.Code);
        Assert.Equal(16_600, blocked.BudgetStatus.ActualTotalTokens);
        Assert.Equal(1, blocked.BudgetStatus.StartedRequests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingUsageAndInterruptedRequestsNeverRefundAnUnknownReservation(bool missingUsage)
    {
        var ledger = new AiQuestionBudgetLedger(new(25_000, 128), _ => 10_000);
        ledger.Reserve(Request());
        if (missingUsage)
            Assert.Equal("full_read_token_usage_unknown", Assert.Throws<AiQuestionBudgetException>(() => ledger.Complete(null)).Code);
        else ledger.MarkInterrupted();

        var snapshot = ledger.Snapshot;
        Assert.True(snapshot.HasUncertainUsage);
        Assert.Null(snapshot.ActualUsage);
        Assert.Equal(18_320, snapshot.UncertainReservedTokens);
        Assert.Equal(6_680, snapshot.RemainingTokens);
        Assert.Equal(1, snapshot.StartedRequests);
        Assert.Equal(0, snapshot.UsageReportedRequests);
        Assert.Equal("full_read_token_usage_unknown", Assert.Throws<AiQuestionBudgetException>(() => ledger.Reserve(Request())).Code);
    }

    [Theory]
    [InlineData(0L, AiCompletionStatus.Completed, false, true)]
    [InlineData(0L, AiCompletionStatus.Completed, true, false)]
    [InlineData(0L, AiCompletionStatus.Incomplete, false, false)]
    [InlineData(25_000L, AiCompletionStatus.Completed, false, false)]
    public void OnlyAnUncappedCompletedReplyCanSettleWithoutUsage(long limit, AiCompletionStatus status,
        bool malformedUsage, bool accepted)
    {
        var ledger = new AiQuestionBudgetLedger(new(limit, 128), _ => 10_000);
        var handle = ledger.Reserve(Request());
        var completion = new AiCompletion("合成答复", status, status == AiCompletionStatus.Completed ? "stop" : "length")
        {
            HasInvalidTokenUsage = malformedUsage
        };
        if (accepted) ledger.CompleteResponse(handle, completion);
        else Assert.Equal("full_read_token_usage_unknown",
            Assert.Throws<AiQuestionBudgetException>(() => ledger.CompleteResponse(handle, completion)).Code);

        Assert.Equal(accepted, ledger.HasVerifiedCompletionWithUnknownUsage);
        Assert.Equal(0, ledger.Snapshot.PendingReservationTokens);
        Assert.Equal(18_320, ledger.Snapshot.UncertainReservedTokens);
        Assert.Null(ledger.Snapshot.ActualUsage);
        Assert.Throws<AiQuestionBudgetException>(() => ledger.Reserve(Request()));
        Assert.Throws<AiQuestionBudgetException>(() => ledger.NextHarnessLimit());
    }

    [Fact]
    public async Task PreparationDoesNotCallTheModelAndExecutionReusesItsOneReadPlanAndOutputCap()
    {
        var fixture = Create([Message("one", "完整合成通知")]);
        var client = new Client();
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "总结",
            budgetSettings: new(25_000, 128));

        Assert.Empty(client.Requests);
        Assert.Equal(1, fixture.Store.Reads);
        Assert.Equal(18_192, prepared.Preview.InputReservationTokens);
        Assert.Equal(128, prepared.Preview.OutputReservationTokens);
        Assert.False(prepared.Preview.RequiresReduction);
        Assert.Equal(1, prepared.Preview.KnownOriginalRequests);
        var result = await service.ExecutePreparedAsync(prepared);

        Assert.Equal(1, fixture.Store.Reads);
        var extraction = Assert.Single(client.Requests);
        Assert.True(FullReadReviewTestReply.IsExtraction(extraction));
        Assert.Equal(128, extraction.MaximumOutputTokens);
        Assert.Equal(new AiTokenUsage(90, 10, 100), result.TokenUsage);
        Assert.Equal(result.TokenUsage, result.BudgetStatus!.ActualUsage);
        Assert.Equal(1, result.BudgetStatus.StartedRequests);
        Assert.True(client.SizerCalls >= 2);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecutePreparedAsync(prepared));
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task InitialBudgetFailureHappensBeforeAnyModelCall()
    {
        var fixture = Create([Message("one", "完整合成通知")]);
        var client = new Client();
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "总结", budgetSettings: new(5000, 1));

        var error = await Assert.ThrowsAsync<AiQuestionBudgetException>(() => service.ExecutePreparedAsync(prepared));

        Assert.Equal("full_read_token_budget_exceeded", error.Code);
        Assert.Empty(client.Requests);
        Assert.Equal(0, error.BudgetStatus.StartedRequests);
        Assert.False(error.BudgetStatus.HasUncertainUsage);
        Assert.Equal(5000, error.BudgetStatus.RemainingTokens);
    }

    [Fact]
    public async Task PreviewWarnsWithoutRejectingTheSumAndEachActionAccountsForItsOwnRequests()
    {
        var messages = Enumerable.Range(1, 3).Select(index => Message(index.ToString(), new string('a', 5000), index)).ToArray();
        var fixture = Create(messages, 26_000);
        var client = new Client();
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "总结", budgetSettings: new(20_000, 128));

        Assert.True(prepared.Preview.OriginalBatchCount > 1);
        Assert.True(prepared.Preview.MayExceedBudget);
        Assert.True(prepared.Preview.RequiresReduction);
        Assert.Empty(client.Requests);
        var result = await service.ExecutePreparedAsync(prepared);

        Assert.Contains(client.Requests, request => request.EvidenceKind == AiEvidenceKind.DerivedSummary);
        Assert.DoesNotContain(client.Requests, request => request.IsEvidenceReview);
        Assert.Equal(result.RequestCount, result.BudgetStatus!.StartedRequests);
        Assert.Equal(result.RequestCount, result.BudgetStatus.UsageReportedRequests);
        Assert.Equal(result.RequestCount * 100L, result.BudgetStatus.ActualTotalTokens);
        var extractions = client.Requests.Where(FullReadReviewTestReply.IsExtraction).ToArray();
        var originalRows = extractions.SelectMany(request => request.Evidence)
            .Where(item => !item.IsReadOnlyOverlapContext).ToArray();
        Assert.Equal(messages.Select(item => item.MessageId),
            originalRows.Select(item => item.MessageId).Distinct(StringComparer.Ordinal));
        Assert.All(messages, message => Assert.Equal(message.VisibleText, string.Concat(originalRows
            .Where(item => item.MessageId == message.MessageId).Select(item => item.Text))));
        var reviewed = await Assert.IsType<FullReadReviewSnapshot>(result.ReviewSnapshot).ReviewAsync();
        Assert.Equal(extractions.Length, reviewed.ReviewRequestCount);
        Assert.Equal(reviewed.ReviewRequestCount, reviewed.BudgetStatus!.StartedRequests);
        Assert.Equal(reviewed.ReviewRequestCount, reviewed.BudgetStatus.UsageReportedRequests);
        Assert.Equal(reviewed.ReviewRequestCount * 100L, reviewed.BudgetStatus.ActualTotalTokens);
        Assert.Equal(result.RequestCount + reviewed.RequestCount, client.Requests.Count);
    }

    [Fact]
    public async Task InsufficientRemainderStopsBeforeTheNextBatchWithoutPublishingAPartialAnswer()
    {
        var messages = Enumerable.Range(1, 3).Select(index => Message(index.ToString(), new string('a', 5000), index)).ToArray();
        var fixture = Create(messages, 26_000);
        var client = new Client { ReportedUsage = new(17_900, 100, 18_000) };
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "总结", budgetSettings: new(25_000, 128));

        var error = await Assert.ThrowsAsync<AiQuestionBudgetException>(() => service.ExecutePreparedAsync(prepared));

        Assert.Equal("full_read_token_budget_exceeded", error.Code);
        Assert.True(FullReadReviewTestReply.IsExtraction(Assert.Single(client.Requests)));
        Assert.Equal(18_000, error.BudgetStatus.ActualTotalTokens);
        Assert.Equal(1, error.BudgetStatus.UsageReportedRequests);
        Assert.False(error.BudgetStatus.HasUncertainUsage);
        Assert.True(prepared.Preview.OriginalBatchCount > client.Requests.Count);
    }

    [Fact]
    public async Task MissingUsageStopsFurtherChunksAndReturnsUnknownConsumptionInsteadOfZero()
    {
        var fixture = Create([Message("one", new string('a', 20_000))], 26_000);
        var client = new Client { ReportedUsage = null };
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "总结", budgetSettings: new());

        var error = await Assert.ThrowsAsync<AiQuestionBudgetException>(() => service.ExecutePreparedAsync(prepared));

        Assert.Equal("full_read_token_usage_unknown", error.Code);
        Assert.Single(client.Requests);
        Assert.True(error.BudgetStatus.HasUncertainUsage);
        // The unconfirmed call keeps its input reservation plus the whole answer allowance.
        Assert.Equal(26_384 - 8192 + AiQuestionBudgetSettings.DefaultMaximumOutputTokens, error.BudgetStatus.UncertainReservedTokens);
        Assert.Equal(0, error.BudgetStatus.UsageReportedRequests);
        Assert.Contains("未确定", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteSingleBatchKeepsValidatedAnswerAndAllowsAnIndependentManualReview()
    {
        var fixture = Create([Message("one", "合成通知")]);
        var client = new Client { ReportedUsage = null };
        var service = new FullReadAiService(client, fixture.Planner);

        var result = await service.AnswerAsync(fixture.Active.Generation, Model, "总结", budgetSettings: new(0));

        Assert.Equal(AiCompletionStatus.Completed, result.Completion.Status);
        Assert.Contains("合成发现", result.Completion.Answer, StringComparison.Ordinal);
        Assert.Single(result.SourceEvidence);
        Assert.Single(client.Requests);
        Assert.True(result.BudgetStatus!.HasUncertainUsage);
        Assert.Null(result.TokenUsage);
        Assert.Equal(0, result.UsageReportedRequests);

        var reviewed = await Assert.IsType<FullReadReviewSnapshot>(result.ReviewSnapshot).ReviewAsync();
        Assert.Equal(AiCompletionStatus.Completed, reviewed.Completion.Status);
        Assert.True(reviewed.BudgetStatus!.HasUncertainUsage);
        Assert.True(client.Requests[1].IsEvidenceReview);
        Assert.Equal(2, client.Requests.Count);
    }

    [Fact]
    public async Task ManualReviewStopsBeforeTheSecondBatchWhenTheFirstReportHasNoUsage()
    {
        var messages = Enumerable.Range(1, 3).Select(index => Message(index.ToString(), new string('a', 5000), index)).ToArray();
        var fixture = Create(messages, 26_000);
        var client = new Client { SkipReviewUsage = true };
        var service = new FullReadAiService(client, fixture.Planner);
        var result = await service.AnswerAsync(fixture.Active.Generation, Model, "总结", budgetSettings: new());
        Assert.True(result.PlannedBatchCount > 1);

        var failure = await Assert.ThrowsAsync<AiQuestionBudgetException>(() =>
            Assert.IsType<FullReadReviewSnapshot>(result.ReviewSnapshot).ReviewAsync());

        Assert.Equal("full_read_token_usage_unknown", failure.Code);
        Assert.Single(client.Requests, request => request.IsEvidenceReview);
        Assert.Equal(1, failure.BudgetStatus.StartedRequests);
        Assert.Equal(0, failure.BudgetStatus.UsageReportedRequests);
        Assert.Equal(AiCompletionStatus.Completed, result.Completion.Status);
    }

    [Fact]
    public async Task FailedManualReviewRetainsItsReservationWithoutChangingTheAnswerBudget()
    {
        var fixture = Create([Message("one", "合成通知")], 26_000);
        var client = new Client { FailAtCall = 2 };
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "总结", budgetSettings: new());

        var result = await service.ExecutePreparedAsync(prepared);
        var snapshot = Assert.IsType<FullReadReviewSnapshot>(result.ReviewSnapshot);

        var error = await Assert.ThrowsAsync<AiQuestionBudgetException>(() => snapshot.ReviewAsync());

        Assert.Equal("full_read_connection_failed", error.Code);
        Assert.Equal(2, client.Requests.Count);
        Assert.True(FullReadReviewTestReply.IsExtraction(client.Requests[0]));
        Assert.True(client.Requests[1].IsEvidenceReview);
        Assert.Equal(new AiTokenUsage(90, 10, 100), result.BudgetStatus!.ActualUsage);
        Assert.Equal(1, result.BudgetStatus.StartedRequests);
        Assert.Null(error.BudgetStatus.ActualUsage);
        Assert.Equal(0, error.BudgetStatus.UsageReportedRequests);
        Assert.Equal(1, error.BudgetStatus.StartedRequests);
        // The unconfirmed call keeps its input reservation plus the whole answer allowance.
        Assert.Equal(26_384 - 8192 + AiQuestionBudgetSettings.DefaultMaximumOutputTokens, error.BudgetStatus.UncertainReservedTokens);
    }

    [Fact]
    public async Task CancelledLateReplyKeepsReservationUnknownAndPreparationCannotBeReused()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = Create([Message("one", "合成通知")]);
        var client = new Client { CancelBeforeReply = cancellation };
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "总结", budgetSettings: new());

        var error = await Assert.ThrowsAsync<AiQuestionBudgetCanceledException>(() =>
            service.ExecutePreparedAsync(prepared, cancellationToken: cancellation.Token));

        Assert.Single(client.Requests);
        Assert.True(error.BudgetStatus.HasUncertainUsage);
        Assert.Null(error.BudgetStatus.ActualUsage);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecutePreparedAsync(prepared));
        Assert.Single(client.Requests);
    }

    [Fact]
    public async Task ScopeRevocationAndForeignServiceCannotSendAPreparedPlan()
    {
        var fixture = Create([Message("one", "合成通知")]);
        var client = new Client();
        var service = new FullReadAiService(client, fixture.Planner);
        var prepared = await service.PrepareAsync(fixture.Active.Generation, Model, "总结", budgetSettings: new());
        await Assert.ThrowsAsync<ArgumentException>(() => new FullReadAiService(client, fixture.Planner).ExecutePreparedAsync(prepared));
        fixture.Manager.Revoke();

        var error = await Assert.ThrowsAsync<AiQuestionBudgetException>(() => service.ExecutePreparedAsync(prepared));

        Assert.Empty(client.Requests);
        Assert.Equal(0, error.BudgetStatus.StartedRequests);
        Assert.False(error.BudgetStatus.HasUncertainUsage);
    }

    [Fact]
    public async Task LegacyCallsWithoutAnExplicitBudgetKeepMissingUsageCompatibility()
    {
        var fixture = Create([Message("one", "合成通知")]);
        var client = new Client { ReportedUsage = null };
        var result = await new FullReadAiService(client, fixture.Planner).AnswerAsync(fixture.Active.Generation, Model, "总结");
        Assert.Null(result.BudgetStatus);
        Assert.Null(result.TokenUsage);
        Assert.Single(client.Requests);
        Assert.All(client.Requests, request => Assert.Null(request.MaximumOutputTokens));
    }

    private static AiRequest Request() => new(Model, "合成问题", [new("id", "合成原文")]);
    private static Fixture Create(IReadOnlyList<CanonicalMessage> messages, int byteBudget = 760_000)
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["synthetic-group"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var store = new Store(messages);
        return new(manager, active, new(manager, store, byteBudget), store);
    }
    private static CanonicalMessage Message(string id, string text, int minute = 1)
    {
        var at = Start.AddMinutes(minute);
        return new(MessageIdentity.CreateStableNative("synthetic-group", id), "synthetic-group", "合成群",
            "synthetic-sender", "合成同学", at, at, at, [new(0, MessageElementKind.Text, text)]);
    }
    private sealed record Fixture(ActiveQueryScopeManager Manager, ActiveQueryScope Active, FullReadPlanner Planner, Store Store);
    private sealed class Store(IReadOnlyList<CanonicalMessage> messages) : IMessageQueryStore
    {
        public int Reads { get; private set; }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Unscoped reads are forbidden.");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) { Reads++; return messages; }
    }
    private sealed class Client : ILocalAiClient, ILocalAiRequestInputSizer
    {
        public List<AiRequest> Requests { get; } = [];
        public int SizerCalls { get; private set; }
        public AiTokenUsage? ReportedUsage { get; init; } = new(90, 10, 100);
        public bool SkipReviewUsage { get; init; }
        public int FailAtCall { get; init; }
        public CancellationTokenSource? CancelBeforeReply { get; init; }
        public long GetInputUtf8ByteUpperBound(AiRequest request) { SizerCalls++; return 10_000; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new(Model)]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (Requests.Count == FailAtCall) throw new LocalAiException("connection_failed", "合成连接失败");
            CancelBeforeReply?.Cancel();
            if (request.IsEvidenceReview)
                return Task.FromResult(FullReadReviewTestReply.NoChanges(request, SkipReviewUsage ? null : ReportedUsage));
            var answer = request.FullReadResponse == FullReadResponseKind.Arrangement
                ? JsonSerializer.Serialize(new { sections = new[] { new { title = "合成分组",
                    finding_ids = request.Evidence.Select(item => item.MessageId).ToArray() } } })
                : JsonSerializer.Serialize(new { findings = request.Evidence.Where(item => !item.IsReadOnlyOverlapContext).Select(item => new {
                    text = "合成发现", sources = new[] { new { message_id = item.MessageId, quote = item.Text } }
                }).ToArray() });
            return Task.FromResult(new AiCompletion(answer,
                AiCompletionStatus.Completed, "stop") { Usage = ReportedUsage });
        }
    }
}
