using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class ReasoningViewModelTests
{
    [Fact]
    public async Task ChoicesAreIndependentAndRestoreAfterRecreatingTheViewModel()
    {
        using var vm = Create();
        AiReasoningPreferenceState saved = AiReasoningPreferenceState.Empty;
        vm.ConfigureAiReasoningPreferences(saved, state => saved = state);
        vm.SelectedAiModel = "gpt-6.1-sol";
        Assert.Equal("low", vm.SelectedAiReasoningOption!.Value);
        vm.SelectedAiReasoningOption = vm.AiReasoningOptions.Single(x => x.Value == "high");
        vm.SelectedAiModel = "gpt-6-luna";
        Assert.Equal("low", vm.SelectedAiReasoningOption!.Value);
        vm.SelectedAiModel = "gpt-6.1-sol";
        Assert.Equal("high", vm.SelectedAiReasoningOption!.Value);
        vm.SelectedAiProvider = MainWindowViewModel.QwenProvider;
        await vm.AiModelCatalogTask;
        Assert.Equal("none", vm.SelectedAiReasoningOption!.Value);
        vm.SelectedAiReasoningOption = vm.AiReasoningOptions.Single(x => x.Value == "xhigh");
        Assert.Equal("xhigh", saved.Selections["qwen|qwen3.8-max"]);
        Assert.Equal("high", saved.Selections["codex|gpt-6.1-sol"]);

        using var restored = Create();
        restored.ConfigureAiReasoningPreferences(AiReasoningPreferences.Decode(AiReasoningPreferences.Encode(saved)), null);
        restored.SelectedAiModel = "gpt-6.1-sol";
        Assert.Equal("high", restored.SelectedAiReasoningOption!.Value);
        restored.SelectedAiProvider = MainWindowViewModel.QwenProvider;
        await restored.AiModelCatalogTask;
        Assert.Equal("xhigh", restored.SelectedAiReasoningOption!.Value);
        Assert.Empty(restored.ChatTurns);
    }

    [Fact]
    public void UnsupportedStoredAndUserValuesCannotBecomeTheSelectedEffort()
    {
        using var vm = Create();
        vm.ConfigureAiReasoningPreferences(new(new Dictionary<string, string> { ["codex|gpt-6.1-sol"] = "none" }), null);
        vm.SelectedAiModel = "gpt-6.1-sol";
        Assert.Equal("low", vm.SelectedAiReasoningOption!.Value);
        Assert.Contains("不适用", vm.AiReasoningPreferenceStatus);
        vm.SelectedAiReasoningOption = new("ultra", "不支持");
        Assert.Equal("low", vm.SelectedAiReasoningOption!.Value);
        vm.SelectedAiModel = "unknown-model";
        Assert.False(vm.CanChangeAiReasoning);
        Assert.Single(vm.AiReasoningOptions);
    }

    [Fact]
    public void FailedPreferenceSaveKeepsCurrentChoiceAndReportsTheFailure()
    {
        using var vm = Create();
        vm.ConfigureAiReasoningPreferences(AiReasoningPreferenceState.Empty, _ => throw new IOException());
        vm.SelectedAiModel = "gpt-6.1-sol";
        vm.SelectedAiReasoningOption = vm.AiReasoningOptions.Single(x => x.Value == "high");
        Assert.Equal("high", vm.SelectedAiReasoningOption!.Value);
        Assert.Contains("未能保存", vm.AiReasoningPreferenceStatus);
    }

    private static MainWindowViewModel Create()
    {
        var store = new Store();
        var start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");
        var vm = new MainWindowViewModel(new LocalMessageQueryService(store), [],
            new TimeRangeViewModel(start, start.AddDays(1), TimeZoneInfo.Utc, allowSampleFallback: false), aiClient: new Client(false));
        var qwen = new Client(true);
        vm.ConfigureQwenProvider(qwen, new FullReadAiService(qwen, new FullReadPlanner(new ActiveQueryScopeManager(), store)),
            _ => Task.FromResult(false));
        return vm;
    }
    private sealed class Client(bool qwen) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new(qwen ? QwenAiDefaults.ModelId : "gpt-6.1-sol")]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Changing reasoning must not call completions.");
    }
    private sealed class Store : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Reasoning preferences must not read messages.");
    }
}
