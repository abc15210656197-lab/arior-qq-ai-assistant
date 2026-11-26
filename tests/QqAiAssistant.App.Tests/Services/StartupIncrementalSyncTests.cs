using QqAiAssistant.App.Services;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Tests.Services;

public sealed class StartupIncrementalSyncTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-23T04:00:00Z");

    [Fact]
    public void BaselineUsesPreListenerArchiveTimeWithOverlapNotLaterRealtimeActivity()
    {
        var original = Group("12345", "10001", Now.AddDays(-3));
        var ledger = StartupIncrementalSyncLedger.Capture("12345", [original], Now);
        ledger.CaptureEnd(Now.AddSeconds(8));
        var window = Assert.Single(ledger.Snapshot());
        Assert.Equal(Now.AddDays(-3).AddSeconds(-1), window.StartUtc);
        Assert.Equal(Now.AddSeconds(8), window.EndUtc);
        Assert.False(window.IsLimitedNewConversation);
    }

    [Fact]
    public void NewAndPrivateCurrentConversationsAreIncludedButArchivedFormerGroupsAreNot()
    {
        var group = Group("12345", "10001", null);
        var friend = Group("12345", "20001", Now.AddHours(-4), ConversationKind.Private);
        var former = Group("12345", "10002", Now.AddDays(-4), current: false);
        var ledger = StartupIncrementalSyncLedger.Capture("12345", [group, friend, former], Now);
        ledger.CaptureEnd(Now.AddSeconds(1));
        Assert.Equal(2, ledger.Count);
        Assert.Equal(Now.AddHours(-24), ledger.Snapshot().Single(item => item.ScopeKey == group.GroupId).StartUtc);
        Assert.True(ledger.Snapshot().Single(item => item.ScopeKey == group.GroupId).IsLimitedNewConversation);
        Assert.Contains(ledger.Snapshot(), item => item.ScopeKey == friend.GroupId);
        Assert.DoesNotContain(ledger.Snapshot(), item => item.ScopeKey == former.GroupId);
    }

    [Fact]
    public void QuietEmptyPrivateChatsAreLeftOutButActiveOrArchivedOnesAndEmptyGroupsStay()
    {
        var neverChatted = Group("12345", "20001", null, ConversationKind.Private);
        var longQuiet = Group("12345", "20002", null, ConversationKind.Private, activity: Now.AddHours(-25));
        var recentlyActive = Group("12345", "20003", null, ConversationKind.Private, activity: Now.AddHours(-23));
        var archived = Group("12345", "20004", Now.AddDays(-3), ConversationKind.Private);
        var emptyGroup = Group("12345", "10001", null);
        var ledger = StartupIncrementalSyncLedger.Capture("12345",
            [neverChatted, longQuiet, recentlyActive, archived, emptyGroup], Now);
        ledger.CaptureEnd(Now.AddSeconds(1));

        Assert.Equal(new[] { recentlyActive.GroupId, archived.GroupId, emptyGroup.GroupId },
            ledger.Snapshot().Select(item => item.ScopeKey));
        Assert.True(ledger.Snapshot().Single(item => item.ScopeKey == recentlyActive.GroupId).IsLimitedNewConversation);

        // Without this connection's recent-contact list, activity is unknown: skip nothing.
        var unknown = StartupIncrementalSyncLedger.Capture("12345",
            [neverChatted, longQuiet, recentlyActive, archived, emptyGroup], Now, recentActivityKnown: false);
        unknown.CaptureEnd(Now.AddSeconds(1));
        Assert.Equal(5, unknown.Count);

        // SnowLuma: QQ refuses the newest page of every empty private chat; requesting them only adds load.
        var snowLuma = StartupIncrementalSyncLedger.Capture("12345",
            [neverChatted, longQuiet, recentlyActive, archived, emptyGroup], Now, recentActivityKnown: false,
            emptyPrivateChatsNeverPage: true);
        snowLuma.CaptureEnd(Now.AddSeconds(1));
        Assert.Equal(new[] { archived.GroupId, emptyGroup.GroupId }, snowLuma.Snapshot().Select(item => item.ScopeKey));
    }

    [Fact]
    public void RetryRetainsEarliestBaselineAndTheExactEndDespiteNewlyArchivedMessages()
    {
        var first = StartupIncrementalSyncLedger.Capture("12345", [Group("12345", "10001", Now.AddDays(-2))], Now);
        first.CaptureEnd(Now.AddSeconds(1));
        var oldWindow = Assert.Single(first.Snapshot());
        var retry = StartupIncrementalSyncLedger.Capture("12345",
            [Group("12345", "10001", Now.AddMinutes(10))], Now.AddMinutes(10), first);
        retry.CaptureEnd(Now.AddMinutes(11));
        Assert.Same(first, retry);
        Assert.Equal(oldWindow, Assert.Single(retry.Snapshot()));
    }

    [Fact]
    public void RetryDoesNotReuseAnotherAccountOrCarryOldCompletedStartupIntoANewConnection()
    {
        var first = StartupIncrementalSyncLedger.Capture("12345", [Group("12345", "10001", Now.AddDays(-2))], Now);
        first.CaptureEnd(Now);
        var other = StartupIncrementalSyncLedger.Capture("54321", [Group("54321", "10001", Now.AddHours(-1))], Now, first);
        Assert.NotSame(first, other);
        first.MarkCompleted("10001", []);
        var next = StartupIncrementalSyncLedger.Capture("12345", [Group("12345", "10001", Now.AddMinutes(1))], Now.AddMinutes(1), first);
        Assert.NotSame(first, next);
    }

    [Fact]
    public async Task ACompletedStartTaskOrPlainConnectedStatusDoesNotProveWebsocketReadiness()
    {
        var coordinator = Coordinator();
        coordinator.ObserveStatus(new(true, "untrusted text", "source task returned"));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.WaitForReceptionReadyAsync(cancellation.Token));
        coordinator.Cancel();
    }

    [Fact]
    public async Task OnlyReceivingHealthCompletesReadinessAndCapturesTheCutoffOnce()
    {
        var ledger = Ledger();
        var clock = Now;
        var coordinator = Coordinator(ledger, utcNow: () => clock);
        coordinator.ObserveStatus(Status(ReceptionHealthState.Starting));
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));
        Assert.True((await coordinator.WaitForReceptionReadyAsync(default)).IsReady);
        clock = Now.AddMinutes(10);
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));
        Assert.Equal(Now, Assert.Single(ledger.Snapshot()).EndUtc);
        coordinator.Cancel();
    }

    [Fact]
    public void ExpandingAnAlreadyCompletedWindowDuringRetryReopensThatConversation()
    {
        var groups = new[] { Group("12345", "10001", Now.AddHours(-1)), Group("12345", "10002", Now.AddHours(-1)) };
        var ledger = StartupIncrementalSyncLedger.Capture("12345", groups, Now);
        ledger.CaptureEnd(Now);
        ledger.MarkCompleted("10001", []);
        var retry = StartupIncrementalSyncLedger.Capture("12345", groups, Now.AddMinutes(10), ledger,
            new Dictionary<string, DateTimeOffset> { ["10001"] = Now.AddDays(-2) });
        Assert.Same(ledger, retry);
        Assert.False(ledger.IsFinished);
        var reopened = ledger.Snapshot().Single(item => item.ScopeKey == "10001");
        Assert.False(reopened.Completed);
        Assert.Equal(Now.AddDays(-2), reopened.StartUtc);
        Assert.Equal(Now, reopened.EndUtc);
    }

    [Fact]
    public void KnownEarlierGapsAreNotHiddenByANewRealtimeLastMessage()
    {
        var ledger = StartupIncrementalSyncLedger.Capture("12345", [Group("12345", "10001", Now)], Now,
            earliestRequested: new Dictionary<string, DateTimeOffset> { ["10001"] = Now.AddDays(-10) });
        ledger.CaptureEnd(Now.AddSeconds(1));
        Assert.Equal(Now.AddDays(-10), Assert.Single(ledger.Snapshot()).StartUtc);
        Assert.False(Assert.Single(ledger.Snapshot()).IsLimitedNewConversation);
    }

    [Fact]
    public async Task RealPageProgressRenewsInactivityBudgetBeyondTheOriginalDeadline()
    {
        StartupIncrementalSyncCoordinator? coordinator = null;
        coordinator = Coordinator(duration: TimeSpan.FromSeconds(1), refresh: async (_, token) =>
        {
            for (var page = 1; page <= 4; page++)
            {
                await Task.Delay(350, token);
                coordinator!.ObserveStatus(new(true, "", "", new(DesktopHistoryPhase.Reading, page, page * 50)));
            }
            return ArchiveRangeReadiness.Ready;
        });
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));
        var result = await coordinator.SyncAsync(null, default);
        Assert.True(result.RequestsFinished);
        Assert.False(result.TimedOut);
        Assert.Equal(4, result.Pages);
        coordinator.Cancel();
    }

    [Fact]
    public async Task WaitTimeoutIsBoundedAndNeverCallsHistory()
    {
        var calls = 0;
        var coordinator = Coordinator(refresh: (_, _) => { calls++; return Task.FromResult(ArchiveRangeReadiness.Ready); },
            duration: TimeSpan.FromMilliseconds(50));
        var ready = await coordinator.WaitForReceptionReadyAsync(default);
        Assert.False(ready.IsReady);
        Assert.True(ready.TimedOut);
        var result = await coordinator.SyncAsync(null, default);
        Assert.False(result.RequestsFinished);
        Assert.True(result.TimedOut);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task AllCurrentConversationsAreSyncedWithCountsAndConflictWarningsWithoutChangingBounds()
    {
        var ledger = StartupIncrementalSyncLedger.Capture("12345",
            [Group("12345", "10001", Now.AddHours(-2)), Group("12345", "20001", null, ConversationKind.Private, activity: Now.AddHours(-1))], Now);
        var calls = new List<StartupConversationWindow>();
        StartupIncrementalSyncCoordinator? coordinator = null;
        coordinator = Coordinator(ledger, refresh: (window, _) =>
        {
            calls.Add(window);
            coordinator!.ObserveStatus(new(true, "", "", new(DesktopHistoryPhase.Completed, 2, 20)));
            return Task.FromResult(new ArchiveRangeReadiness(true, [])
                { Warnings = [new(window.ScopeKey, HistoryFailureCode.MessageIdentityConflict)] });
        });
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));
        var progress = new List<StartupIncrementalSyncProgress>();
        var result = await coordinator.SyncAsync(new InlineProgress(progress.Add), default);
        Assert.True(result.RequestsFinished);
        Assert.Equal(2, calls.Count);
        Assert.Equal(2, result.CompletedConversations);
        Assert.Equal(40, result.ProcessedMessages);
        Assert.Equal(4, result.Pages);
        Assert.Equal(1, result.LimitedNewConversations);
        Assert.Equal(2, result.Warnings.Count);
        Assert.All(calls, window => Assert.Equal(Now, window.EndUtc));
        Assert.Contains("不代表 QQ 历史完整", result.DisplayText, StringComparison.Ordinal);
        Assert.Contains("更早历史未补查", result.DisplayText, StringComparison.Ordinal);
        Assert.All(progress, item => Assert.DoesNotContain("10001", item.DisplayText, StringComparison.Ordinal));
        coordinator.Cancel();
    }

    [Fact]
    public async Task SourceBudgetCancelsAndDrainsTheHistoryCallBeforeReturningTimeout()
    {
        var active = 0;
        var coordinator = Coordinator(refresh: async (_, token) =>
        {
            Interlocked.Increment(ref active);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); return ArchiveRangeReadiness.Ready; }
            finally { Interlocked.Decrement(ref active); }
        }, duration: TimeSpan.FromMilliseconds(80));
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));
        var result = await coordinator.SyncAsync(null, default);
        Assert.False(result.RequestsFinished);
        Assert.True(result.TimedOut);
        Assert.Equal(0, active);
    }

    [Fact]
    public async Task ExternalCancellationCannotBeConvertedToASuccessOrTimeoutResult()
    {
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = Coordinator(refresh: async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return ArchiveRangeReadiness.Ready;
        });
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));
        var pending = coordinator.SyncAsync(null, cancellation.Token);
        await started.Task;
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        coordinator.Cancel();
    }

    [Fact]
    public async Task DisconnectDuringBackfillCancelsTheCallAndPreservesThePendingRetryWindow()
    {
        var ledger = Ledger();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = Coordinator(ledger, refresh: async (_, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return ArchiveRangeReadiness.Ready;
        });
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));
        var original = Assert.Single(ledger.Snapshot());
        var pending = coordinator.SyncAsync(null, default);
        await started.Task;
        coordinator.ObserveStatus(Status(ReceptionHealthState.Reconnecting));
        var result = await pending;
        Assert.False(result.RequestsFinished);
        Assert.False(result.TimedOut);
        Assert.Equal(HistoryFailureCode.SourceUnavailable, Assert.Single(result.Issues).ErrorCode);
        Assert.Equal(original, Assert.Single(ledger.Snapshot()));
        coordinator.Cancel();
    }

    [Fact]
    public async Task StorageFailureStopsFurtherAutomaticWritesAndMarksEveryUnfinishedConversation()
    {
        var ledger = StartupIncrementalSyncLedger.Capture("12345",
            [Group("12345", "10001", Now.AddHours(-2)), Group("12345", "10002", Now.AddHours(-1))], Now);
        var calls = 0;
        var coordinator = Coordinator(ledger, refresh: (window, _) =>
        {
            calls++;
            return Task.FromResult(new ArchiveRangeReadiness(false, [new(window.ScopeKey, HistoryFailureCode.StorageWriteDenied)]));
        });
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));
        var result = await coordinator.SyncAsync(null, default);
        Assert.False(result.RequestsFinished);
        Assert.Equal(1, calls);
        Assert.Equal(2, result.Issues.Count);
        Assert.All(result.Issues, issue => Assert.Equal(HistoryFailureCode.StorageWriteDenied, issue.ErrorCode));
        coordinator.Cancel();
    }

    [Fact]
    public async Task RetrySkipsAlreadyCompletedConversationsButKeepsTheUnfinishedExactCheckpoint()
    {
        var ledger = StartupIncrementalSyncLedger.Capture("12345",
            [Group("12345", "10001", Now.AddHours(-2)), Group("12345", "10002", Now.AddHours(-1))], Now);
        ledger.CaptureEnd(Now);
        ledger.MarkCompleted("10001", []);
        var retryLedger = StartupIncrementalSyncLedger.Capture("12345",
            [Group("12345", "10001", Now.AddHours(1)), Group("12345", "10002", Now.AddHours(1))], Now.AddHours(1), ledger);
        var calls = new List<StartupConversationWindow>();
        var coordinator = Coordinator(retryLedger, refresh: (window, _) => { calls.Add(window); return Task.FromResult(ArchiveRangeReadiness.Ready); });
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));
        var result = await coordinator.SyncAsync(null, default);
        Assert.True(result.RequestsFinished);
        var request = Assert.Single(calls);
        Assert.Equal("10002", request.ScopeKey);
        Assert.Equal(Now.AddHours(-1).AddSeconds(-1), request.StartUtc);
        Assert.Equal(Now, request.EndUtc);
        coordinator.Cancel();
    }

    [Fact]
    public async Task SupersededGenerationNeverStartsSourceReads()
    {
        var calls = 0;
        var coordinator = new StartupIncrementalSyncCoordinator(Ledger(), () => false,
            (_, _) => { calls++; return Task.FromResult(ArchiveRangeReadiness.Ready); }, () => Now);
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));
        Assert.False((await coordinator.WaitForReceptionReadyAsync(default)).IsReady);
        Assert.False((await coordinator.SyncAsync(null, default)).RequestsFinished);
        Assert.Equal(0, calls);
        coordinator.Cancel();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LastProgressCallbackDisconnectCannotReturnAStaleSuccess(bool completedPhase)
    {
        var coordinator = Coordinator();
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));
        var result = await coordinator.SyncAsync(new InlineProgress(value =>
        {
            if (value.CompletedConversations == value.TotalConversations &&
                value.Phase == (completedPhase ? StartupIncrementalSyncPhase.Completed : StartupIncrementalSyncPhase.CheckingMessages))
                coordinator.ObserveStatus(Status(ReceptionHealthState.Reconnecting));
        }), default);
        Assert.False(result.RequestsFinished);
        coordinator.Cancel();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LastProgressCallbackCancellationCannotReturnAStaleSuccess(bool completedPhase)
    {
        using var cancellation = new CancellationTokenSource();
        var coordinator = Coordinator();
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.SyncAsync(new InlineProgress(value =>
        {
            if (value.CompletedConversations == value.TotalConversations &&
                value.Phase == (completedPhase ? StartupIncrementalSyncPhase.Completed : StartupIncrementalSyncPhase.CheckingMessages))
                cancellation.Cancel();
        }), cancellation.Token));
        coordinator.Cancel();
    }

    [Fact]
    public async Task EachHistoryBatchUpdatesProgressBeforeTheConversationFinishes()
    {
        StartupIncrementalSyncCoordinator? coordinator = null;
        var updates = new List<StartupIncrementalSyncProgress>();
        coordinator = Coordinator(refresh: (_, _) =>
        {
            coordinator!.ObserveStatus(new(true, "", "", new(DesktopHistoryPhase.Reading, 1, 50)));
            Assert.Contains(updates, item => item.ProcessedMessages == 50 && item.CompletedConversations == 0);
            Assert.Contains(updates, item => item.ProcessedMessages == 50 && item.ActiveConversationOrdinal == 1 &&
                item.DisplayText.Contains("正在核对第 1 个", StringComparison.Ordinal) &&
                item.DisplayText.Contains("含重复", StringComparison.Ordinal));
            coordinator.ObserveStatus(new(true, "", "", new(DesktopHistoryPhase.Completed, 2, 73)));
            return Task.FromResult(ArchiveRangeReadiness.Ready);
        });
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));
        var result = await coordinator.SyncAsync(new InlineProgress(updates.Add), default);
        Assert.True(result.RequestsFinished);
        Assert.Equal(73, result.ProcessedMessages);
        Assert.Equal(2, result.Pages);
        var count = updates.Count;
        coordinator.ObserveStatus(new(true, "", "", new(DesktopHistoryPhase.Reading, 3, 123)));
        Assert.Equal(count, updates.Count); // No stale page updates after the operation ends.
        coordinator.Cancel();
    }

    [Fact]
    public async Task LaterGapInTheSameWindowKeepsEarlierCountsAndShowsPagesRead()
    {
        StartupIncrementalSyncCoordinator? coordinator = null;
        var updates = new List<StartupIncrementalSyncProgress>();
        coordinator = Coordinator(refresh: (_, _) =>
        {
            // A new tail first, then an old gap located through pages outside the window.
            coordinator!.ObserveStatus(new(true, "", "", new(DesktopHistoryPhase.Starting)));
            coordinator.ObserveStatus(new(true, "", "", new(DesktopHistoryPhase.Reading, 1, 49)));
            coordinator.ObserveStatus(new(true, "", "", new(DesktopHistoryPhase.Completed, 1, 49)));
            coordinator.ObserveStatus(new(true, "", "", new(DesktopHistoryPhase.Starting)));
            coordinator.ObserveStatus(new(true, "", "", new(DesktopHistoryPhase.Reading, 123, 0)));
            Assert.Contains(updates, item => item.ProcessedMessages == 49 && item.Pages == 124 &&
                item.DisplayText.Contains("已翻 124 页", StringComparison.Ordinal));
            coordinator.ObserveStatus(new(true, "", "", new(DesktopHistoryPhase.Completed, 130, 21)));
            return Task.FromResult(ArchiveRangeReadiness.Ready);
        });
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));

        var result = await coordinator.SyncAsync(new InlineProgress(updates.Add), default);

        Assert.Equal(70, result.ProcessedMessages);
        Assert.Equal(131, result.Pages);
        var processed = updates.Select(item => item.ProcessedMessages).ToArray();
        Assert.Equal(processed.Order(), processed); // Never drops back to zero mid-window.
        coordinator.Cancel();
    }

    [Fact]
    public async Task FailedFirstConversationDoesNotHideWhichConversationIsNowBeingRead()
    {
        var ledger = StartupIncrementalSyncLedger.Capture("12345",
            [Group("12345", "10001", Now.AddHours(-1)), Group("12345", "10002", Now.AddHours(-1))], Now);
        StartupIncrementalSyncCoordinator? coordinator = null;
        var updates = new List<StartupIncrementalSyncProgress>();
        var called = 0;
        coordinator = Coordinator(ledger, refresh: (window, _) =>
        {
            called++;
            coordinator!.ObserveStatus(new(true, "", "", new(DesktopHistoryPhase.Reading, 1, 50)));
            Assert.Contains(updates, item => item.ActiveConversationOrdinal == called &&
                item.CompletedConversations == 0 && item.ProcessedMessages == called * 50);
            return Task.FromResult(called == 1
                ? new ArchiveRangeReadiness(false, [new(window.ScopeKey, HistoryFailureCode.CursorRepeated)])
                : ArchiveRangeReadiness.Ready);
        });
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));
        var result = await coordinator.SyncAsync(new InlineProgress(updates.Add), default);
        Assert.Equal(2, called);
        Assert.Equal(1, result.CompletedConversations);
        Assert.False(result.RequestsFinished);
        Assert.Equal(100, result.ProcessedMessages);
        Assert.Contains(updates, item => item.ActiveConversationOrdinal == 2 &&
            item.DisplayText.Contains("正在核对第 2 个", StringComparison.Ordinal));
        Assert.Equal(0, updates[^1].ActiveConversationOrdinal);
        coordinator.Cancel();
    }

    [Fact]
    public async Task SourceRejectionOfAConversationWithoutArchivedMessagesNeitherHoldsStartupNorCountsAsCompleted()
    {
        var group = Group("12345", "10001", Now.AddHours(-2));
        var friend = Group("12345", "20001", null, ConversationKind.Private, activity: Now.AddHours(-1));
        var ledger = StartupIncrementalSyncLedger.Capture("12345", [group, friend], Now);
        var coordinator = Coordinator(ledger, refresh: (window, _) => Task.FromResult(window.ScopeKey == friend.GroupId
            ? new ArchiveRangeReadiness(false, [new(window.ScopeKey, HistoryFailureCode.SourceApiRejected)]) { HasNoArchivedMessages = true }
            : ArchiveRangeReadiness.Ready));
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));

        var result = await coordinator.SyncAsync(null, default);

        Assert.True(result.RequestsFinished);
        Assert.Equal(1, result.CompletedConversations);
        Assert.Empty(result.Issues);
        var rejected = Assert.Single(result.RejectedEmptyConversations);
        Assert.Equal(friend.GroupId, rejected.ScopeKey);
        Assert.Equal(HistoryFailureCode.SourceApiRejected, rejected.ErrorCode);
        Assert.False(ledger.Snapshot().Single(item => item.ScopeKey == friend.GroupId).Completed);
        Assert.Contains("1/2", result.DisplayText, StringComparison.Ordinal);
        Assert.Contains("保持未核对", result.DisplayText, StringComparison.Ordinal);
        coordinator.Cancel();
    }

    [Fact]
    public async Task ConversationWithoutAKernelPagingAnchorNeitherHoldsStartupNorCountsAsCompleted()
    {
        // SnowLuma: an archived group it has not yet seen live has no paging anchor.
        var quiet = Group("12345", "10001", Now.AddHours(-2));
        var busy = Group("12345", "10002", Now.AddHours(-1));
        var ledger = StartupIncrementalSyncLedger.Capture("12345", [quiet, busy], Now);
        var coordinator = Coordinator(ledger, refresh: (window, _) => Task.FromResult(window.ScopeKey == quiet.GroupId
            ? new ArchiveRangeReadiness(false, [new(window.ScopeKey, HistoryFailureCode.SourceNoHistoryAnchor)])
            : ArchiveRangeReadiness.Ready));
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));

        var result = await coordinator.SyncAsync(null, default);

        Assert.True(result.RequestsFinished);
        Assert.Equal(1, result.CompletedConversations);
        Assert.Empty(result.Issues);
        Assert.Equal(quiet.GroupId, Assert.Single(result.AnchorUnavailableConversations).ScopeKey);
        Assert.False(ledger.Snapshot().Single(item => item.ScopeKey == quiet.GroupId).Completed);
        Assert.Contains("尚无翻页起点", result.DisplayText, StringComparison.Ordinal);
        coordinator.Cancel();
    }

    [Fact]
    public async Task RequestBudgetDeferralNeitherHoldsStartupNorCountsAsCompleted()
    {
        var deferredGroup = Group("12345", "10001", Now.AddHours(-2));
        var busy = Group("12345", "10002", Now.AddHours(-1));
        var ledger = StartupIncrementalSyncLedger.Capture("12345", [deferredGroup, busy], Now);
        var coordinator = Coordinator(ledger, refresh: (window, _) => Task.FromResult(window.ScopeKey == deferredGroup.GroupId
            ? new ArchiveRangeReadiness(false, [new(window.ScopeKey, HistoryFailureCode.RateLimitDeferred)])
            : ArchiveRangeReadiness.Ready));
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));

        var result = await coordinator.SyncAsync(null, default);

        Assert.True(result.RequestsFinished);
        Assert.Empty(result.Issues);
        Assert.Equal(deferredGroup.GroupId, Assert.Single(result.DeferredConversations).ScopeKey);
        Assert.False(ledger.Snapshot().Single(item => item.ScopeKey == deferredGroup.GroupId).Completed);
        Assert.Contains("减少对 QQ 的请求", result.DisplayText, StringComparison.Ordinal);
        coordinator.Cancel();
    }

    [Fact]
    public async Task DeferralMixedWithAMissingAnchorDoesNotHoldStartup()
    {
        var group = Group("12345", "10001", Now.AddHours(-2));
        var ledger = StartupIncrementalSyncLedger.Capture("12345", [group], Now);
        var coordinator = Coordinator(ledger, refresh: (window, _) => Task.FromResult(new ArchiveRangeReadiness(false,
            [new(window.ScopeKey, HistoryFailureCode.SourceNoHistoryAnchor), new(window.ScopeKey, HistoryFailureCode.RateLimitDeferred)])));
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));

        var result = await coordinator.SyncAsync(null, default);

        Assert.True(result.RequestsFinished);
        Assert.Equal(group.GroupId, Assert.Single(result.DeferredConversations).ScopeKey);
        coordinator.Cancel();
    }

    [Fact]
    public async Task MissingAnchorMixedWithAnotherFailureStillHoldsStartup()
    {
        var group = Group("12345", "10001", Now.AddHours(-2));
        var ledger = StartupIncrementalSyncLedger.Capture("12345", [group], Now);
        var coordinator = Coordinator(ledger, refresh: (window, _) => Task.FromResult(new ArchiveRangeReadiness(false,
            [new(window.ScopeKey, HistoryFailureCode.SourceNoHistoryAnchor), new(window.ScopeKey, HistoryFailureCode.SourceTimeout)])));
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));

        var result = await coordinator.SyncAsync(null, default);

        Assert.False(result.RequestsFinished);
        Assert.Empty(result.AnchorUnavailableConversations);
        coordinator.Cancel();
    }

    [Theory]
    // A newest page stored before a later refusal leaves archived messages.
    [InlineData(false, HistoryFailureCode.SourceApiRejected, HistoryFailureCode.None)]
    [InlineData(true, HistoryFailureCode.CursorRepeated, HistoryFailureCode.None)]
    [InlineData(true, HistoryFailureCode.SourceApiRejected, HistoryFailureCode.SourceTimeout)]
    public async Task StoredPagesOtherCodesAndMixedFailuresStillHoldStartup(bool emptyAfterRequest,
        HistoryFailureCode first, HistoryFailureCode second)
    {
        // Empty before startup: only the state after this request decides.
        var friend = Group("12345", "20001", null, ConversationKind.Private, activity: Now.AddHours(-1));
        var ledger = StartupIncrementalSyncLedger.Capture("12345", [friend], Now);
        var codes = new[] { first, second }.Where(code => code != HistoryFailureCode.None);
        var coordinator = Coordinator(ledger, refresh: (window, _) => Task.FromResult(new ArchiveRangeReadiness(false,
            codes.Select(code => new ArchiveSyncIssue(window.ScopeKey, code)).ToArray()) { HasNoArchivedMessages = emptyAfterRequest }));
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));

        var result = await coordinator.SyncAsync(null, default);

        Assert.False(result.RequestsFinished);
        Assert.Empty(result.RejectedEmptyConversations);
        Assert.Equal(first, Assert.Single(result.Issues).ErrorCode);
        coordinator.Cancel();
    }

    [Fact]
    public async Task SingleTimeoutRetriesOnceAndSucceeds()
    {
        var group = Group("12345", "10001", Now.AddHours(-2));
        var ledger = StartupIncrementalSyncLedger.Capture("12345", [group], Now);
        var attempts = 0;
        var coordinator = Coordinator(ledger, refresh: (window, _) => Task.FromResult(++attempts == 1
            ? new ArchiveRangeReadiness(false, [new(window.ScopeKey, HistoryFailureCode.SourceTimeout)])
            : ArchiveRangeReadiness.Ready));
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));

        var result = await coordinator.SyncAsync(null, default);

        Assert.Equal(2, attempts);
        Assert.True(result.RequestsFinished);
        Assert.Empty(result.TimedOutConversations);
        Assert.Empty(result.Issues);
        coordinator.Cancel();
    }

    [Fact]
    public async Task RepeatedSingleTimeoutSkipsConversationWithoutHoldingStartup()
    {
        var group = Group("12345", "10001", Now.AddHours(-2));
        var ledger = StartupIncrementalSyncLedger.Capture("12345", [group], Now);
        var attempts = 0;
        var coordinator = Coordinator(ledger, refresh: (window, _) =>
        {
            attempts++;
            return Task.FromResult(new ArchiveRangeReadiness(false, [new(window.ScopeKey, HistoryFailureCode.SourceTimeout)]));
        });
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));

        var result = await coordinator.SyncAsync(null, default);

        Assert.Equal(2, attempts);
        Assert.True(result.RequestsFinished);
        Assert.Equal(group.GroupId, Assert.Single(result.TimedOutConversations).ScopeKey);
        Assert.Contains("重试一次后仍超时", result.DisplayText, StringComparison.Ordinal);
        coordinator.Cancel();
    }

    [Fact]
    public async Task IncompleteForwardCatchupRetriesAutomaticallyAndCompletes()
    {
        var group = Group("12345", "10001", Now.AddHours(-2));
        var ledger = StartupIncrementalSyncLedger.Capture("12345", [group], Now);
        var attempts = 0;
        var coordinator = Coordinator(ledger, refresh: (window, _) => Task.FromResult(++attempts < 3
            ? new ArchiveRangeReadiness(false, [new(window.ScopeKey, HistoryFailureCode.Incomplete)])
            : ArchiveRangeReadiness.Ready));
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));

        var result = await coordinator.SyncAsync(null, default);

        Assert.Equal(3, attempts);
        Assert.True(result.RequestsFinished);
        Assert.Equal(1, result.CompletedConversations);
        Assert.Empty(result.DeferredConversations);
        Assert.Empty(result.Issues);
        coordinator.Cancel();
    }

    [Fact]
    public async Task PersistentIncompleteAfterForwardRetriesDefersWithoutHoldingStartup()
    {
        var group = Group("12345", "10001", Now.AddHours(-2));
        var ledger = StartupIncrementalSyncLedger.Capture("12345", [group], Now);
        var attempts = 0;
        var coordinator = Coordinator(ledger, refresh: (window, _) =>
        {
            attempts++;
            return Task.FromResult(new ArchiveRangeReadiness(false, [new(window.ScopeKey, HistoryFailureCode.Incomplete)]));
        });
        coordinator.ObserveStatus(Status(ReceptionHealthState.Receiving));

        var result = await coordinator.SyncAsync(null, default);

        Assert.Equal(1 + StartupIncrementalSyncCoordinator.MaximumIncompleteForwardRetries, attempts);
        Assert.True(result.RequestsFinished);
        Assert.Empty(result.Issues);
        Assert.Equal(group.GroupId, Assert.Single(result.DeferredConversations).ScopeKey);
        Assert.False(ledger.Snapshot().Single(item => item.ScopeKey == group.GroupId).Completed);
        coordinator.Cancel();
    }

    private static StartupIncrementalSyncLedger Ledger() => StartupIncrementalSyncLedger.Capture("12345",
        [Group("12345", "10001", Now.AddHours(-1))], Now);
    private static StartupIncrementalSyncCoordinator Coordinator(StartupIncrementalSyncLedger? ledger = null,
        Func<StartupConversationWindow, CancellationToken, Task<ArchiveRangeReadiness>>? refresh = null,
        Func<DateTimeOffset>? utcNow = null, TimeSpan? duration = null) =>
        new(ledger ?? Ledger(), () => true, refresh ?? ((_, _) => Task.FromResult(ArchiveRangeReadiness.Ready)), utcNow ?? (() => Now), duration);
    private static DesktopSessionStatus Status(ReceptionHealthState state) => new(true, "", "", ReceptionHealth: new(state));
    private static DesktopGroup Group(string account, string peer, DateTimeOffset? last,
        ConversationKind kind = ConversationKind.Group, bool current = true, DateTimeOffset? activity = null)
    {
        var descriptor = new ConversationDescriptor(new ConversationRef(account, kind, peer), "合成会话",
            isCurrent: current, lastActivityUtc: activity);
        return new(descriptor.Identity.ScopeKey, "合成会话", descriptor, LastMessageUtc: last);
    }
    [Fact]
    public void PendingWindowsCoverOnlyTheRunningCheckAndDropEachConcludedConversation()
    {
        var first = Group("12345", "10001", Now.AddDays(-1));
        var second = Group("12345", "10002", Now.AddDays(-2));
        var ledger = StartupIncrementalSyncLedger.Capture("12345", [first, second], Now);
        Assert.Empty(ledger.PendingWindows(Now));

        ledger.BeginRun();
        // Before reception is confirmed the end is unknown, so a pending window runs to the present.
        Assert.Equal(2, ledger.PendingWindows(Now.AddSeconds(5)).Count);
        Assert.All(ledger.PendingWindows(Now.AddSeconds(5)), item => Assert.Equal(Now.AddSeconds(5), item.EndUtc));
        ledger.CaptureEnd(Now.AddSeconds(8));
        // A failure concludes a conversation without completing it.
        ledger.MarkConcluded(first.GroupId);
        var pending = Assert.Single(ledger.PendingWindows(Now.AddMinutes(1)));
        Assert.Equal(second.GroupId, pending.ScopeKey);
        Assert.Equal(Now.AddDays(-2).AddSeconds(-1), pending.StartUtc);
        Assert.Equal(Now.AddSeconds(8), pending.EndUtc);
        ledger.EndRun();
        Assert.Empty(ledger.PendingWindows(Now.AddMinutes(1)));

        // A retry shows the unfinished conversation as loading again; a completed one stays settled.
        ledger.MarkCompleted(second.GroupId, []);
        ledger.BeginRun();
        Assert.Equal(first.GroupId, Assert.Single(ledger.PendingWindows(Now.AddMinutes(1))).ScopeKey);
    }

    private sealed class InlineProgress(Action<StartupIncrementalSyncProgress> report) : IProgress<StartupIncrementalSyncProgress>
    { public void Report(StartupIncrementalSyncProgress value) => report(value); }
}
