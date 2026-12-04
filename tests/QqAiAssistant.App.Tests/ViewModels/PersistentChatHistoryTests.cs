using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Tests.Services;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

/// <summary>Synthetic in-memory history only: no credentials, archive originals, QQ, or model calls.</summary>
public sealed class PersistentChatHistoryTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 23, 0, 0, 0, TimeSpan.Zero);

    // The command clears its running flag after the read it awaited; a second open issued before that
    // is ignored by design. Under parallel test load the flag could still be set.
    private static async Task OpenHistoryAsync(MainWindowViewModel vm)
    {
        vm.OpenSelectedHistoryCommand.Execute(null);
        await vm.HistoryRefreshTask;
        var deadline = Environment.TickCount64 + 5000;
        while (vm.OpenSelectedHistoryCommand.IsRunning && Environment.TickCount64 < deadline) await Task.Delay(1);
        Assert.False(vm.OpenSelectedHistoryCommand.IsRunning);
    }

    private static MainWindowViewModel Create() => new(new LocalMessageQueryService(new InMemoryMessageCatalog()),
        [new GroupOptionViewModel("synthetic-group", "合成群")],
        new TimeRangeViewModel(Start.AddDays(-1), Start.AddDays(30), Start, Start.AddDays(1), TimeZoneInfo.Utc));
    private static ChatHistoryTurn Turn(int number = 0, ChatHistoryScope? scope = null) => new(Guid.NewGuid().ToString("N"),
        $"合成问题{number}", $"合成答案{number}", "合成出处", "合成归档说明", "synthetic-model", [],
        scope ?? ChatHistoryScope.Capture("10001", new QueryScope(["synthetic-group"], Start, Start.AddDays(1))),
        Start.AddSeconds(number), Start.AddSeconds(number + 1), TimeSpan.FromSeconds(1).Ticks,
        new AiTokenUsage(10, 5, 15), 1, 1, ChatHistoryTurnStatus.Completed);

    [Fact]
    public async Task ReopeningAcademicTurnRestoresCardOrderReferencesAndResolutionWithoutSending()
    {
        var store = new FakeStore();
        var session = store.Seed([Turn() with
        {
            Scope = null,
            IsAcademicChatContext = true,
            AcademicImport = ChatHistoryCodecTests.AcademicImport()
        }]);
        using (var vm = Create())
        {
            vm.ConfigureChatHistory(store);
            await vm.HistoryRefreshTask;
            vm.SelectedHistorySession = session;
            await OpenHistoryAsync(vm);
            var turn = Assert.Single(vm.ChatTurns);
            var proposals = Assert.IsType<System.Collections.ObjectModel.ObservableCollection<AcademicChatProposalViewModel>>(
                turn.AcademicProposals);
            Assert.Equal(["合成考试", "合成问卷"], proposals.Select(card => card.Title));
            Assert.Equal(["mentioned-item", "saved-item"], turn.ReferencedAcademicItems!.Select(chip => chip.ItemId));
            Assert.True(proposals[0].IsPending);
            Assert.Equal("✓ 已存入待确认", proposals[1].StatusText);
            Assert.False(proposals[1].DismissCommand.CanExecute(null));
            Assert.Equal(0, store.Writes);
            proposals[0].DismissCommand.Execute(null);
            await vm.ChatHistorySaveTask;
            Assert.Equal(ChatHistoryAcademicProposalStatus.Dismissed,
                Assert.Single(store.AllTurns).AcademicImport!.Proposals[0].Status);
        }

        using var reopened = Create();
        reopened.ConfigureChatHistory(store);
        await reopened.HistoryRefreshTask;
        reopened.SelectedHistorySession = session;
        await OpenHistoryAsync(reopened);
        var cards = Assert.Single(reopened.ChatTurns).AcademicProposals!;
        Assert.Equal("已放弃", cards[0].StatusText);
        Assert.All(cards, card => Assert.False(card.IsPending));
        Assert.Equal(1, store.Writes);
    }

    [Fact]
    public async Task StartupKeepsANewChatAndAnExplicitHistoryOpenRestoresPagesWithoutDeletingAnything()
    {
        var store = new FakeStore(); var session = store.Seed(Enumerable.Range(0, 55).Select(index => Turn(index)).ToArray());
        using var vm = Create(); vm.ConfigureChatHistory(store); await vm.HistoryRefreshTask;
        Assert.Empty(vm.ChatTurns); Assert.Null(vm.CurrentChatSessionId); Assert.False(vm.HasOlderChatTurns);
        Assert.Equal(0, store.Reads); Assert.Equal(session.SessionId, Assert.Single(vm.HistorySessions).SessionId);
        Assert.Empty(vm.GetConversationContext(new QueryScope(["synthetic-group"], Start, Start.AddDays(1))));
        vm.SelectedHistorySession = session; await OpenHistoryAsync(vm);
        Assert.Equal(session.SessionId, vm.CurrentChatSessionId); Assert.Equal(20, vm.ChatTurns.Count);
        Assert.Equal("合成问题35", vm.ChatTurns.First().Question); Assert.True(vm.HasOlderChatTurns);
        vm.LoadOlderChatTurnsCommand.Execute(null); await vm.HistoryRefreshTask;
        Assert.Equal(40, vm.ChatTurns.Count); Assert.Equal("合成问题15", vm.ChatTurns.First().Question);
        vm.LoadOlderChatTurnsCommand.Execute(null); await vm.HistoryRefreshTask;
        Assert.Equal(55, vm.ChatTurns.Count); Assert.False(vm.HasOlderChatTurns);
        Assert.Equal(55, store.TotalTurns); Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task NewChatClearsOnlyCurrentDisplayAndOpeningHistoryRestoresPreviousConversation()
    {
        var store = new FakeStore(); var session = store.Seed([Turn()]);
        using var vm = Create(); vm.ConfigureChatHistory(store); await vm.HistoryRefreshTask;
        vm.SelectedHistorySession = session; await OpenHistoryAsync(vm);
        Assert.Single(vm.ChatTurns);
        vm.NewChatCommand.Execute(null);
        Assert.Empty(vm.ChatTurns); Assert.Null(vm.CurrentChatSessionId); Assert.Equal(1, store.TotalTurns);
        vm.SelectedHistorySession = session; await OpenHistoryAsync(vm);
        Assert.Single(vm.ChatTurns); Assert.Equal(session.SessionId, vm.CurrentChatSessionId);
        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task PendingTurnRestoresAsInterruptedWithoutAnyAutomaticRequestOrWrite()
    {
        var store = new FakeStore();
        using (var first = Create())
        {
            first.ConfigureChatHistory(store); await first.HistoryRefreshTask;
            Assert.True(await first.BeginPendingChatTurnAsync("合成待完成问题", new QueryScope(["synthetic-group"], Start, Start.AddDays(1))));
            Assert.Equal(ChatHistoryTurnStatus.Pending, Assert.Single(store.AllTurns).Status);
        }
        var writes = store.Writes;
        using var restored = Create(); restored.ConfigureChatHistory(store); await restored.HistoryRefreshTask;
        Assert.Empty(restored.ChatTurns); Assert.Null(restored.CurrentChatSessionId); Assert.Equal(0, store.Reads);
        restored.SelectedHistorySession = Assert.Single(restored.HistorySessions);
        await OpenHistoryAsync(restored);
        var turn = Assert.Single(restored.ChatTurns);
        Assert.Equal(ChatHistoryTurnStatus.Interrupted, turn.HistoryStatus);
        Assert.Contains("未自动重发", turn.Answer, StringComparison.Ordinal); Assert.Equal(writes, store.Writes);
        Assert.Empty(restored.GetConversationContext(new QueryScope(["synthetic-group"], Start, Start.AddDays(1))));
    }

    [Fact]
    public async Task RestoredHistoryShowsFullAnswersWithUnknownOrPartialUsageAndKeepsInterruptedTurnsIncomplete()
    {
        var store = new FakeStore();
        var unknown = Turn(0) with { TokenUsage = null, UsageReportedRequests = 0 };
        var partial = Turn(1) with { ModelRequests = 2 };
        var interrupted = Turn(2) with
        {
            TokenUsage = null, UsageReportedRequests = 0, Status = ChatHistoryTurnStatus.Interrupted
        };
        var session = store.Seed([unknown, partial, interrupted]);
        using var vm = Create();
        vm.ConfigureChatHistory(store);
        await vm.HistoryRefreshTask;
        vm.SelectedHistorySession = session;
        await OpenHistoryAsync(vm);

        Assert.Collection(vm.ChatTurns,
            restored =>
            {
                Assert.Equal(unknown.Answer, restored.Answer);
                Assert.Equal(ChatHistoryTurnStatus.Completed, restored.HistoryStatus);
                Assert.Contains("用量未知", restored.CompletionSummary);
                Assert.DoesNotContain("0 token", restored.CompletionSummary);
            },
            restored =>
            {
                Assert.Equal(partial.Answer, restored.Answer);
                Assert.Contains("已报告 15 token", restored.CompletionSummary);
                Assert.Contains("仅 1/2 次请求已报告", restored.CompletionSummary);
                Assert.Contains("其余用量未知", restored.CompletionSummary);
            },
            restored =>
            {
                Assert.Equal(ChatHistoryTurnStatus.Interrupted, restored.HistoryStatus);
                Assert.Contains("未完成", restored.CompletionSummary);
                Assert.Contains("用量未知", restored.CompletionSummary);
            });
        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task ContextExcludesOtherAccountsAndNoLongerCoveredRangesAndKeepsEveryEligibleTurnThatFits()
    {
        var store = new FakeStore();
        var turns = Enumerable.Range(0, 12).Select(index => Turn(index)).ToList();
        turns.Add(Turn(20, ChatHistoryScope.Capture("20002", new QueryScope(["synthetic-group"], Start, Start.AddDays(1)))));
        turns.Add(Turn(21, ChatHistoryScope.Capture("10001", new QueryScope(["other-group"], Start, Start.AddDays(1)))));
        store.Seed(turns.ToArray());
        using var vm = Create(); vm.ConfigureChatHistory(store); await vm.HistoryRefreshTask;
        await OpenHistoryAsync(vm);
        var context = vm.GetConversationContext(new QueryScope(["synthetic-group"], Start, Start.AddDays(2)));
        Assert.Equal(12, context.Count); Assert.Equal("合成问题0", context[0].Question); Assert.Equal("合成问题11", context[^1].Question);
        Assert.Empty(vm.GetConversationContext(new QueryScope(["synthetic-group"], Start.AddHours(1), Start.AddDays(2))));
        Assert.Equal(14, vm.ChatTurns.Count);
    }

    [Fact]
    public async Task DirectContextLeavesUnselectedMediaTurnsInVisibleHistoryOnly()
    {
        var store = new FakeStore();
        var document = new string('A', 64);
        store.Seed([Turn(0),
            Turn(1) with { MediaScope = new([document], false, false) },
            Turn(2) with { Sources = [new AiEvidence($"attachment_{document}_1", "旧附件")] },
            Turn(3) with { MediaScope = new([], false, true) }]);
        using var vm = Create();
        vm.ConfigureChatHistory(store);
        await vm.HistoryRefreshTask;
        vm.OpenSelectedHistoryCommand.Execute(null);
        await vm.HistoryRefreshTask;

        var scope = new QueryScope(["synthetic-group"], Start, Start.AddDays(1));
        Assert.Equal("合成问题0", Assert.Single(vm.GetConversationContext(scope)).Question);
        Assert.Equal(4, vm.ChatTurns.Count);
    }

    [Fact]
    public async Task CompletingSavedHistoryDoesNotNeedToBeVisibleToRemainOnDiskAndSaveFailureIsVisible()
    {
        var store = new FakeStore { FailSave = true };
        using var vm = Create(); vm.ConfigureChatHistory(store); await vm.HistoryRefreshTask;
        Assert.False(await vm.BeginPendingChatTurnAsync("合成写入失败问题"));
        Assert.False(vm.ChatHistoryLastSaveSucceeded); Assert.True(vm.HasWorkspaceNotice);
        Assert.Contains("历史保存失败", vm.WorkspaceNoticeMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("private-synthetic-error", vm.WorkspaceNoticeMessage, StringComparison.Ordinal);
        Assert.Empty(store.AllTurns);
    }

    [Fact]
    public async Task ExplicitInterruptedHookUpdatesSamePendingTurnRatherThanCreatingDuplicate()
    {
        var store = new FakeStore(); using var vm = Create(); vm.ConfigureChatHistory(store); await vm.HistoryRefreshTask;
        Assert.True(await vm.BeginPendingChatTurnAsync("合成取消问题"));
        var id = Assert.Single(store.AllTurns).TurnId;
        await vm.MarkPendingChatTurnInterruptedAsync(); await vm.MarkPendingChatTurnInterruptedAsync();
        var saved = Assert.Single(store.AllTurns);
        Assert.Equal(id, saved.TurnId); Assert.Equal(ChatHistoryTurnStatus.Interrupted, saved.Status); Assert.Equal(2, store.Writes);
    }

    [Fact]
    public async Task OpeningHistoryHidesWorkspaceButDoesNotChangeReferenceTimeOrSelection()
    {
        using var vm = Create(); var store = new FakeStore(); vm.ConfigureChatHistory(store); await vm.HistoryRefreshTask;
        var start = vm.TimeRange.StartUtcInclusive; var end = vm.TimeRange.EndUtcExclusive;
        vm.OpenHistoryCommand.Execute(null); await vm.HistoryRefreshTask;
        Assert.True(vm.IsHistoryVisible); Assert.False(vm.IsSettingsVisible);
        Assert.Equal(start, vm.TimeRange.StartUtcInclusive); Assert.Equal(end, vm.TimeRange.EndUtcExclusive);
        Assert.Equal(0, vm.SelectedCount); vm.CloseHistoryCommand.Execute(null); Assert.False(vm.IsHistoryVisible);
    }

    [Fact]
    public async Task FreshStartupForEachViewModelLeavesPersistedHistoryAndADraftUntouched()
    {
        var store = new FakeStore(); var session = store.Seed([Turn()]);
        using (var previous = Create())
        {
            previous.ConfigureChatHistory(store); await previous.HistoryRefreshTask;
            await OpenHistoryAsync(previous);
            Assert.Equal(session.SessionId, previous.CurrentChatSessionId);
        }
        var reads = store.Reads; using var next = Create(); next.AiQuestion = "未发送的合成草稿";
        next.ConfigureChatHistory(store); await next.HistoryRefreshTask;
        Assert.Empty(next.ChatTurns); Assert.Null(next.CurrentChatSessionId); Assert.Equal(reads, store.Reads);
        Assert.Equal("未发送的合成草稿", next.AiQuestion); Assert.Single(next.HistorySessions); Assert.Equal(1, store.TotalTurns); Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task VisitingSettingsHistoryAndInboxDoesNotClearAnExplicitlyOpenedConversationOrDraft()
    {
        var store = new FakeStore(); var session = store.Seed([Turn()]); using var vm = Create();
        vm.ConfigureChatHistory(store); await vm.HistoryRefreshTask;
        await OpenHistoryAsync(vm);
        var displayed = Assert.Single(vm.ChatTurns); vm.AiQuestion = "继续编辑的合成草稿";
        vm.OpenSettingsCommand.Execute(null); vm.CloseSettingsCommand.Execute(null);
        vm.OpenHistoryCommand.Execute(null); await vm.HistoryRefreshTask; vm.CloseHistoryCommand.Execute(null);
        vm.ShowInboxCommand.Execute(null); vm.ShowAiCommand.Execute(null);
        Assert.Same(displayed, Assert.Single(vm.ChatTurns)); Assert.Equal(session.SessionId, vm.CurrentChatSessionId);
        Assert.Equal("继续编辑的合成草稿", vm.AiQuestion); Assert.Equal(1, store.Reads); Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task LoadingHistoryListNeverDestroysTheExistingRecoverableFailedDraft()
    {
        var catalog = new InMemoryMessageCatalog(); var live = new FakeLiveSession();
        using var vm = new MainWindowViewModel(new LocalMessageQueryService(catalog), [],
            new TimeRangeViewModel(Start, Start.AddDays(1), TimeZoneInfo.Utc), liveSession: live,
            aiClient: new NoModelRequestsClient(), aiEvidenceBuilder: new LocalAiEvidenceBuilder(live.ScopeManager, catalog));
        vm.ChatTurns.Add(new ChatTurnViewModel("可恢复的合成问题", "合成回答", "", "", "synthetic", []));
        vm.ReportUnexpectedUiFailure(); vm.NewChatCommand.Execute(null); Assert.True(vm.HasRecoverableAiDraft);
        var store = new FakeStore(); store.Seed([Turn()]); vm.ConfigureChatHistory(store); await vm.HistoryRefreshTask;
        Assert.Empty(vm.ChatTurns); Assert.Null(vm.CurrentChatSessionId); Assert.True(vm.HasRecoverableAiDraft);
        vm.RestoreAiDraftCommand.Execute(null); Assert.Equal("可恢复的合成问题", vm.AiQuestion); Assert.Equal(0, store.Reads); Assert.Equal(0, store.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingHistoryOrOpeningSettingsDiscardsALateHistoryRead(bool openSettings)
    {
        var store = new FakeStore(); var session = store.Seed([Turn()]);
        using var vm = Create(); vm.ConfigureChatHistory(store); await vm.HistoryRefreshTask;
        vm.NewChatCommand.Execute(null); vm.OpenHistoryCommand.Execute(null); await vm.HistoryRefreshTask;
        vm.SelectedHistorySession = session; store.DelayNextRead();
        vm.OpenSelectedHistoryCommand.Execute(null); var lateRead = vm.HistoryRefreshTask;
        await store.ReadStarted.WaitAsync(TimeSpan.FromSeconds(5));
        if (openSettings) vm.OpenSettingsCommand.Execute(null); else vm.CloseHistoryCommand.Execute(null);
        store.ReleaseRead(); await lateRead;
        Assert.Empty(vm.ChatTurns); Assert.Null(vm.CurrentChatSessionId);
        Assert.Equal(openSettings, vm.IsSettingsVisible);
    }

    [Fact]
    public async Task AcceptedNewQuestionInvalidatesLateReadEvenAfterAFastLocalAnswerIsAlreadyComplete()
    {
        var store = new FakeStore(); var oldSession = store.Seed([Turn()]);
        var localCatalog = new InMemoryMessageCatalog(); var live = new FakeLiveSession();
        using var vm = new MainWindowViewModel(new LocalMessageQueryService(localCatalog),
            [new GroupOptionViewModel("synthetic-group", "合成群")],
            new TimeRangeViewModel(Start.AddDays(-1), Start.AddDays(30), Start, Start.AddDays(1), TimeZoneInfo.Utc),
            liveSession: live, aiClient: new NoModelRequestsClient(),
            aiEvidenceBuilder: new LocalAiEvidenceBuilder(live.ScopeManager, localCatalog));
        vm.ConfigureChatHistory(store); await vm.HistoryRefreshTask;
        vm.NewChatCommand.Execute(null); vm.OpenHistoryCommand.Execute(null); await vm.HistoryRefreshTask;
        vm.SelectedHistorySession = oldSession; store.DelayNextRead();
        vm.OpenSelectedHistoryCommand.Execute(null); var lateRead = vm.HistoryRefreshTask;
        await store.ReadStarted.WaitAsync(TimeSpan.FromSeconds(5));
        vm.AiQuestion = "你能看到什么？";
        vm.AskAiCommand.Execute(null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (vm.IsAiBusy) await Task.Delay(1, timeout.Token);
        var answer = Assert.Single(vm.ChatTurns); var newSession = vm.CurrentChatSessionId;
        Assert.Equal("你能看到什么？", answer.Question); Assert.NotEqual(oldSession.SessionId, newSession);
        store.ReleaseRead(); await lateRead;
        Assert.Same(answer, Assert.Single(vm.ChatTurns)); Assert.Equal(newSession, vm.CurrentChatSessionId);
    }

    [Fact]
    public async Task ShutdownDrainMarksPendingInterruptedAndPreventsAcceptingNewQuestions()
    {
        var store = new FakeStore(); using var vm = Create(); vm.ConfigureChatHistory(store); await vm.HistoryRefreshTask;
        Assert.True(await vm.BeginPendingChatTurnAsync("合成关闭时问题"));
        await vm.DrainChatHistoryAsync();
        Assert.Equal(ChatHistoryTurnStatus.Interrupted, Assert.Single(store.AllTurns).Status);
        Assert.False(await vm.BeginPendingChatTurnAsync("关闭中不再接受问题"));
        Assert.Single(store.AllTurns); Assert.True(vm.ChatHistoryLastSaveSucceeded);
    }

    private sealed class FakeLiveSession : ILiveDesktopSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged { add { } remove { } }
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("Unexpected QQ call.");
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset startUtcInclusive,
            DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) => throw new InvalidOperationException("Unexpected QQ call.");
        public void StopCollection() { }
    }

    private sealed class NoModelRequestsClient : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected model call.");
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected model call.");
    }

    private sealed class FakeStore : IChatHistoryStore
    {
        private readonly Dictionary<string, (ChatHistorySession Session, List<ChatHistoryTurn> Turns)> _sessions = [];
        public string AccountId => "10001";
        public int Writes { get; private set; }
        public int Reads { get; private set; }
        public bool FailSave { get; init; }
        private int _delayNextRead;
        private readonly ManualResetEventSlim _releaseRead = new(false);
        private readonly TaskCompletionSource _readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task ReadStarted => _readStarted.Task;
        public void DelayNextRead() { _releaseRead.Reset(); Interlocked.Exchange(ref _delayNextRead, 1); }
        public void ReleaseRead() => _releaseRead.Set();
        public int TotalTurns => _sessions.Values.Sum(item => item.Turns.Count);
        public IReadOnlyList<ChatHistoryTurn> AllTurns => _sessions.Values.SelectMany(item => item.Turns).ToArray();
        public ChatHistorySession Seed(ChatHistoryTurn[] turns)
        {
            var session = new ChatHistorySession(Guid.NewGuid().ToString("N"), "合成历史", Start, Start.AddHours(1), turns.Length);
            _sessions.Add(session.SessionId, (session, turns.ToList())); return session;
        }
        public IReadOnlyList<ChatHistorySession> ListSessions(int offset = 0, int count = 50) =>
            _sessions.Values.Select(item => item.Session).OrderByDescending(item => item.UpdatedAtUtc).Skip(offset).Take(count).ToArray();
        public ChatHistoryPage ReadTurns(string sessionId, long? beforeSequence = null, int count = 50)
        {
            Reads++;
            if (Interlocked.Exchange(ref _delayNextRead, 0) == 1)
            {
                _readStarted.TrySetResult();
                if (!_releaseRead.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Synthetic delayed history read timed out.");
            }
            var all = _sessions[sessionId].Turns;
            var end = beforeSequence.HasValue ? (int)beforeSequence.Value - 1 : all.Count;
            var first = Math.Max(0, end - count);
            return new(all.Skip(first).Take(end - first).ToArray(), first > 0 ? first + 1 : null);
        }
        public void SaveTurn(ChatHistorySession session, ChatHistoryTurn turn)
        {
            if (FailSave) throw new IOException("private-synthetic-error");
            Writes++;
            if (!_sessions.TryGetValue(session.SessionId, out var existing)) existing = (session, []);
            var index = existing.Turns.FindIndex(item => item.TurnId == turn.TurnId);
            if (index < 0) existing.Turns.Add(turn); else existing.Turns[index] = turn;
            _sessions[session.SessionId] = (session with { TurnCount = existing.Turns.Count }, existing.Turns);
        }
    }
}
