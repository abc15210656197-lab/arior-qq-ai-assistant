using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

/// <summary>In-memory chat, catalog and archive-metadata tests; no real messages, credentials, proxy or QQ.</summary>
public sealed class MainWindowChatWorkflowTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");

    [Fact]
    public async Task CapabilityQuestionWithoutAuthorizationOrModelsIsAnsweredLocallyWithoutReadingMessageBodies()
    {
        using var test = new Fixture(autoAuthorize: false);
        test.ViewModel.AiQuestion = "你都能看到什么？";

        Assert.Null(test.Session.ScopeManager.GetCurrent());
        Assert.Empty(test.ViewModel.AiModels);
        Assert.Null(test.ViewModel.SelectedAiModel);
        Assert.True(test.ViewModel.CanAskAi);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        var turn = Assert.Single(test.ViewModel.ChatTurns);
        Assert.Equal("你都能看到什么？", turn.Question);
        Assert.Equal("本地范围说明", turn.ModelLabel);
        Assert.Contains("不能读取消息", turn.Answer, StringComparison.Ordinal);
        Assert.Contains("未调用模型", test.ViewModel.AiRuntimeStatus, StringComparison.Ordinal);
        Assert.Contains("未读取或上传消息正文", turn.EvidenceNotice, StringComparison.Ordinal);
        Assert.Empty(turn.Citations);
        Assert.Equal(0, test.MetadataReads);
        AssertNoMessageBodyOrModelCalls(test);
    }

    [Fact]
    public async Task AuthorizedCapabilityQuestionReadsOnlySyntheticCountsAndDoesNotRequireASelectedModel()
    {
        using var test = new Fixture(snapshot: new LocalArchiveSnapshot(7, 781, Start, Start.AddDays(4)));
        test.ViewModel.Groups[0].IsSelected = true;
        await test.ViewModel.ArchiveAvailabilityRefreshTask;
        var generation = test.Session.ScopeManager.GetCurrent()!.Generation;
        test.ViewModel.AiQuestion = "看看当前可参考的范围";

        Assert.Empty(test.ViewModel.AiModels);
        Assert.True(test.ViewModel.CanAskAi);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);

        var turn = Assert.Single(test.ViewModel.ChatTurns);
        Assert.Contains("合成甲群", turn.Answer, StringComparison.Ordinal);
        Assert.Contains("7 条", turn.Answer, StringComparison.Ordinal);
        Assert.DoesNotContain("合成乙群", turn.Answer, StringComparison.Ordinal);
        Assert.Contains("本地范围说明", turn.ModelLabel, StringComparison.Ordinal);
        Assert.Equal(generation, test.Session.ScopeManager.GetCurrent()!.Generation);
        Assert.True(test.MetadataReads > 0);
        AssertNoMessageBodyOrModelCalls(test);
    }

    [Theory]
    [InlineData("你 都 能 看 到 什 么？？", true)]
    [InlineData("What can you see?", true)]
    [InlineData("你能做什么！", true)]
    [InlineData("课程作业什么时候交？", false)]
    public void CapabilityRecognitionIsAnExactNormalizedAllowlist(string question, bool expected)
    {
        Assert.Equal(expected, MainWindowViewModel.IsCapabilityQuestion(question));
    }

    [Fact]
    public async Task PreferredModelIsSelectedEvenWhenItIsNotTheFirstCatalogEntry()
    {
        using var test = new Fixture();

        await RunAsync(test.ViewModel, test.ViewModel.ConnectAiModelCommand);

        Assert.Equal(new[] { "synthetic-first", LocalAiDefaults.PreferredModelId, "synthetic-other" }, test.ViewModel.AiModels);
        Assert.Equal(LocalAiDefaults.PreferredModelId, test.ViewModel.SelectedAiModel);
        Assert.Equal("中", test.ViewModel.AiEffortLabel);
        Assert.Equal(1, test.Client.ModelCalls);
        Assert.Equal(0, test.Client.CompletionCalls);
        Assert.Equal(0, test.Store.BodyReads);
    }

    [Fact]
    public async Task RefreshingCatalogPreservesAnExistingExplicitModelChoice()
    {
        using var test = new Fixture();
        await RunAsync(test.ViewModel, test.ViewModel.ConnectAiModelCommand);
        test.ViewModel.SelectedAiModel = "synthetic-other";

        await RunAsync(test.ViewModel, test.ViewModel.ConnectAiModelCommand);

        Assert.Equal("synthetic-other", test.ViewModel.SelectedAiModel);
        Assert.Equal(2, test.Client.ModelCalls);
        Assert.Equal(0, test.Client.CompletionCalls);
    }

    [Fact]
    public async Task OrdinaryQuestionsStillRequireAnAuthorizedScopeAndAnActuallyListedModel()
    {
        using var test = new Fixture(autoAuthorize: false);
        test.ViewModel.Groups[0].IsSelected = true;
        test.ViewModel.AiQuestion = "课程安排是什么？";
        Assert.False(test.ViewModel.CanAskAi);
        await RunAsync(test.ViewModel, test.ViewModel.ConnectAiModelCommand);
        Assert.False(test.ViewModel.CanAskAi);

        test.ViewModel.AuthorizeCommand.Execute(null);
        Assert.True(test.ViewModel.CanAskAi);
        test.ViewModel.SelectedAiModel = "not-in-catalog";
        Assert.False(test.ViewModel.CanAskAi);
        test.ViewModel.SelectedAiModel = LocalAiDefaults.PreferredModelId;
        Assert.True(test.ViewModel.CanAskAi);
        test.ViewModel.RevokeCommand.Execute(null);
        Assert.False(test.ViewModel.CanAskAi);
        Assert.Equal(0, test.Store.BodyReads);
        Assert.Equal(0, test.Client.CompletionCalls);
    }

    [Fact]
    public async Task TypingTheNextQuestionKeepsCompletedTurnsAndDoesNotMakeAnotherRequest()
    {
        using var test = new Fixture();
        await PrepareQuestionAsync(test);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        var completed = Assert.Single(test.ViewModel.ChatTurns);
        Assert.NotEmpty(completed.Answer);
        Assert.NotEmpty(completed.Citations);

        test.ViewModel.AiQuestion = "下一条问题还没发送";

        Assert.Same(completed, Assert.Single(test.ViewModel.ChatTurns));
        Assert.Equal("课程", completed.Question);
        Assert.True(test.ViewModel.HasChatTurns);
        Assert.False(test.ViewModel.IsChatEmpty);
        Assert.Equal(1, test.Client.CompletionCalls);
        Assert.Single(test.Client.Requests);
    }

    [Theory]
    [InlineData("model")]
    [InlineData("group")]
    [InlineData("time")]
    [InlineData("context")]
    [InlineData("revoke")]
    public async Task ChangingModelOrAuthorizedRangePreservesCompletedChatHistory(string mutation)
    {
        using var test = new Fixture();
        await PrepareQuestionAsync(test);
        await RunAsync(test.ViewModel, test.ViewModel.AskAiCommand);
        Assert.Single(test.ViewModel.ChatTurns);

        switch (mutation)
        {
            case "model": test.ViewModel.SelectedAiModel = "synthetic-other"; break;
            case "group": test.ViewModel.Groups[1].IsSelected = true; break;
            case "time": test.ViewModel.TimeRange.SetRange(Start, Start.AddHours(12)); break;
            case "context": test.ViewModel.AllowContext = true; break;
            case "revoke": test.ViewModel.RevokeCommand.Execute(null); break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }

        Assert.Single(test.ViewModel.ChatTurns);
        Assert.True(test.ViewModel.HasChatTurns);
        Assert.False(test.ViewModel.IsChatEmpty);
        Assert.Equal(1, test.Client.CompletionCalls);
    }

    [Fact]
    public async Task EmptyCurrentMetadataDoesNotSilentlyExpandScopeToOlderArchivedDates()
    {
        var first = Start.AddDays(-1).AddSeconds(31);
        var last = Start.AddDays(4).AddHours(11).AddMinutes(10).AddSeconds(59);
        using var test = new Fixture(snapshot: new LocalArchiveSnapshot(0, 781, first, last));
        test.ViewModel.Groups[0].IsSelected = true;
        var scope = test.Session.ScopeManager.GetCurrent()!;
        var start = test.ViewModel.TimeRange.StartUtcInclusive;
        var end = test.ViewModel.TimeRange.EndUtcExclusive;

        await test.ViewModel.ArchiveAvailabilityRefreshTask;

        Assert.Contains("暂无归档消息", test.ViewModel.ArchiveAvailabilityText, StringComparison.Ordinal);
        Assert.Contains("不会自动扩大", test.ViewModel.ArchiveAvailabilityDetail, StringComparison.Ordinal);
        Assert.Contains("781", test.ViewModel.ArchivedRangeText, StringComparison.Ordinal);
        Assert.True(test.ViewModel.UseArchivedRangeCommand.CanExecute(null));
        Assert.Equal(start, test.ViewModel.TimeRange.StartUtcInclusive);
        Assert.Equal(end, test.ViewModel.TimeRange.EndUtcExclusive);
        Assert.Equal(scope.Generation, test.Session.ScopeManager.GetCurrent()!.Generation);
        Assert.True(test.Session.ScopeManager.GetCurrent()!.Scope.HasSameCoverage(scope.Scope));
        AssertNoMessageBodyOrModelCalls(test);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(59)]
    public async Task ExplicitUseArchivedRangeUsesAvailableFirstMinuteAndExclusiveEndOfLastMinute(int lastSeconds)
    {
        var first = Start.AddDays(-1).AddSeconds(31);
        var lastMinute = Start.AddDays(4).AddHours(11).AddMinutes(10);
        using var test = new Fixture(snapshot: new LocalArchiveSnapshot(0, 781, first, lastMinute.AddSeconds(lastSeconds)));
        test.ViewModel.Groups[0].IsSelected = true;
        var previous = test.Session.ScopeManager.GetCurrent()!;
        await test.ViewModel.ArchiveAvailabilityRefreshTask;
        Assert.True(test.ViewModel.UseArchivedRangeCommand.CanExecute(null));

        test.ViewModel.UseArchivedRangeCommand.Execute(null);
        await test.ViewModel.ArchiveAvailabilityRefreshTask;

        Assert.Equal(Start.AddDays(-1), test.ViewModel.TimeRange.StartUtcInclusive);
        Assert.Equal(lastMinute.AddMinutes(1), test.ViewModel.TimeRange.EndUtcExclusive);
        var current = test.Session.ScopeManager.GetCurrent()!;
        Assert.NotEqual(previous.Generation, current.Generation);
        Assert.Equal(test.ViewModel.TimeRange.StartUtcInclusive, current.Scope.StartUtcInclusive);
        Assert.Equal(test.ViewModel.TimeRange.EndUtcExclusive, current.Scope.EndUtcExclusive);
        Assert.True(current.Scope.GroupIds.SetEquals(["10001"]));
        Assert.Throws<StaleScopeException>(() => test.Session.ScopeManager.GetActive(previous.Generation));
        AssertNoMessageBodyOrModelCalls(test);
    }

    [Fact]
    public async Task NoArchivedMetadataDisablesTheRangeShortcutAndDoesNotAlterSelection()
    {
        using var test = new Fixture(snapshot: new LocalArchiveSnapshot(0, 0, null, null));
        test.ViewModel.Groups[0].IsSelected = true;
        var start = test.ViewModel.TimeRange.StartUtcInclusive;
        var end = test.ViewModel.TimeRange.EndUtcExclusive;
        await test.ViewModel.ArchiveAvailabilityRefreshTask;

        Assert.False(test.ViewModel.UseArchivedRangeCommand.CanExecute(null));
        test.ViewModel.UseArchivedRangeCommand.Execute(null);

        Assert.Equal(start, test.ViewModel.TimeRange.StartUtcInclusive);
        Assert.Equal(end, test.ViewModel.TimeRange.EndUtcExclusive);
        Assert.Equal(1, test.ViewModel.SelectedCount);
        AssertNoMessageBodyOrModelCalls(test);
    }

    private static async Task PrepareQuestionAsync(Fixture test)
    {
        test.ViewModel.Groups[0].IsSelected = true;
        await test.ViewModel.ArchiveAvailabilityRefreshTask;
        await RunAsync(test.ViewModel, test.ViewModel.ConnectAiModelCommand);
        test.ViewModel.AiQuestion = "课程";
        Assert.True(test.ViewModel.CanAskAi);
    }

    private static void AssertNoMessageBodyOrModelCalls(Fixture test)
    {
        Assert.Equal(0, test.Store.BodyReads);
        Assert.Equal(0, test.Client.ModelCalls);
        Assert.Equal(0, test.Client.CompletionCalls);
        Assert.Equal(0, test.RuntimeCalls);
        Assert.Equal(0, test.Session.ConnectCalls);
        Assert.Equal(0, test.Session.SynchronizeCalls);
    }

    private static async Task RunAsync(MainWindowViewModel viewModel, AsyncRelayCommand command)
    {
        if (ReferenceEquals(command, viewModel.ConnectAiModelCommand))
        {
            await ModelCatalogTestSupport.RefreshAsync(viewModel);
            return;
        }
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
        private int _metadataReads;
        public Fixture(bool autoAuthorize = true, LocalArchiveSnapshot? snapshot = null)
        {
            var metadata = snapshot ?? new LocalArchiveSnapshot(1, 1, Start.AddHours(1), Start.AddHours(1));
            ViewModel = new MainWindowViewModel(new LocalMessageQueryService(Store),
                [new GroupOptionViewModel("10001", "合成甲群"), new GroupOptionViewModel("10002", "合成乙群")],
                new TimeRangeViewModel(Start.AddDays(-10), Start.AddDays(10), Start, Start.AddDays(1),
                    TimeZoneInfo.Utc, allowSampleFallback: false),
                liveSession: Session, confirmAiScope: _ => true, autoAuthorizeSelectedScope: autoAuthorize,
                aiClient: Client, aiEvidenceBuilder: new LocalAiEvidenceBuilder(Session.ScopeManager, Store),
                ensureAiRuntime: _ => { RuntimeCalls++; return Task.CompletedTask; },
                readArchiveSnapshot: _ => { Interlocked.Increment(ref _metadataReads); return metadata; });
        }
        public FakeSession Session { get; } = new();
        public FakeClient Client { get; } = new();
        public SyntheticStore Store { get; } = new();
        public MainWindowViewModel ViewModel { get; }
        public int RuntimeCalls { get; private set; }
        public int MetadataReads => Volatile.Read(ref _metadataReads);
        public void Dispose() => ViewModel.Dispose();
    }

    private sealed class FakeClient : ILocalAiClient
    {
        public int ModelCalls { get; private set; }
        public int CompletionCalls { get; private set; }
        public List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
        {
            ModelCalls++;
            return Task.FromResult<IReadOnlyList<AiModel>>(
                [new("synthetic-first"), new(LocalAiDefaults.PreferredModelId), new("synthetic-other")]);
        }
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            CompletionCalls++;
            Requests.Add(request);
            return Task.FromResult(new AiCompletion("合成课程回答。", AiCompletionStatus.Completed, "stop"));
        }
    }

    private sealed class SyntheticStore : IBoundedMessageQueryStore
    {
        private readonly CanonicalMessage _message = new(MessageIdentity.CreateStableNative("10001", "fixture-chat-message"),
            "10001", "合成甲群", "fictional-student", "合成同学", Start.AddHours(1), Start.AddHours(1), Start.AddHours(1),
            [new MessageElement(0, MessageElementKind.Text, "课程安排在合成教室")]);
        private int _bodyReads;
        public int BodyReads => Volatile.Read(ref _bodyReads);
        public IReadOnlyList<CanonicalMessage> ReadMessages(QueryScope scope, int maximumResults)
        {
            Interlocked.Increment(ref _bodyReads);
            return [_message];
        }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope)
        {
            Interlocked.Increment(ref _bodyReads);
            return [_message];
        }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() =>
            throw new InvalidOperationException("Unscoped original-message reads are forbidden in synthetic chat tests.");
    }

    private sealed class FakeSession : ILiveDesktopSession
    {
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
