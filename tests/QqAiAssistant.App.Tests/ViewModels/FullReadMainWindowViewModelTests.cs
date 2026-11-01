using System.Collections.Concurrent;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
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

    [Fact]
    public async Task Budget_failure_keeps_reported_cost_and_unknown_inflight_usage_in_interrupted_history()
    {
        using var test = new Fixture(Enumerable.Range(0, 3)
            .Select(index => Message($"budget-{index}", new string('a', 3000), Start.AddSeconds(index))).ToArray(),
            inputByteBudget: 22_000);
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
        Assert.Contains("未确定", test.ViewModel.AiBudgetPreviewText);
        var saved = Assert.IsType<ChatHistoryTurn>(history.LastTurn);
        Assert.Equal(ChatHistoryTurnStatus.Interrupted, saved.Status);
        Assert.Equal(120, saved.TokenUsage!.TotalTokens);
        Assert.Equal(2, saved.ModelRequests);
        Assert.Equal(1, saved.UsageReportedRequests);
        Assert.Contains("消耗未确定", saved.EvidenceNotice);
        Assert.DoesNotContain("synthetic private failure", saved.EvidenceNotice);
        Assert.Equal(saved.TokenUsage, ChatHistoryCodec.Decode(ChatHistoryCodec.Encode(saved, "10001"), "10001").TokenUsage);
    }

    private sealed class BudgetHistoryStore : IChatHistoryStore
    {
        public string AccountId => "10001";
        public ChatHistoryTurn? LastTurn { get; private set; }
        public IReadOnlyList<ChatHistorySession> ListSessions(int offset = 0, int count = 50) => [];
        public ChatHistoryPage ReadTurns(string sessionId, long? beforeSequence = null, int count = 50) => new([], null);
        public void SaveTurn(ChatHistorySession session, ChatHistoryTurn turn) => LastTurn = turn;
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

        var originals = test.Client.Requests.Where(request => request.EvidenceKind == AiEvidenceKind.Original)
            .SelectMany(request => request.Evidence).ToArray();
        Assert.Equal(expected.Length, originals.Length);
        Assert.Equal(expected.Select(message => message.MessageId).Order(StringComparer.Ordinal),
            originals.Select(evidence => evidence.MessageId).Order(StringComparer.Ordinal));
        Assert.All(expected, message => Assert.Contains(originals, evidence => evidence.Text == message.VisibleText));
        Assert.DoesNotContain(originals, evidence => evidence.Text.Contains("不得上传", StringComparison.Ordinal));
        Assert.All(test.Client.Requests, request => Assert.Equal(LocalAiDefaults.PreferredModelId, request.ModelId));
        Assert.Equal("低", test.ViewModel.AiEffortLabel);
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
    public async Task FailedHistoryPreflightUsesAuthorizedArchiveAndMakesOnlyOneModelRequestWithoutWaiting()
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        test.Session.Readiness = new(false, [new("10001", HistoryFailureCode.SourceUnavailable)]);
        var generation = test.Session.ScopeManager.GetCurrent()!.Generation;
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Single(test.ViewModel.ChatTurns);
        Assert.Equal(1, test.Client.CompletionCalls);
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
    public async Task NonemptyMessagesWithNoKeywordMatchStillReachTheModelAsAFullRead()
    {
        using var test = new Fixture([Message("weather", "合成群讨论天气，没有问题中的字词", Start.AddHours(1))]);
        await PrepareAsync(test);
        test.ViewModel.AiQuestion = "押金退款";
        test.Client.CompletionHandler = (_, _) => Task.FromResult(
            new AiCompletion("【本段无相关发现】", AiCompletionStatus.Completed, "stop"));

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Equal("合成群讨论天气，没有问题中的字词", Assert.Single(Assert.Single(test.Client.Requests).Evidence).Text);
        Assert.Equal(1, test.Client.CompletionCalls);
        Assert.Equal(0, test.Store.BoundedReads);
        Assert.Contains("已通读", test.ViewModel.AiAnswer, StringComparison.Ordinal);
        Assert.Contains("不代表", test.ViewModel.AiAnswer, StringComparison.Ordinal);
        Assert.Contains("1/1", test.ViewModel.AiEvidenceNotice, StringComparison.Ordinal);
        Assert.Single(test.ViewModel.ChatTurns);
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
    [InlineData("group")]
    [InlineData("time")]
    [InlineData("model")]
    [InlineData("cancel")]
    public async Task MutatingTheActiveRequestCancelsAndRejectsAnUncooperativeLateProvider(string mutation)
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
    [InlineData("failure")]
    [InlineData("truncated")]
    [InlineData("refused")]
    [InlineData("invented-reference")]
    public async Task FailedOrIncompleteFullReadingNeverCreatesAnApparentlyCompleteAnswerOrTurn(string failure)
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        test.Client.CompletionHandler = (_, _) => failure switch
        {
            "failure" => Task.FromException<AiCompletion>(new InvalidOperationException("Unsafe synthetic provider detail.")),
            "truncated" => Task.FromResult(new AiCompletion("部分结果不得展示", AiCompletionStatus.Incomplete, "length")),
            "refused" => Task.FromResult(new AiCompletion("拒绝内容不得展示", AiCompletionStatus.Refused, "refusal")),
            _ => Task.FromResult(new AiCompletion("伪造引用 [message_id:not-a-source]", AiCompletionStatus.Completed, "stop"))
        };

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Empty(test.ViewModel.AiAnswer);
        Assert.Empty(test.ViewModel.AiCitations);
        Assert.Empty(test.ViewModel.ChatTurns);
        Assert.Contains("全量阅读未完成", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
        Assert.Contains("不展示部分结果", test.ViewModel.AiEvidenceNotice, StringComparison.Ordinal);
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
    public async Task ManyBatchesShowReadableProgressThenExactlyNOfNWithoutIntermediateCompletedTurns()
    {
        var messages = Enumerable.Range(0, 8).Select(index => Message($"progress-{index}",
            new string((char)('a' + index), 2_000), Start.AddMinutes(index))).ToArray();
        using var test = new Fixture(messages, inputByteBudget: 24_000);
        await PrepareAsync(test);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondResponse = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Client.CompletionHandler = (request, _) =>
        {
            Assert.Empty(test.ViewModel.AiAnswer);
            Assert.Empty(test.ViewModel.ChatTurns);
            if (test.Client.CompletionCalls == 2)
            {
                requested.TrySetResult();
                return secondResponse.Task;
            }
            return Task.FromResult(CompletionFor(request));
        };
        var operation = RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(test.ViewModel.IsAiBusy);
        Assert.Contains("全量阅读进度", test.ViewModel.AiEvidenceNotice, StringComparison.Ordinal);
        Assert.Contains("/ 8 条", test.ViewModel.AiEvidenceNotice, StringComparison.Ordinal);
        Assert.DoesNotContain("已处理 0 / 8", test.ViewModel.AiEvidenceNotice, StringComparison.Ordinal);
        Assert.Contains("等待模型响应：本段 2/", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
        Assert.Empty(test.ViewModel.ChatTurns);
        secondResponse.SetResult(CompletionFor(test.Client.Requests.Last()));
        await operation;

        Assert.Contains("8/8", test.ViewModel.AiEvidenceNotice, StringComparison.Ordinal);
        Assert.Contains("已完成所选归档 8 / 8", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
        Assert.True(test.Client.Requests.Count > 2);
        Assert.Contains(test.Client.Requests, request => request.EvidenceKind == AiEvidenceKind.DerivedSummary);
        Assert.Single(test.ViewModel.ChatTurns);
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
        test.Client.StreamingHandler = (request, _, _) => { started.TrySetResult(request); return release.Task; };
        var operation = RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var captured = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("high", captured.ReasoningEffort);
        Assert.False(test.ViewModel.CanChangeAiReasoning);
        test.ViewModel.SelectedAiReasoningOption = test.ViewModel.AiReasoningOptions.Single(item => item.Value == "low");
        Assert.Equal("high", test.ViewModel.SelectedAiReasoningOption!.Value);
        release.SetResult(CompletionFor(captured));
        await operation;
        Assert.True(test.ViewModel.CanChangeAiReasoning);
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
    public async Task StreamingDraftAppearsBeforeCompletionAndIsClearedOnCancelOrSuccess(bool cancel)
    {
        using var test = new Fixture();
        await PrepareAsync(test);
        var started = new TaskCompletionSource<AiRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        IProgress<AiStreamingProgress>? lateProgress = null;
        test.Client.StreamingHandler = (request, progress, _) =>
        {
            lateProgress = progress;
            var draft = "## 通知\n生成中的内容[message_id:" + request.Evidence[0].MessageId + "]";
            progress?.Report(new(draft.Length, draft));
            started.TrySetResult(request);
            return release.Task;
        };
        var operation = RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var captured = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("生成中的内容", test.ViewModel.AiStreamingText);
        Assert.DoesNotContain("message_id", test.ViewModel.AiStreamingText);
        Assert.Empty(test.ViewModel.AiAnswer);
        Assert.Empty(test.ViewModel.ChatTurns);
        Assert.Contains("正在生成", test.ViewModel.AiStageLabel);
        if (cancel)
        {
            test.ViewModel.CancelAiCommand.Execute(null);
            Assert.Empty(test.ViewModel.AiStreamingText);
        }
        release.SetResult(CompletionFor(captured));
        await operation;
        Assert.Empty(test.ViewModel.AiStreamingText);
        if (cancel) Assert.Empty(test.ViewModel.ChatTurns);
        else Assert.Single(test.ViewModel.ChatTurns);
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

    private static async Task RunAsync(MainWindowViewModel model, AsyncRelayCommand command)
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

    private static AiCompletion CompletionFor(AiRequest request)
    {
        var id = request.EvidenceKind == AiEvidenceKind.Original ? request.Evidence[0].MessageId :
            request.SourceMessageIds?.FirstOrDefault();
        return new AiCompletion(id is null ? "【本段无相关发现】" : $"合成范围内发现 [message_id:{id}]",
            AiCompletionStatus.Completed, "stop");
    }

    private static CanonicalMessage Message(string id, string text, DateTimeOffset time, string groupId = "10001") =>
        new(MessageIdentity.CreateStableNative(groupId, id), groupId, "合成群", "synthetic-student", "合成同学",
            time, time, time, [new MessageElement(0, MessageElementKind.Text, text)]);

    private sealed class InlineContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) => callback(state);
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
            CancellationToken cancellationToken = default) => StreamingHandler?.Invoke(request, progress, cancellationToken) ?? CompleteAsync(request, cancellationToken);
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
        {
            ModelCalls++;
            return Task.FromResult<IReadOnlyList<AiModel>>([new("synthetic-first"),
                new(LocalAiDefaults.PreferredModelId), new("synthetic-other")]);
        }
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            CompletionCalls++;
            LastCompletionToken = cancellationToken;
            Requests.Enqueue(request);
            return CompletionHandler?.Invoke(request, cancellationToken) ?? Task.FromResult(CompletionFor(request));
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
        public IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FullReads++;
            LastFullScope = scope;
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
        public int ReadinessCalls { get; private set; }
        public Task<ArchiveRangeReadiness> EnsureArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> conversations,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken)
        { ReadinessCalls++; return Task.FromResult(Readiness); }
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
