using System.Threading.Channels;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class CoverageTimelineViewModelTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-20T00:00:00Z");
    [Fact]
    public async Task RepeatedMetadataSignalsAreCoalescedAndCannotPaintAChangedScope()
    {
        using var vm = Create();
        vm.Groups[0].IsSelected = true;
        var source = new Source();
        vm.ConfigureCoverageTimeline(source);
        for (var i = 0; i < 100; i++) source.Emit();
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(1, source.Calls);
        Assert.Equal(CoverageTimelinePlanner.DisplayBucketCount, vm.CoverageTimelineSegments.Count);
        vm.SelectCoverageSegment(vm.CoverageTimelineSegments[0]);
        Assert.True(vm.HasCoverageTimelineDetails);
        vm.Groups[0].IsSelected = false;
        Assert.Empty(vm.CoverageTimelineSegments);
        Assert.False(vm.HasCoverageTimelineDetails);
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(1, source.Calls);
    }
    [Fact]
    public async Task DisposedViewModelUnsubscribesAndDoesNotStartMoreMetadataReads()
    {
        var vm = Create();
        vm.Groups[0].IsSelected = true;
        var source = new Source();
        vm.ConfigureCoverageTimeline(source);
        vm.Dispose();
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(3));
        source.Emit();
        Assert.Equal(0, source.Calls);
    }

    [Fact]
    public async Task SlowReadKeepsANonemptyUnknownTrackForTheCurrentRange()
    {
        using var vm = Create();
        vm.Groups[0].IsSelected = true;
        var source = new ControlledSource();
        vm.ConfigureCoverageTimeline(source);
        var initial = await source.NextAsync();
        initial.Complete(Snapshot(initial.Scope, initial.Buckets, CoverageTimelineState.RequestFinished));
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.All(vm.CoverageTimelineSegments, segment => Assert.Equal(CoverageTimelineState.RequestFinished, segment.State));
        var observedCounts = new List<int>();
        vm.CoverageTimelineSegments.CollectionChanged += (_, _) => observedCounts.Add(vm.CoverageTimelineSegments.Count);

        vm.TimeRange.StartLocalInclusive = Start.AddHours(1);
        AssertLoadingTrack(vm, Start.AddHours(1), Start.AddDays(2));
        Assert.Contains("10-20 01:00", vm.CoverageTimelineSummary);
        Assert.DoesNotContain("点色条查看详情", vm.CoverageTimelineSummary);
        var pending = await source.NextAsync();
        AssertLoadingTrack(vm, Start.AddHours(1), Start.AddDays(2));
        pending.Complete(Snapshot(pending.Scope, pending.Buckets, CoverageTimelineState.Archived));
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));

        Assert.NotEmpty(observedCounts);
        Assert.DoesNotContain(0, observedCounts);
        Assert.All(vm.CoverageTimelineSegments, segment => Assert.Equal(CoverageTimelineState.Archived, segment.State));
    }

    [Fact]
    public async Task QuestionRecheckPreservesGreenAndOnlyShowsProgressOnTheRealGap()
    {
        var session = new QuestionSession();
        using var vm = new MainWindowViewModel(new LocalMessageQueryService(new Store()),
            [new GroupOptionViewModel("10001", "合成群")],
            new TimeRangeViewModel(Start, Start.AddDays(2), TimeZoneInfo.Utc, new Clock()),
            liveSession: session, autoAuthorizeSelectedScope: true) { SyncBeforeAsk = true };
        vm.Groups[0].IsSelected = true;
        var source = new ControlledSource();
        vm.ConfigureCoverageTimeline(source);
        var initial = await source.NextAsync();
        var complete = Snapshot(initial.Scope, initial.Buckets, CoverageTimelineState.RequestFinished);
        var freshStart = Start.AddDays(1);
        var verifiedEnd = freshStart.AddHours(12);
        var verified = complete with { Archive = complete.Archive with
        { Receipts = complete.Archive.Receipts.Select(receipt => receipt with { EndUtc = verifiedEnd }).ToArray() } };
        initial.Complete(verified);
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(CoverageTimelineState.Unknown, vm.CoverageTimelineSegments[^1].State);
        vm.SelectCoverageSegment(vm.CoverageTimelineSegments[^1]);

        var question = vm.EnsureArchiveReadyForQuestionAsync(CancellationToken.None);
        Assert.All(vm.CoverageTimelineSegments.Where(segment => segment.EndUtc <= verifiedEnd), segment =>
            Assert.Equal(CoverageTimelineState.RequestFinished, segment.State));
        Assert.All(vm.CoverageTimelineSegments.Where(segment => segment.StartUtc >= verifiedEnd), segment =>
            Assert.Equal(CoverageTimelineState.Synchronizing, segment.State));
        Assert.Contains("本次提问正在核对", vm.CoverageTimelineDetails);

        session.Result.SetResult(new(false, [new("10001", HistoryFailureCode.RateLimitDeferred)]));
        var next = await source.NextAsync();
        Assert.Equal(CoverageTimelineState.Synchronizing, vm.CoverageTimelineSegments[^1].State);
        var pause = new ArchiveTimelineReceipt("10001", freshStart, Start.AddDays(2),
            ArchiveTimelineReceiptState.Paused, ArchiveTimelineReason.Incomplete, Start.AddDays(4));
        next.Complete(verified with { Archive = verified.Archive with { Receipts = [.. verified.Archive.Receipts, pause] } });
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        var coveredRecheck = vm.CoverageTimelineSegments.First(segment => segment.StartUtc >= freshStart);
        Assert.Equal(CoverageTimelineState.RequestFinished, coveredRecheck.State);
        Assert.Contains("后续核对提示", Assert.Single(coveredRecheck.Conversations).Reason);
        Assert.Equal(CoverageTimelineState.NeedsContinuation, vm.CoverageTimelineSegments[^1].State);
        Assert.True(vm.CanContinueWithArchived);
        vm.ContinueWithArchivedCommand.Execute(null);
        Assert.True(await question.WaitAsync(TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public async Task ContinuousInteractionDoesNotReadAndEndingItReadsTheFinalScopeOnce()
    {
        using var vm = Create();
        vm.Groups[0].IsSelected = true;
        var source = new ControlledSource();
        vm.ConfigureCoverageTimeline(source);
        vm.TimeRange.BeginTimelineInteraction();
        for (var index = 1; index <= 40; index++)
        {
            vm.TimeRange.StartLocalInclusive = Start.AddMinutes(index);
            source.Emit();
        }
        await Task.Delay(900);
        Assert.Equal(0, source.Calls);
        AssertLoadingTrack(vm, Start.AddMinutes(40), Start.AddDays(2));

        vm.TimeRange.EndTimelineInteraction();
        var request = await source.NextAsync();
        Assert.Equal(Start.AddMinutes(40), request.Scope.StartUtcInclusive);
        request.Complete(Snapshot(request.Scope, request.Buckets, CoverageTimelineState.Archived));
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(1, source.Calls);
        Assert.Equal(CoverageTimelinePlanner.DisplayBucketCount, vm.CoverageTimelineSegments.Count);
    }

    [Fact]
    public async Task LateOldResultCannotRepaintTheNewInteractionScope()
    {
        using var vm = Create();
        vm.Groups[0].IsSelected = true;
        var source = new ControlledSource();
        vm.ConfigureCoverageTimeline(source);
        var old = await source.NextAsync();
        vm.TimeRange.BeginTimelineInteraction();
        Assert.True(old.Cancellation.IsCancellationRequested);
        vm.TimeRange.StartLocalInclusive = Start.AddHours(3);
        vm.TimeRange.EndTimelineInteraction();
        AssertLoadingTrack(vm, Start.AddHours(3), Start.AddDays(2));

        // Deliberately emulate a source that completes despite cancellation.
        old.Complete(Snapshot(old.Scope, old.Buckets, CoverageTimelineState.RequestFinished));
        var current = await source.NextAsync();
        Assert.Equal(2, source.Calls);
        AssertLoadingTrack(vm, Start.AddHours(3), Start.AddDays(2));
        Assert.Equal(Start.AddHours(3), current.Scope.StartUtcInclusive);
        current.Complete(Snapshot(current.Scope, current.Buckets, CoverageTimelineState.Archived));
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.All(vm.CoverageTimelineSegments, segment => Assert.Equal(CoverageTimelineState.Archived, segment.State));
    }

    [Fact]
    public async Task ReadFailureRetainsUnknownSegmentsAndTheMatchingRangeLabel()
    {
        using var vm = Create();
        vm.Groups[0].IsSelected = true;
        var source = new ControlledSource();
        vm.ConfigureCoverageTimeline(source);
        var initial = await source.NextAsync();
        initial.Complete(Snapshot(initial.Scope, initial.Buckets, CoverageTimelineState.RequestFinished));
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        vm.TimeRange.StartLocalInclusive = Start.AddHours(6);
        var failed = await source.NextAsync();
        failed.Fail(new IOException("Synthetic metadata read failure."));
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));

        // A failed read is not 'still loading': it falls back to the unchecked gray.
        AssertTrack(vm, Start.AddHours(6), Start.AddDays(2), CoverageTimelineState.Unknown, "#D2CDD3");
        Assert.Contains("10-20 06:00", vm.CoverageTimelineSummary);
        Assert.Contains("暂未读取成功", vm.CoverageTimelineSummary);
        Assert.DoesNotContain("Synthetic", vm.CoverageTimelineSummary);
    }

    [Fact]
    public async Task OrdinaryRangeEditsUseOneTrailingReadAndNeverAnEmptyTrack()
    {
        using var vm = Create();
        vm.Groups[0].IsSelected = true;
        var source = new ControlledSource();
        vm.ConfigureCoverageTimeline(source);
        for (var index = 1; index <= 30; index++)
        {
            vm.TimeRange.StartLocalInclusive = Start.AddMinutes(index);
            AssertLoadingTrack(vm, Start.AddMinutes(index), Start.AddDays(2));
        }
        var request = await source.NextAsync();
        Assert.Equal(Start.AddMinutes(30), request.Scope.StartUtcInclusive);
        request.Complete(Snapshot(request.Scope, request.Buckets, CoverageTimelineState.Archived));
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(1, source.Calls);
    }

    [Fact]
    public async Task InvalidRangeClearsTheTrackWithoutReadingMetadata()
    {
        using var vm = Create();
        vm.Groups[0].IsSelected = true;
        var source = new Source();
        vm.ConfigureCoverageTimeline(source);
        vm.TimeRange.EndLocalText = "invalid synthetic time";
        Assert.Empty(vm.CoverageTimelineSegments);
        await vm.CoverageTimelineRefreshTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.Equal(0, source.Calls);
        Assert.Contains("有效时间范围", vm.CoverageTimelineSummary);
    }

    private static void AssertLoadingTrack(MainWindowViewModel vm, DateTimeOffset start, DateTimeOffset end) =>
        AssertTrack(vm, start, end, CoverageTimelineState.Loading, CoverageTimelineSegment.LoadingColor);

    private static void AssertTrack(MainWindowViewModel vm, DateTimeOffset start, DateTimeOffset end, CoverageTimelineState state, string color)
    {
        Assert.Equal(CoverageTimelinePlanner.DisplayBucketCount, vm.CoverageTimelineSegments.Count);
        Assert.Equal(start, vm.CoverageTimelineSegments[0].StartUtc);
        Assert.Equal(end, vm.CoverageTimelineSegments[^1].EndUtc);
        Assert.All(vm.CoverageTimelineSegments, segment =>
        {
            Assert.Equal(state, segment.State);
            Assert.Equal(color, segment.Color);
            Assert.All(segment.Conversations, conversation =>
            {
                Assert.Equal(state, conversation.State);
                Assert.Equal(0, conversation.ArchivedMessages);
            });
        });
    }

    private static CoverageTimelineSnapshot Snapshot(QueryScope scope, int buckets, CoverageTimelineState state)
    {
        var conversations = scope.GroupIds.Select(key => new ArchiveTimelineConversation(key, "合成群")).ToArray();
        var counts = state == CoverageTimelineState.Archived
            ? conversations.SelectMany(conversation => Enumerable.Range(0, buckets)
                .Select(index => new ArchiveTimelineBucket(conversation.ScopeKey, index, 1, 0))).ToArray() : [];
        var receipts = state == CoverageTimelineState.RequestFinished
            ? conversations.Select(conversation => new ArchiveTimelineReceipt(conversation.ScopeKey,
                scope.StartUtcInclusive, scope.EndUtcExclusive, ArchiveTimelineReceiptState.Finished,
                ArchiveTimelineReason.None, Start.AddDays(3))).ToArray() : [];
        return new(new ArchiveCoverageTimeline("12345", scope.StartUtcInclusive, scope.EndUtcExclusive,
            buckets, conversations, counts, receipts), []);
    }
    private static MainWindowViewModel Create() => new(new LocalMessageQueryService(new Store()),
        [new GroupOptionViewModel("10001", "合成群")], new TimeRangeViewModel(Start, Start.AddDays(2), TimeZoneInfo.Utc));
    private sealed class Store : IMessageQueryStore { public IReadOnlyList<CanonicalMessage> SnapshotMessages() => []; }
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Start.AddDays(10); }
    private sealed class QuestionSession : ILiveDesktopSession, IQuestionArchiveReadinessSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged { add { } remove { } }
        public TaskCompletionSource<ArchiveRangeReadiness> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<DesktopGroup>>([]);
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> conversations, DateTimeOffset start,
            DateTimeOffset end, CancellationToken token) => Task.CompletedTask;
        public void StopCollection() { }
        public Task<ArchiveRangeReadiness> EnsureArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> conversations,
            DateTimeOffset start, DateTimeOffset end, CancellationToken token) => Task.FromResult(ArchiveRangeReadiness.Ready);
        public Task<ArchiveRangeReadiness> EnsureQuestionArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> conversations,
            DateTimeOffset start, DateTimeOffset end, CancellationToken token, bool retryFromCheckpoint = false) => Result.Task;
    }
    private sealed class Source : ICoverageTimelineSource
    {
        public event Action? CoverageTimelineChanged;
        public int Calls { get; private set; }
        public void Emit() => CoverageTimelineChanged?.Invoke();
        public Task<CoverageTimelineSnapshot> ReadCoverageTimelineAsync(QueryScope scope, int buckets, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(new CoverageTimelineSnapshot(new ArchiveCoverageTimeline("12345", scope.StartUtcInclusive,
                scope.EndUtcExclusive, buckets, scope.GroupIds.Select(key => new ArchiveTimelineConversation(key, "合成群")).ToArray(), [], []), []));
        }
    }
    private sealed class ControlledSource : ICoverageTimelineSource
    {
        private readonly Channel<PendingRead> _requests = Channel.CreateUnbounded<PendingRead>();
        private int _calls;
        public event Action? CoverageTimelineChanged;
        public int Calls => Volatile.Read(ref _calls);
        public void Emit() => CoverageTimelineChanged?.Invoke();
        public async Task<PendingRead> NextAsync() => await _requests.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));
        public Task<CoverageTimelineSnapshot> ReadCoverageTimelineAsync(QueryScope scope, int buckets, CancellationToken token)
        {
            Interlocked.Increment(ref _calls);
            var pending = new PendingRead(scope, buckets, token);
            Assert.True(_requests.Writer.TryWrite(pending));
            return pending.Completion.Task;
        }
    }
    private sealed class PendingRead(QueryScope scope, int buckets, CancellationToken token)
    {
        public QueryScope Scope { get; } = scope;
        public int Buckets { get; } = buckets;
        public CancellationToken Cancellation { get; } = token;
        public TaskCompletionSource<CoverageTimelineSnapshot> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Complete(CoverageTimelineSnapshot snapshot) => Assert.True(Completion.TrySetResult(snapshot));
        public void Fail(Exception exception) => Assert.True(Completion.TrySetException(exception));
    }
}
