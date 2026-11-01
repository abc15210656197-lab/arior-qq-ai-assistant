using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    public const string CodexProvider = "Codex 订阅";
    public const string QwenProvider = "阿里云千问";
    private string _selectedAiProvider = CodexProvider;
    private ILocalAiClient? _codexClient;
    private FullReadAiService? _codexFullRead;
    private Func<CancellationToken, Task>? _codexEnsureRuntime;
    private ILocalAiClient? _qwenClient;
    private FullReadAiService? _qwenFullRead;
    private Func<CancellationToken, Task<bool>>? _configureQwenKey;
    private long _aiProviderSelectionVersion;
    private CancellationTokenSource? _aiModelCatalogCancellation;
    private long _aiModelCatalogVersion;

    public Task AiModelCatalogTask { get; private set; } = Task.CompletedTask;

    public IReadOnlyList<string> AiProviders { get; private set; } = [CodexProvider];
    public bool IsQwenProvider => SelectedAiProvider == QwenProvider;
    public bool CanChangeAiProvider => !_aiBusy;
    public string AiRecipient => IsQwenProvider ? "阿里云千问" : "OpenAI";
    public string AiDataDisclosure => $"发送前自动同步缺口；本次选定会话和时间的全部已归档文本会提交给{AiRecipient}，超长分段全读。历史仍可能缺失。";
    public AsyncRelayCommand ConfigureQwenKeyCommand { get; private set; } = null!;
    public string SelectedAiProvider
    {
        get => _selectedAiProvider;
        set => SelectAiProvider(value, loadModels: true);
    }

    private void SelectAiProvider(string value, bool loadModels)
    {
        if (_disposed || value == _selectedAiProvider || !AiProviders.Contains(value)) return;
        _aiProviderSelectionVersion++;
        InvalidateLocalAiAnswer(clearHistory: true);
        _selectedAiProvider = value;
        _localAiClient = IsQwenProvider ? _qwenClient : _codexClient;
        _fullReadAiService = IsQwenProvider ? _qwenFullRead : _codexFullRead;
        _ensureAiRuntime = IsQwenProvider ? null : _codexEnsureRuntime;
        AiModels.Clear();
        _selectedAiModel = null;
        AiRuntimeStatus = IsQwenProvider
            ? "千问入口已选。先配置专用 Key，再连接模型；免费额度耗尽即停，不自动切换。"
            : "Codex 入口已选，请连接 / 刷新模型；使用订阅额度。";
        foreach (var property in new[] { nameof(SelectedAiProvider), nameof(IsQwenProvider), nameof(AiRecipient),
                     nameof(AiDataDisclosure), nameof(AiEffortLabel), nameof(SelectedAiModel), nameof(IsAiAvailable),
                     nameof(ModeBanner), nameof(HelpPrivacyText) })
            OnPropertyChanged(property);
        ConfigureQwenKeyCommand?.NotifyCanExecuteChanged();
        RefreshLocalAiAvailability();
        if (loadModels) _ = StartAiModelCatalogLoad();
    }

    /// <summary>
    /// Selects the approved startup provider and loads its local pinned configuration.
    /// This is not a completion, authentication probe, quota check or cloud-setting change.
    /// </summary>
    public async Task InitializeDefaultQwenAsync(CancellationToken startupCancellation = default)
    {
        if (_disposed || _qwenClient is null) return;
        SelectAiProvider(QwenProvider, loadModels: false);
        await StartAiModelCatalogLoad(startupCancellation, startupQwen: true);
    }

    private Task StartAiModelCatalogLoad(CancellationToken cancellationToken = default, bool startupQwen = false)
    {
        if (_disposed || _localAiClient is null) return Task.CompletedTask;
        _aiModelCatalogCancellation?.Cancel();
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        _aiModelCatalogCancellation = cancellation;
        var version = ++_aiModelCatalogVersion;
        var providerVersion = _aiProviderSelectionVersion;
        var provider = SelectedAiProvider;
        var client = _localAiClient;
        var ensureRuntime = _ensureAiRuntime;
        var previousModel = SelectedAiModel;
        AiModels.Clear();
        _selectedAiModel = null;
        OnPropertyChanged(nameof(SelectedAiModel));
        AiRuntimeStatus = startupQwen ? "正在载入本机千问配置；不发送消息、不检查云端额度。" :
            provider == QwenProvider ? "正在检查本机千问配置；不发送群消息。" :
                "正在连接本机订阅代理并读取模型；不发送群消息。";
        RefreshLocalAiAvailability();
        AiModelCatalogTask = LoadAiModelCatalogAsync(client, ensureRuntime, provider, providerVersion,
            version, previousModel, cancellation, startupQwen);
        return AiModelCatalogTask;
    }

    private async Task LoadAiModelCatalogAsync(ILocalAiClient client,
        Func<CancellationToken, Task>? ensureRuntime, string provider, long providerVersion,
        long version, string? previousModel, CancellationTokenSource cancellation, bool startupQwen)
    {
        var token = cancellation.Token;
        bool IsCurrent() => !_disposed && !token.IsCancellationRequested &&
            version == _aiModelCatalogVersion && providerVersion == _aiProviderSelectionVersion &&
            SelectedAiProvider == provider && ReferenceEquals(_localAiClient, client);
        try
        {
            if (ensureRuntime is not null) await ensureRuntime(token);
            if (!IsCurrent()) return;
            IReadOnlyList<AiModel> models;
            for (var attempt = 0; ; attempt++)
            {
                try { models = await client.GetModelsAsync(token); break; }
                catch (LocalAiException exception) when (exception.Code == "invalid_models" && attempt < 2)
                { await Task.Delay(TimeSpan.FromSeconds(attempt + 1), token); }
            }
            if (!IsCurrent()) return;
            if (provider == QwenProvider && (models.Any(model => !QwenAiDefaults.IsApprovedModel(model.Id)) ||
                models.Select(model => model.Id).Distinct(StringComparer.Ordinal).Count() != models.Count))
                throw new LocalAiException("model_not_listed", "千问已批准模型配置不可用。");
            if (models.Count == 0) throw new LocalAiException("invalid_models", "本机模型服务没有返回可用模型。");
            AiModels.Clear();
            foreach (var model in models) AiModels.Add(model.Id);
            var selected = previousModel is not null && AiModels.Contains(previousModel) ? previousModel :
                provider == QwenProvider && AiModels.Contains(QwenAiDefaults.ModelId) ? QwenAiDefaults.ModelId :
                AiModels.Contains(LocalAiDefaults.PreferredModelId) ? LocalAiDefaults.PreferredModelId : AiModels.First();
            _selectedAiModel = selected;
            OnPropertyChanged(nameof(SelectedAiModel));
            AiRuntimeStatus = provider == QwenProvider
                ? $"已载入 {selected}；Key 有效性和免费额度以真实请求为准。免费额度耗尽即停，不自动切换。"
                : $"已连接 {selected}。已读取 {models.Count} 个模型，以实际回答为准；消耗 Codex 订阅额度。" +
                    (!AiModels.Contains(LocalAiDefaults.PreferredModelId) ? $" 当前列表没有 {LocalAiDefaults.PreferredModelId}，请确认所选模型。" : string.Empty);
            if (WorkspaceNoticeMessage.Contains("模型", StringComparison.Ordinal) ||
                WorkspaceNoticeMessage.Contains("AI", StringComparison.Ordinal) ||
                WorkspaceNoticeMessage.Contains("授权", StringComparison.Ordinal) ||
                WorkspaceNoticeMessage.Contains("千问", StringComparison.Ordinal))
                SetWorkspaceNotice(string.Empty, isError: false);
            RefreshLocalAiAvailability();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!IsCurrent()) return;
            AiModels.Clear();
            _selectedAiModel = null;
            OnPropertyChanged(nameof(SelectedAiModel));
            AiRuntimeStatus = startupQwen
                ? "千问本机配置未就绪；可点当前提示进入模型设置，检查或配置专用 Key。未发送消息，未切换服务。"
                : exception is LocalAiException or CliProxyRuntimeException ? exception.Message :
                    "本机模型服务未就绪。可重试连接；首次使用 Codex 订阅时请本人完成订阅登录。已有归档和原文搜索不受影响。";
            SetWorkspaceNotice(AiRuntimeStatus);
            RefreshLocalAiAvailability();
        }
        finally
        {
            if (ReferenceEquals(_aiModelCatalogCancellation, cancellation)) _aiModelCatalogCancellation = null;
            cancellation.Dispose();
        }
    }

    public void ConfigureQwenProvider(ILocalAiClient client, FullReadAiService fullRead,
        Func<CancellationToken, Task<bool>> configureKey)
    {
        _codexClient = _localAiClient;
        _codexFullRead = _fullReadAiService;
        _codexEnsureRuntime = _ensureAiRuntime;
        _qwenClient = client;
        _qwenFullRead = fullRead;
        _configureQwenKey = configureKey;
        AiProviders = [CodexProvider, QwenProvider];
        ConfigureQwenKeyCommand = new AsyncRelayCommand(async () =>
        {
            if (_configureQwenKey is null) return;
            try
            {
                if (await _configureQwenKey(_lifetime.Token)) await ConnectAiModelAsync();
            }
            catch (OperationCanceledException) { AiRuntimeStatus = "千问配置已取消，已有凭据未改变。"; }
            catch (Exception) { AiRuntimeStatus = "千问 Key 未能安全保存；未调用模型。"; SetWorkspaceNotice(AiRuntimeStatus); }
        }, () => IsQwenProvider && !_aiBusy && !_disposed);
        OnPropertyChanged(nameof(AiProviders));
        OnPropertyChanged(nameof(ConfigureQwenKeyCommand));
    }
}
