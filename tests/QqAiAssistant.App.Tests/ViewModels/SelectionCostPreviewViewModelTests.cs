using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class SelectionCostPreviewViewModelTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 26, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SelectedScopeIsEstimatedBeforeSendingWithoutChangingAuthorizationOrCallingAi()
    {
        using var fixture = Create();
        var scope = new QueryScope(["10001"], Start, Start.AddDays(1));
        var proposal = fixture.Session.ScopeManager.Propose(scope);
        var active = fixture.Session.ScopeManager.Apply(proposal, fixture.Session.ScopeManager.Confirm(proposal));
        var source = new Source((_, _) => Task.FromResult(Estimate(37, "完整本地选区")));

        fixture.Vm.ConfigureSelectionCostEstimates(source.ReadAsync);
        await fixture.Vm.SelectionCostRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));

        var call = Assert.Single(source.Calls);
        Assert.True(scope.HasSameCoverage(call.Request.Scope));
        Assert.Equal(string.Empty, call.Request.Question);
        Assert.Contains("37", fixture.Vm.SelectionCostText, StringComparison.Ordinal);
        Assert.Contains("预计输入", fixture.Vm.SelectionCostText, StringComparison.Ordinal);
        Assert.Contains("完整本地选区", fixture.Vm.SelectionCostDetails, StringComparison.Ordinal);
        Assert.Same(active, fixture.Session.ScopeManager.GetCurrent());
        Assert.Equal(0, fixture.Client.Calls);
        Assert.Equal(0, fixture.Session.ConnectCalls);
        Assert.Equal(0, fixture.Session.SynchronizeCalls);
        Assert.Empty(fixture.Vm.ChatTurns);
    }

    [Fact]
    public async Task TokenizerPreviewShowsOneApproximateTextCount()
    {
        using var fixture = Create();
        var estimate = new SelectionCostEstimate(37, 1234, 1234, null, null, "图片和后续汇总另计。", false)
        {
            OriginalBatchCount = 1,
            UsesLocalTextTokenizer = true
        };
        fixture.Vm.ConfigureSelectionCostEstimates((_, _) => Task.FromResult(estimate));

        await fixture.Vm.SelectionCostRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Contains($"预计输入文字约 {1234:N0} token", fixture.Vm.SelectionCostText);
        Assert.DoesNotContain("–", fixture.Vm.SelectionCostText);
        Assert.Contains("订阅额度", fixture.Vm.SelectionCostText);
        Assert.Equal(estimate.Details, fixture.Vm.SelectionCostDetails);
    }

    [Fact]
    public async Task QuestionEditsKeepThePublishedEstimateWhileTheNewDraftIsDebouncedAndRead()
    {
        using var fixture = Create();
        var latest = new TaskCompletionSource<SelectionCostEstimate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source((call, _) => call == 1 ? Task.FromResult(Estimate(37, "当前费用")) : latest.Task);
        fixture.Vm.ConfigureSelectionCostEstimates(source.ReadAsync);
        await source.NextAsync();
        await fixture.Vm.SelectionCostRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        var oldText = fixture.Vm.SelectionCostText;
        var oldDetails = fixture.Vm.SelectionCostDetails;

        fixture.Vm.AiQuestion = "新增问题";
        Assert.Equal(oldText, fixture.Vm.SelectionCostText);
        Assert.Equal(oldDetails, fixture.Vm.SelectionCostDetails);
        Assert.Equal("新增问题", (await source.NextAsync()).Request.Question);
        Assert.Equal(oldText, fixture.Vm.SelectionCostText);

        latest.SetResult(Estimate(42, "更新费用"));
        await fixture.Vm.SelectionCostRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Contains("42", fixture.Vm.SelectionCostText, StringComparison.Ordinal);
        Assert.Equal("更新费用", fixture.Vm.SelectionCostDetails);
    }

    [Fact]
    public async Task ArchiveChangesOnlyQueueAPreviewForConversationsInTheSelectedScope()
    {
        var session = new ScopedRevisionSession();
        using var fixture = Create(session: session);
        var source = new Source((_, _) => Task.FromResult(Estimate(37, "当前费用")));
        fixture.Vm.ConfigureSelectionCostEstimates(source.ReadAsync);
        var first = fixture.Vm.SelectionCostRefreshTask;
        await first.WaitAsync(TimeSpan.FromSeconds(4));

        session.ArchiveChanged("10002");
        Assert.Same(first, fixture.Vm.SelectionCostRefreshTask);
        Assert.Single(source.Calls);

        session.ArchiveChanged("10001");
        var refresh = fixture.Vm.SelectionCostRefreshTask;
        Assert.NotSame(first, refresh);
        fixture.Vm.Dispose();
        await refresh.WaitAsync(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task DraggingCancelsQueuedWorkAndReadsOnlyTheFinalRangeOnceAfterRelease()
    {
        using var fixture = Create();
        var source = new Source((_, _) => Task.FromResult(Estimate(42, "松手后的最终范围")));
        fixture.Vm.ConfigureSelectionCostEstimates(source.ReadAsync);
        fixture.Vm.TimeRange.BeginTimelineInteraction();
        for (var minute = 1; minute <= 40; minute++) fixture.Vm.TimeRange.StartLocalInclusive = Start.AddMinutes(minute);
        await Task.Delay(850);
        Assert.Empty(source.Calls);
        Assert.Contains("松手", fixture.Vm.SelectionCostText, StringComparison.Ordinal);

        fixture.Vm.TimeRange.EndTimelineInteraction();
        await fixture.Vm.SelectionCostRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));

        var call = Assert.Single(source.Calls);
        Assert.Equal(Start.AddMinutes(40), call.Request.Scope.StartUtcInclusive);
        Assert.Equal(Start.AddDays(1), call.Request.Scope.EndUtcExclusive);
        Assert.Contains("42", fixture.Vm.SelectionCostText, StringComparison.Ordinal);
        await Task.Delay(850);
        Assert.Single(source.Calls);
        Assert.Equal(0, fixture.Client.Calls);
        Assert.Equal(0, fixture.Session.SynchronizeCalls);
    }

    [Fact]
    public async Task SlowCancelledResultCannotReplaceTheNewScopeQuestionOrGroupSelection()
    {
        using var fixture = Create();
        var oldReply = new TaskCompletionSource<SelectionCostEstimate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newReply = new TaskCompletionSource<SelectionCostEstimate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source((call, _) => call == 1 ? oldReply.Task : newReply.Task);
        var published = new ConcurrentQueue<string>();
        fixture.Vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.SelectionCostDetails))
                published.Enqueue(fixture.Vm.SelectionCostDetails);
        };
        fixture.Vm.ConfigureSelectionCostEstimates(source.ReadAsync);
        var old = await source.NextAsync();
        var oldCancelled = CancellationObserved(old.Token);

        fixture.Vm.Groups[0].IsSelected = false;
        fixture.Vm.Groups[1].IsSelected = true;
        fixture.Vm.TimeRange.StartLocalInclusive = Start.AddHours(2);
        fixture.Vm.AiQuestion = "新的草稿问题";
        await oldCancelled.WaitAsync(TimeSpan.FromSeconds(2));
        // The fake deliberately ignores cancellation. The view model may keep
        // one worker, but must not publish this obsolete successful response.
        oldReply.SetResult(Estimate(111, "OLD-SCOPE-RESULT"));
        var latest = await source.NextAsync();
        Assert.Equal(new[] { "10002" }, latest.Request.Scope.GroupIds);
        Assert.Equal(Start.AddHours(2), latest.Request.Scope.StartUtcInclusive);
        Assert.Equal("新的草稿问题", latest.Request.Question);
        newReply.SetResult(Estimate(222, "NEW-SCOPE-RESULT"));
        await fixture.Vm.SelectionCostRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Equal("NEW-SCOPE-RESULT", fixture.Vm.SelectionCostDetails);
        Assert.Contains("222", fixture.Vm.SelectionCostText, StringComparison.Ordinal);
        Assert.DoesNotContain(published, text => text.Contains("OLD-SCOPE-RESULT", StringComparison.Ordinal));
        Assert.Equal(2, source.Calls.Count);
        Assert.Equal(0, fixture.Client.Calls);
    }

    [Fact]
    public async Task ModelAndProviderChangesInvalidateAnInFlightEstimate()
    {
        using var fixture = Create(configureQwen: true);
        var oldReply = new TaskCompletionSource<SelectionCostEstimate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source((call, _) => call == 1 ? oldReply.Task : Task.FromResult(Estimate(19, "NEW-MODEL")));
        fixture.Vm.SelectedAiModel = "synthetic-old-model";
        fixture.Vm.ConfigureSelectionCostEstimates(source.ReadAsync);
        var old = await source.NextAsync();
        var oldCancelled = CancellationObserved(old.Token);

        fixture.Vm.SelectedAiProvider = MainWindowViewModel.QwenProvider;
        await fixture.Vm.AiModelCatalogTask;
        fixture.Vm.SelectedAiModel = QwenAiDefaults.ModelId;
        await oldCancelled.WaitAsync(TimeSpan.FromSeconds(2));
        oldReply.SetResult(Estimate(999, "OLD-MODEL"));
        var latest = await source.NextAsync();
        await fixture.Vm.SelectionCostRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Equal(MainWindowViewModel.QwenProvider, latest.Request.Provider);
        Assert.Equal(QwenAiDefaults.ModelId, latest.Request.ModelId);
        Assert.Equal("NEW-MODEL", fixture.Vm.SelectionCostDetails);
        Assert.DoesNotContain("999", fixture.Vm.SelectionCostText, StringComparison.Ordinal);
        Assert.Equal(1, fixture.Client.ModelCalls);
        Assert.Equal(0, fixture.Client.CompletionCalls);
        Assert.Equal(0, fixture.Session.ConnectCalls);
        Assert.Equal(0, fixture.Session.SynchronizeCalls);
    }

    [Fact]
    public async Task MissingModelPriceIsUnknownRatherThanAZeroYuanQuote()
    {
        using var fixture = Create(configureQwen: true);
        fixture.Vm.SelectedAiProvider = MainWindowViewModel.QwenProvider;
        await fixture.Vm.AiModelCatalogTask;
        fixture.Vm.SelectedAiModel = null;
        var source = new Source((_, _) => Task.FromResult(Estimate(23, "没有确认模型单价", priced: false)));

        fixture.Vm.ConfigureSelectionCostEstimates(source.ReadAsync);
        await fixture.Vm.SelectionCostRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Equal(string.Empty, Assert.Single(source.Calls).Request.ModelId);
        Assert.Contains("23", fixture.Vm.SelectionCostText, StringComparison.Ordinal);
        Assert.Contains("价格待确认", fixture.Vm.SelectionCostText, StringComparison.Ordinal);
        Assert.DoesNotContain("¥0", fixture.Vm.SelectionCostText, StringComparison.Ordinal);
        Assert.Equal(1, fixture.Client.ModelCalls);
        Assert.Equal(0, fixture.Client.CompletionCalls);
        Assert.Equal(0, fixture.Session.ConnectCalls);
        Assert.Equal(0, fixture.Session.SynchronizeCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadFailureDoesNotKeepTheOldCountOrPresentPartialDataAsZero(bool resourceLimit)
    {
        using var fixture = Create();
        var source = new Source((call, _) => call == 1 ? Task.FromResult(Estimate(137, "已完成旧估算")) :
            Task.FromException<SelectionCostEstimate>(resourceLimit ? new FullScopeReadLimitException() : new IOException("synthetic-private-detail")));
        fixture.Vm.ConfigureSelectionCostEstimates(source.ReadAsync);
        await fixture.Vm.SelectionCostRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Contains("137", fixture.Vm.SelectionCostText, StringComparison.Ordinal);

        fixture.Vm.TimeRange.StartLocalInclusive = Start.AddHours(1);
        await fixture.Vm.SelectionCostRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.DoesNotContain("137", fixture.Vm.SelectionCostText, StringComparison.Ordinal);
        Assert.DoesNotContain("0 条", fixture.Vm.SelectionCostText, StringComparison.Ordinal);
        Assert.DoesNotContain("¥0", fixture.Vm.SelectionCostText, StringComparison.Ordinal);
        Assert.Contains(resourceLimit ? "范围过大" : "暂未算出", fixture.Vm.SelectionCostText, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-private-detail", fixture.Vm.SelectionCostDetails, StringComparison.Ordinal);
        Assert.Equal(0, fixture.Client.Calls);
    }

    [Fact]
    public async Task SourceOnlyBurstsUseTheFiveSecondThrottleWithoutStartingAiOrSynchronization()
    {
        using var fixture = Create();
        var source = new Source((call, _) => Task.FromResult(Estimate(call, "SOURCE-ONLY-REFRESH")));
        fixture.Vm.ConfigureSelectionCostEstimates(source.ReadAsync);
        var first = await source.NextAsync();
        await fixture.Vm.SelectionCostRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        for (var index = 0; index < 20; index++) fixture.Session.EmitSourceChanged();
        await Task.Delay(900);
        Assert.Single(source.Calls);

        var next = await source.NextAsync(TimeSpan.FromSeconds(7));
        await fixture.Vm.SelectionCostRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.True(Stopwatch.GetElapsedTime(first.Timestamp, next.Timestamp) >= TimeSpan.FromSeconds(4.7),
            "Source-only metadata bursts must not bypass the five-second local-read throttle.");
        Assert.Equal(2, source.Calls.Count);
        Assert.Equal(0, fixture.Client.Calls);
        Assert.Equal(0, fixture.Session.SynchronizeCalls);
    }

    [Fact]
    public async Task ReceptionStatusEventsNeitherResetTheEstimateNorBypassTheThrottle()
    {
        using var fixture = Create();
        var source = new Source((call, _) => Task.FromResult(Estimate(call == 1 ? 58 : 59, "STATUS-BURST")));
        fixture.Vm.ConfigureSelectionCostEstimates(source.ReadAsync);
        await source.NextAsync();
        await fixture.Vm.SelectionCostRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        var published = new ConcurrentQueue<string>();
        fixture.Vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.SelectionCostText)) published.Enqueue(fixture.Vm.SelectionCostText);
        };

        // Every status event re-announces IsAiBusy although no answer started or finished.
        for (var index = 0; index < 20; index++) fixture.Session.EmitStatus(index);
        await Task.Delay(900);

        Assert.Single(source.Calls);
        Assert.Empty(published);
        Assert.Contains("58", fixture.Vm.SelectionCostText, StringComparison.Ordinal);
        Assert.Equal(0, fixture.Client.Calls);
        Assert.Equal(0, fixture.Session.SynchronizeCalls);
    }

    [Fact]
    public async Task DisposalCancelsTheReaderAndRejectsItsLateReplyAndFurtherEvents()
    {
        using var fixture = Create();
        var reply = new TaskCompletionSource<SelectionCostEstimate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new Source((_, _) => reply.Task);
        fixture.Vm.ConfigureSelectionCostEstimates(source.ReadAsync);
        var call = await source.NextAsync();
        var cancelled = CancellationObserved(call.Token);
        var textBeforeDispose = fixture.Vm.SelectionCostText;

        fixture.Vm.Dispose();
        await cancelled.WaitAsync(TimeSpan.FromSeconds(2));
        fixture.Session.EmitSourceChanged();
        fixture.Vm.TimeRange.BeginTimelineInteraction();
        fixture.Vm.TimeRange.StartLocalInclusive = Start.AddHours(2);
        fixture.Vm.TimeRange.EndTimelineInteraction();
        reply.SetResult(Estimate(777, "LATE-AFTER-DISPOSAL"));
        await fixture.Vm.SelectionCostRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.Single(source.Calls);
        Assert.Equal(textBeforeDispose, fixture.Vm.SelectionCostText);
        Assert.DoesNotContain("LATE-AFTER-DISPOSAL", fixture.Vm.SelectionCostDetails, StringComparison.Ordinal);
        Assert.Equal(0, fixture.Client.Calls);
    }

    private static SelectionCostEstimate Estimate(int messages, string details, bool priced = true) =>
        new(messages, 1000, 2000, priced ? .012m : null, priced ? .024m : null, details, false) { OriginalBatchCount = 1 };
    private static Task CancellationObserved(CancellationToken token)
    {
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        token.Register(() => observed.TrySetResult());
        return observed.Task;
    }
    private static Fixture Create(bool configureQwen = false, Session? session = null)
    {
        session ??= new Session();
        var store = new LocalStore();
        var client = new Client();
        var vm = new MainWindowViewModel(new LocalMessageQueryService(store),
            [new GroupOptionViewModel("10001", "合成群一"), new GroupOptionViewModel("10002", "合成群二")],
            new TimeRangeViewModel(Start.AddDays(-30), Start.AddDays(30), Start, Start.AddDays(1),
                TimeZoneInfo.Utc, new Clock(), allowSampleFallback: false),
            liveSession: session, autoAuthorizeSelectedScope: false, aiClient: client);
        if (configureQwen)
            vm.ConfigureQwenProvider(client, new FullReadAiService(client, new FullReadPlanner(session.ScopeManager, store)),
                _ => Task.FromResult(false));
        vm.Groups[0].IsSelected = true;
        return new(vm, session, client);
    }
    private sealed record Fixture(MainWindowViewModel Vm, Session Session, Client Client) : IDisposable
    { public void Dispose() => Vm.Dispose(); }
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Start.AddDays(5); }
    private sealed class LocalStore : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("No archive read is authorized by this fake estimator.");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => throw new InvalidOperationException("The delegate, not query search or FullRead preparation, must estimate this fixture.");
    }
    private sealed class Client : ILocalAiClient
    {
        public int Calls => ModelCalls + CompletionCalls;
        public int ModelCalls { get; private set; }
        public int CompletionCalls { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
        {
            ModelCalls++;
            return Task.FromResult<IReadOnlyList<AiModel>>([new(QwenAiDefaults.ModelId)]);
        }
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        { CompletionCalls++; throw new InvalidOperationException("Local estimates must not send an AI request."); }
    }
    private class Session : ILiveDesktopSession, ICoverageTimelineSource
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public int ConnectCalls { get; private set; }
        public int SynchronizeCalls { get; private set; }
        public event Action<DesktopSessionStatus>? StatusChanged;
        public event Action? CoverageTimelineChanged;
        public void EmitSourceChanged() => CoverageTimelineChanged?.Invoke();
        public void EmitStatus(int index) => StatusChanged?.Invoke(new(false, $"收件状态 {index}", "○ 连接 / 等待新消息"));
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken)
        { ConnectCalls++; throw new InvalidOperationException("Local estimates must not connect to QQ."); }
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset startUtcInclusive,
            DateTimeOffset endUtcExclusive, CancellationToken cancellationToken)
        { SynchronizeCalls++; throw new InvalidOperationException("Local estimates must not trigger a source synchronization."); }
        public void StopCollection() { }
        public Task<CoverageTimelineSnapshot> ReadCoverageTimelineAsync(QueryScope scope, int buckets, CancellationToken token) =>
            throw new InvalidOperationException("Only the source-changed event is used by this fixture.");
    }
    private sealed class ScopedRevisionSession : Session, ISelectionMaterialRevisionSource
    {
        private readonly ConcurrentDictionary<string, long> _revisions = new(StringComparer.Ordinal);
        private long _sequence;
        public long ReadKnownSelectionMaterialRevision(QueryScope scope) =>
            scope.GroupIds.Max(group => _revisions.GetValueOrDefault(group));
        public void ArchiveChanged(string group)
        {
            _revisions[group] = Interlocked.Increment(ref _sequence);
            EmitSourceChanged();
        }
    }
    private sealed record Call(SelectionCostEstimateRequest Request, CancellationToken Token, long Timestamp);
    private sealed class Source(Func<int, CancellationToken, Task<SelectionCostEstimate>> read)
    {
        private readonly Channel<Call> _entered = Channel.CreateUnbounded<Call>();
        private int _count;
        public ConcurrentQueue<Call> Calls { get; } = new();
        public Task<SelectionCostEstimate> ReadAsync(SelectionCostEstimateRequest request, CancellationToken token)
        {
            var call = new Call(request, token, Stopwatch.GetTimestamp());
            Calls.Enqueue(call);
            _entered.Writer.TryWrite(call);
            return read(Interlocked.Increment(ref _count), token);
        }
        public Task<Call> NextAsync(TimeSpan? timeout = null) =>
            _entered.Reader.ReadAsync().AsTask().WaitAsync(timeout ?? TimeSpan.FromSeconds(4));
    }
}
