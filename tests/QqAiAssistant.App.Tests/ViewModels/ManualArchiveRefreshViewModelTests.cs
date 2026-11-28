using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class ManualArchiveRefreshViewModelTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");

    [Fact]
    public async Task ExplicitRefreshCallsTheSourceRecheckEvenWhenIncrementalEnsureWouldBeReady()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        await ExecuteAsync(vm.RefreshMessagesCommand);
        await ExecuteAsync(vm.RefreshMessagesCommand);
        Assert.Equal(2, session.RefreshCalls);
        Assert.Equal(0, session.EnsureCalls);
        Assert.Equal(0, session.ConnectCalls);
        Assert.Empty(vm.ChatTurns);
        Assert.Contains("请求已结束", vm.AutoSyncStatus);
    }

    [Fact]
    public async Task NonthrowingRefreshFailureIsNotReplacedByOldIncrementalReadiness()
    {
        var session = new Session { Result = new(false, [new("10001", HistoryFailureCode.SourceUnavailable)]) };
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        await ExecuteAsync(vm.RefreshMessagesCommand);
        Assert.Contains("未完成", vm.AutoSyncStatus);
        Assert.Contains("合成甲群", vm.AutoSyncIssueDetails);
        Assert.Contains("SourceUnavailable", vm.AutoSyncIssueDetails);
        Assert.False(vm.CanContinueWithArchived);
        Assert.Equal(0, session.EnsureCalls);
        Assert.Empty(vm.ChatTurns);
    }

    [Fact]
    public async Task SourceRecheckStillClipsTheFutureEndWithoutChangingTheVisibleQuery()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        vm.TimeRange.SetRange(Start.AddDays(9), Start.AddDays(12));
        await ExecuteAsync(vm.RefreshMessagesCommand);
        Assert.Equal((Start.AddDays(9), Start.AddDays(10)), Assert.Single(session.Ranges));
        Assert.Equal(Start.AddDays(12), vm.TimeRange.EndUtcExclusive);
    }

    [Fact]
    public async Task EarlySourceRecheckExceptionListsTheSelectedConversationWithoutRawExceptionText()
    {
        var session = new Session { Handler = _ => throw new IOException("sensitive synthetic path") };
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        await ExecuteAsync(vm.RefreshMessagesCommand);
        Assert.Contains("合成甲群", vm.AutoSyncIssueDetails);
        Assert.Contains("StorageIo", vm.AutoSyncIssueDetails);
        Assert.DoesNotContain("sensitive", vm.AutoSyncIssueDetails);
        Assert.DoesNotContain("sensitive", vm.AutoSyncStatus);
    }

    [Fact]
    public async Task RangeChangeCancelsOnlyTheManualSourceRecheckWithoutCallingGlobalStop()
    {
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new Session { Handler = async token =>
        {
            started.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return ArchiveRangeReadiness.Ready;
        } };
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        var running = ExecuteAsync(vm.RefreshMessagesCommand);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        vm.TimeRange.SetRange(Start.AddHours(1), Start.AddDays(1));
        await running.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(session.RefreshToken.IsCancellationRequested);
        Assert.Equal(0, session.StopCalls);
        Assert.Contains("已取消", vm.AutoSyncStatus);
        Assert.Empty(vm.ChatTurns);
    }

    [Fact]
    public async Task SendingAQuestionWaitsForTheUsersRunningHistoryRecheckThenChecksCoverage()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource<ArchiveRangeReadiness>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new Session { Handler = _ => { started.TrySetResult(); return complete.Task; } };
        using var vm = Create(session); vm.Groups[0].IsSelected = true;
        var running = ExecuteAsync(vm.RefreshMessagesCommand); await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var generation = session.ScopeManager.GetCurrent()!.Generation;
        var pending = vm.EnsureArchiveReadyForQuestionAsync(CancellationToken.None);
        Assert.False(pending.IsCompleted);
        Assert.False(vm.QuestionUsedArchivedOnly);
        Assert.False(session.RefreshToken.IsCancellationRequested); Assert.False(running.IsCompleted);
        Assert.Equal(1, session.RefreshCalls); Assert.Equal(0, session.EnsureCalls); Assert.Equal(0, session.StopCalls);
        Assert.Equal(generation, session.ScopeManager.GetCurrent()!.Generation);
        complete.TrySetResult(ArchiveRangeReadiness.Ready); await running.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(vm.QuestionUsedArchivedOnly);
        Assert.Equal(1, session.EnsureCalls);
        Assert.False(session.RefreshToken.IsCancellationRequested); Assert.Equal(1, session.RefreshCalls);
    }

    [Fact]
    public async Task HealthySegmentRetryClearsItsOldNoticeAndOnlyRecordsSuccessInTheFeed()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        vm.ConfigureCoverageTimeline(session);
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        vm.SelectCoverageSegment(vm.CoverageTimelineSegments[0]);
        vm.ReportStartupAnimationFailure("这段来源补查尚未完成。");
        await ExecuteAsync(vm.RetryCoverageSegmentCommand);
        Assert.False(vm.HasWorkspaceNotice);
        Assert.Contains(vm.ApplicationNotices, item => item.Text.Contains("来源核对请求已结束", StringComparison.Ordinal));
        Assert.Equal(1, session.RefreshCalls);
    }

    [Fact]
    public async Task BoardSegmentRetryCoversOnlyThatChatAndPeriodAndLeavesTheSelectionAlone()
    {
        var session = new Session();
        using var vm = Create(session, new GroupOptionViewModel("10002", "合成乙群"));
        vm.ConfigureCoverageTimeline(session);
        vm.IsCoverageBoardVisible = true;
        await vm.CoverageBoardRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        var row = vm.CoverageBoardCategories.SelectMany(category => category.Rows).Single(item => item.Conversation.GroupId == "10002");
        var segment = Assert.Single(row.Segments);
        Assert.Equal(CoverageTimelineState.Unknown, segment.State);

        vm.SelectCoverageBoardSegmentCommand.Execute(segment);
        Assert.True(vm.HasCoverageBoardDetails);
        Assert.Contains("合成乙群", vm.CoverageBoardDetails);
        Assert.Equal("补查这段", vm.RetryCoverageBoardSegmentLabel);
        await ExecuteAsync(vm.RetryCoverageBoardSegmentCommand);

        Assert.Equal(["10002"], Assert.Single(session.Conversations));
        Assert.Equal((segment.StartUtc, segment.EndUtc), Assert.Single(session.Ranges));
        Assert.Equal(0, vm.SelectedCount);
    }

    [Fact]
    public async Task FutureSegmentRetrySendsNothingAndKeepsTheRealUnfinishedNotice()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        vm.TimeRange.SetRange(Start.AddDays(9), Start.AddDays(12)); // now is Start + 10 days
        vm.ConfigureCoverageTimeline(session);
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        vm.SelectCoverageSegment(vm.CoverageTimelineSegments.Last(segment => segment.StartUtc >= Start.AddDays(10)));
        vm.ReportStartupAnimationFailure("2 个会话的补查未完成：合成甲群。");

        await ExecuteAsync(vm.RetryCoverageSegmentCommand);

        Assert.Equal(0, session.RefreshCalls);
        Assert.True(vm.HasWorkspaceNotice);
        Assert.Contains("补查未完成", vm.WorkspaceNoticeMessage);
        Assert.DoesNotContain(vm.ApplicationNotices, item => item.Text.Contains("请求已结束", StringComparison.Ordinal));
        Assert.Contains(vm.ApplicationNotices, item => item.Text.Contains("尚未到来", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FutureOnlyRefreshDoesNotClaimASourceRequestOrClearTheNotice()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        vm.TimeRange.SetRange(Start.AddDays(11), Start.AddDays(12));
        vm.ReportStartupAnimationFailure("2 个会话的补查未完成：合成甲群。");

        await ExecuteAsync(vm.RefreshMessagesCommand);

        Assert.Equal(0, session.RefreshCalls);
        Assert.Contains("尚未到来", vm.AutoSyncStatus);
        Assert.DoesNotContain("请求已结束", vm.AutoSyncStatus);
        Assert.Contains("补查未完成", vm.WorkspaceNoticeMessage);
    }

    [Fact]
    public async Task SegmentRetryKeepsContentConflictVisibleEvenWhenSourcePagingEnded()
    {
        var session = new Session
        {
            Result = new(true, []) { Warnings = [new("10001", HistoryFailureCode.MessageIdentityConflict)] }
        };
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        vm.ConfigureCoverageTimeline(session);
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        vm.SelectCoverageSegment(vm.CoverageTimelineSegments[0]);
        await ExecuteAsync(vm.RetryCoverageSegmentCommand);
        Assert.True(vm.HasWorkspaceNotice);
        Assert.False(vm.WorkspaceNoticeIsError);
        Assert.Contains("冲突", vm.WorkspaceNoticeMessage);
        Assert.Contains("合成甲群", vm.WorkspaceNoticeMessage);
    }

    [Theory]
    [InlineData(HistoryFailureCode.Incomplete, false)]
    [InlineData(HistoryFailureCode.SourceUnavailable, true)]
    public async Task SegmentRetrySeparatesResumableProgressFromOtherIssuesAndKeepsConflictDetails(
        HistoryFailureCode code, bool expectedError)
    {
        var session = new Session
        {
            Result = new(false, [new("10001", code)]) { Warnings = [new("10001", HistoryFailureCode.MessageIdentityConflict)] }
        };
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        vm.ConfigureCoverageTimeline(session);
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        vm.SelectCoverageSegment(vm.CoverageTimelineSegments[0]);

        await ExecuteAsync(vm.RetryCoverageSegmentCommand);

        Assert.True(vm.HasWorkspaceNotice);
        Assert.Equal(expectedError, vm.WorkspaceNoticeIsError);
        Assert.Equal(!expectedError, vm.WorkspaceNoticeMessage.Contains("可以继续补查", StringComparison.Ordinal));
        Assert.Contains(code.ToString(), vm.AutoSyncIssueDetails);
        Assert.Contains("合成甲群", vm.WorkspaceNoticeMessage);
        Assert.Contains("内容存在冲突", vm.WorkspaceNoticeMessage);
    }

    private static MainWindowViewModel Create(Session session, params GroupOptionViewModel[] more) => new(
        new LocalMessageQueryService(new InMemoryMessageCatalog()), [new GroupOptionViewModel("10001", "合成甲群"), .. more],
        new TimeRangeViewModel(Start, Start.AddDays(20), Start, Start.AddDays(1), TimeZoneInfo.Utc,
            new Clock(), allowSampleFallback: false), liveSession: session, autoAuthorizeSelectedScope: true);

    private static async Task ExecuteAsync(AsyncRelayCommand command)
    {
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = false;
        void Observe(object? sender, EventArgs args)
        {
            if (!command.CanExecute(null)) running = true;
            else if (running) finished.TrySetResult(true);
        }
        command.CanExecuteChanged += Observe;
        try { command.Execute(null); await finished.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { command.CanExecuteChanged -= Observe; }
    }

    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Start.AddDays(10); }
    private sealed class Session : ILiveDesktopSession, IArchiveRefreshSession, ICoverageTimelineSource
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged { add { } remove { } }
        public int EnsureCalls { get; private set; }
        public int RefreshCalls { get; private set; }
        public int ConnectCalls { get; private set; }
        public int StopCalls { get; private set; }
        public CancellationToken RefreshToken { get; private set; }
        public List<(DateTimeOffset, DateTimeOffset)> Ranges { get; } = [];
        public List<string[]> Conversations { get; } = [];
        public ArchiveRangeReadiness Result { get; init; } = ArchiveRangeReadiness.Ready;
        public Func<CancellationToken, Task<ArchiveRangeReadiness>>? Handler { get; init; }
        public event Action? CoverageTimelineChanged { add { } remove { } }
        public Task<CoverageTimelineSnapshot> ReadCoverageTimelineAsync(QueryScope scope, int buckets, CancellationToken token) =>
            Task.FromResult(new CoverageTimelineSnapshot(new ArchiveCoverageTimeline("12345", scope.StartUtcInclusive,
                scope.EndUtcExclusive, buckets, [new("10001", "合成甲群")], [], []), []));
        public Task<ArchiveRangeReadiness> EnsureArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> conversations,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken)
        { EnsureCalls++; return Task.FromResult(ArchiveRangeReadiness.Ready); }
        public Task<ArchiveRangeReadiness> RefreshArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> conversations,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken)
        {
            RefreshCalls++;
            RefreshToken = cancellationToken;
            Conversations.Add(conversations.Select(item => item.GroupId).ToArray());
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
