using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

/// <summary>Catalog-only orchestration: synthetic clients, no network, credentials, QQ or completions.</summary>
public sealed class ProviderModelCatalogViewModelTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");

    [Fact]
    public async Task ApiCatalogDefaultsToTheSavedModelAndKeepsAnExplicitChoiceOnRefresh()
    {
        using var fixture = new Fixture();
        fixture.Qwen.Models = _ => Task.FromResult<IReadOnlyList<AiModel>>([new(QwenAiDefaults.FlashModelId), new(QwenAiDefaults.ModelId)]);
        await fixture.SelectQwenAsync();
        // The synthetic Bailian connection saved qwen3.8-max as its model.
        Assert.Equal(QwenAiDefaults.ModelId, fixture.ViewModel.SelectedAiModel);
        Assert.Equal(new[] { QwenAiDefaults.FlashModelId, QwenAiDefaults.ModelId }, fixture.ViewModel.AiModels);
        Assert.Equal(new[] { "none", "low", "medium", "xhigh" }, fixture.ViewModel.AiReasoningOptions.Select(option => option.Value));
        Assert.Equal("none", fixture.ViewModel.SelectedAiReasoningOption!.Value); Assert.Equal(1_000_000, fixture.ViewModel.ContextWindowTokens);
        fixture.ViewModel.SelectedAiModel = QwenAiDefaults.FlashModelId;
        await ModelCatalogTestSupport.RefreshAsync(fixture.ViewModel);
        Assert.Equal(QwenAiDefaults.FlashModelId, fixture.ViewModel.SelectedAiModel);
        Assert.Equal(0, fixture.Store.Reads); Assert.Equal(0, fixture.Session.SourceCalls); Assert.Equal(0, fixture.Qwen.CompletionCalls);
    }

    [Theory]
    [InlineData("qwen3.8-flash-latest")]
    [InlineData("deepseek-chat")]
    public async Task AnotherServicesModelBecomesSelectableWithOnlyTheServiceDefault(string model)
    {
        using var fixture = new Fixture();
        fixture.Qwen.Models = _ => Task.FromResult<IReadOnlyList<AiModel>>([new(QwenAiDefaults.ModelId), new(model)]);
        await fixture.SelectQwenAsync();
        Assert.Equal(new[] { QwenAiDefaults.ModelId, model }, fixture.ViewModel.AiModels);
        fixture.ViewModel.SelectedAiModel = model;
        Assert.Equal("none", Assert.Single(fixture.ViewModel.AiReasoningOptions).Value);
        Assert.Equal(0, fixture.Codex.ModelCalls); Assert.Equal(0, fixture.Qwen.CompletionCalls); Assert.Equal(0, fixture.Store.Reads);
    }

    [Fact]
    public async Task ACodexModelInTheApiCatalogIsRejectedBeforeBinding()
    {
        using var fixture = new Fixture();
        fixture.Qwen.Models = _ => Task.FromResult<IReadOnlyList<AiModel>>([new(QwenAiDefaults.ModelId), new("gpt-6.1-sol")]);
        await fixture.SelectQwenAsync();
        Assert.Empty(fixture.ViewModel.AiModels); Assert.Null(fixture.ViewModel.SelectedAiModel);
        Assert.True(fixture.ViewModel.HasWorkspaceNotice); Assert.Equal(0, fixture.Qwen.CompletionCalls);
    }

    [Fact]
    public async Task DuplicateApprovedQwenCatalogEntriesAreRejectedBeforeBinding()
    {
        using var fixture = new Fixture();
        fixture.Qwen.Models = _ => Task.FromResult<IReadOnlyList<AiModel>>([new(QwenAiDefaults.FlashModelId), new(QwenAiDefaults.FlashModelId)]);
        await fixture.SelectQwenAsync();
        Assert.Empty(fixture.ViewModel.AiModels); Assert.Null(fixture.ViewModel.SelectedAiModel); Assert.Equal(0, fixture.Qwen.CompletionCalls);
    }

    [Fact]
    public async Task ExplicitSwitchAutomaticallyListsModelsWithoutAnswerStateOrDataAccess()
    {
        using var fixture = new Fixture();
        await fixture.SelectQwenAsync();
        var pending = new TaskCompletionSource<IReadOnlyList<AiModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Codex.Models = _ => pending.Task;

        fixture.ViewModel.SelectedAiProvider = MainWindowViewModel.CodexProvider;
        var load = fixture.ViewModel.AiModelCatalogTask;

        Assert.False(load.IsCompleted);
        Assert.Empty(fixture.ViewModel.AiModels);
        Assert.Null(fixture.ViewModel.SelectedAiModel);
        Assert.Contains("正在检测 Codex 连接", fixture.ViewModel.AiRuntimeStatus);
        Assert.Equal(AiConnectionState.Checking, fixture.ViewModel.CodexConnection);
        Assert.False(fixture.ViewModel.IsAiBusy);
        Assert.True(fixture.ViewModel.CanChangeAiProvider);
        Assert.Equal(1, fixture.RuntimeCalls);
        pending.SetResult([new("synthetic-other"), new(LocalAiDefaults.PreferredModelId)]);
        await load.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(LocalAiDefaults.PreferredModelId, fixture.ViewModel.SelectedAiModel);
        Assert.Equal(2, fixture.ViewModel.AiModels.Count);
        Assert.Equal(0, fixture.Codex.CompletionCalls + fixture.Qwen.CompletionCalls);
        Assert.Equal(0, fixture.Store.Reads);
        Assert.Equal(0, fixture.Session.SourceCalls);
        Assert.Equal(0, fixture.DialogCalls);
        Assert.Empty(fixture.ViewModel.ChatTurns);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateCatalogSuccessOrFailureCannotOverwriteAnotherProvider(bool failure)
    {
        using var fixture = new Fixture();
        await fixture.SelectQwenAsync();
        var pending = new TaskCompletionSource<IReadOnlyList<AiModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Codex.Models = _ => pending.Task;
        fixture.ViewModel.SelectedAiProvider = MainWindowViewModel.CodexProvider;
        var older = fixture.ViewModel.AiModelCatalogTask;
        var olderToken = fixture.Codex.LastToken;

        fixture.ViewModel.SelectedAiProvider = MainWindowViewModel.QwenProvider;
        await fixture.ViewModel.AiModelCatalogTask;
        var currentStatus = fixture.ViewModel.AiRuntimeStatus;
        Assert.True(olderToken.IsCancellationRequested);
        if (failure) pending.SetException(new InvalidOperationException("unsafe synthetic provider detail"));
        else pending.SetResult([new("older-model")]);
        await older.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(MainWindowViewModel.QwenProvider, fixture.ViewModel.SelectedAiProvider);
        Assert.Equal(QwenAiDefaults.ModelId, Assert.Single(fixture.ViewModel.AiModels));
        Assert.Equal(QwenAiDefaults.ModelId, fixture.ViewModel.SelectedAiModel);
        Assert.Equal(currentStatus, fixture.ViewModel.AiRuntimeStatus);
        Assert.False(fixture.ViewModel.HasWorkspaceNotice);
        Assert.False(fixture.ViewModel.IsAiBusy);
    }

    [Fact]
    public async Task SupersededRuntimePreparationCannotCallAnOldProvidersClient()
    {
        using var fixture = new Fixture();
        await fixture.SelectQwenAsync();
        var runtime = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Runtime = _ => runtime.Task;
        fixture.ViewModel.SelectedAiProvider = MainWindowViewModel.CodexProvider;
        var older = fixture.ViewModel.AiModelCatalogTask;

        fixture.ViewModel.SelectedAiProvider = MainWindowViewModel.QwenProvider;
        await fixture.ViewModel.AiModelCatalogTask;
        runtime.SetResult();
        await older.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(0, fixture.Codex.ModelCalls);
        Assert.Equal(QwenAiDefaults.ModelId, fixture.ViewModel.SelectedAiModel);
        Assert.Equal(0, fixture.Session.SourceCalls);
    }

    [Fact]
    public async Task ManualRefreshSupersedesAutomaticLoadAndPreservesTheNewerCatalog()
    {
        using var fixture = new Fixture();
        await fixture.SelectQwenAsync();
        var pending = new TaskCompletionSource<IReadOnlyList<AiModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Codex.Models = _ => pending.Task;
        fixture.ViewModel.SelectedAiProvider = MainWindowViewModel.CodexProvider;
        var older = fixture.ViewModel.AiModelCatalogTask;
        var token = fixture.Codex.LastToken;

        fixture.Codex.Models = _ => Task.FromResult<IReadOnlyList<AiModel>>([new("current-model")]);
        await ModelCatalogTestSupport.RefreshAsync(fixture.ViewModel);
        pending.SetResult([new("older-model")]);
        await older.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(token.IsCancellationRequested);
        Assert.Equal("current-model", fixture.ViewModel.SelectedAiModel);
        Assert.Equal("current-model", Assert.Single(fixture.ViewModel.AiModels));
        Assert.False(fixture.ViewModel.IsAiBusy);
        Assert.Equal(0, fixture.Codex.CompletionCalls);
    }

    [Fact]
    public async Task DisposingCancelsModelLoadAndRejectsItsLateResult()
    {
        using var fixture = new Fixture();
        await fixture.SelectQwenAsync();
        var pending = new TaskCompletionSource<IReadOnlyList<AiModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Codex.Models = _ => pending.Task;
        fixture.ViewModel.SelectedAiProvider = MainWindowViewModel.CodexProvider;
        var load = fixture.ViewModel.AiModelCatalogTask;
        var token = fixture.Codex.LastToken;

        fixture.ViewModel.Dispose();
        Assert.True(token.IsCancellationRequested);
        pending.SetResult([new("late-model")]);
        await load.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Empty(fixture.ViewModel.AiModels);
        Assert.Null(fixture.ViewModel.SelectedAiModel);
        Assert.Equal(0, fixture.Codex.CompletionCalls);
    }

    [Fact]
    public async Task CurrentLoadFailureShowsRetryInformationWithoutAnAutomaticFallback()
    {
        using var fixture = new Fixture();
        await fixture.SelectQwenAsync();
        fixture.Codex.Models = _ => Task.FromException<IReadOnlyList<AiModel>>(new InvalidOperationException("unsafe synthetic transport detail"));

        fixture.ViewModel.SelectedAiProvider = MainWindowViewModel.CodexProvider;
        await fixture.ViewModel.AiModelCatalogTask;

        Assert.Equal(MainWindowViewModel.CodexProvider, fixture.ViewModel.SelectedAiProvider);
        Assert.Empty(fixture.ViewModel.AiModels);
        Assert.Null(fixture.ViewModel.SelectedAiModel);
        Assert.True(fixture.ViewModel.HasWorkspaceNotice);
        Assert.Contains("重试", fixture.ViewModel.AiRuntimeStatus);
        Assert.DoesNotContain("unsafe", fixture.ViewModel.AiRuntimeStatus);
        Assert.Equal(1, fixture.Qwen.ModelCalls);
        Assert.Equal(0, fixture.Codex.CompletionCalls + fixture.Qwen.CompletionCalls);
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            ViewModel = new(new LocalMessageQueryService(Store), [new GroupOptionViewModel("10001", "合成课程群")],
                new TimeRangeViewModel(Start, Start.AddDays(1), TimeZoneInfo.Utc, allowSampleFallback: false),
                liveSession: Session, aiClient: Codex,
                aiEvidenceBuilder: new LocalAiEvidenceBuilder(Session.ScopeManager, Store),
                ensureAiRuntime: token => { RuntimeCalls++; return Runtime?.Invoke(token) ?? Task.CompletedTask; });
            Qwen.Models = _ => Task.FromResult<IReadOnlyList<AiModel>>([new(QwenAiDefaults.ModelId)]);
            ViewModel.ConfigureQwenProvider(Qwen,
                new FullReadAiService(Qwen, new FullReadPlanner(Session.ScopeManager, Store,
                    QwenAiDefaults.InputByteBudget, "阿里云千问")),
                _ => { DialogCalls++; return Task.FromResult(false); });
        }
        public MainWindowViewModel ViewModel { get; }
        public Client Codex { get; } = new();
        public Client Qwen { get; } = new();
        public Store Store { get; } = new();
        public Session Session { get; } = new();
        public int RuntimeCalls { get; private set; }
        public int DialogCalls { get; private set; }
        public Func<CancellationToken, Task>? Runtime { get; set; }
        public Task SelectQwenAsync()
        {
            ViewModel.SelectedAiProvider = MainWindowViewModel.QwenProvider;
            return ViewModel.AiModelCatalogTask;
        }
        public void Dispose() => ViewModel.Dispose();
    }

    private sealed class Client : ILocalAiClient
    {
        public int ModelCalls { get; private set; }
        public int CompletionCalls { get; private set; }
        public CancellationToken LastToken { get; private set; }
        public Func<CancellationToken, Task<IReadOnlyList<AiModel>>>? Models { get; set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
        {
            ModelCalls++;
            LastToken = cancellationToken;
            return Models?.Invoke(cancellationToken) ?? Task.FromResult<IReadOnlyList<AiModel>>([new(LocalAiDefaults.PreferredModelId)]);
        }
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        { CompletionCalls++; throw new InvalidOperationException("Model catalogs cannot complete questions."); }
    }

    private sealed class Store : IMessageQueryStore
    {
        public int Reads { get; private set; }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() { Reads++; throw new InvalidOperationException("Catalogs cannot read archive text."); }
    }

    private sealed class Session : ILiveDesktopSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public int SourceCalls { get; private set; }
        public event Action<DesktopSessionStatus>? StatusChanged { add { } remove { } }
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken)
        { SourceCalls++; throw new InvalidOperationException("Catalogs cannot connect QQ."); }
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken)
        { SourceCalls++; throw new InvalidOperationException("Catalogs cannot synchronize QQ."); }
        public void StopCollection() { }
    }
}
