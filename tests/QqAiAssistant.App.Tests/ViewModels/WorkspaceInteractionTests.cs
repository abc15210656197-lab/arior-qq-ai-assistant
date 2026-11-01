using System.Collections.Specialized;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

/// <summary>Synthetic workspace interactions: manual consent, sync banners, search and chat scrolling.</summary>
public sealed class WorkspaceInteractionTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");

    [Fact]
    public async Task FollowNowQuestionAsksAgainForManualConsentInsteadOfSilentlyDroppingTheClick()
    {
        var confirmations = new List<QueryScope>();
        using var test = new Fixture(scope => { confirmations.Add(scope); return true; });
        await test.AuthorizeManuallyAsync();
        Assert.Single(confirmations);

        test.Clock.Now = Start.AddHours(2).AddMinutes(10);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Equal(2, confirmations.Count);
        Assert.Equal(Start.AddHours(2).AddMinutes(10), confirmations[1].EndUtcExclusive);
        Assert.Equal(Start.AddHours(2).AddMinutes(10), test.Session.ScopeManager.GetCurrent()!.Scope.EndUtcExclusive);
        Assert.Equal("课程", Assert.Single(test.ViewModel.ChatTurns).Question);
        Assert.True(test.Client.CompletionCalls > 0);
    }

    [Fact]
    public async Task DeclinedReconfirmationKeepsTheDraftAndExplainsWhyNothingWasSent()
    {
        var answers = new Queue<bool>([true, false]);
        using var test = new Fixture(_ => answers.Dequeue());
        await test.AuthorizeManuallyAsync();

        test.Clock.Now = Start.AddHours(2).AddMinutes(10);
        test.ViewModel.AskAiCommand.Execute(null);

        Assert.Empty(answers);
        Assert.Null(test.Session.ScopeManager.GetCurrent());
        Assert.Equal("课程", test.ViewModel.AiQuestion);
        Assert.Empty(test.ViewModel.ChatTurns);
        Assert.Equal(0, test.Client.CompletionCalls);
        Assert.Contains("重新确认 AI 授权", test.ViewModel.WorkspaceNoticeMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void SynchronizeRunThatReportsFailedConversationsKeepsItsFailureBanner()
    {
        using var test = new Fixture(_ => true);
        test.Session.SynchronizeHandler = () => test.Session.Emit(new(true, "补查结束", "○ 历史补查任务",
            new DesktopHistoryProgress(DesktopHistoryPhase.Failed, 3, 10, 1, HistoryFailureCode.SourceApiRejected)));
        test.Session.SynchronizeResult = new(false, [new("10001", HistoryFailureCode.SourceApiRejected)]);
        test.Connect();

        test.ViewModel.SynchronizeCommand.Execute(null);

        Assert.Equal(1, test.Session.SynchronizeCalls);
        Assert.True(test.ViewModel.HasWorkspaceNotice);
        Assert.Contains("补查失败", test.ViewModel.WorkspaceNoticeMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HistoryFailureCode.SourceNoHistoryAnchor, false, "当前内核尚无翻页起点")]
    [InlineData(HistoryFailureCode.SourceApiRejected, true, "本地尚无消息")]
    public void SourceLimitationIsReportedPlainlyWithoutAFailureBanner(HistoryFailureCode code, bool emptyRejected, string reason)
    {
        using var test = new Fixture(_ => true);
        test.Connect();
        var progress = new DesktopHistoryProgress(DesktopHistoryPhase.Failed, 0, 0, 1, code) { EmptyConversationRejected = emptyRejected };
        test.Session.Emit(new(true, "补查结束", "○ 历史补查任务", progress));

        Assert.True(progress.IsSourceLimitation);
        Assert.Contains("暂不能补查", progress.DisplayText, StringComparison.Ordinal);
        Assert.Contains(reason, progress.DisplayText, StringComparison.Ordinal);
        Assert.DoesNotContain("失败", progress.DisplayText, StringComparison.Ordinal);
        Assert.DoesNotContain("错误码", progress.DisplayText, StringComparison.Ordinal);
        Assert.False(test.ViewModel.HasWorkspaceNotice);
        // The same code without the empty-conversation proof stays a failure.
        Assert.False(new DesktopHistoryProgress(DesktopHistoryPhase.Failed, 0, 0, 1, HistoryFailureCode.SourceApiRejected).IsSourceLimitation);
    }

    [Fact]
    public void CompletedSynchronizeRunClearsAnOlderSourceFailureBanner()
    {
        using var test = new Fixture(_ => true);
        test.Connect();
        test.Session.Emit(new(true, "补查结束", "○ 历史补查任务",
            new DesktopHistoryProgress(DesktopHistoryPhase.Failed, 1, 1, 1, HistoryFailureCode.SourceTimeout)));
        Assert.True(test.ViewModel.HasWorkspaceNotice);
        // The final status may be dispatched after the awaiting continuation; the returned result decides.
        test.Session.SynchronizeResult = ArchiveRangeReadiness.Ready;

        test.ViewModel.SynchronizeCommand.Execute(null);

        Assert.False(test.ViewModel.HasWorkspaceNotice);
    }

    [Fact]
    public void CompletedSynchronizeRunKeepsANoticeItDidNotRaise()
    {
        using var test = new Fixture(_ => true);
        test.Connect();
        test.ViewModel.ReportStartupAnimationFailure("断线期间可能有缺口，请补查。");
        test.Session.SynchronizeResult = ArchiveRangeReadiness.Ready;

        test.ViewModel.SynchronizeCommand.Execute(null);

        Assert.Contains("请补查", test.ViewModel.WorkspaceNoticeMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReconfirmedManualScopeSurvivesTheNextReceptionStatusEvent()
    {
        var confirmations = 0;
        using var test = new Fixture(_ => { confirmations++; return true; }, new ReadinessSession());
        test.Session.Emit(new(true, "连接已验证", "○ 连接 / 等待新消息"));
        await test.AuthorizeManuallyAsync();
        test.Clock.Now = Start.AddHours(2).AddMinutes(10);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var confirmed = test.Session.ScopeManager.GetCurrent()!;

        // A new message after the answer must not move "截至此刻" and revoke the confirmed scope.
        test.Clock.Now = Start.AddHours(2).AddMinutes(15);
        test.Session.Emit(new(true, "已收录实时消息", "● 已收录实时消息"));

        Assert.Equal(2, confirmations);
        Assert.Same(confirmed, test.Session.ScopeManager.GetCurrent());
        Assert.Equal(Start.AddHours(2).AddMinutes(10), test.ViewModel.TimeRange.EndUtcExclusive);
    }

    [Fact]
    public async Task StatusEventWhileTheConsentDialogIsOpenDoesNotVoidTheUsersYes()
    {
        Fixture? test = null;
        var confirmations = 0;
        using var fixture = test = new Fixture(_ =>
        {
            if (++confirmations == 2)
            {
                // The dialog's nested message loop delivers a reception status meanwhile.
                test!.Clock.Now = Start.AddHours(2).AddMinutes(12);
                test.Session.Emit(new(true, "已收录实时消息", "● 已收录实时消息"));
            }
            return true;
        }, new ReadinessSession());
        test.Session.Emit(new(true, "连接已验证", "○ 连接 / 等待新消息"));
        await test.AuthorizeManuallyAsync();
        test.Clock.Now = Start.AddHours(2).AddMinutes(10);

        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        Assert.Equal(2, confirmations);
        Assert.Equal("课程", Assert.Single(test.ViewModel.ChatTurns).Question);
        Assert.True(test.Client.CompletionCalls > 0);
    }

    [Fact]
    public async Task SearchRunsOffTheCallingThreadAndDropsAResultForAChangedKeyword()
    {
        using var test = new Fixture(_ => true);
        test.ViewModel.Groups[0].IsSelected = true;
        test.ViewModel.SearchText = "课程";
        test.Store.Gate.Reset();

        test.ViewModel.SearchCommand.Execute(null);
        var running = test.ViewModel.SearchTask;
        Assert.False(running.IsCompleted);
        test.ViewModel.SearchText = "合成教室";
        test.Store.Gate.Set();
        await running.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(test.ViewModel.Results);
        Assert.DoesNotContain("找到", test.ViewModel.StatusMessage, StringComparison.Ordinal);

        test.ViewModel.SearchCommand.Execute(null);
        await test.ViewModel.SearchTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(test.ViewModel.Results);
        Assert.Contains("找到 1 条", test.ViewModel.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyAppendedOrReplacedChatTurnsFollowTheConversationToTheEnd()
    {
        var turn = new object();
        Assert.True(MainWindow.FollowsChatChange(new(NotifyCollectionChangedAction.Add, turn, 4), 5));
        Assert.True(MainWindow.FollowsChatChange(new(NotifyCollectionChangedAction.Replace, turn, new object(), 2), 5));
        // Older history inserted above the reader keeps the reading position.
        Assert.False(MainWindow.FollowsChatChange(new(NotifyCollectionChangedAction.Add, turn, 0), 5));
        Assert.False(MainWindow.FollowsChatChange(new(NotifyCollectionChangedAction.Reset), 0));
    }

    private static async Task RunAsync(MainWindowViewModel viewModel, AsyncRelayCommand command)
    {
        Assert.True(command.CanExecute(null));
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = false;
        EventHandler observer = (_, _) =>
        {
            if (viewModel.CancelAiCommand.CanExecute(null)) started = true;
            else if (started) completed.TrySetResult();
        };
        viewModel.CancelAiCommand.CanExecuteChanged += observer;
        try
        {
            command.Execute(null);
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { viewModel.CancelAiCommand.CanExecuteChanged -= observer; }
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture(Func<QueryScope, bool> confirm, FakeSession? session = null)
        {
            Session = session ?? new FakeSession();
            ViewModel = new MainWindowViewModel(new LocalMessageQueryService(Store),
                [new GroupOptionViewModel("10001", "合成甲群"), new GroupOptionViewModel("10002", "合成乙群")],
                new TimeRangeViewModel(Start.AddDays(-10), Start.AddDays(10), Start, Start.AddHours(2),
                    TimeZoneInfo.Utc, Clock, allowSampleFallback: false),
                liveSession: Session, confirmAiScope: confirm, autoAuthorizeSelectedScope: false,
                aiClient: Client, aiEvidenceBuilder: new LocalAiEvidenceBuilder(Session.ScopeManager, Store),
                ensureAiRuntime: _ => Task.CompletedTask);
        }

        public MutableClock Clock { get; } = new(Start.AddHours(2));
        public FakeSession Session { get; }
        public FakeClient Client { get; } = new();
        public GatedStore Store { get; } = new();
        public MainWindowViewModel ViewModel { get; }

        public async Task AuthorizeManuallyAsync()
        {
            ViewModel.TimeRange.FollowNow = true;
            ViewModel.Groups[0].IsSelected = true;
            ViewModel.AiQuestion = "课程";
            await ModelCatalogTestSupport.RefreshAsync(ViewModel);
            ViewModel.AuthorizeCommand.Execute(null);
            Assert.NotNull(Session.ScopeManager.GetCurrent());
            Assert.True(ViewModel.CanAskAi);
        }

        public void Connect()
        {
            Session.Emit(new(true, "连接已验证", "○ 连接 / 等待新消息"));
            ViewModel.Groups[0].IsSelected = true;
            Assert.True(ViewModel.SynchronizeCommand.CanExecute(null));
        }

        public void Dispose() => ViewModel.Dispose();
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeClient : ILocalAiClient
    {
        public int CompletionCalls { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new("synthetic-a")]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            CompletionCalls++;
            return Task.FromResult(new AiCompletion("合成课程回答。", AiCompletionStatus.Completed, "stop"));
        }
    }

    private sealed class GatedStore : IBoundedMessageQueryStore
    {
        private readonly CanonicalMessage _message = new(MessageIdentity.CreateStableNative("10001", "interaction-message"),
            "10001", "合成甲群", "fictional-student", "合成同学", Start.AddHours(1), Start.AddHours(1), Start.AddHours(1),
            [new MessageElement(0, MessageElementKind.Text, "课程安排在合成教室")]);
        public ManualResetEventSlim Gate { get; } = new(true);
        public IReadOnlyList<CanonicalMessage> ReadMessages(QueryScope scope, int maximumResults) => [_message];
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope)
        {
            Assert.True(Gate.Wait(TimeSpan.FromSeconds(5)));
            return [_message];
        }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() =>
            throw new InvalidOperationException("Unscoped original-message reads are forbidden in synthetic tests.");
    }

    private class FakeSession : ILiveDesktopSession, IReportingSynchronizeSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged;
        public int SynchronizeCalls { get; private set; }
        public Action? SynchronizeHandler { get; set; }
        public ArchiveRangeReadiness SynchronizeResult { get; set; } = ArchiveRangeReadiness.Ready;
        public void Emit(DesktopSessionStatus status) => StatusChanged?.Invoke(status);
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DesktopGroup>>([]);
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups, DateTimeOffset startUtcInclusive,
            DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) =>
            SynchronizeWithReadinessAsync(groups, startUtcInclusive, endUtcExclusive, cancellationToken);
        public Task<ArchiveRangeReadiness> SynchronizeWithReadinessAsync(IReadOnlyList<DesktopCollectionChoice> groups,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken)
        {
            SynchronizeCalls++;
            SynchronizeHandler?.Invoke();
            return Task.FromResult(SynchronizeResult);
        }
        public void StopCollection() { }
    }

    /// <summary>Connected readiness enables the background range sync that resolves "截至此刻".</summary>
    private sealed class ReadinessSession : FakeSession, IArchiveReadinessSession
    {
        public Task<ArchiveRangeReadiness> EnsureArchiveRangeAsync(IReadOnlyList<DesktopCollectionChoice> conversations,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) =>
            Task.FromResult(ArchiveRangeReadiness.Ready);
    }
}
