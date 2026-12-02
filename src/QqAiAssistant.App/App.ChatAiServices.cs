using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App;

public partial class App
{
    private (HarnessLocalAiClient Codex, FullReadAiService FullRead, Func<CancellationToken, Task> EnsureRuntime,
        Action<MainWindowViewModel, CodexCliAiClient> ConfigureAlternateProviders)
        CreateChatAiServices(FullReadPlanner planner, Func<Guid, bool> scopeIsActive,
            HarnessRuntimeHost host, string harnessToken, string materialToken)
    {
        // Each chat owns its facades and their model allowlists. The underlying transport,
        // gateway and material host are shared with the other chats.
        var codex = new HarnessLocalAiClient("codex", _aiClient!, _harnessGateway!, _harnessMaterials!,
            host, harnessToken, materialToken, scopeIsActive, () => true);
        var qwen = new HarnessLocalAiClient("qwen", _qwenClient!, _harnessGateway!, _harnessMaterials!,
            host, harnessToken, materialToken, scopeIsActive, IsQwenChatConfigured, readModels: GetQwenChatModelsAsync);
        Func<CancellationToken, Task> ensureRuntime = _aiRuntime!.EnsureRunningAsync;
        return (codex, new FullReadAiService(codex, planner, ensureRuntime), ensureRuntime, ConfigureAlternateProviders);

        void ConfigureAlternateProviders(MainWindowViewModel viewModel, CodexCliAiClient directCodex)
        {
            viewModel.ConfigureDirectCodexClient(directCodex, new FullReadAiService(directCodex,
                planner.ForProvider(FullReadPlanner.DefaultInputByteBudget, "OpenAI", stableMaterialPacking: true)));
            viewModel.ConfigureQwenProvider(qwen, new FullReadAiService(qwen,
                planner.ForProvider(QwenAiDefaults.InputByteBudget, "阿里云千问", stableMaterialPacking: true)),
                ConfigureQwenKeyAsync);
            viewModel.ConfigureDirectApiClient(_qwenClient!);
            viewModel.ConfigureCodexLogin(directCodex.RunInteractiveLoginAsync);
            viewModel.ConfigureCodexMaterialTools((generation, images, files, token) => CodexCliMaterialSession.OpenAsync(
                _harnessMaterials!, materialToken, generation, images, files, () => scopeIsActive(generation), token));
            viewModel.ConfigureQwenKeyState(IsQwenChatConfigured);
        }
    }
}
