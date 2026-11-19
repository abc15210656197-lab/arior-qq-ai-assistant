using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.App;

public partial class App
{
    private void ConfigureChatAiProvider(MainWindowViewModel viewModel, ClientPreferences preferences)
    {
        viewModel.ConfigureGlobalAiProviderSettings(SwitchGlobalAiProviderAsync);
        viewModel.ApplyGlobalAiProvider(preferences.GlobalAiProvider, loadModels: false);
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.SelectedAiModel)) RememberApiModel(viewModel);
        };
    }

    private async Task<bool> SwitchGlobalAiProviderAsync(string provider, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_chatShutdownStarted || _clientPreferences is not { } preferences || _academicWorkflow is not { } workflow)
            return false;
        var previous = preferences.GlobalAiProvider;
        var useQwen = provider == MainWindowViewModel.QwenProvider;
        if (useQwen && !IsQwenChatConfigured())
        {
            if (!await ConfigureQwenKeyAsync(token) || !IsQwenChatConfigured()) return false;
            token.ThrowIfCancellationRequested();
            if (_chatShutdownStarted) return false;
        }
        if (useQwen)
        {
            using var verification = CancellationTokenSource.CreateLinkedTokenSource(token);
            verification.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                // Listing the service's models confirms the address and key without spending a reply.
                await _qwenClient!.GetModelsAsync(verification.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new LocalAiException("timeout", "API 连接验证超时，请稍后重试。");
            }
            token.ThrowIfCancellationRequested();
        }
        if (provider == previous) return true;

        preferences.SaveGlobalAiProvider(provider);
        try
        {
            workflow.SelectProviderRecipient(useQwen);
        }
        catch
        {
            preferences.SaveGlobalAiProvider(previous);
            throw;
        }
        _primaryChatViewModel?.ApplyGlobalAiProvider(provider);
        foreach (var entry in _chatThreads)
        {
            if (!ReferenceEquals(entry.ViewModel, _primaryChatViewModel)) entry.ViewModel.ApplyGlobalAiProvider(provider);
        }
        return true;
    }

    private bool HasQwenWorkspaceCredential()
    {
        try { return _qwenCredentials?.IsConfigured == true; }
        catch (QwenCredentialException) { return false; }
    }
}
