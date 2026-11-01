using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

/// <summary>Synthetic startup configuration only; no credentials, QQ, network or completion.</summary>
public sealed class DefaultQwenStartupTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");

    [Fact]
    public async Task StartupSelectsPinnedQwenClientWithoutStartingCodexOrAskingAnything()
    {
        using var fixture = new Fixture();
        await fixture.ViewModel.InitializeDefaultQwenAsync();

        Assert.Equal(MainWindowViewModel.QwenProvider, fixture.ViewModel.SelectedAiProvider);
        Assert.Equal(QwenAiDefaults.ModelId, fixture.ViewModel.SelectedAiModel);
        Assert.Equal(QwenAiDefaults.ModelId, Assert.Single(fixture.ViewModel.AiModels));
        Assert.Equal(1, fixture.Qwen.ModelCalls);
        Assert.Equal(0, fixture.Codex.ModelCalls);
        Assert.Equal(0, fixture.Qwen.CompletionCalls);
        Assert.Equal(0, fixture.Codex.CompletionCalls);
        Assert.Equal(0, fixture.RuntimeCalls);
        Assert.Equal(0, fixture.CredentialDialogCalls);
        Assert.Equal(0, fixture.Store.Reads);
        Assert.Equal(0, fixture.Session.SourceCalls);
        Assert.Empty(fixture.ViewModel.ChatTurns);
        Assert.False(fixture.ViewModel.IsAiBusy);
        Assert.Contains("免费额度耗尽即停", fixture.ViewModel.AiRuntimeStatus);
        Assert.Contains("Key 有效性和免费额度以真实请求为准", fixture.ViewModel.AiRuntimeStatus);
    }

    [Fact]
    public async Task MissingCredentialStaysOnQwenAndSuggestsSettingsWithoutFallbackOrDialog()
    {
        using var fixture = new Fixture();
        fixture.Qwen.ModelsHandler = _ => Task.FromException<IReadOnlyList<AiModel>>(
            new LocalAiException("credential_unavailable", "unsafe synthetic credential detail"));

        await fixture.ViewModel.InitializeDefaultQwenAsync();

        Assert.Equal(MainWindowViewModel.QwenProvider, fixture.ViewModel.SelectedAiProvider);
        Assert.Null(fixture.ViewModel.SelectedAiModel);
        Assert.Empty(fixture.ViewModel.AiModels);
        Assert.Contains("可点当前提示进入模型设置", fixture.ViewModel.AiRuntimeStatus);
        Assert.True(fixture.ViewModel.HasWorkspaceNotice);
        Assert.True(fixture.ViewModel.CanOpenModelSettingsFromNotice);
        Assert.DoesNotContain("unsafe", fixture.ViewModel.AiRuntimeStatus);
        Assert.Equal(0, fixture.Codex.ModelCalls);
        Assert.Equal(0, fixture.Codex.CompletionCalls);
        Assert.Equal(0, fixture.Qwen.CompletionCalls);
        Assert.Equal(0, fixture.RuntimeCalls);
        Assert.Equal(0, fixture.CredentialDialogCalls);
    }

    [Fact]
    public async Task DisposingCancelsInitializationAndRejectsLateModelResult()
    {
        using var fixture = new Fixture();
        var pending = new TaskCompletionSource<IReadOnlyList<AiModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Qwen.ModelsHandler = _ => pending.Task;
        var initialization = fixture.ViewModel.InitializeDefaultQwenAsync();
        Assert.False(initialization.IsCompleted);

        fixture.ViewModel.Dispose();
        Assert.True(fixture.Qwen.LastModelToken.IsCancellationRequested);
        pending.SetResult([new(QwenAiDefaults.ModelId)]);
        await initialization.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Empty(fixture.ViewModel.AiModels);
        Assert.Null(fixture.ViewModel.SelectedAiModel);
        Assert.Equal(0, fixture.Qwen.CompletionCalls);
    }

    [Fact]
    public async Task LateQwenInitializationCannotOverwriteExplicitProviderSwitch()
    {
        using var fixture = new Fixture();
        var pending = new TaskCompletionSource<IReadOnlyList<AiModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Qwen.ModelsHandler = _ => pending.Task;
        var initialization = fixture.ViewModel.InitializeDefaultQwenAsync();

        fixture.ViewModel.SelectedAiProvider = MainWindowViewModel.CodexProvider;
        await fixture.ViewModel.AiModelCatalogTask;
        var statusAfterSwitch = fixture.ViewModel.AiRuntimeStatus;
        pending.SetResult([new(QwenAiDefaults.ModelId)]);
        await initialization.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(MainWindowViewModel.CodexProvider, fixture.ViewModel.SelectedAiProvider);
        Assert.Equal(statusAfterSwitch, fixture.ViewModel.AiRuntimeStatus);
        Assert.Equal(LocalAiDefaults.PreferredModelId, Assert.Single(fixture.ViewModel.AiModels));
        Assert.Equal(1, fixture.RuntimeCalls);
        Assert.Equal(1, fixture.Codex.ModelCalls);
    }

    [Fact]
    public async Task SwitchingAwayAndBackStillInvalidatesOlderInitialization()
    {
        using var fixture = new Fixture();
        var pending = new TaskCompletionSource<IReadOnlyList<AiModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Qwen.ModelsHandler = _ => pending.Task;
        var initialization = fixture.ViewModel.InitializeDefaultQwenAsync();
        fixture.ViewModel.SelectedAiProvider = MainWindowViewModel.CodexProvider;
        await fixture.ViewModel.AiModelCatalogTask;
        fixture.Qwen.ModelsHandler = _ => Task.FromResult<IReadOnlyList<AiModel>>([new(QwenAiDefaults.ModelId)]);
        fixture.ViewModel.SelectedAiProvider = MainWindowViewModel.QwenProvider;
        await fixture.ViewModel.AiModelCatalogTask;
        var statusAfterSwitch = fixture.ViewModel.AiRuntimeStatus;

        pending.SetResult([new(QwenAiDefaults.ModelId)]);
        await initialization.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(statusAfterSwitch, fixture.ViewModel.AiRuntimeStatus);
        Assert.Equal(QwenAiDefaults.ModelId, Assert.Single(fixture.ViewModel.AiModels));
        Assert.Equal(QwenAiDefaults.ModelId, fixture.ViewModel.SelectedAiModel);
    }

    [Fact]
    public async Task UnpinnedModelCannotBeActivatedAsTheStartupModel()
    {
        using var fixture = new Fixture();
        fixture.Qwen.ModelsHandler = _ => Task.FromResult<IReadOnlyList<AiModel>>([new("synthetic-unapproved-model")]);

        await fixture.ViewModel.InitializeDefaultQwenAsync();

        Assert.Equal(MainWindowViewModel.QwenProvider, fixture.ViewModel.SelectedAiProvider);
        Assert.Empty(fixture.ViewModel.AiModels);
        Assert.Null(fixture.ViewModel.SelectedAiModel);
        Assert.Equal(0, fixture.Qwen.CompletionCalls);
        Assert.Equal(0, fixture.Codex.ModelCalls);
    }

    [Fact]
    public async Task AlreadyDisposedViewModelDoesNotReadAnyConfiguration()
    {
        using var fixture = new Fixture();
        fixture.ViewModel.Dispose();

        await fixture.ViewModel.InitializeDefaultQwenAsync();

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
