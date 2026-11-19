using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private string _globalAiProvider = CodexProvider;
    private bool _changingGlobalAiProvider;
    private string _globalAiProviderStatus = string.Empty;

    public bool IsGlobalCodexProvider => _globalAiProvider == CodexProvider;
    public bool IsGlobalQwenProvider => _globalAiProvider == QwenProvider;
    public bool HasGlobalAiProviderSettings => UseGlobalCodexCommand is not null;
    public string GlobalQwenBackgroundModelLabel => $"API · {ApiConnection.Current?.Model ?? "未选择模型"}";
    public string GlobalAiProviderStatus
    {
        get => _globalAiProviderStatus;
        private set => SetProperty(ref _globalAiProviderStatus, value);
    }
    public AsyncRelayCommand? UseGlobalCodexCommand { get; private set; }
    public AsyncRelayCommand? UseGlobalQwenCommand { get; private set; }

    internal void ConfigureGlobalAiProviderSettings(Func<string, CancellationToken, Task<bool>> switchProvider)
    {
        UseGlobalCodexCommand = new(() => SwitchAsync(CodexProvider), () => !_changingGlobalAiProvider && !_disposed);
        UseGlobalQwenCommand = new(() => SwitchAsync(QwenProvider), () => !_changingGlobalAiProvider && !_disposed);
        OnPropertyChanged(nameof(UseGlobalCodexCommand));
        OnPropertyChanged(nameof(UseGlobalQwenCommand));
        OnPropertyChanged(nameof(HasGlobalAiProviderSettings));

        async Task SwitchAsync(string provider)
        {
            if (provider == _globalAiProvider && provider != QwenProvider) return;
            _changingGlobalAiProvider = true;
            GlobalAiProviderStatus = string.Empty;
            NotifyCommands();
            try
            {
                var changed = await switchProvider(provider, _lifetime.Token);
                if (_disposed) return;
                if (changed)
                {
                    UpdateGlobalAiProviderSetting(provider);
                }
                else if (provider == QwenProvider) GlobalAiProviderStatus = "需要先设置 API 接口地址和 Key。";
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (LocalAiException error)
            {
                // Also in the workspace notice: a switch started from the composer must not fail out of sight.
                if (!_disposed) { GlobalAiProviderStatus = error.Message; SetWorkspaceNotice(error.Message); }
            }
            catch (Exception)
            {
                if (!_disposed) { GlobalAiProviderStatus = "模型服务切换失败，请稍后重试。"; SetWorkspaceNotice(GlobalAiProviderStatus); }
            }
            finally
            {
                _changingGlobalAiProvider = false;
                NotifyCommands();
            }
        }

        void NotifyCommands()
        {
            UseGlobalCodexCommand?.NotifyCanExecuteChanged();
            UseGlobalQwenCommand?.NotifyCanExecuteChanged();
        }
    }

    internal void UpdateGlobalAiProviderSetting(string provider)
    {
        if (_disposed || provider == _globalAiProvider) return;
        _globalAiProvider = provider;
        GlobalAiProviderStatus = string.Empty;
        OnPropertyChanged(nameof(IsGlobalCodexProvider));
        OnPropertyChanged(nameof(IsGlobalQwenProvider));
        OnPropertyChanged(nameof(ComposerProviderChoices));
        NotifyConnectionCards();
    }
}
