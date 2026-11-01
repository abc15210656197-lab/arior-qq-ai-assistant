using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class ArchiveReadinessViewModelTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");

    [Fact]
    public async Task SuccessfulPreflightUsesTheExactAuthorizedWindowWithoutLaunchingLogin()
    {
        var session = new Session();
        var loginCalls = 0;
        using var vm = Create(session, _ => { loginCalls++; return Task.CompletedTask; });
        vm.Groups[0].IsSelected = true;
        var generation = session.ScopeManager.GetCurrent()!.Generation;
        Assert.True(await vm.EnsureArchiveReadyForQuestionAsync(CancellationToken.None));
        Assert.Equal(0, loginCalls);
        Assert.Equal(0, session.ConnectCalls);
        Assert.Equal(generation, session.ScopeManager.GetCurrent()!.Generation);
        Assert.Equal((Start, Start.AddDays(1)), Assert.Single(session.Ranges));
        Assert.False(vm.QuestionUsedArchivedOnly);
    }

    [Fact]
    public async Task FailedPreflightContinuesThisQuestionFromArchiveWithoutWaitingForAnotherDecision()
    {
        var session = new Session { Result = new(false, [new("10001", HistoryFailureCode.SourceUnavailable)]) };
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        Assert.True(await vm.EnsureArchiveReadyForQuestionAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(vm.CanContinueWithArchived);
        Assert.False(vm.IsSettingsVisible);
        Assert.True(vm.IsWorkspaceVisible);
        Assert.True(vm.HasWorkspaceNotice);
        Assert.Contains("部分历史尚未核对", vm.WorkspaceNoticeMessage);
        Assert.Contains("合成甲群", vm.AutoSyncIssueDetails);
        Assert.Contains("SourceUnavailable", vm.AutoSyncIssueDetails);
        Assert.True(vm.QuestionUsedArchivedOnly);
        Assert.False(vm.CanContinueWithArchived);
        Assert.Single(session.Ranges); Assert.Equal(["10001"], Assert.Single(session.RequestedGroups));
        Assert.Equal(0, session.OrdinaryReadinessCalls);
    }

    [Fact]
    public async Task ANewExplicitQuestionCanRecheckAfterFailureWithoutReplayingTheEarlierQuestion()
    {
        var session = new Session { Result = new(false, [new("10001", HistoryFailureCode.SourceUnavailable)]) };
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        var generation = session.ScopeManager.GetCurrent()!.Generation;
        Assert.True(await vm.EnsureArchiveReadyForQuestionAsync(CancellationToken.None));
        Assert.False(vm.CanContinueWithArchived);
        Assert.False(vm.CanConnectModelFromNotice); // A QQ failure mentioning AI is not a model failure.
        session.Result = ArchiveRangeReadiness.Ready;
        Assert.True(await vm.EnsureArchiveReadyForQuestionAsync(CancellationToken.None));
        Assert.False(vm.QuestionUsedArchivedOnly);
        Assert.False(vm.CanContinueWithArchived);
        Assert.Equal(generation, session.ScopeManager.GetCurrent()!.Generation);
        Assert.Equal(new[] { (Start, Start.AddDays(1)), (Start, Start.AddDays(1)) }, session.Ranges);
        Assert.Equal(0, session.ConnectCalls);
    }

    [Fact]
    public async Task RangeChangeInvalidatesAnInFlightPreflightWithoutStoppingGlobalReceipt()
    {
        var completion = new TaskCompletionSource<ArchiveRangeReadiness>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new Session { Handler = _ => completion.Task };
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        var task = vm.EnsureArchiveReadyForQuestionAsync(CancellationToken.None);
        Assert.False(task.IsCompleted);
        vm.TimeRange.SetRange(Start.AddHours(1), Start.AddDays(1));
        completion.TrySetResult(ArchiveRangeReadiness.Ready);
        Assert.False(await task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(vm.CanContinueWithArchived);
        Assert.Equal(0, session.StopCalls);
    }

    [Fact]
    public async Task LatePreflightResultFromPreviousScopeCannotAuthorizeAQuestion()
    {
        var completion = new TaskCompletionSource<ArchiveRangeReadiness>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new Session { Handler = _ => completion.Task };
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        var task = vm.EnsureArchiveReadyForQuestionAsync(CancellationToken.None);
        vm.Groups[1].IsSelected = true;
        completion.SetResult(ArchiveRangeReadiness.Ready);
        Assert.False(await task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(vm.CanContinueWithArchived);
    }

    [Fact]
    public async Task FutureQueryDoesNotAskTheSourceForFutureHistory()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        vm.TimeRange.SetRange(Start.AddDays(9), Start.AddDays(12));
        Assert.True(await vm.EnsureArchiveReadyForQuestionAsync(CancellationToken.None));
        Assert.Equal((Start.AddDays(9), Start.AddDays(10)), Assert.Single(session.Ranges));
        Assert.Equal(Start.AddDays(12), vm.TimeRange.EndUtcExclusive);
    }

    [Fact]
    public async Task FailureDetailsListEveryConversationAndUseSafeClassifiedReasons()
    {
        var session = new Session { Result = new(false,
            [new("10001", HistoryFailureCode.MessageIdentityConflict), new("10002", HistoryFailureCode.StorageWriteDenied)]) };
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        vm.Groups[1].IsSelected = true;
        using var cancellation = new CancellationTokenSource();
        Assert.True(await vm.EnsureArchiveReadyForQuestionAsync(cancellation.Token));
        Assert.Contains("合成甲群：同一条消息返回了不同内容", vm.AutoSyncIssueDetails);
        Assert.Contains("合成乙群：D 盘", vm.AutoSyncIssueDetails);
        Assert.Equal(2, vm.AutoSyncIssueDetails.Split('\n').Length);
        Assert.True(vm.QuestionUsedArchivedOnly);
    }

    [Fact]
    public async Task AUserCancellationStillStopsTheQuestionInsteadOfFallingBackToArchive()
    {
        var completion = new TaskCompletionSource<ArchiveRangeReadiness>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new Session { Handler = _ => completion.Task }; using var vm = Create(session); vm.Groups[0].IsSelected = true;
        using var cancellation = new CancellationTokenSource(); var pending = vm.EnsureArchiveReadyForQuestionAsync(cancellation.Token);
        cancellation.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        completion.TrySetResult(ArchiveRangeReadiness.Ready); Assert.False(vm.QuestionUsedArchivedOnly); Assert.Equal(0, session.StopCalls);
    }

    [Fact]
    public async Task AnUnresponsiveSourceHasABoundedQuestionWaitWithoutInventingSuccessfulCoverage()
    {
        var completion = new TaskCompletionSource<ArchiveRangeReadiness>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new Session { Handler = _ => completion.Task }; using var vm = Create(session); vm.Groups[0].IsSelected = true;
        vm.QuestionReadinessWait = TimeSpan.FromMilliseconds(40);
        Assert.True(await vm.EnsureArchiveReadyForQuestionAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(vm.QuestionUsedArchivedOnly); Assert.Contains("SourceTimeout", vm.AutoSyncIssueDetails);
        Assert.False(vm.CanContinueWithArchived); completion.TrySetResult(ArchiveRangeReadiness.Ready);
    }

    [Fact]
    public async Task BusyBackgroundHistoryDoesNotQueueTheQuestionBehindOtherConversations()
    {
        var session = new Session { Result = new(false, [new("10001", HistoryFailureCode.StateInvalid)]) { BackgroundBusy = true } };
        using var vm = Create(session); vm.Groups[0].IsSelected = true;
        Assert.True(await vm.EnsureArchiveReadyForQuestionAsync(CancellationToken.None)); Assert.True(vm.QuestionUsedArchivedOnly);
        Assert.Contains("后台仍在补查", vm.AutoSyncStatus); Assert.Equal(["10001"], Assert.Single(session.RequestedGroups));
        Assert.DoesNotContain("合成乙群", vm.AutoSyncIssueDetails); Assert.Equal(0, session.OrdinaryReadinessCalls);
    }

    private static MainWindowViewModel Create(Session session, Func<CancellationToken, Task>? login = null) =>
        new(new LocalMessageQueryService(new InMemoryMessageCatalog()),
            [new GroupOptionViewModel("10001", "合成甲群"), new GroupOptionViewModel("10002", "合成乙群")],
            new TimeRangeViewModel(Start, Start.AddDays(20), Start, Start.AddDays(1), TimeZoneInfo.Utc,
                new Clock(), allowSampleFallback: false), liveSession: session,
            autoAuthorizeSelectedScope: true, ensureQqLogin: login);

    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Start.AddDays(10); }
    private sealed class Session : ILiveDesktopSession, IQuestionArchiveReadinessSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged { add { } remove { } }
        public int ConnectCalls { get; private set; }
        public int StopCalls { get; private set; }
        public int OrdinaryReadinessCalls { get; private set; }
        public List<string[]> RequestedGroups { get; } = [];
        public List<(DateTimeOffset, DateTimeOffset)> Ranges { get; } = [];
        public ArchiveRangeReadiness Result { get; set; } = ArchiveRangeReadiness.Ready;
        public Func<CancellationToken, Task<ArchiveRangeReadiness>>? Handler { get; init; }
        public Task<ArchiveRangeReadiness> EnsureArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> conversations,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken)
        {
            OrdinaryReadinessCalls++;
            return EnsureQuestionArchiveRangeAsync(conversations, startUtcInclusive, endUtcExclusive, cancellationToken);
        }
        public Task<ArchiveRangeReadiness> EnsureQuestionArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> conversations,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken)
        {
            RequestedGroups.Add(conversations.Select(item => item.GroupId).ToArray());
            Ranges.Add((startUtcInclusive, endUtcExclusive));
            return Handler?.Invoke(cancellationToken) ?? Task.FromResult(Result);
        }
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken)
        { ConnectCalls++; return Task.FromResult<IReadOnlyList<DesktopGroup>>([]); }
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset startUtcInclusive,
            DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) => Task.CompletedTask;
        public void StopCollection() => StopCalls++;
    }
}
