using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class AutomaticArchiveTimelineInteractionTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");

    [Fact]
    public async Task DragCancelsAnAlreadyQueuedSyncAndOnlyItsFinalRangeRunsAfterRelease()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        await ConnectAsync(vm);
        var queuedBeforeDrag = vm.AutomaticArchiveSyncTask;
        Assert.False(queuedBeforeDrag.IsCompleted);

        vm.TimeRange.BeginTimelineInteraction();
        await queuedBeforeDrag.WaitAsync(TimeSpan.FromSeconds(4));
        for (var index = 1; index <= 40; index++) vm.TimeRange.StartLocalInclusive = Start.AddMinutes(index);
        await Task.Delay(800); // Longer than the production 600 ms selection-sync debounce.
        Assert.Empty(session.Ranges);

        vm.TimeRange.EndTimelineInteraction();
        await vm.AutomaticArchiveSyncTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal((Start.AddMinutes(40), Start.AddDays(1)), Assert.Single(session.Ranges));
        await Task.Delay(800);
        Assert.Single(session.Ranges);
        Assert.Equal(1, session.ConnectCalls);
        Assert.Equal(0, session.StopCalls);
        Assert.True(vm.AutoReceiveEnabled);
        Assert.Empty(vm.ChatTurns);
    }

    [Fact]
    public async Task DragCancelsARunningHistoryReadWithoutStoppingReceiptAndReleaseSchedulesOneNewRead()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new Session
        {
            Handler = async (call, token) =>
            {
                if (call != 1) return ArchiveRangeReadiness.Ready;
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return ArchiveRangeReadiness.Ready;
            }
        };
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        await ConnectAsync(vm);
        var original = vm.AutomaticArchiveSyncTask;
        await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        var originalToken = Assert.Single(session.Tokens);

        vm.TimeRange.BeginTimelineInteraction();
        vm.TimeRange.StartLocalInclusive = Start.AddHours(2);
        await original.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.True(originalToken.IsCancellationRequested);
        await Task.Delay(800);
        Assert.Single(session.Ranges);

        vm.TimeRange.EndTimelineInteraction();
        await vm.AutomaticArchiveSyncTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(2, session.Ranges.Count);
        Assert.Equal((Start.AddHours(2), Start.AddDays(1)), session.Ranges[1]);
        Assert.Equal(0, session.StopCalls);
        Assert.True(vm.AutoReceiveEnabled);
        Assert.Empty(vm.ChatTurns);
    }

    [Fact]
    public async Task ReleasingWithoutAnotherRangeChangeStillSchedulesTheCancelledScopeOnce()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        await ConnectAsync(vm);
        var queued = vm.AutomaticArchiveSyncTask;
        vm.TimeRange.BeginTimelineInteraction();
        await queued.WaitAsync(TimeSpan.FromSeconds(4));
        await Task.Delay(800);
        Assert.Empty(session.Ranges);

        vm.TimeRange.EndTimelineInteraction();
        await vm.AutomaticArchiveSyncTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal((Start, Start.AddDays(1)), Assert.Single(session.Ranges));
        Assert.Equal(0, session.StopCalls);
    }

    [Fact]
    public async Task ReleaseDoesNotReenableAnExplicitlyDisabledAutomaticRangeSync()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.SyncBeforeAsk = false;
        vm.Groups[0].IsSelected = true;
        await ConnectAsync(vm);
        vm.TimeRange.BeginTimelineInteraction();
        vm.TimeRange.StartLocalInclusive = Start.AddHours(2);
        vm.TimeRange.EndTimelineInteraction();
        await vm.AutomaticArchiveSyncTask.WaitAsync(TimeSpan.FromSeconds(4));
        await Task.Delay(800);
        Assert.Empty(session.Ranges);
        Assert.False(vm.SyncBeforeAsk);
        Assert.True(vm.AutoReceiveEnabled);
    }

    [Fact]
    public async Task DisposalDuringInteractionUnsubscribesBeforeReleaseCanQueueMoreSourceWork()
    {
        var session = new Session();
        using var vm = Create(session);
        vm.Groups[0].IsSelected = true;
        await ConnectAsync(vm);
        var queued = vm.AutomaticArchiveSyncTask;
        vm.TimeRange.BeginTimelineInteraction();
        await queued.WaitAsync(TimeSpan.FromSeconds(4));
        vm.Dispose();
        vm.TimeRange.EndTimelineInteraction();
        await Task.Delay(800);
        Assert.Empty(session.Ranges);
        Assert.Equal(1, session.ConnectCalls);
    }

    private static MainWindowViewModel Create(Session session) => new(
        new LocalMessageQueryService(new InMemoryMessageCatalog()),
        [new GroupOptionViewModel("10001", "合成群")],
        new TimeRangeViewModel(Start, Start.AddDays(20), Start, Start.AddDays(1), TimeZoneInfo.Utc,
            new Clock(), allowSampleFallback: false),
        liveSession: session, autoAuthorizeSelectedScope: true);

    private static async Task ConnectAsync(MainWindowViewModel vm)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = false;
        void Observe(object? sender, EventArgs args)
        {
            if (!vm.ConnectCommand.CanExecute(null)) running = true;
            else if (running) finished.TrySetResult();
        }
        vm.ConnectCommand.CanExecuteChanged += Observe;
        try
        {
            Assert.True(vm.ConnectCommand.CanExecute(null));
            vm.ConnectCommand.Execute(null);
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(4));
        }
        finally { vm.ConnectCommand.CanExecuteChanged -= Observe; }
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Start.AddDays(10);
    }

    private sealed class Session : ILiveDesktopSession, IArchiveReadinessSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged { add { } remove { } }
        public Func<int, CancellationToken, Task<ArchiveRangeReadiness>>? Handler { get; init; }
        public List<(DateTimeOffset Start, DateTimeOffset End)> Ranges { get; } = [];
        public List<CancellationToken> Tokens { get; } = [];
        public int ConnectCalls { get; private set; }
        public int StopCalls { get; private set; }
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConnectCalls++;
            return Task.FromResult<IReadOnlyList<DesktopGroup>>([new("10001", "合成群")]);
        }
        public Task<ArchiveRangeReadiness> EnsureArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> conversations,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken)
        {
            Assert.Equal("10001", Assert.Single(conversations).GroupId);
            Ranges.Add((startUtcInclusive, endUtcExclusive));
            Tokens.Add(cancellationToken);
            return Handler?.Invoke(Ranges.Count, cancellationToken) ?? Task.FromResult(ArchiveRangeReadiness.Ready);
        }
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The automatic preflight must use the readiness boundary, not the legacy collector.");
        public void StopCollection() => StopCalls++;
    }
}
