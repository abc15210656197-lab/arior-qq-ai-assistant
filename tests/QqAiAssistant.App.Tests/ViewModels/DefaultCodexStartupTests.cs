using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

/// <summary>Offline provider tests using synthetic catalogs and responses.</summary>
public sealed class DefaultCodexStartupTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");

    [Fact]
    public async Task CodexCatalogComesOnlyFromTheInstalledCliAndNeverStartsTheProxy()
    {
        using var fixture = new Fixture();
        var direct = new Client { ModelsHandler = _ => Task.FromResult<IReadOnlyList<AiModel>>(
            [new("gpt-6-astra"), new("gpt-6.1-terra"), new("gpt-6.1-sol")]) };
        fixture.ViewModel.ConfigureDirectCodexClient(direct,
            new FullReadAiService(direct, new FullReadPlanner(fixture.Session.ScopeManager, fixture.Store)));
        fixture.Codex.ModelsHandler = _ => Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6.1-sol")]);

        await fixture.ViewModel.InitializeDefaultCodexAsync();

        Assert.Equal(new[] { "gpt-6-astra", "gpt-6.1-terra", "gpt-6.1-sol" }, fixture.ViewModel.AiModels);
        Assert.Equal("gpt-6.1-terra", fixture.ViewModel.SelectedAiModel);
        Assert.Equal("medium", fixture.ViewModel.SelectedAiReasoningOption?.Value);
        Assert.Equal(AiConnectionState.Connected, fixture.ViewModel.CodexConnection);
        Assert.Equal("已连接", fixture.ViewModel.CodexConnectionLabel);

        await ModelCatalogTestSupport.RefreshAsync(fixture.ViewModel);

        Assert.Equal(2, direct.ModelCalls);
        Assert.Equal(0, fixture.Codex.ModelCalls);
        Assert.Equal(0, fixture.RuntimeCalls);
        Assert.Equal(0, direct.CompletionCalls + fixture.Codex.CompletionCalls);
    }

    [Fact]
    public async Task ComposerOffersTheSameTwoConnectionsAsSettingsAndSwitchesTheWholeApp()
    {
        using var fixture = new Fixture();
        var viewModel = fixture.ViewModel;
        var requested = new List<string>();
        viewModel.ConfigureGlobalAiProviderSettings((provider, _) => { requested.Add(provider); return Task.FromResult(true); });
        viewModel.ApplyGlobalAiProvider(MainWindowViewModel.CodexProvider, loadModels: false);

        var choices = viewModel.ComposerProviderChoices;
        Assert.Equal(new[] { "Codex", "API" }, choices.Select(choice => choice.Label));
        Assert.True(choices[0].IsSelected);
        Assert.Equal("Codex", viewModel.AiProviderLabel);

        choices[1].SelectCommand.Execute(null);
        await Task.Yield();

        Assert.Equal(MainWindowViewModel.QwenProvider, Assert.Single(requested));
        Assert.True(viewModel.IsGlobalQwenProvider);
        Assert.True(viewModel.ComposerProviderChoices[1].IsSelected);
    }

    [Fact]
    public async Task ASignedOutCliShowsSignedOutWithoutFallingBackToTheProxy()
    {
        using var fixture = new Fixture();
        var direct = new Client { ModelsHandler = _ => Task.FromException<IReadOnlyList<AiModel>>(
            new LocalAiException("authentication_failed", "Codex 尚未登录 ChatGPT 账号，请在「模型」设置里登录 Codex。")) };
        fixture.ViewModel.ConfigureDirectCodexClient(direct,
            new FullReadAiService(direct, new FullReadPlanner(fixture.Session.ScopeManager, fixture.Store)));
        fixture.Codex.ModelsHandler = _ => Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6.1-sol")]);

        await fixture.ViewModel.InitializeDefaultCodexAsync();

        Assert.Empty(fixture.ViewModel.AiModels);
        Assert.Equal(AiConnectionState.SignedOut, fixture.ViewModel.CodexConnection);
        Assert.Equal("未登录", fixture.ViewModel.CodexConnectionLabel);
        Assert.Contains("登录 ChatGPT 账号", fixture.ViewModel.CodexConnectionDetail);
        Assert.Equal(0, fixture.Codex.ModelCalls);
        Assert.Equal(0, fixture.RuntimeCalls);
    }

    [Fact]
    public async Task StartupSelectsTerraMediumFromCodexCatalogWithoutAskingAnything()
    {
        using var fixture = new Fixture();
        fixture.Codex.ModelsHandler = _ => Task.FromResult<IReadOnlyList<AiModel>>(
            [new("gpt-6.1-sol"), new("gpt-6.1-terra")]);
        await fixture.ViewModel.InitializeDefaultCodexAsync();

        Assert.Equal(MainWindowViewModel.CodexProvider, fixture.ViewModel.SelectedAiProvider);
        Assert.Equal("gpt-6.1-terra", fixture.ViewModel.SelectedAiModel);
        Assert.Equal("medium", fixture.ViewModel.SelectedAiReasoningOption?.Value);
        Assert.Equal(new[] { "gpt-6.1-sol", "gpt-6.1-terra" }, fixture.ViewModel.AiModels);
        Assert.Equal(0, fixture.Qwen.ModelCalls);
        Assert.Equal(1, fixture.Codex.ModelCalls);
        Assert.Equal(0, fixture.Qwen.CompletionCalls);
        Assert.Equal(0, fixture.Codex.CompletionCalls);
        Assert.Equal(1, fixture.RuntimeCalls);
        Assert.Equal(0, fixture.CredentialDialogCalls);
        Assert.Equal(0, fixture.Store.Reads);
        Assert.Equal(0, fixture.Session.SourceCalls);
        Assert.Empty(fixture.ViewModel.ChatTurns);
        Assert.False(fixture.ViewModel.IsAiBusy);
        Assert.Contains("已连接", fixture.ViewModel.AiRuntimeStatus);
    }

    [Fact]
    public async Task StartupRestoresRememberedCodexModelSuchAsLunaAndFallsBackWhenMissing()
    {
        using var fixture = new Fixture();
        fixture.Codex.ModelsHandler = _ => Task.FromResult<IReadOnlyList<AiModel>>(
            [new("gpt-6.2-sol"), new("gpt-6.1-terra"), new("gpt-6-luna")]);
        fixture.ViewModel.ConfigurePreferredCodexModel("gpt-6-luna");
        await fixture.ViewModel.InitializeDefaultCodexAsync();

        Assert.Equal("gpt-6-luna", fixture.ViewModel.SelectedAiModel);

        // If a previously saved model is no longer in the catalog, startup falls back to PreferredModelId.
        using var fallbackFixture = new Fixture();
        fallbackFixture.Codex.ModelsHandler = _ => Task.FromResult<IReadOnlyList<AiModel>>(
            [new("gpt-6.2-sol"), new("gpt-6.1-terra")]);
        fallbackFixture.ViewModel.ConfigurePreferredCodexModel("gpt-6-retired");
        await fallbackFixture.ViewModel.InitializeDefaultCodexAsync();

        Assert.Equal(LocalAiDefaults.PreferredModelId, fallbackFixture.ViewModel.SelectedAiModel);
    }

    [Fact]
    public async Task GlobalQwenStartupSkipsBothCodexCatalogsAndRuntime()
    {
        using var fixture = new Fixture();
        var direct = new Client
        {
            ModelsHandler = _ => Task.FromResult<IReadOnlyList<AiModel>>([new(LocalAiDefaults.PreferredModelId)])
        };
        var viewModel = fixture.ViewModel;
        viewModel.ConfigureDirectCodexClient(direct,
            new FullReadAiService(direct, new FullReadPlanner(fixture.Session.ScopeManager, fixture.Store)));
        viewModel.ApplyGlobalAiProvider(MainWindowViewModel.QwenProvider, loadModels: false);
        Assert.Equal(0, fixture.Qwen.ModelCalls);

        await viewModel.InitializeActiveAiProviderAsync();

        Assert.True(viewModel.IsGlobalQwenProvider);
        Assert.Equal(MainWindowViewModel.QwenProvider, viewModel.SelectedAiProvider);
        Assert.Equal(QwenAiDefaults.ModelId, Assert.Single(viewModel.AiModels));
        Assert.Equal(QwenAiDefaults.ModelId, viewModel.SelectedAiModel);
        Assert.Equal(1, fixture.Qwen.ModelCalls);
        Assert.Equal(0, direct.ModelCalls);
        Assert.Equal(0, fixture.Codex.ModelCalls);
        Assert.Equal(0, fixture.RuntimeCalls);
        Assert.Equal(0, fixture.CredentialDialogCalls);
        Assert.Equal(0, fixture.Session.SourceCalls);
        Assert.Equal(0, fixture.Store.Reads);
        Assert.Equal(0, fixture.Qwen.CompletionCalls + fixture.Codex.CompletionCalls + direct.CompletionCalls);
    }

    [Fact]
    public async Task GlobalQwenStartupWithMissingCredentialStaysOnQwenAndSuggestsSettingsWithoutFallbackOrDialog()
    {
        using var fixture = new Fixture();
        // The real client builds this message from the code; the synthetic one carries no key material.
        fixture.Qwen.ModelsHandler = _ => Task.FromException<IReadOnlyList<AiModel>>(
            new LocalAiException("credential_unavailable", "千问 API Key 尚未配置或无法由当前 Windows 用户解锁；请在本机配置，勿发到聊天。"));
        var viewModel = fixture.ViewModel;
        viewModel.ApplyGlobalAiProvider(MainWindowViewModel.QwenProvider, loadModels: false);

        await viewModel.InitializeActiveAiProviderAsync();

        Assert.Equal(MainWindowViewModel.QwenProvider, viewModel.SelectedAiProvider);
        Assert.Null(viewModel.SelectedAiModel);
        Assert.Empty(viewModel.AiModels);
        Assert.Contains("千问 API Key 尚未配置", viewModel.AiRuntimeStatus);
        Assert.True(viewModel.HasWorkspaceNotice);
        Assert.True(viewModel.CanOpenModelSettingsFromNotice);
        Assert.Equal(1, fixture.Qwen.ModelCalls);
        Assert.Equal(0, fixture.Codex.ModelCalls);
        Assert.Equal(0, fixture.RuntimeCalls);
        Assert.Equal(0, fixture.CredentialDialogCalls);
        Assert.Equal(0, fixture.Qwen.CompletionCalls + fixture.Codex.CompletionCalls);
    }

    [Fact]
    public async Task GlobalQwenStartupRejectsAnUnapprovedModelInsteadOfActivatingIt()
    {
        using var fixture = new Fixture();
        fixture.Qwen.ModelsHandler = _ => Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6.1-sol")]);
        var viewModel = fixture.ViewModel;
        viewModel.ApplyGlobalAiProvider(MainWindowViewModel.QwenProvider, loadModels: false);

        await viewModel.InitializeActiveAiProviderAsync();

        Assert.Equal(MainWindowViewModel.QwenProvider, viewModel.SelectedAiProvider);
        Assert.Empty(viewModel.AiModels);
        Assert.Null(viewModel.SelectedAiModel);
        Assert.Contains("模型列表无效", viewModel.AiRuntimeStatus);
        Assert.Equal(0, fixture.Qwen.CompletionCalls);
        Assert.Equal(0, fixture.Codex.ModelCalls);
        Assert.Equal(0, fixture.RuntimeCalls);
    }

    [Fact]
    public async Task GlobalProviderControlsComposerAndCanSwitchBackToCodex()
    {
        using var fixture = new Fixture();
        var viewModel = fixture.ViewModel;
        var staleChoice = Assert.Single(viewModel.ComposerProviderChoices,
            choice => choice.Label == MainWindowViewModel.CodexProvider);
        viewModel.ApplyGlobalAiProvider(MainWindowViewModel.QwenProvider);
        await viewModel.AiModelCatalogTask;

        Assert.Equal(MainWindowViewModel.QwenProvider, Assert.Single(viewModel.ComposerProviderChoices).Label);
        Assert.False(staleChoice.SelectCommand.CanExecute(null));
        staleChoice.SelectCommand.Execute(null);
        viewModel.SelectedAiProvider = MainWindowViewModel.CodexProvider;
        Assert.Equal(MainWindowViewModel.QwenProvider, viewModel.SelectedAiProvider);
        Assert.Equal(0, fixture.Codex.ModelCalls);

        viewModel.ApplyGlobalAiProvider(MainWindowViewModel.CodexProvider);
        await viewModel.AiModelCatalogTask;

        Assert.True(viewModel.IsGlobalCodexProvider);
        Assert.Equal(MainWindowViewModel.CodexProvider, Assert.Single(viewModel.ComposerProviderChoices).Label);
        Assert.Equal(MainWindowViewModel.CodexProvider, viewModel.SelectedAiProvider);
        Assert.Equal(LocalAiDefaults.PreferredModelId, Assert.Single(viewModel.AiModels));
        Assert.Equal(LocalAiDefaults.PreferredModelId, viewModel.SelectedAiModel);
        Assert.Equal(1, fixture.Qwen.ModelCalls);
        Assert.Equal(1, fixture.Codex.ModelCalls);
        Assert.Equal(1, fixture.RuntimeCalls);
    }

    [Fact]
    public async Task GlobalSwitchWaitsForTheRunningQuestionAndKeepsItsAnswer()
    {
        using var fixture = new Fixture();
        var viewModel = fixture.ViewModel;
        var requestReceived = new TaskCompletionSource<(AiRequest Request, CancellationToken Token)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<AiCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Qwen.CompletionHandler = (request, token) =>
        {
            requestReceived.TrySetResult((request, token));
            return response.Task;
        };
        viewModel.ApplyGlobalAiProvider(MainWindowViewModel.QwenProvider);
        await viewModel.AiModelCatalogTask;
        viewModel.PublicWebEnabled = true;
        viewModel.AiQuestion = "合成公开问题";
        Assert.True(viewModel.AskAiCommand.CanExecute(null));
        var commandFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler finished = (_, _) =>
        {
            if (!viewModel.AskAiCommand.IsRunning) commandFinished.TrySetResult();
        };
        viewModel.AskAiCommand.CanExecuteChanged += finished;
        try
        {
            viewModel.AskAiCommand.Execute(null);
            var request = await requestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            viewModel.ApplyGlobalAiProvider(MainWindowViewModel.CodexProvider);

            Assert.True(viewModel.IsGlobalCodexProvider);
            Assert.True(viewModel.IsAiBusy);
            Assert.Equal(MainWindowViewModel.QwenProvider, viewModel.SelectedAiProvider);
            Assert.Equal(QwenAiDefaults.ModelId, request.Request.ModelId);
            Assert.False(request.Token.IsCancellationRequested);
            Assert.Equal(0, fixture.Codex.ModelCalls);

            response.SetResult(new("千问合成回答", AiCompletionStatus.Completed, "stop") { Usage = new(10, 5, 15) });
            await commandFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await viewModel.AiModelCatalogTask;

            Assert.False(viewModel.IsAiBusy);
            Assert.True(viewModel.ChatTurns.Count == 1, viewModel.AiEvidenceNotice);
            Assert.Equal("千问合成回答", Assert.Single(viewModel.ChatTurns).Answer);
            Assert.Equal(MainWindowViewModel.CodexProvider, viewModel.SelectedAiProvider);
            Assert.Equal(LocalAiDefaults.PreferredModelId, viewModel.SelectedAiModel);
            Assert.Equal(1, fixture.Codex.ModelCalls);
            Assert.Equal(0, fixture.Codex.CompletionCalls);
            Assert.Equal(1, fixture.Qwen.CompletionCalls);
        }
        finally
        {
            viewModel.AskAiCommand.CanExecuteChanged -= finished;
            response.TrySetCanceled();
        }
    }

    [Fact]
    public async Task FailedCatalogKeepsTerraWithoutFallbackOrDialog()
    {
        using var fixture = new Fixture();
        fixture.Codex.ModelsHandler = _ => Task.FromException<IReadOnlyList<AiModel>>(
            new InvalidOperationException("unsafe synthetic transport detail"));

        await fixture.ViewModel.InitializeDefaultCodexAsync();

        Assert.Equal(MainWindowViewModel.CodexProvider, fixture.ViewModel.SelectedAiProvider);
        Assert.Equal("gpt-6.1-terra", fixture.ViewModel.SelectedAiModel);
        Assert.Empty(fixture.ViewModel.AiModels);
        Assert.Contains("Codex 未能连接", fixture.ViewModel.AiRuntimeStatus);
        Assert.Equal(AiConnectionState.Failed, fixture.ViewModel.CodexConnection);
        Assert.True(fixture.ViewModel.HasWorkspaceNotice);
        Assert.True(fixture.ViewModel.CanOpenModelSettingsFromNotice);
        Assert.DoesNotContain("unsafe", fixture.ViewModel.AiRuntimeStatus);
        Assert.Equal(0, fixture.Qwen.ModelCalls);
        Assert.Equal(0, fixture.Codex.CompletionCalls);
        Assert.Equal(0, fixture.Qwen.CompletionCalls);
        Assert.Equal(1, fixture.RuntimeCalls);
        Assert.Equal(0, fixture.CredentialDialogCalls);
    }

    [Fact]
    public void OfflineStartupShowsTerraMediumWithoutLoadingAnyCatalog()
    {
        using var fixture = new Fixture();
        fixture.ViewModel.ShowOfflineDefaultCodex();

        Assert.Equal(MainWindowViewModel.CodexProvider, fixture.ViewModel.SelectedAiProvider);
        Assert.Equal("gpt-6.1-terra", fixture.ViewModel.SelectedAiModel);
        Assert.Equal("medium", fixture.ViewModel.SelectedAiReasoningOption?.Value);
        Assert.Empty(fixture.ViewModel.AiModels);
        Assert.Equal(0, fixture.Codex.ModelCalls + fixture.Qwen.ModelCalls);
        Assert.Equal(0, fixture.RuntimeCalls);
    }

    [Fact]
    public async Task DisposingCancelsInitializationAndRejectsLateModelResult()
    {
        using var fixture = new Fixture();
        var pending = new TaskCompletionSource<IReadOnlyList<AiModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Codex.ModelsHandler = _ => pending.Task;
        var initialization = fixture.ViewModel.InitializeDefaultCodexAsync();
        Assert.False(initialization.IsCompleted);

        fixture.ViewModel.Dispose();
        Assert.True(fixture.Codex.LastModelToken.IsCancellationRequested);
        pending.SetResult([new(LocalAiDefaults.PreferredModelId)]);
        await initialization.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Empty(fixture.ViewModel.AiModels);
        Assert.Null(fixture.ViewModel.SelectedAiModel);
        Assert.Equal(0, fixture.Codex.CompletionCalls);
    }

    [Fact]
    public async Task LateCodexInitializationCannotOverwriteExplicitProviderSwitch()
    {
        using var fixture = new Fixture();
        var pending = new TaskCompletionSource<IReadOnlyList<AiModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Codex.ModelsHandler = _ => pending.Task;
        var initialization = fixture.ViewModel.InitializeDefaultCodexAsync();

        fixture.ViewModel.SelectedAiProvider = MainWindowViewModel.QwenProvider;
        await fixture.ViewModel.AiModelCatalogTask;
        var statusAfterSwitch = fixture.ViewModel.AiRuntimeStatus;
        pending.SetResult([new(LocalAiDefaults.PreferredModelId)]);
        await initialization.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(MainWindowViewModel.QwenProvider, fixture.ViewModel.SelectedAiProvider);
        Assert.Equal(statusAfterSwitch, fixture.ViewModel.AiRuntimeStatus);
        Assert.Equal(QwenAiDefaults.ModelId, Assert.Single(fixture.ViewModel.AiModels));
        Assert.Equal(1, fixture.RuntimeCalls);
        Assert.Equal(1, fixture.Codex.ModelCalls);
    }

    [Fact]
    public async Task SwitchingAwayAndBackStillInvalidatesOlderInitialization()
    {
        using var fixture = new Fixture();
        var pending = new TaskCompletionSource<IReadOnlyList<AiModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Codex.ModelsHandler = _ => pending.Task;
        var initialization = fixture.ViewModel.InitializeDefaultCodexAsync();
        fixture.ViewModel.SelectedAiProvider = MainWindowViewModel.QwenProvider;
        await fixture.ViewModel.AiModelCatalogTask;
        fixture.Codex.ModelsHandler = _ => Task.FromResult<IReadOnlyList<AiModel>>([new(LocalAiDefaults.PreferredModelId)]);
        fixture.ViewModel.SelectedAiProvider = MainWindowViewModel.CodexProvider;
        await fixture.ViewModel.AiModelCatalogTask;
        var statusAfterSwitch = fixture.ViewModel.AiRuntimeStatus;

        pending.SetResult([new("synthetic-late-model")]);
        await initialization.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(statusAfterSwitch, fixture.ViewModel.AiRuntimeStatus);
        Assert.Equal(LocalAiDefaults.PreferredModelId, Assert.Single(fixture.ViewModel.AiModels));
        Assert.Equal(LocalAiDefaults.PreferredModelId, fixture.ViewModel.SelectedAiModel);
    }

    [Fact]
    public async Task MissingTerraLeavesAlternativesAvailableForManualSelection()
    {
        using var fixture = new Fixture();
        fixture.Codex.ModelsHandler = _ => Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6.1-sol")]);

        await fixture.ViewModel.InitializeDefaultCodexAsync();

        Assert.Equal(MainWindowViewModel.CodexProvider, fixture.ViewModel.SelectedAiProvider);
        Assert.Equal("gpt-6.1-sol", Assert.Single(fixture.ViewModel.AiModels));
        Assert.Equal("gpt-6.1-terra", fixture.ViewModel.SelectedAiModel);
        Assert.Contains("请选择其他模型", fixture.ViewModel.AiRuntimeStatus);
        Assert.Equal(0, fixture.Codex.CompletionCalls);
        Assert.Equal(0, fixture.Qwen.ModelCalls);
        await ModelCatalogTestSupport.RefreshAsync(fixture.ViewModel);
        Assert.Equal("gpt-6.1-terra", fixture.ViewModel.SelectedAiModel);
        fixture.ViewModel.SelectedAiModel = "gpt-6.1-sol";
        await ModelCatalogTestSupport.RefreshAsync(fixture.ViewModel);
        Assert.Equal("gpt-6.1-sol", fixture.ViewModel.SelectedAiModel);
    }

    [Fact]
    public async Task AlreadyDisposedViewModelDoesNotReadAnyConfiguration()
    {
        using var fixture = new Fixture();
        fixture.ViewModel.Dispose();

        await fixture.ViewModel.InitializeDefaultCodexAsync();

        Assert.Equal(0, fixture.Qwen.ModelCalls);
        Assert.Equal(0, fixture.Codex.ModelCalls);
        Assert.Equal(0, fixture.CredentialDialogCalls);
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            Codex.ModelsHandler = _ => Task.FromResult<IReadOnlyList<AiModel>>([new(LocalAiDefaults.PreferredModelId)]);
            ViewModel = new(new LocalMessageQueryService(Store), [new GroupOptionViewModel("10001", "合成课程群")],
                new TimeRangeViewModel(Start, Start.AddDays(1), TimeZoneInfo.Utc, allowSampleFallback: false),
                liveSession: Session, aiClient: Codex,
                aiEvidenceBuilder: new LocalAiEvidenceBuilder(Session.ScopeManager, Store),
                ensureAiRuntime: _ => { RuntimeCalls++; return Task.CompletedTask; });
            ViewModel.ConfigureQwenProvider(Qwen,
                new FullReadAiService(Qwen, new FullReadPlanner(Session.ScopeManager, Store,
                    QwenAiDefaults.InputByteBudget, "阿里云千问")),
                _ => { CredentialDialogCalls++; return Task.FromResult(false); });
        }
        public Session Session { get; } = new();
        public Client Codex { get; } = new();
        public Client Qwen { get; } = new();
        public Store Store { get; } = new();
        public MainWindowViewModel ViewModel { get; }
        public int RuntimeCalls { get; private set; }
        public int CredentialDialogCalls { get; private set; }
        public void Dispose() => ViewModel.Dispose();
    }

    private sealed class Client : ILocalAiClient
    {
        public int ModelCalls { get; private set; }
        public int CompletionCalls { get; private set; }
        public CancellationToken LastModelToken { get; private set; }
        public Func<CancellationToken, Task<IReadOnlyList<AiModel>>>? ModelsHandler { get; set; }
        public Func<AiRequest, CancellationToken, Task<AiCompletion>>? CompletionHandler { get; set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
        {
            ModelCalls++;
            LastModelToken = cancellationToken;
            return ModelsHandler?.Invoke(cancellationToken) ??
                Task.FromResult<IReadOnlyList<AiModel>>([new(QwenAiDefaults.ModelId)]);
        }
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            CompletionCalls++;
            return CompletionHandler?.Invoke(request, cancellationToken) ??
                throw new InvalidOperationException("Startup must never invoke a completion.");
        }
    }

    private sealed class Store : IMessageQueryStore
    {
        public int Reads { get; private set; }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope)
        { Reads++; throw new InvalidOperationException("Startup must not read source text."); }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages()
        { Reads++; throw new InvalidOperationException("Startup must not read the archive."); }
    }

    private sealed class Session : ILiveDesktopSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged { add { } remove { } }
        public int SourceCalls { get; private set; }
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken)
        { SourceCalls++; throw new InvalidOperationException("Model initialization must not connect QQ."); }
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken)
        { SourceCalls++; throw new InvalidOperationException("Model initialization must not synchronize QQ."); }
        public void StopCollection() { }
    }
}
