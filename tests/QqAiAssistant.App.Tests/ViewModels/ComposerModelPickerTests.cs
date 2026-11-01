using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class ComposerModelPickerTests
{
    [Fact]
    public async Task PickerOpensOnOverviewAndUsesOnlyTheSelectedProvidersCatalogWithoutSendingAQuestion()
    {
        var codex = new Client(["gpt-6.1-sol", "gpt-6-astra"]);
        var qwen = new Client([QwenAiDefaults.ModelId]);
        using var vm = Create(codex, qwen);
        vm.OpenComposerModelPicker();
        await ModelCatalogTestSupport.RefreshAsync(vm);
        Assert.True(vm.IsComposerModelOverviewVisible);
        Assert.False(vm.IsComposerModelListVisible);
        Assert.Equal(vm.AiProviders, vm.ComposerProviderChoices.Select(choice => choice.Label));
        Assert.Equal(codex.Models, vm.ComposerModelChoices.Select(choice => choice.Label));
        vm.OpenComposerModelListCommand.Execute(null);
        Assert.True(vm.IsComposerModelListVisible);
        Assert.False(vm.IsComposerModelOverviewVisible);
        var staleCodexChoice = vm.ComposerModelChoices[0];
        vm.ComposerProviderChoices.Single(choice => choice.Label == MainWindowViewModel.QwenProvider).SelectCommand.Execute(null);
        await vm.AiModelCatalogTask;
        Assert.Equal(MainWindowViewModel.QwenProvider, vm.SelectedAiProvider);
        Assert.Equal(QwenAiDefaults.ModelId, Assert.Single(vm.ComposerModelChoices).Label);
        Assert.False(staleCodexChoice.SelectCommand.CanExecute(null));
        staleCodexChoice.SelectCommand.Execute(null);
        Assert.Equal(QwenAiDefaults.ModelId, vm.SelectedAiModel);
        Assert.True(vm.IsComposerModelListVisible);
        Assert.Equal(0, codex.Completions + qwen.Completions);
    }

    [Fact]
    public async Task SelectingALoadedModelReturnsToTheStrengthOverviewAndPreservesTheUnsentDraft()
    {
        var codex = new Client(["gpt-6.1-sol", "gpt-6-astra"]);
        using var vm = Create(codex, new([QwenAiDefaults.ModelId]));
        await ModelCatalogTestSupport.RefreshAsync(vm);
        vm.AiQuestion = "这份中文草稿尚未发送😀";
        vm.OpenComposerModelPicker();
        vm.OpenComposerModelListCommand.Execute(null);
        vm.ComposerModelChoices.Single(choice => choice.Label == "gpt-6-astra").SelectCommand.Execute(null);
        Assert.Equal("gpt-6-astra", vm.SelectedAiModel);
        Assert.True(vm.IsComposerModelOverviewVisible);
        Assert.Equal("这份中文草稿尚未发送😀", vm.AiQuestion);
        Assert.Equal(4, vm.ComposerReasoningMaximum);
        Assert.Equal(0, vm.ComposerReasoningIndex);
        Assert.Equal(0, codex.Completions);
        Assert.Empty(vm.ChatTurns);
    }

    [Fact]
    public async Task SliderPositionsExactlyMatchSupportedEffortsAndRestoreEachProvidersSavedChoice()
    {
        using var vm = Create(new(["gpt-6.1-sol"]), new([QwenAiDefaults.ModelId]));
        vm.OpenComposerModelPicker();
        await ModelCatalogTestSupport.RefreshAsync(vm);
        var saved = AiReasoningPreferenceState.Empty;
        vm.ConfigureAiReasoningPreferences(saved, value => saved = value);
        for (var index = 0; index <= vm.ComposerReasoningMaximum; index++)
        {
            vm.ComposerReasoningIndex = index;
            Assert.Equal(vm.AiReasoningOptions[index].Value, vm.SelectedAiReasoningOption!.Value);
        }
        Assert.Equal("max", vm.SelectedAiReasoningOption!.Value);
        vm.ComposerProviderChoices.Single(choice => choice.Label == MainWindowViewModel.QwenProvider).SelectCommand.Execute(null);
        await vm.AiModelCatalogTask;
        Assert.Equal(3, vm.ComposerReasoningMaximum);
        Assert.Equal("none", vm.SelectedAiReasoningOption!.Value);
        vm.ComposerReasoningIndex = 3;
        Assert.Equal("xhigh", vm.SelectedAiReasoningOption!.Value);
        Assert.Equal("xhigh", saved.Selections["qwen|" + QwenAiDefaults.ModelId]);
        vm.ComposerProviderChoices.Single(choice => choice.Label == MainWindowViewModel.CodexProvider).SelectCommand.Execute(null);
        await vm.AiModelCatalogTask;
        Assert.Equal("max", vm.SelectedAiReasoningOption!.Value);
        Assert.Equal(4, vm.ComposerReasoningIndex);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-1)]
    [InlineData(100)]
    public async Task InvalidSliderValuesCannotSelectAnUnsupportedReasoningEffort(double value)
    {
        using var vm = Create(new(["gpt-6.1-sol"]), new([QwenAiDefaults.ModelId]));
        vm.OpenComposerModelPicker();
        await ModelCatalogTestSupport.RefreshAsync(vm);
        vm.ComposerReasoningIndex = value;
        Assert.Equal("low", vm.SelectedAiReasoningOption!.Value);
        Assert.Equal(0, vm.ComposerReasoningIndex);
    }

    [Fact]
    public async Task AModelWithOnlyOneVerifiedEffortCannotGainInventedSliderStops()
    {
        using var vm = Create(new(["synthetic-approved-unknown-model"]), new([QwenAiDefaults.ModelId]));
        vm.OpenComposerModelPicker();
        await ModelCatalogTestSupport.RefreshAsync(vm);
        Assert.Single(vm.AiReasoningOptions);
        Assert.Equal(0, vm.ComposerReasoningMaximum);
        Assert.False(vm.CanChangeAiReasoning);
        vm.ComposerReasoningIndex = 2;
        Assert.Equal("low", vm.SelectedAiReasoningOption!.Value);
    }

    [Fact]
    public async Task CatalogAndReasoningUpdatesNotifyTheOpenPickerAndDisposalDisablesItsCapturedCommands()
    {
        var vm = Create(new(["gpt-6.1-sol"]), new([QwenAiDefaults.ModelId]));
        vm.OpenComposerModelPicker();
        var notifications = new List<string>();
        vm.PropertyChanged += (_, args) => notifications.Add(args.PropertyName ?? "");
        await ModelCatalogTestSupport.RefreshAsync(vm);
        vm.SelectedAiReasoningOption = vm.AiReasoningOptions[^1];
        Assert.Contains(nameof(vm.ComposerModelChoices), notifications);
        Assert.Contains(nameof(vm.ComposerReasoningIndex), notifications);
        var model = vm.ComposerModelChoices[0];
        var provider = vm.ComposerProviderChoices[0];
        vm.Dispose();
        Assert.False(model.SelectCommand.CanExecute(null));
        Assert.False(provider.SelectCommand.CanExecute(null));
        Assert.False(vm.OpenComposerModelListCommand.CanExecute(null));
        model.SelectCommand.Execute(null);
        provider.SelectCommand.Execute(null);
        vm.OpenComposerModelPicker();
    }

    private static MainWindowViewModel Create(Client codex, Client qwen)
    {
        var store = new Store();
        var session = new Session();
        var start = DateTimeOffset.Parse("2026-10-27T00:00:00Z");
        var vm = new MainWindowViewModel(new LocalMessageQueryService(store), [],
            new(start, start.AddDays(1), TimeZoneInfo.Utc, allowSampleFallback: false),
            liveSession: session, aiClient: codex,
            aiEvidenceBuilder: new LocalAiEvidenceBuilder(session.ScopeManager, store));
        vm.ConfigureQwenProvider(qwen, new FullReadAiService(qwen, new FullReadPlanner(new ActiveQueryScopeManager(), store)),
            _ => Task.FromResult(false));
        return vm;
    }
    private sealed class Client(string[] models) : ILocalAiClient
    {
        internal string[] Models => models;
        internal int Completions;
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>(models.Select(model => new AiModel(model)).ToArray());
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        { Completions++; throw new InvalidOperationException("Changing a model or strength cannot send a question."); }
    }
    private sealed class Store : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Model selection must not read user messages.");
    }
    private sealed class Session : ILiveDesktopSession
    {
        public ActiveQueryScopeManager ScopeManager { get; } = new();
        public event Action<DesktopSessionStatus>? StatusChanged { add { } remove { } }
        public Task<IReadOnlyList<DesktopGroup>> ConnectAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Model selection cannot connect QQ.");
        public Task SynchronizeAsync(IReadOnlyList<DesktopCollectionChoice> groups,
            DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Model selection cannot synchronize QQ.");
        public void StopCollection() { }
    }
}
