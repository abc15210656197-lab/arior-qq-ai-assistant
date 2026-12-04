using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadRetryTests
{
    private const string TestModel = LocalAiDefaults.PreferredModelId;
    private const string TestQuestion = "总结群消息";
    private static readonly DateTimeOffset AskedAt = new(2026, 12, 3, 6, 39, 0, TimeSpan.Zero);
    private static readonly AiQuestionBudgetSettings TestBudget = new(500_000);
    // Both planning estimators charge two tokens per kana character. Each source fits,
    // and together the two sources exceed the actual model's planning budget.
    private static readonly string BatchFiller = new('あ', RequestTokenEstimator.PlanningInputTokenBudgetForCodex(TestModel) * 3 / 10);

    [Fact]
    public async Task StreamingRetryWithAllConfirmedBatchesCompletesWithoutDispatchOrCurrentUsage()
    {
        var (generation, planner, _) = TestArchive();
        using var retry = new FullReadAiService.RetryCheckpoint(generation, AskedAt);
        var client = new CodexCliAiClient();
        await AddConfirmedBatchesAsync(planner, client, retry, includeSecond: true);
        Assert.True(retry.RetainForRetry());
        Assert.True(retry.TryBeginRetry(generation));
        var service = new FullReadAiService(client, planner, _ =>
            throw new InvalidOperationException("Model access is disabled for this retry regression."));
        var updates = new List<FullReadProgress>();
        var result = await service.AnswerStreamingAsync(generation, TestModel, TestQuestion,
            new InlineProgress(updates.Add), CancellationToken.None, budgetSettings: TestBudget, reasoningEffort: "medium", retry: retry);

        Assert.DoesNotContain(updates, update => update.Kind == FullReadProgressKind.BatchSent);
        var completed = updates.Where(update => update.Kind == FullReadProgressKind.BatchCompleted).ToArray();
        Assert.Equal(new[] { 1, 2 }, completed.Select(update => update.BatchIndex));
        Assert.All(completed, update =>
        {
            Assert.True(update.Reused);
            Assert.Equal(0, update.SentOriginalMessageCount);
            Assert.Null(update.ReportedInputTokens);
        });
        Assert.Equal(2, result.ReusedReadParts);
        Assert.Equal(2, result.ProcessedMessages);
        Assert.Equal(2, result.TotalMessages);
        Assert.Equal(0, result.RequestCount);
        Assert.Equal(0, result.BudgetStatus!.StartedRequests);
        Assert.Equal(0, result.BudgetStatus.PendingReservationTokens);
        Assert.Equal(0, result.StreamingPreparation!.KnownOriginalRequests);
        Assert.Equal(0, result.StageTimings!.ExtractionRequests);
        Assert.Null(result.TokenUsage);
        Assert.Contains("周三开会", result.Completion.Answer);
    }

    [Theory]
    [InlineData("full_read_timeout", false)]
    [InlineData("full_read_invalid_findings", true)]
    public async Task StreamingRetryAttemptsAnUnconfirmedSiblingAndRejectsAChangedEarlierBatch(
        string failureCode, bool rejectDuplicateCitations)
    {
        var (generation, planner, store) = TestArchive();
        using var retry = new FullReadAiService.RetryCheckpoint(generation, AskedAt);
        var client = new CodexCliAiClient();
        await AddConfirmedBatchesAsync(planner, client, retry, includeSecond: false, rejectDuplicateCitations);
        Assert.True(retry.RetainForRetry());
        Assert.True(retry.TryBeginRetry(generation));
        var connecting = new List<int>();
        var progress = new InlineProgress(update =>
        {
            if (update.Stage == "connecting") connecting.Add(update.BatchIndex);
        });
        var service = new FullReadAiService(client, planner, _ =>
            throw new LocalAiException(failureCode, "Synthetic failure before external model access."));

        var failure = await Assert.ThrowsAsync<AiQuestionBudgetException>(() =>
            service.AnswerStreamingAsync(generation, TestModel, TestQuestion, progress, CancellationToken.None,
                budgetSettings: TestBudget, reasoningEffort: "medium", retry: retry, rejectDuplicateCitations: rejectDuplicateCitations));
        Assert.Equal(failureCode, failure.Code);
        Assert.Equal(2, Assert.Single(connecting));

        store.Messages = [Message("group-1", "周四开会"), Message("group-2", "暂无其他事项")];
        connecting.Clear();
        Assert.True(retry.RetainForRetry());
        Assert.True(retry.TryBeginRetry(generation));
        await Assert.ThrowsAsync<AiQuestionBudgetException>(() =>
            service.AnswerStreamingAsync(generation, TestModel, TestQuestion, progress, CancellationToken.None,
                budgetSettings: TestBudget, reasoningEffort: "medium", retry: retry, rejectDuplicateCitations: rejectDuplicateCitations));
        Assert.Equal(1, Assert.Single(connecting));
    }

    [Fact]
    public void OnlyPreviousAttemptResultsCanBeReused()
    {
        var saidAt = new DateTimeOffset(2026, 12, 3, 6, 39, 0, TimeSpan.Zero);
        var generation = Guid.NewGuid();
        using var retry = new FullReadAiService.RetryCheckpoint(generation, saidAt);
        var firstDraft = new FullReadFindingBatch([new("f1", "来周三开会", [new("msg1", "周三开会")])], []);
        var secondDraft = new FullReadFindingBatch([new("f1", "老师发来图片", [new("img1", null)])], []);
        string[] delivered = ["img1"];
        retry.Save("first", firstDraft, 0, []);
        Assert.Null(retry.Find("first"));
        Assert.True(retry.RetainForRetry());
        Assert.False(retry.TryBeginRetry(Guid.NewGuid()));
        Assert.Null(retry.Find("first"));
        Assert.True(retry.TryBeginRetry(generation));

        Assert.Equal(saidAt, retry.QuestionTime);
        Assert.Same(firstDraft, retry.Find("first")!.Draft);
        Assert.Null(retry.Find("failed"));
        retry.Save("second", secondDraft, 1, delivered);
        delivered[0] = "different";
        Assert.Null(retry.Find("second"));
        Assert.True(retry.RetainForRetry());
        Assert.True(retry.TryBeginRetry(generation));
        var saved = Assert.IsType<FullReadAiService.ConfirmedRead>(retry.Find("second"));
        Assert.Same(secondDraft, saved.Draft);
        Assert.Equal(1, saved.CorrectedQuotes);
        Assert.Equal("img1", Assert.Single(saved.DeliveredVisualSources));

        retry.Dispose();
        Assert.Null(retry.Find("first"));
        Assert.False(retry.RetainForRetry());
    }

    [Fact]
    public void AResultAboveTheMemoryLimitDoesNotDisplaceValidatedResults()
    {
        var generation = Guid.NewGuid();
        using var retry = new FullReadAiService.RetryCheckpoint(generation, DateTimeOffset.UtcNow);
        var small = new FullReadFindingBatch([], []);
        var large = new FullReadFindingBatch([new("f1", new string('字', 2_000_000), [new("msg1", "字")])], []);
        retry.Save("first", small, 0, []);
        retry.Save("large", large, 0, []);

        Assert.True(retry.RetainForRetry());
        Assert.True(retry.TryBeginRetry(generation));
        Assert.Same(small, retry.Find("first")!.Draft);
        Assert.Null(retry.Find("large"));
    }

    [Fact]
    public async Task IdentityIncludesExactModelPromptSourceBindingsAndPreparedImageBytes()
    {
        var imageId = new string('a', 64);
        var sourceId = $"attachment_{imageId}_1";
        using var original = new HarnessImageAsset(imageId, sourceId, "image/png", new byte[] { 1, 2, 3 }, 30);
        using var streamed = HarnessImageAsset.WithEncodedReader(imageId, original, () => new MemoryStream([1, 2, 3]));
        using var changedBytes = new HarnessImageAsset(imageId, sourceId, "image/png", new byte[] { 1, 2, 4 }, 30);
        using var alteredSpool = HarnessImageAsset.WithEncodedReader(imageId, original, () => new MemoryStream([1, 2, 4]));
        var message = new AiEvidence("msg1", "周三开会");
        var image = new AiEvidence(sourceId, "[画面]", "第 1 张图片") { FullReadAnchorMessageId = message.MessageId };
        var request = new AiRequest("gpt-6.1-terra", "总结这段消息。", [message, image])
        {
            FullReadResponse = FullReadResponseKind.Findings,
            ReasoningEffort = "medium"
        };
        var key = Identity(request, original);

        Assert.Equal(key, Identity(request, streamed));
        Assert.Equal(key, Identity(request, alteredSpool));
        Assert.True(await FullReadAiService.RetryImagesMatchAsync([streamed], CancellationToken.None));
        Assert.False(await FullReadAiService.RetryImagesMatchAsync([alteredSpool], CancellationToken.None));
        Assert.NotEqual(key, Identity(request, changedBytes));
        Assert.NotEqual(key, Identity(request with { Question = "找时间。" }, original));
        Assert.NotEqual(key, Identity(request with { ReasoningEffort = "high" }, original));
        Assert.NotEqual(key, Identity(request with { MaximumOutputTokens = 4096 }, original));
        Assert.NotEqual(key, Identity(request, original, new(5000)));
        Assert.NotEqual(key, FullReadAiService.ComputeRetryIdentity(request, null, [original], CancellationToken.None,
            rejectDuplicateCitations: true));
        Assert.NotEqual(key, Identity(request with { Evidence = [message with { Text = "周四开会" }, image] }, original));
        Assert.NotEqual(key, Identity(request with { Evidence = [message, image with { FullReadAnchorMessageId = "msg2" }] }, original));

        static string Identity(AiRequest request, HarnessImageAsset image, AiQuestionBudgetSettings? settings = null) =>
            FullReadAiService.ComputeRetryIdentity(request, settings, [image], CancellationToken.None);
    }

    [Fact]
    public async Task PreparedVisualAuthorizationIsCheckedBeforeItsBytesAreReused()
    {
        var imageId = new string('a', 64);
        var sourceId = $"attachment_{imageId}_1";
        using var image = new HarnessImageAsset(imageId, sourceId, "image/png", new byte[] { 1, 2, 3 }, 30);
        var checkedAuthorization = false;
        image.VerifySource = _ => checkedAuthorization = true;
        Assert.True(await FullReadAiService.RetryImagesMatchAsync([image], CancellationToken.None));
        Assert.True(checkedAuthorization);

        using var token = new CancellationTokenSource();
        image.VerifySource = _ => token.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FullReadAiService.RetryImagesMatchAsync([image], token.Token));
    }

    private static async Task AddConfirmedBatchesAsync(FullReadPlanner planner, CodexCliAiClient client,
        FullReadAiService.RetryCheckpoint retry, bool includeSecond, bool rejectDuplicateCitations = false)
    {
        var plan = await planner.WithTokenBudget(client, TestModel).BuildStreamingAsync(retry.ScopeGeneration, TestQuestion,
            (_, _) => AsyncEnumerable.Empty<AiEvidence>(), AddBatch, questionTime: AskedAt);
        Assert.Equal(2, plan.Batches.Count);

        ValueTask AddBatch(FullReadPlan stagePlan, FullReadBatch batch, CancellationToken token)
        {
            if (batch.Index != 1 && !includeSecond) return ValueTask.CompletedTask;
            var request = new AiRequest(TestModel, FullReadPrompt.ExtractionQuestion(stagePlan.Background, stagePlan.Question,
                batch.Index, batch.CutReason == FullReadCutReason.EndOfMaterials ? batch.Index : 0, default,
                directMaterial: true), batch.Evidence)
            {
                ConversationTurns = stagePlan.ConversationTurns,
                FullReadResponse = FullReadResponseKind.Findings,
                GroupBackgroundScope = stagePlan.GroupBackgroundScope,
                IsStandaloneArchiveSummary = ChatQuestionRouting.IsStandaloneSummary(TestQuestion),
                MaximumOutputTokens = TestBudget.MaximumOutputTokens,
                QuestionAfterMaterial = false,
                ReasoningEffort = "medium"
            };
            var source = Assert.Single(batch.Evidence, item => !item.IsReadOnlyOverlapContext);
            var reply = batch.Index == 1
                ? JsonSerializer.Serialize(new { findings = new[] { new
                    { text = "周三开会", sources = new[] { new { message_id = source.MessageId, quote = "周三开会" } } } } })
                : """{"findings":[]}""";
            var number = 0;
            var draft = FullReadFindings.Parse(reply, batch.Evidence, new HashSet<string>(), ref number, rejectDuplicateCitations);
            retry.Save(FullReadAiService.ComputeRetryIdentity(request, TestBudget, [], token, rejectDuplicateCitations), draft, 0, []);
            return ValueTask.CompletedTask;
        }
    }

    private static (Guid Generation, FullReadPlanner Planner, ArchiveStore Store) TestArchive()
    {
        var manager = new ActiveQueryScopeManager();
        var scope = new QueryScope(["group-1", "group-2"], AskedAt.AddHours(-1), AskedAt.AddHours(1));
        var proposal = manager.Propose(scope);
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var store = new ArchiveStore { Messages = [Message("group-1", "周三开会"), Message("group-2", "暂无其他事项")] };
        return (active.Generation, new FullReadPlanner(manager, store), store);
    }

    private static CanonicalMessage Message(string group, string text) =>
        new(MessageIdentity.CreateStableNative(group, "1"), group, group, "sender", "同学",
            AskedAt.AddMinutes(-1), AskedAt.AddMinutes(-1), AskedAt.AddMinutes(-1),
            [
                new(0, MessageElementKind.Text, text),
                .. BatchFiller.Chunk(60_000).Select((part, index) =>
                    new MessageElement(index + 1, MessageElementKind.Text, new string(part)))
            ]);

    private sealed class ArchiveStore : IMessageQueryStore
    {
        internal IReadOnlyList<CanonicalMessage> Messages { get; set; } = [];
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Expected a scoped read.");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => Messages;
    }

    private sealed class InlineProgress(Action<FullReadProgress> report) : IProgress<FullReadProgress>
    {
        public void Report(FullReadProgress value) => report(value);
    }
}
