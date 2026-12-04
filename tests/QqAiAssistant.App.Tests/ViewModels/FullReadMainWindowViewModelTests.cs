using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Windows.Input;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Tests.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

/// <summary>Production-style full-reading composition, with synthetic memory-only dependencies.</summary>
public sealed partial class FullReadMainWindowViewModelTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultTerraUsesDirectCliForTextAndKeepsTheHarnessForMedia(bool includeImages)
    {
        using var test = new Fixture(harness: true);
        const string directAnswer = "第一项是先阅读实验要求。第二项是在课程平台提交报告，并把计算过程整理在附件中。";
        var direct = new FakeClient { CompletionHandler = (request, _) => Task.FromResult(CompletionFor(request, directAnswer)) };
        var directPreviews = new List<string>();
        test.ViewModel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(test.ViewModel.AiStreamingText) && test.ViewModel.AiStreamingText.Length > 0)
                directPreviews.Add(test.ViewModel.AiStreamingText);
        };
        test.ViewModel.ConfigureDirectCodexClient(direct,
            new FullReadAiService(direct, new FullReadPlanner(test.Session.ScopeManager, test.Store)));
        const string workspaceMemory = "称呼：测试用户\n回答风格：按时间排序。";
        var memoryReads = 0;
        test.ViewModel.ConfigureWorkspaceMemory(() =>
        {
            Interlocked.Increment(ref memoryReads);
            return workspaceMemory;
        });
        await test.ViewModel.InitializeDefaultCodexAsync();
        test.ViewModel.Groups[0].IsSelected = true;
        test.ViewModel.Groups[0].IsMediaAssociated = includeImages;
        test.ViewModel.AiQuestion = "课程的具体要求是什么？";

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        var requests = includeImages ? test.Client.Requests : direct.Requests;
        var request = Assert.Single(requests, FullReadReviewTestReply.IsExtraction);
        Assert.DoesNotContain(requests, item => item.IsEvidenceReview);
        Assert.Single(requests);
        Assert.Equal("gpt-6.1-terra", request.ModelId);
        Assert.Equal("medium", request.ReasoningEffort);
        Assert.Equal(workspaceMemory, request.WorkspaceMemory);
        Assert.Equal(1, memoryReads);
        Assert.Contains(request.Evidence, item => item.Text.Contains("合成教室", StringComparison.Ordinal));
        Assert.Equal(includeImages ? 1 : 0, test.Harness!.Questions.Count);
        Assert.Equal(includeImages ? 1 : 0, test.Client.ModelCalls);
        Assert.Equal(includeImages ? 1 : 0, test.Client.CompletionCalls);
        Assert.Equal(includeImages ? 0 : 1, direct.CompletionCalls);
        Assert.Equal(includeImages, test.RuntimeCalls > 0);
        var turn = Assert.Single(test.ViewModel.ChatTurns);
        if (!includeImages)
        {
            Assert.Contains(directAnswer, turn.Answer, StringComparison.Ordinal);
            Assert.Empty(directPreviews);
        }
    }

    [Fact]
    public async Task Budget_failure_keeps_reported_cost_and_unknown_inflight_usage_in_interrupted_history()
    {
        using var test = new Fixture(Enumerable.Range(0, 3)
            .Select(index => Message($"budget-{index}", new string('a', 6000), Start.AddSeconds(index))).ToArray(),
            inputByteBudget: 30_000);
        await PrepareAsync(test);
        var history = new BudgetHistoryStore();
        test.ViewModel.ConfigureChatHistory(history);
        await test.ViewModel.HistoryRefreshTask;
        test.ViewModel.ConfigureAiBudgetPreferences(1_000_000, _ => { });
        test.Client.CompletionHandler = (request, _) => test.Client.CompletionCalls == 1
            ? Task.FromResult(CompletionFor(request) with { Usage = new AiTokenUsage(100, 20, 120) })
            : Task.FromException<AiCompletion>(new InvalidOperationException("synthetic private failure"));

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Equal(2, test.Client.CompletionCalls);
        Assert.Equal(1, test.Store.FullReads);
        Assert.Empty(test.ViewModel.AiAnswer);
        Assert.Empty(test.ViewModel.ChatTurns);
        Assert.Contains("本题未完成", test.ViewModel.AiBudgetPreviewText);
        Assert.Contains("已报告 120 token", test.ViewModel.AiBudgetPreviewText);
        Assert.Contains("其余用量未知", test.ViewModel.AiBudgetPreviewText);
        Assert.Contains("已停止后续请求", test.ViewModel.AiBudgetPreviewText);
        var saved = Assert.IsType<ChatHistoryTurn>(history.LastTurn);
        Assert.Equal(ChatHistoryTurnStatus.Interrupted, saved.Status);
        Assert.Equal(120, saved.TokenUsage!.TotalTokens);
        Assert.Equal(2, saved.ModelRequests);
        Assert.Equal(1, saved.UsageReportedRequests);
        Assert.Contains("消耗未确定", saved.EvidenceNotice);
        Assert.DoesNotContain("synthetic private failure", saved.EvidenceNotice);
        Assert.Equal(saved.TokenUsage, ChatHistoryCodec.Decode(ChatHistoryCodec.Encode(saved, "10001"), "10001").TokenUsage);
        var progress = Assert.IsType<ChatHistoryFullReadProgress>(saved.FullReadProgress);
        Assert.Equal(ChatHistoryFullReadEnd.Failed, progress.End);
        Assert.False(progress.ArrangementStarted);
        Assert.Contains(progress.Batches, batch => batch.Index == 1 && batch.State == ChatHistoryFullReadBatchState.Completed);
        Assert.Contains(progress.Batches, batch => batch.Index == 2 && batch.State == ChatHistoryFullReadBatchState.Failed);
    }

    [Fact]
    public async Task EvidenceConflictRetainsConfirmedReadsUntilExplicitRetry()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        var vm = test.ViewModel;
        var question = vm.AiQuestion;
        test.Client.CompletionHandler = (_, _) => Task.FromResult(new AiCompletion(
            """{"findings":[{"text":"虚构的事实","sources":[{"message_id":"outside-scope","quote":"课程安排"}]}]}""",
            AiCompletionStatus.Completed, "stop"));
        await RunAsync(vm, vm.AskAiCommand);
        Assert.True(vm.HasLastAiFailure);
        Assert.Contains("未知 source", vm.LastAiFailureMessage);
        Assert.Empty(vm.ChatTurns);
        var firstRequest = Assert.Single(test.Client.Requests);

        // The fake provider cannot own a direct Codex checkpoint. Seed one validated read and
        // exercise the same retention boundary called by the normal question failure handler.
        using var checkpoint = new FullReadAiService.RetryCheckpoint(test.Session.ScopeManager.GetCurrent()!.Generation,
            DateTimeOffset.UtcNow);
        var nextId = 0;
        var confirmed = FullReadFindings.Parse(CompletionFor(firstRequest).Answer, firstRequest.Evidence,
            new HashSet<string>(), ref nextId);
        const string confirmedKey = "confirmed-read";
        checkpoint.Save(confirmedKey, confirmed, 0, []);
        const BindingFlags instancePrivate = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(MainWindowViewModel);
        var settings = type.GetMethod("FullReadRetrySettings", instancePrivate)!.Invoke(vm, null);
        var attempt = Activator.CreateInstance(type.GetNestedType("FullReadRetryAttempt", BindingFlags.NonPublic)!,
            question, settings, false, checkpoint);
        var failure = new LocalAiException("full_read_invalid_findings", vm.LastAiFailureMessage);
        Assert.True(Assert.IsType<bool>(type.GetMethod("RetainFullReadRetry", instancePrivate)!
            .Invoke(vm, [attempt, failure, CancellationToken.None])));
        Assert.Null(checkpoint.Find(confirmedKey));
        Assert.Single(test.Client.Requests);

        var resumed = false;
        test.Client.CompletionHandler = (request, _) =>
        {
            resumed = ReferenceEquals(confirmed, checkpoint.Find(confirmedKey)?.Draft);
            return Task.FromResult(CompletionFor(request));
        };
        await RunAsync(vm, vm.RetryLastAiFailureCommand);

        Assert.True(resumed);
        Assert.Equal(2, test.Client.CompletionCalls);
        Assert.Single(vm.ChatTurns);
        Assert.False(vm.HasLastAiFailure);
    }

    private sealed class BudgetHistoryStore : IChatHistoryStore
    {
        public string AccountId => "10001";
        public bool FailReviewWrite { get; set; }
        public ChatHistoryTurn? LastTurn { get; private set; }
        public ChatHistorySession? LastSession { get; private set; }
        public IReadOnlyList<ChatHistorySession> ListSessions(int offset = 0, int count = 50) =>
            LastSession is { } session ? [session] : [];
        public ChatHistoryPage ReadTurns(string sessionId, long? beforeSequence = null, int count = 50) =>
            LastSession?.SessionId == sessionId && LastTurn is { } turn ? new([turn], null) : new([], null);
        public void SaveTurn(ChatHistorySession session, ChatHistoryTurn turn)
        {
            if (FailReviewWrite && turn.ReviewFeedback is not null) throw new InvalidOperationException("Synthetic write failure.");
            LastSession = session;
            var (payload, progress) = ChatHistoryCodec.EncodeWithProgress(turn, AccountId);
            LastTurn = ChatHistoryCodec.Decode(payload, AccountId, progress);
        }
    }

    [Fact]
    public async Task ManualReviewUpdatesAndPersistsTheOriginalTurnWithoutAnotherArchiveRead()
    {
        using var test = new Fixture([
            Message("first", "课程安排在合成教室", Start.AddHours(1)),
            Message("second", "报名截止时间为下周一", Start.AddHours(2))]);
        await PrepareAsync(test);
        var history = new BudgetHistoryStore();
        test.ViewModel.ConfigureChatHistory(history);
        await test.ViewModel.HistoryRefreshTask;
        test.Client.CompletionHandler = (request, _) =>
        {
            if (!request.IsEvidenceReview)
                return Task.FromResult(CompletionFor(request, "合成首答") with { Usage = new(100, 20, 120) });
            const string addedKey = "a1";
            var source = request.Evidence.Single(item => item.Text == "报名截止时间为下周一");
            var json = JsonSerializer.Serialize(new
            {
                findings = new[] { new { key = addedKey, text = "补充报名截止时间", sources = new[]
                    { new { message_id = source.MessageId, quote = source.Text } } } },
                exclude = Array.Empty<object>(),
                placements = request.ReviewFindings.Select(item => new { key = item.Key, topic = item.Topic })
                    .Append(new { key = addedKey, topic = "报名" }).ToArray()
            });
            return Task.FromResult(new AiCompletion(json, AiCompletionStatus.Completed, "stop") { Usage = new(60, 30, 90) });
        };

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var original = Assert.Single(test.ViewModel.ChatTurns);
        Assert.NotNull(original.ReviewSnapshot);
        Assert.False(original.IsReviewed);
        var extraction = Assert.Single(test.Client.Requests);

        await test.ViewModel.ReviewAnswerAsync(original);
        var reviewed = Assert.Single(test.ViewModel.ChatTurns);
        Assert.Equal(original.TurnId, reviewed.TurnId);
        Assert.Equal(original.StartedAtUtc, reviewed.StartedAtUtc);
        Assert.True(reviewed.IsReviewed);
        Assert.False(reviewed.IsReviewing);
        Assert.Null(reviewed.ReviewSnapshot);
        Assert.Equal("复核完成：补充 1 项、修订 0 项、排除 0 项。", reviewed.ReviewFeedback);
        Assert.Contains("合成首答", reviewed.Answer);
        Assert.Contains("补充报名截止时间", reviewed.Answer);
        Assert.Equal(2, reviewed.Presentation.Citations.Count);
        Assert.Equal(2, reviewed.ModelRequests);
        Assert.Equal(210, reviewed.TokenUsage!.TotalTokens);
        Assert.Equal(1, test.Store.FullReads);
        var review = Assert.Single(test.Client.Requests, request => request.IsEvidenceReview);
        Assert.Equal(extraction.ModelId, review.ModelId);
        Assert.Equal(extraction.Evidence.Select(evidence => evidence.MessageId), review.Evidence.Select(evidence => evidence.MessageId));

        var saved = Assert.IsType<ChatHistoryTurn>(history.LastTurn);
        var session = Assert.IsType<ChatHistorySession>(history.LastSession);
        Assert.Equal(1, session.TurnCount);
        Assert.Equal(reviewed.TurnId, saved.TurnId);
        Assert.Equal(reviewed.Answer, saved.Answer);
        Assert.Equal(reviewed.ReviewFeedback, saved.ReviewFeedback);
        await test.ViewModel.OpenSavedChatAsync(session);
        var restored = Assert.Single(test.ViewModel.ChatTurns);
        Assert.Equal(reviewed.Answer, restored.Answer);
        Assert.True(restored.IsReviewed);
        Assert.Null(restored.ReviewSnapshot);
        await test.ViewModel.ReviewAnswerAsync(original);
        await test.ViewModel.ReviewAnswerAsync(restored);
        Assert.Single(test.Client.Requests, request => request.IsEvidenceReview);
    }

    [Fact]
    public async Task ManualReviewCapturesTheCurrentDuplicateCitationSettingForEachAttempt()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var original = Assert.Single(test.ViewModel.ChatTurns);

        test.ViewModel.FullReadQuoteHandling.SelectedIndex = 1;
        var requested = new TaskCompletionSource<AiRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Client.CompletionHandler = (request, _) =>
        {
            requested.TrySetResult(request);
            return reply.Task;
        };

        var firstReview = test.ViewModel.ReviewAnswerAsync(original);
        var request = await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(request.IsEvidenceReview);
        var finding = Assert.Single(request.ReviewFindings);
        var citedSource = Assert.Single(finding.Sources);
        var source = new { message_id = citedSource.MessageId, quote = citedSource.Quote };
        const string revisedText = "调整课程安排的表述";
        var response = JsonSerializer.Serialize(new
        {
            findings = new[] { new { key = finding.Key, text = revisedText, sources = new[] { source, source } } },
            exclude = Array.Empty<object>(),
            placements = new[] { new { key = finding.Key, topic = finding.Topic } }
        });
        test.ViewModel.FullReadQuoteHandling.SelectedIndex = 0;
        reply.SetResult(new AiCompletion(response, AiCompletionStatus.Completed, "stop"));
        await firstReview;

        var preserved = Assert.Single(test.ViewModel.ChatTurns);
        Assert.False(preserved.IsReviewed);
        Assert.Equal(original.Answer, preserved.Answer);
        Assert.Contains("复核未完成", preserved.ReviewFeedback);
        Assert.Same(original.ReviewSnapshot, preserved.ReviewSnapshot);

        await test.ViewModel.ReviewAnswerAsync(preserved);

        var reviewed = Assert.Single(test.ViewModel.ChatTurns);
        Assert.True(reviewed.IsReviewed);
        Assert.Contains(revisedText, reviewed.Answer);
        Assert.Single(reviewed.Presentation.Citations);
        Assert.Equal(2, test.Client.Requests.Count(item => item.IsEvidenceReview));
        Assert.Equal(1, test.Store.FullReads);
    }

    [Fact]
    public async Task CancelledManualReviewIgnoresLateResultAndAllowsRetry()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var original = Assert.Single(test.ViewModel.ChatTurns);
        var requested = new TaskCompletionSource<AiRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Client.CompletionHandler = (request, _) =>
        {
            Assert.True(request.IsEvidenceReview);
            requested.TrySetResult(request);
            return reply.Task;
        };

        var run = test.ViewModel.ReviewAnswerAsync(original);
        var request = await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reviewing = Assert.Single(test.ViewModel.ChatTurns);
        Assert.True(reviewing.IsReviewing);
        Assert.True(test.ViewModel.IsAnswerReviewInProgress);
        Assert.False(test.ViewModel.ShowAiGenerationPanel);
        Assert.Equal(original.Answer, reviewing.Answer);
        await test.ViewModel.ReviewAnswerAsync(original);
        await test.ViewModel.ReviewAnswerAsync(reviewing);
        test.ViewModel.CancelAiCommand.Execute(null);
        reply.SetResult(FullReadReviewTestReply.NoChanges(request));
        await run;

        var cancelled = Assert.Single(test.ViewModel.ChatTurns);
        Assert.False(cancelled.IsReviewed);
        Assert.False(cancelled.IsReviewing);
        Assert.False(test.ViewModel.IsAiBusy);
        Assert.Contains("复核已取消", cancelled.ReviewFeedback);
        Assert.Equal(original.Answer, cancelled.Answer);
        Assert.Single(test.Client.Requests, item => item.IsEvidenceReview);
        test.Client.CompletionHandler = (item, _) => Task.FromResult(FullReadReviewTestReply.NoChanges(item));
        await test.ViewModel.ReviewAnswerAsync(cancelled);
        Assert.True(Assert.Single(test.ViewModel.ChatTurns).IsReviewed);
        Assert.Equal(2, test.Client.Requests.Count(item => item.IsEvidenceReview));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedReviewIsAppliedOnlyAfterTheUiAcceptsItWithTheOriginalAuthorization(bool revoke)
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        test.Client.CompletionHandler = (request, _) => Task.FromResult(
            CompletionFor(request) with { Usage = new(100, 20, 120) });
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var initial = Assert.Single(test.ViewModel.ChatTurns);
        var generation = test.Session.ScopeManager.GetCurrent()!.Generation;
        var provider = new TaskCompletionSource<FullReadAiResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviews = 0;
        var snapshot = new FullReadReviewSnapshot(
            () => test.Session.ScopeManager.GetCurrent()?.Generation == generation,
            (_, _) => { reviews++; return provider.Task; });
        var original = initial with { ReviewSnapshot = snapshot };
        test.ViewModel.ChatTurns[0] = original;
        var deferredUi = new DeferredReviewContext();
        var previous = SynchronizationContext.Current;
        Task pending;
        try
        {
            SynchronizationContext.SetSynchronizationContext(deferredUi);
            pending = test.ViewModel.ReviewAnswerAsync(original);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        provider.SetResult(new FullReadAiResult(new("复核后补充的答案", AiCompletionStatus.Completed, "stop"),
            "复核正文已齐全。", original.Citations, 1, 1, 1)
        {
            SourceEvidence = original.Sources!,
            ReviewAddedFindings = 1,
            ReviewRequestCount = 1,
            TokenUsage = new(60, 30, 90),
            UsageReportedRequests = 1,
            StageTimings = new() { TotalReviewMs = 600, ArrangementMs = 140, ReadPhaseMs = 780 }
        });
        var (resume, state) = await deferredUi.Posted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (revoke) test.Session.ScopeManager.Revoke();
        else test.ViewModel.CancelAiCommand.Execute(null);
        resume(state);
        await pending;

        var preserved = Assert.Single(test.ViewModel.ChatTurns);
        Assert.False(preserved.IsReviewed);
        Assert.Equal(original.Answer, preserved.Answer);
        Assert.Equal(original.TokenUsage, preserved.TokenUsage);
        Assert.Equal(original.Elapsed, preserved.Elapsed);
        if (revoke)
        {
            Assert.Contains("原阅读范围的授权已变更", preserved.ReviewFeedback);
            Assert.Null(preserved.ReviewSnapshot);
            await test.ViewModel.ReviewAnswerAsync(preserved);
            Assert.Same(preserved, Assert.Single(test.ViewModel.ChatTurns));
        }
        else
        {
            Assert.Contains("复核已取消", preserved.ReviewFeedback);
            Assert.Same(snapshot, preserved.ReviewSnapshot);
            await test.ViewModel.ReviewAnswerAsync(preserved);
            var reviewed = Assert.Single(test.ViewModel.ChatTurns);
            Assert.True(reviewed.IsReviewed);
            Assert.Equal("复核后补充的答案", reviewed.Answer);
            Assert.Equal(original.CompletedAtUtc, reviewed.CompletedAtUtc);
            Assert.Equal(original.Elapsed + TimeSpan.FromMilliseconds(780), reviewed.Elapsed);
            Assert.Equal(210, reviewed.TokenUsage!.TotalTokens);
            Assert.Equal(2, reviewed.ModelRequests);
            Assert.Equal(2, reviewed.UsageReportedRequests);
        }
        Assert.Equal(1, reviews);
    }

    [Fact]
    public async Task ReviewRemainsVisibleWhenUpdatingHistoryFails()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        var history = new BudgetHistoryStore();
        test.ViewModel.ConfigureChatHistory(history);
        await test.ViewModel.HistoryRefreshTask;
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var original = Assert.Single(test.ViewModel.ChatTurns);
        var saved = Assert.IsType<ChatHistoryTurn>(history.LastTurn);
        history.FailReviewWrite = true;

        await test.ViewModel.ReviewAnswerAsync(original);

        var reviewed = Assert.Single(test.ViewModel.ChatTurns);
        Assert.True(reviewed.IsReviewed);
        Assert.Contains("复核完成", reviewed.ReviewFeedback);
        Assert.Equal(original.TurnId, reviewed.TurnId);
        Assert.Null(reviewed.ReviewSnapshot);
        Assert.False(test.ViewModel.ChatHistoryLastSaveSucceeded);
        Assert.Contains("历史保存失败", test.ViewModel.ChatHistoryStatus);
        Assert.Same(saved, history.LastTurn);
    }

    [Fact]
    public async Task ManualReviewCannotResendAfterTheOriginatingAuthorizationIsRevoked()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var turn = Assert.Single(test.ViewModel.ChatTurns);
        test.ViewModel.RevokeCommand.Execute(null);

        await test.ViewModel.ReviewAnswerAsync(turn);

        var unavailable = Assert.Single(test.ViewModel.ChatTurns);
        Assert.Equal(turn.Answer, unavailable.Answer);
        Assert.Null(unavailable.ReviewSnapshot);
        Assert.Contains("原阅读范围的授权已变更", unavailable.ReviewFeedback);
        Assert.DoesNotContain(test.Client.Requests, request => request.IsEvidenceReview);
    }

    [Fact]
    public async Task ReopenedHistoryKeepsTheOverviewAndDraftWithoutRestoringTheReviewAction()
    {
        using var test = new Fixture();
        var stored = ChatHistoryCodecTests.Turn() with
        {
            AnswerDraft = new(
                [new("f000001", "可供核对的底稿发现", [new("source", "确切引文")])],
                [new("原始主题", ["f000001"])],
                [new("先看精简结论", ["f000001"])],
                []),
            Sources = [new("source", "确切引文")]
        };
        var session = new ChatHistorySession(Guid.NewGuid().ToString("N"), stored.Question,
            stored.StartedAtUtc, stored.CompletedAtUtc!.Value, 1);
        var history = new BudgetHistoryStore();
        history.SaveTurn(session, stored);
        test.ViewModel.ConfigureChatHistory(history);
        await test.ViewModel.HistoryRefreshTask;

        await test.ViewModel.OpenSavedChatAsync(session);

        var turn = Assert.Single(test.ViewModel.ChatTurns);
        Assert.NotNull(turn.Presentation.FullReadDraft);
        Assert.Contains("先看精简结论", turn.Presentation.CopyText);
        Assert.Contains("可供核对的底稿发现", turn.Presentation.CopyText);
        Assert.Equal("source", Assert.Single(turn.Presentation.Citations).MessageId);
        Assert.Null(turn.ReviewSnapshot);
        await test.ViewModel.ReviewAnswerAsync(turn);
        Assert.Empty(test.Client.Requests);
    }

    [Fact]
    public async Task AConcreteQuestionSendsEveryScopedMessageBeyondBothLegacyLimitsWithoutKeywordFiltering()
    {
        var expected = Enumerable.Range(0, 1_205)
            .Select(index => Message($"source-{index}", $"与押金问题无关的合成闲聊 {index}", Start.AddSeconds(index))).ToArray();
        using var test = new Fixture(expected.Concat([
            Message("before", "范围之前不得上传", Start.AddTicks(-1)),
            Message("end", "结束边界不得上传", Start.AddDays(1)),
            Message("other", "其他群不得上传", Start.AddHours(1), "10002")]).ToArray());
        await PrepareAsync(test);
        var authorized = test.Session.ScopeManager.GetCurrent()!;
        test.ViewModel.AiQuestion = "押金退款的截止日期是什么？";

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        var originals = test.Client.Requests.Where(FullReadReviewTestReply.IsExtraction)
            .SelectMany(request => request.Evidence.Where(item => !item.IsReadOnlyOverlapContext)).ToArray();
        Assert.DoesNotContain(test.Client.Requests, request => request.IsEvidenceReview);
        Assert.Equal(expected.Length, originals.Length);
        Assert.Equal(expected.Select(message => message.MessageId).Order(StringComparer.Ordinal),
            originals.Select(evidence => evidence.MessageId).Order(StringComparer.Ordinal));
        Assert.All(expected, message => Assert.Contains(originals, evidence => evidence.Text == message.VisibleText));
        Assert.DoesNotContain(originals, evidence => evidence.Text.Contains("不得上传", StringComparison.Ordinal));
        Assert.All(test.Client.Requests, request => Assert.Equal(LocalAiDefaults.PreferredModelId, request.ModelId));
        Assert.Equal("中", test.ViewModel.AiEffortLabel);
        Assert.Equal("全量阅读 · 不抽样", test.ViewModel.AiReadModeLabel);
        Assert.Same(authorized.Scope, test.Store.LastFullScope);
        Assert.Equal(1, test.Store.FullReads);
        Assert.Equal(0, test.Store.BoundedReads);
        Assert.Equal(0, test.Store.ScopedReads);
        Assert.Equal(0, test.Store.UnscopedReads);
        Assert.Equal(authorized.Generation, test.Session.ScopeManager.GetCurrent()!.Generation);
        Assert.Contains("1205/1205", test.ViewModel.AiEvidenceNotice, StringComparison.Ordinal);
        Assert.Single(test.ViewModel.ChatTurns);
        AssertNoQqOperations(test);
    }

    [Fact]
    public async Task FailedHistoryPreflightMakesNoModelRequestUntilExplicitArchiveChoice()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        test.ViewModel.AiQuestion = "线性代数考试什么时候";
        test.Session.Readiness = new(false, [new("10001", HistoryFailureCode.SourceUnavailable)]);
        var generation = test.Session.ScopeManager.GetCurrent()!.Generation;
        var checkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Session.ReadinessHandler = async token =>
        {
            checkStarted.TrySetResult();
            await finishCheck.Task.WaitAsync(token);
            return test.Session.Readiness;
        };
        var decisionShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stages = new List<string>();
        test.ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(test.ViewModel.CanContinueWithArchived) && test.ViewModel.CanContinueWithArchived)
                decisionShown.TrySetResult();
            if (args.PropertyName == nameof(test.ViewModel.AiStageLabel)) stages.Add(test.ViewModel.AiStageLabel);
        };
        var pending = RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            await checkStarted.Task.WaitAsync(timeout);
            Assert.True(test.ViewModel.ShowFullReadProgress);
            Assert.Equal("发送前补查", test.ViewModel.AiStageLabel);
            Assert.Equal("已发送 0 批", test.ViewModel.FullReadDispatchedBatchText);
            Assert.Equal("已解析附件 0 个", test.ViewModel.FullReadParsedAttachmentText);
            finishCheck.SetResult();

            await decisionShown.Task.WaitAsync(timeout);
            Assert.False(pending.IsCompleted);
            Assert.Empty(test.Client.Requests);
            Assert.Equal(0, test.Client.CompletionCalls);
            Assert.True(test.ViewModel.ShowFullReadProgress);
            Assert.Equal("等待补查选择", test.ViewModel.AiStageLabel);
            Assert.Equal("已发送 0 批", test.ViewModel.FullReadDispatchedBatchText);
            test.ViewModel.ContinueWithArchivedCommand.Execute(null);
            await pending.WaitAsync(timeout);
        }
        finally
        {
            if (test.ViewModel.IsAiBusy) test.ViewModel.CancelAiCommand.Execute(null);
            await pending.WaitAsync(timeout);
        }
        var turn = Assert.Single(test.ViewModel.ChatTurns);
        Assert.Contains("使用已有归档 · 准备回答", stages);
        Assert.Equal("已发送至第 1 批", test.ViewModel.FullReadDispatchedBatchText);
        Assert.False(turn.HasSourceWarning);
        Assert.Contains("基于已有归档", turn.CompletionSummary);
        Assert.Equal(1, test.Client.CompletionCalls);
        Assert.Single(test.Client.Requests, FullReadReviewTestReply.IsExtraction);
        Assert.DoesNotContain(test.Client.Requests, request => request.IsEvidenceReview);
        Assert.Equal(1, test.Session.ReadinessCalls);
        Assert.Equal(generation, test.Session.ScopeManager.GetCurrent()!.Generation);
        Assert.True(test.ViewModel.QuestionUsedArchivedOnly); Assert.False(test.ViewModel.CanContinueWithArchived);
        Assert.Contains("部分历史未核对", test.ViewModel.AiEvidenceNotice);
    }

    [Fact]
    public async Task AnEmptyRangeIsLocalAndNeverStartsRuntimeOrExpandsTheAuthorizedRange()
    {
        using var test = new Fixture([Message("outside", "已有但不在范围内", Start.AddDays(-1))]);
        await PrepareAsync(test);
        var before = test.Session.ScopeManager.GetCurrent()!;
        var runtimeCalls = test.RuntimeCalls;

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Empty(test.Client.Requests);
        Assert.Equal(0, test.Client.CompletionCalls);
        Assert.Equal(runtimeCalls, test.RuntimeCalls);
        Assert.Equal(1, test.Store.FullReads);
        Assert.Equal(0, test.Store.BoundedReads);
        Assert.Equal(before.Generation, test.Session.ScopeManager.GetCurrent()!.Generation);
        Assert.Same(before.Scope, test.Session.ScopeManager.GetCurrent()!.Scope);
        Assert.Equal(Start, test.ViewModel.TimeRange.StartUtcInclusive);
        Assert.Equal(Start.AddDays(1), test.ViewModel.TimeRange.EndUtcExclusive);
        Assert.Contains("没有已归档消息", test.ViewModel.AiAnswer, StringComparison.Ordinal);
        Assert.Contains("不会自动扩大范围", test.ViewModel.AiAnswer, StringComparison.Ordinal);
        Assert.Contains("未调用模型", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
        Assert.Equal("本地范围检查", Assert.Single(test.ViewModel.ChatTurns).ModelLabel);
        AssertNoQqOperations(test);
    }

    [Fact]
    public async Task NonmatchingMessagesStillReachFullReadAndShowTheModelsContextualAnswer()
    {
        const string answer = "这段聊天没有提到押金怎么退。你可以先看活动报名页上的退款规则。";
        using var test = new Fixture([Message("weather", "合成群讨论天气，没有问题中的字词", Start.AddHours(1))]);
        await PrepareAsync(test);
        test.ViewModel.AiQuestion = "押金退款";
        test.Client.CompletionHandler = (request, _) => Task.FromResult(
            request.FullReadResponse == FullReadResponseKind.NoFindingsAnswer
                ? new AiCompletion(JsonSerializer.Serialize(new { answer }), AiCompletionStatus.Completed, "stop")
                : CompletionFor(request, text: null));

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Equal("合成群讨论天气，没有问题中的字词",
            Assert.Single(Assert.Single(test.Client.Requests, FullReadReviewTestReply.IsExtraction).Evidence).Text);
        Assert.DoesNotContain(test.Client.Requests, request => request.IsEvidenceReview);
        Assert.Single(test.Client.Requests, request => request.FullReadResponse == FullReadResponseKind.NoFindingsAnswer);
        Assert.Equal(2, test.Client.CompletionCalls);
        Assert.Equal(0, test.Store.BoundedReads);
        Assert.Equal(answer, test.ViewModel.AiAnswer);
        Assert.Empty(test.ViewModel.AiCitations);
        Assert.Contains("1/1", test.ViewModel.AiEvidenceNotice, StringComparison.Ordinal);
        var turn = Assert.Single(test.ViewModel.ChatTurns);
        Assert.Equal(answer, turn.Answer);
        Assert.Null(turn.ReviewSnapshot);
        Assert.Equal(answer, turn.Presentation.CopyText);
        Assert.Empty(turn.Sources ?? []);
        Assert.Empty(turn.Presentation.Citations);
        Assert.All(turn.Presentation.Sections, section => Assert.Empty(section.Resources));
        Assert.Equal(2, turn.ModelRequests);
        AssertNoQqOperations(test);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapabilityQuestionsStayLocalWithNoBodyModelOrRuntimeRead(bool authorized)
    {
        using var test = new Fixture(autoAuthorize: authorized);
        if (authorized) test.ViewModel.Groups[0].IsSelected = true;
        test.ViewModel.AiQuestion = "你都能看到什么？";

        Assert.True(test.ViewModel.CanAskAi);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Equal(0, test.Store.FullReads);
        Assert.Equal(0, test.Store.BoundedReads);
        Assert.Equal(0, test.Store.ScopedReads);
        Assert.Equal(0, test.Store.UnscopedReads);
        Assert.Equal(0, test.RuntimeCalls);
        Assert.Equal(0, test.Client.ModelCalls);
        Assert.Equal(0, test.Client.CompletionCalls);
        var turn = Assert.Single(test.ViewModel.ChatTurns);
        Assert.Equal("本地范围说明", turn.ModelLabel);
        Assert.Contains("未读取或上传消息正文", turn.EvidenceNotice, StringComparison.Ordinal);
        Assert.Empty(turn.Citations);
        AssertNoQqOperations(test);
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("cancel")]
    public async Task StoppingTheActiveRequestCancelsAndRejectsAnUncooperativeLateProvider(string mutation)
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Client.CompletionHandler = (_, _) => { requested.TrySetResult(); return response.Task; };
        var operation = RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Mutate(test.ViewModel, mutation);

        Assert.True(test.Client.LastCompletionToken.IsCancellationRequested);
        Assert.Empty(test.ViewModel.AiAnswer);
        Assert.Empty(test.ViewModel.AiCitations);
        Assert.Empty(test.ViewModel.ChatTurns);
        response.SetResult(new AiCompletion("迟到的旧范围完整回答不得展示", AiCompletionStatus.Completed, "stop"));
        await operation;

        Assert.Empty(test.ViewModel.AiAnswer);
        Assert.Empty(test.ViewModel.AiCitations);
        Assert.Empty(test.ViewModel.ChatTurns);
        Assert.DoesNotContain("已完成所选归档", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
        Assert.Equal(1, test.Client.CompletionCalls);
        Assert.False(test.ViewModel.IsAiBusy);
        AssertNoQqOperations(test);
    }

    [Theory]
    [InlineData("group")]
    [InlineData("time")]
    [InlineData("model")]
    public async Task EditingTheNextRequestKeepsTheCurrentAnswerAndItsCapturedScope(string mutation)
    {
        using var test = new Fixture();
        var history = new HarnessHistory(0);
        test.ViewModel.ConfigureChatHistory(history);
        await test.ViewModel.HistoryRefreshTask;
        await PrepareAsync(test);

        var originalScope = test.Session.ScopeManager.GetCurrent()!.Scope;
        var requested = new TaskCompletionSource<AiRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Client.CompletionHandler = (request, _) => requested.TrySetResult(request)
            ? response.Task : Task.FromResult(CompletionFor(request));
        var operation = RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var captured = await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Mutate(test.ViewModel, mutation);
        var tokenWasCancelled = test.Client.LastCompletionToken.IsCancellationRequested;
        var operationWasBusy = test.ViewModel.IsAiBusy;
        var scopeDuringAnswer = test.Session.ScopeManager.GetCurrent()?.Scope;
        response.SetResult(CompletionFor(captured));
        await operation;
        await test.ViewModel.ChatHistorySaveTask;

        Assert.False(tokenWasCancelled);
        Assert.True(operationWasBusy);
        Assert.Same(originalScope, scopeDuringAnswer);
        Assert.Same(originalScope, test.Store.LastFullScope);
        Assert.All(test.Client.Requests, request => Assert.Equal(captured.ModelId, request.ModelId));
        Assert.Contains("合成范围内发现", test.ViewModel.AiAnswer, StringComparison.Ordinal);
        Assert.Single(test.ViewModel.ChatTurns);
        Assert.Equal(ChatHistoryTurnStatus.Completed, history.LastSaved!.Status);
        Assert.True(originalScope.HasSameCoverage(history.LastSaved.Scope!.ToQueryScope()));
        Assert.False(test.ViewModel.IsAiBusy);
        AssertNoQqOperations(test);
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("truncated")]
    [InlineData("refused")]
    public async Task FailedOrIncompleteFullReadingNeverCreatesAnApparentlyCompleteAnswerOrTurn(string failure)
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        test.Client.CompletionHandler = (_, _) => failure switch
        {
            "failure" => Task.FromException<AiCompletion>(new InvalidOperationException("Unsafe synthetic provider detail.")),
            "truncated" => Task.FromResult(new AiCompletion("部分结果不得展示", AiCompletionStatus.Incomplete, "length")),
            _ => Task.FromResult(new AiCompletion("拒绝内容不得展示", AiCompletionStatus.Refused, "refusal"))
        };

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Empty(test.ViewModel.AiAnswer);
        Assert.Empty(test.ViewModel.AiCitations);
        Assert.Empty(test.ViewModel.ChatTurns);
        Assert.Contains("全量阅读未完成", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
        Assert.Equal(test.ViewModel.AiRuntimeStatus, test.ViewModel.AiEvidenceNotice);
        Assert.Equal(test.ViewModel.AiRuntimeStatus, test.ViewModel.WorkspaceNoticeMessage);
        Assert.DoesNotContain("Unsafe synthetic", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
        Assert.DoesNotContain("已完成所选归档", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
        Assert.Empty(test.ViewModel.AiQuestion);
        Assert.True(test.ViewModel.HasRecoverableAiDraft);
        Assert.True(test.ViewModel.RestoreAiDraftCommand.CanExecute(null));
        test.ViewModel.RestoreAiDraftCommand.Execute(null);
        Assert.True(test.ViewModel.CanAskAi);
        AssertNoQqOperations(test);
    }

    [Fact]
    public async Task InventedReferenceRejectsTheWholeFindingsBatchWithoutShowingAPartialAnswer()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        test.Client.CompletionHandler = (request, _) => Task.FromResult(new AiCompletion(JsonSerializer.Serialize(new
        {
            findings = new[]
            {
                new { text = "范围内真实发现也不能提前显示", sources = new[] {
                    new { message_id = request.Evidence[0].MessageId, quote = request.Evidence[0].Text } } },
                new { text = "无效来源的结论", sources = new[] {
                    new { message_id = "not-a-source", quote = request.Evidence[0].Text } } }
            },
            sections = Array.Empty<object>()
        }), AiCompletionStatus.Completed, "stop"));

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Empty(test.ViewModel.AiAnswer);
        Assert.Empty(test.ViewModel.AiCitations);
        Assert.Contains("未知 source", test.ViewModel.AiEvidenceNotice, StringComparison.Ordinal);
        Assert.Equal(test.ViewModel.AiEvidenceNotice, test.ViewModel.WorkspaceNoticeMessage);
        Assert.Empty(test.ViewModel.ChatTurns);
        Assert.Single(test.Client.Requests, FullReadReviewTestReply.IsExtraction);
        Assert.DoesNotContain(test.Client.Requests, request => request.IsEvidenceReview);
        Assert.Equal(1, test.Client.CompletionCalls);
        AssertNoQqOperations(test);
    }

    [Fact]
    public async Task ManyBatchesShowDispatchedBatchAndPreserveTheFullAnswer()
    {
        var messages = Enumerable.Range(0, 8).Select(index => Message($"progress-{index}",
            new string((char)('a' + index), 2_000), Start.AddMinutes(index))).ToArray();
        using var test = new Fixture([.. messages, messages[3]], inputByteBudget: 32_000);
        await PrepareAsync(test);
        var history = new BudgetHistoryStore();
        test.ViewModel.ConfigureChatHistory(history);
        await test.ViewModel.HistoryRefreshTask;
        var dispatchedBatches = new List<string>();
        var secondBatchStatus = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        test.ViewModel.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName != nameof(test.ViewModel.FullReadDispatchedBatchText)) return;
            var batch = test.ViewModel.FullReadDispatchedBatchText;
            dispatchedBatches.Add(batch);
            // The inline test context can drain progress on a worker while this test resumes.
            // Read the row synchronously inside the progress notification, before the next update.
            if (batch == "已发送至第 2 批")
                secondBatchStatus.TrySetResult(test.ViewModel.FullReadTimeline.FullReadBatchRows
                    .SingleOrDefault(row => row.BatchIndex == 2)?.StatusText);
        };
        var requested = new TaskCompletionSource<AiRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondResponse = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrangementStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowArrangement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Client.CompletionHandler = async (request, token) =>
        {
            Assert.Empty(test.ViewModel.AiAnswer);
            Assert.Empty(test.ViewModel.ChatTurns);
            if (FullReadReviewTestReply.IsExtraction(request) &&
                test.Client.Requests.Count(FullReadReviewTestReply.IsExtraction) == 2)
            {
                requested.TrySetResult(request);
                return await secondResponse.Task.WaitAsync(token);
            }
            if (request.EvidenceKind == AiEvidenceKind.DerivedSummary)
            {
                arrangementStarted.TrySetResult();
                await allowArrangement.Task.WaitAsync(token);
            }
            return CompletionFor(request);
        };
        var operation = RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var secondRequest = await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));

        try
        {
            Assert.True(test.ViewModel.IsAiBusy);
            Assert.True(test.ViewModel.ShowFullReadProgress);
            Assert.Equal("已发送至第 2 批", test.ViewModel.FullReadDispatchedBatchText);
            Assert.Equal("已解析附件 0 个", test.ViewModel.FullReadParsedAttachmentText);
            Assert.Empty(test.ViewModel.AiLoadingDetail);
            Assert.DoesNotContain(test.ViewModel.AiLoadingSteps, step => step.Key is "plan" or "read_parallel" or "media");
            Assert.Empty(test.ViewModel.ChatTurns);
            Assert.False(test.ViewModel.FullReadTimeline.ShowFullReadArrangement);
            Assert.Equal("阅读中", await secondBatchStatus.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            secondResponse.SetResult(CompletionFor(secondRequest));
            await arrangementStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(test.ViewModel.FullReadTimeline.IsFullReadLocalActive);
            Assert.True(test.ViewModel.FullReadTimeline.IsFullReadArrangementActive);
            Assert.Equal("已发送消息 8 / 8 条", test.ViewModel.FullReadTimeline.FullReadOriginalMessagesText);
            Assert.All(test.ViewModel.FullReadTimeline.FullReadBatchRows, row => Assert.True(row.IsComplete));
        }
        finally
        {
            secondResponse.TrySetResult(CompletionFor(secondRequest));
            allowArrangement.TrySetResult();
            await operation;
        }

        Assert.Contains("8/8", test.ViewModel.AiEvidenceNotice, StringComparison.Ordinal);
        Assert.Contains("已完成所选归档 8 / 8", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
        Assert.True(test.Client.Requests.Count > 2);
        Assert.Contains(test.Client.Requests, request => request.EvidenceKind == AiEvidenceKind.DerivedSummary);
        Assert.DoesNotContain(test.Client.Requests, request => request.IsEvidenceReview);
        var sentOriginalIds = test.Client.Requests.Where(FullReadReviewTestReply.IsExtraction)
            .SelectMany(request => request.Evidence).Where(item => !item.IsReadOnlyOverlapContext)
            .Select(item => item.MessageId);
        Assert.Equal(messages.Select(item => item.MessageId), sentOriginalIds);
        var actualBatchCount = test.Client.Requests.Count(FullReadReviewTestReply.IsExtraction);
        Assert.Equal(new[] { "已发送 0 批" }.Concat(Enumerable.Range(1, actualBatchCount)
            .Select(index => $"已发送至第 {index} 批")), dispatchedBatches);
        Assert.False(test.ViewModel.ShowFullReadProgress);
        Assert.DoesNotContain("文字复核", test.ViewModel.AiEvidenceNotice, StringComparison.Ordinal);
        var completed = Assert.Single(test.ViewModel.ChatTurns);
        Assert.Equal("已完成", completed.FullReadTimeline?.FullReadArrangementStatusText);
        Assert.Equal(actualBatchCount, completed.FullReadTimeline?.FullReadBatchRows.Count);
        Assert.Equal(actualBatchCount, history.LastTurn?.FullReadProgress?.Batches.Length);
        using var reopened = new Fixture();
        reopened.ViewModel.ConfigureChatHistory(history);
        await reopened.ViewModel.HistoryRefreshTask;
        reopened.ViewModel.SelectedHistorySession = Assert.Single(reopened.ViewModel.HistorySessions);
        reopened.ViewModel.OpenSelectedHistoryCommand.Execute(null);
        await reopened.ViewModel.HistoryRefreshTask;
        var restored = Assert.IsType<FullReadProgressTimeline>(Assert.Single(reopened.ViewModel.ChatTurns).FullReadTimeline);
        Assert.Equal("已发送消息 8 / 8 条", restored.FullReadOriginalMessagesText);
        Assert.Equal("已完成", restored.FullReadArrangementStatusText);
        Assert.Equal(Enumerable.Range(1, actualBatchCount), restored.FullReadBatchRows.Select(row => row.BatchIndex));
        Assert.False(test.ViewModel.IsAiBusy);
        AssertNoQqOperations(test);
    }

    [Fact]
    public async Task FullReadStillRequiresTheExistingExplicitAuthorizationAndNeverGrantsOrWidensIt()
    {
        using var test = new Fixture(autoAuthorize: false);
        test.ViewModel.Groups[0].IsSelected = true;
        test.ViewModel.AiQuestion = "请总结全部信息";
        await RunAsync(test.ViewModel, test.ViewModel.ConnectAiModelCommand);

        Assert.Null(test.Session.ScopeManager.GetCurrent());
        Assert.False(test.ViewModel.AskAiCommand.CanExecute(null));
        test.ViewModel.AskAiCommand.Execute(null);
        Assert.Equal(0, test.Store.FullReads);
        Assert.Equal(0, test.Client.CompletionCalls);
        test.ViewModel.AuthorizeCommand.Execute(null);
        var authorized = test.Session.ScopeManager.GetCurrent()!;

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Equal(authorized.Generation, test.Session.ScopeManager.GetCurrent()!.Generation);
        Assert.Same(authorized.Scope, test.Session.ScopeManager.GetCurrent()!.Scope);
        Assert.Equal(new[] { "10001" }, authorized.Scope.GroupIds);
        Assert.False(authorized.Scope.AllowContext);
        Assert.Equal(Start, authorized.Scope.StartUtcInclusive);
        Assert.Equal(Start.AddDays(1), authorized.Scope.EndUtcExclusive);
        Assert.Equal(1, test.Store.FullReads);
        AssertNoQqOperations(test);
    }

    [Fact]
    public async Task SelectedReasoningIsCapturedForTheQuestionAndCannotChangeWhileGenerating()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        test.ViewModel.SelectedAiReasoningOption = test.ViewModel.AiReasoningOptions.Single(item => item.Value == "high");
        var started = new TaskCompletionSource<AiRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Client.StreamingHandler = (request, _, _) =>
        {
            if (!FullReadReviewTestReply.IsExtraction(request)) return Task.FromResult(CompletionFor(request));
            started.TrySetResult(request);
            return release.Task;
        };
        var operation = RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var captured = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("high", captured.ReasoningEffort);
        Assert.False(test.ViewModel.CanChangeAiReasoning);
        test.ViewModel.SelectedAiReasoningOption = test.ViewModel.AiReasoningOptions.Single(item => item.Value == "low");
        Assert.Equal("high", test.ViewModel.SelectedAiReasoningOption!.Value);
        release.SetResult(CompletionFor(captured));
        await operation;
        Assert.True(test.ViewModel.CanChangeAiReasoning);
        Assert.Single(test.ViewModel.ChatTurns);
        Assert.Equal(1, test.Client.CompletionCalls);
        Assert.All(test.Client.Requests, request => Assert.Equal("high", request.ReasoningEffort));
        AssertNoQqOperations(test);
    }

    private static async Task PrepareAsync(Fixture test)
    {
        test.ViewModel.Groups[0].IsSelected = true;
        test.ViewModel.AiQuestion = "课程的具体要求是什么？";
        await RunAsync(test.ViewModel, test.ViewModel.ConnectAiModelCommand);
        Assert.Equal(LocalAiDefaults.PreferredModelId, test.ViewModel.SelectedAiModel);
        Assert.True(test.ViewModel.CanAskAi);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamingJsonShowsProgressWithoutExposingUnvalidatedContentOnCancelOrSuccess(bool cancel)
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        var started = new TaskCompletionSource<AiRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        var previews = new List<string>();
        void ObserveProgress(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(MainWindowViewModel.AiStreamingText))
                previews.Add(test.ViewModel.AiStreamingText);
        }

        IProgress<AiStreamingProgress>? lateProgress = null;
        test.Client.StreamingHandler = (request, progress, _) =>
        {
            if (!FullReadReviewTestReply.IsExtraction(request)) return Task.FromResult(CompletionFor(request));
            lateProgress = progress;
            var draft = CompletionFor(request, "未复核的生成内容").Answer;
            progress?.Report(new(draft.Length, draft));
            started.TrySetResult(request);
            return release.Task;
        };
        test.ViewModel.PropertyChanged += ObserveProgress;
        var operation = RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        AiRequest captured;
        try
        {
            captured = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(test.ViewModel.IsAiBusy);
            Assert.True(test.ViewModel.ShowFullReadProgress);
            Assert.Equal("已发送至第 1 批", test.ViewModel.FullReadDispatchedBatchText);
            Assert.Equal("已解析附件 0 个", test.ViewModel.FullReadParsedAttachmentText);
            Assert.Empty(test.ViewModel.AiStreamingText);
            Assert.All(previews, preview => Assert.Empty(preview));
            Assert.Empty(test.ViewModel.AiAnswer);
            Assert.Empty(test.ViewModel.ChatTurns);
            Assert.DoesNotContain("未复核的生成内容", test.ViewModel.AiRuntimeStatus);
            if (cancel)
            {
                test.ViewModel.CancelAiCommand.Execute(null);
                Assert.Empty(test.ViewModel.AiStreamingText);
            }
            release.SetResult(CompletionFor(captured));
        }
        finally
        {
            test.ViewModel.PropertyChanged -= ObserveProgress;
            if (!release.Task.IsCompleted)
            {
                test.ViewModel.CancelAiCommand.Execute(null);
                release.TrySetCanceled();
            }
            await operation;
        }
        Assert.Empty(test.ViewModel.AiStreamingText);
        if (cancel)
        {
            Assert.Empty(test.ViewModel.ChatTurns);
            Assert.Equal(1, test.Client.CompletionCalls);
            Assert.DoesNotContain(test.Client.Requests, request => request.IsEvidenceReview);
        }
        else
        {
            Assert.Single(test.ViewModel.ChatTurns);
            Assert.Equal(1, test.Client.CompletionCalls);
            Assert.DoesNotContain(test.Client.Requests, request => request.IsEvidenceReview);
        }
        lateProgress!.Report(new(10, "迟到内容不得显示"));
        Assert.Empty(test.ViewModel.AiStreamingText);
        AssertNoQqOperations(test);
    }

    private static void Mutate(MainWindowViewModel model, string mutation)
    {
        switch (mutation)
        {
            case "revoke": model.RevokeCommand.Execute(null); break;
            case "group": model.Groups[1].IsSelected = true; break;
            case "time": model.TimeRange.SetRange(Start, Start.AddHours(12)); break;
            case "question": model.AiQuestion = "换一个问题"; break;
            case "model": model.SelectedAiModel = "synthetic-other"; break;
            case "cancel": model.CancelAiCommand.Execute(null); break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }
    }

    private static void AssertNoQqOperations(Fixture test)
    {
        Assert.Equal(0, test.Session.ConnectCalls);
        Assert.Equal(0, test.Session.SynchronizeCalls);
        Assert.Equal(0, test.LoginCalls);
        Assert.Equal(0, test.Store.UnscopedReads);
    }

    private static async Task RunAsync(MainWindowViewModel model, ICommand command)
    {
        if (ReferenceEquals(command, model.ConnectAiModelCommand))
        {
            await ModelCatalogTestSupport.RefreshAsync(model);
            return;
        }
        Assert.True(command.CanExecute(null));
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        EventHandler observer = (_, _) =>
        {
            if (model.CancelAiCommand.CanExecute(null)) started = true;
            else if (started) completed.TrySetResult();
        };
        model.CancelAiCommand.CanExecuteChanged += observer;
        try
        {
            // Progress<T> and async-void commands capture this deterministic UI-like context.
            // It dispatches immediately and never relies on thread-pool progress ordering.
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new InlineContext());
            try { command.Execute(null); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally { model.CancelAiCommand.CanExecuteChanged -= observer; }
    }

    private static AiCompletion CompletionFor(AiRequest request, string? text = "合成范围内发现")
    {
        if (request.IsEvidenceReview) return FullReadReviewTestReply.NoChanges(request);
        if (request.FullReadResponse == FullReadResponseKind.Arrangement)
        {
            var ids = request.Evidence.Select(item =>
            {
                using var document = JsonDocument.Parse(item.Text);
                return document.RootElement.GetProperty("finding_id").GetString()!;
            }).ToArray();
            return new AiCompletion(JsonSerializer.Serialize(new
            {
                sections = new[] { new { title = "合成主题", finding_ids = ids } }
            }), AiCompletionStatus.Completed, "stop");
        }
        Assert.True(FullReadReviewTestReply.IsExtraction(request));
        var source = request.Evidence.First(item => !item.IsReadOnlyOverlapContext);
        return new AiCompletion(JsonSerializer.Serialize(new
        {
            findings = text is null ? Array.Empty<object>() : new object[]
            {
                new { text, sources = new[] {
                    new { message_id = source.MessageId, quote = source.Text[..Math.Min(source.Text.Length, 80)] } } }
            },
            sections = Array.Empty<object>()
        }), AiCompletionStatus.Completed, "stop");
    }

    private static CanonicalMessage Message(string id, string text, DateTimeOffset time, string groupId = "10001") =>
        new(MessageIdentity.CreateStableNative(groupId, id), groupId, "合成群", "synthetic-student", "合成同学",
            time, time, time, [new MessageElement(0, MessageElementKind.Text, text)]);

    private sealed class InlineContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state)
        {
            // Like the dispatcher, keep the context current for awaits and Progress<T>
            // created inside this callback, even when a worker completed the previous await.
            var previous = Current;
            SetSynchronizationContext(this);
            try { callback(state); }
            finally { SetSynchronizationContext(previous); }
        }
    }

    private sealed class DeferredReviewContext : SynchronizationContext
    {
        public TaskCompletionSource<(SendOrPostCallback Resume, object? State)> Posted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void Post(SendOrPostCallback callback, object? state) =>
            Posted.TrySetResult((callback, state));
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture(IReadOnlyList<CanonicalMessage>? messages = null, bool autoAuthorize = true,
            int inputByteBudget = 760_000, bool harness = false)
        {
            Store = new SyntheticStore(messages ?? [Message("default", "课程安排在合成教室", Start.AddHours(1))]);
            Harness = harness ? new FakeHarnessFacade(Client) : null;
            ILocalAiClient effective = Harness is null ? Client : Harness;
            var fullRead = new FullReadAiService(effective, new FullReadPlanner(Session.ScopeManager, Store, inputByteBudget),
                EnsureRuntime);
            ViewModel = new MainWindowViewModel(new LocalMessageQueryService(Store),
                [new GroupOptionViewModel("10001", "合成甲群"), new GroupOptionViewModel("10002", "合成乙群")],
                new TimeRangeViewModel(Start, Start.AddDays(1), TimeZoneInfo.Utc, allowSampleFallback: false),
                liveSession: Session, confirmAiScope: _ => true, autoAuthorizeSelectedScope: autoAuthorize,
                aiClient: effective, aiEvidenceBuilder: new LocalAiEvidenceBuilder(Session.ScopeManager, Store),
                ensureAiRuntime: EnsureRuntime, loginAiSubscription: _ => { LoginCalls++; return Task.FromResult(false); },
                fullReadAiService: fullRead);
        }
        public FakeSession Session { get; } = new();
        public FakeClient Client { get; } = new();
        public FakeHarnessFacade? Harness { get; }
        public SyntheticStore Store { get; }
        public MainWindowViewModel ViewModel { get; }
        public int RuntimeCalls { get; private set; }
        public int LoginCalls { get; private set; }
        private Task EnsureRuntime(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            RuntimeCalls++;
            return Task.CompletedTask;
        }
        public void Dispose() => ViewModel.Dispose();
    }

    private sealed class FakeClient : IStreamingLocalAiClient
    {
        public int ModelCalls { get; private set; }
        public int CompletionCalls { get; private set; }
        public ConcurrentQueue<AiRequest> Requests { get; } = new();
        public CancellationToken LastCompletionToken { get; private set; }
        public Func<AiRequest, CancellationToken, Task<AiCompletion>>? CompletionHandler { get; set; }
        public Func<AiRequest, IProgress<AiStreamingProgress>?, CancellationToken, Task<AiCompletion>>? StreamingHandler { get; set; }
        public Task<AiCompletion> CompleteStreamingAsync(AiRequest request, IProgress<AiStreamingProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (StreamingHandler is null) return CompleteAsync(request, cancellationToken);
            Record(request, cancellationToken);
            return StreamingHandler(request, progress, cancellationToken);
        }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
        {
            ModelCalls++;
            return Task.FromResult<IReadOnlyList<AiModel>>([new("synthetic-first"),
                new(LocalAiDefaults.PreferredModelId), new("synthetic-other")]);
        }
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Record(request, cancellationToken);
            return CompletionHandler?.Invoke(request, cancellationToken) ?? Task.FromResult(CompletionFor(request));
        }
        private void Record(AiRequest request, CancellationToken cancellationToken)
        {
            CompletionCalls++;
            LastCompletionToken = cancellationToken;
            Requests.Enqueue(request);
        }
    }

    private sealed class SyntheticStore(IReadOnlyList<CanonicalMessage> messages) :
        IFullScopeMessageQueryStore, IBoundedMessageQueryStore
    {
        public int FullReads { get; private set; }
        public int BoundedReads { get; private set; }
        public int ScopedReads { get; private set; }
        public int UnscopedReads { get; private set; }
        public QueryScope? LastFullScope { get; private set; }
        public Action<CancellationToken>? BeforeFullRead { get; set; }
        public IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FullReads++;
            LastFullScope = scope;
            BeforeFullRead?.Invoke(cancellationToken);
            return messages; // The planner must independently enforce group and time boundaries.
        }
        public IReadOnlyList<CanonicalMessage> ReadMessages(QueryScope scope, int maximumResults)
        {
            BoundedReads++;
            return messages.Where(message => scope.Contains(message.GroupId, message.ServerTimestampUtc))
                .Take(maximumResults).ToArray();
        }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope)
        {
            ScopedReads++;
            return messages.Where(message => scope.Contains(message.GroupId, message.ServerTimestampUtc)).ToArray();
        }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages()
        {
            UnscopedReads++;
            throw new InvalidOperationException("Synthetic full-read UI tests must never read an unscoped archive.");
        }
    }

    private sealed class FakeSession : ILiveDesktopSession, IArchiveReadinessSession
    {
        public ArchiveRangeReadiness Readiness { get; set; } = ArchiveRangeReadiness.Ready;
        public Func<CancellationToken, Task<ArchiveRangeReadiness>>? ReadinessHandler { get; set; }
        public int ReadinessCalls { get; private set; }
        public Task<ArchiveRangeReadiness> EnsureArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> conversations,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken)
        {
            ReadinessCalls++;
            return ReadinessHandler?.Invoke(cancellationToken) ?? Task.FromResult(Readiness);
        }
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged { add { } remove { } }
        public int ConnectCalls { get; private set; }
        public int SynchronizeCalls { get; private set; }
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken)
        {
            ConnectCalls++;
            return Task.FromResult<IReadOnlyList<DesktopGroup>>([]);
        }
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset startUtcInclusive,
            DateTimeOffset endUtcExclusive, CancellationToken cancellationToken)
        {
            SynchronizeCalls++;
            return Task.CompletedTask;
        }
        public void StopCollection() { }
    }
}
