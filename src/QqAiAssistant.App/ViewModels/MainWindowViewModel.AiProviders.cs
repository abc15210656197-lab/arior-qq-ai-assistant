using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    public const string CodexProvider = "Codex 订阅";
    public const string QwenProvider = "阿里云千问";
    private string _selectedAiProvider = CodexProvider;
    private string? _applicationAiProvider;
    private string? _preferredCodexModel;
    private readonly Dictionary<string, string> _lastModelByProvider = new(StringComparer.Ordinal);
    private ILocalAiClient? _codexClient;
    private FullReadAiService? _codexFullRead;
    private Func<CancellationToken, Task>? _codexEnsureRuntime;
    private ILocalAiClient? _directCodexClient;
    private FullReadAiService? _directCodexFullRead;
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
    public string AiRecipient => IsQwenProvider ? ApiConnection.Current?.BaseUri.Host ?? "API 服务" : "OpenAI";
    public string AiDataDisclosure => $"发送前自动同步缺口；本次选定会话和时间的全部已归档文本会提交给{AiRecipient}，超长分段全读。历史仍可能缺失。";
    public AsyncRelayCommand ConfigureQwenKeyCommand { get; private set; } = null!;
    public string SelectedAiProvider
    {
        get => _selectedAiProvider;
        set
        {
            if (_applicationAiProvider is null) SelectAiProvider(value, loadModels: true);
        }
    }

    internal void ApplyGlobalAiProvider(string provider, bool loadModels = true)
    {
        if (_disposed || !AiProviders.Contains(provider)) return;
        var firstAssignment = _applicationAiProvider is null;
        _applicationAiProvider = provider;
        if (firstAssignment) OnPropertyChanged(nameof(ComposerProviderChoices));
        if (!_aiBusy) SelectAiProvider(provider, loadModels);
        UpdateGlobalAiProviderSetting(provider);
    }

    private void ApplyAiProviderAfterOperation()
    {
        if (_applicationAiProvider is { } provider) SelectAiProvider(provider, loadModels: true);
    }

    private void SelectAiProvider(string value, bool loadModels)
    {
        if (_disposed || _aiBusy || value == _selectedAiProvider || !AiProviders.Contains(value)) return;
        if (_selectedAiModel is not null) _lastModelByProvider[_selectedAiProvider] = _selectedAiModel;
        _aiProviderSelectionVersion++;
        _aiModelCatalogCancellation?.Cancel();
        ResetScopeAppendSession();
        if (_applicationAiProvider is null) InvalidateLocalAiAnswer(clearHistory: true);
        _selectedAiProvider = value;
        _localAiClient = IsQwenProvider ? _qwenClient : _codexClient;
        _fullReadAiService = IsQwenProvider ? _qwenFullRead : _codexFullRead;
        _ensureAiRuntime = IsQwenProvider ? null : _codexEnsureRuntime;
        AiModels.Clear();
        _selectedAiModel = null;
        AiRuntimeStatus = IsQwenProvider ? "已选千问，检测连接后即可提问。" : "已选 Codex，检测连接后即可提问。";
        foreach (var property in new[] { nameof(SelectedAiProvider), nameof(IsQwenProvider), nameof(AiRecipient),
                     nameof(AiDataDisclosure), nameof(AiEffortLabel), nameof(SelectedAiModel), nameof(IsAiAvailable),
                     nameof(ModeBanner), nameof(HelpPrivacyText), nameof(AiProviderLabel) })
            OnPropertyChanged(property);
        ConfigureQwenKeyCommand?.NotifyCanExecuteChanged();
        RefreshLocalAiAvailability();
        if (loadModels) _ = StartAiModelCatalogLoad(startupDefault: _applicationAiProvider is not null);
    }

    /// <summary>
    /// Loads the startup provider's catalog without completing a question or changing credentials.
    /// </summary>
    public Task InitializeDefaultCodexAsync(CancellationToken startupCancellation = default)
        => InitializeActiveAiProviderAsync(startupCancellation);

    internal Task InitializeActiveAiProviderAsync(CancellationToken startupCancellation = default)
    {
        if (_disposed) return Task.CompletedTask;
        SelectAiProvider(_applicationAiProvider ?? CodexProvider, loadModels: false);
        return StartAiModelCatalogLoad(startupCancellation, startupDefault: true);
    }

    internal void ConfigurePreferredCodexModel(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId) || !AiRequestPolicy.IsModelId(modelId.Trim()))
        {
            _preferredCodexModel = null;
            return;
        }
        var normalized = modelId.Trim();
        _preferredCodexModel = normalized;
        _lastModelByProvider[CodexProvider] = normalized;
    }

    internal void ShowOfflineDefaultCodex()
    {
        if (_disposed || !IsLive) return;
        if (_applicationAiProvider == QwenProvider) return;
        SelectAiProvider(CodexProvider, loadModels: false);
        var fallback = _preferredCodexModel ?? LocalAiDefaults.PreferredModelId;
        SelectedAiModel = fallback;
        if (!AiModels.Contains(fallback) && !HasWorkspaceNotice)
            AiRuntimeStatus = $"默认使用 Codex · {CodexCliModelCatalog.GetDisplayName(fallback)}。检测连接后即可提问。";
    }

    private Task StartAiModelCatalogLoad(CancellationToken cancellationToken = default, bool startupDefault = false)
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
        var previousModel = SelectedAiModel ?? _lastModelByProvider.GetValueOrDefault(provider);
        if (startupDefault && (previousModel is null || _applicationAiProvider is null))
            previousModel = provider == QwenProvider
                ? ApiConnection.Current?.Model ?? QwenAiDefaults.ModelId
                : _preferredCodexModel ?? LocalAiDefaults.PreferredModelId;
        AiModels.Clear();
        _selectedAiModel = null;
        OnPropertyChanged(nameof(SelectedAiModel));
        var directClient = provider == CodexProvider ? _directCodexClient : null;
        AiRuntimeStatus = provider == QwenProvider ? "正在检测千问连接…" : "正在检测 Codex 连接…";
        SetConnectionState(provider, AiConnectionState.Checking);
        RefreshLocalAiAvailability();
        AiModelCatalogTask = LoadAiModelCatalogAsync(client, ensureRuntime, provider, providerVersion,
            version, previousModel, cancellation, directClient, startupDefault);
        return AiModelCatalogTask;
    }

    private async Task LoadAiModelCatalogAsync(ILocalAiClient client,
        Func<CancellationToken, Task>? ensureRuntime, string provider, long providerVersion,
        long version, string? previousModel, CancellationTokenSource cancellation,
        ILocalAiClient? directClient, bool startupDefault)
    {
        var token = cancellation.Token;
        bool IsCurrent() => !_disposed && !token.IsCancellationRequested &&
            version == _aiModelCatalogVersion && providerVersion == _aiProviderSelectionVersion &&
            SelectedAiProvider == provider && ReferenceEquals(_localAiClient, client);
        try
        {
            IReadOnlyList<AiModel> models;
            if (directClient is not null)
            {
                // Codex is one connection: the installed Codex CLI with its own ChatGPT login serves every model.
                models = await directClient.GetModelsAsync(token);
            }
            else
            {
                if (ensureRuntime is not null) await ensureRuntime(token);
                if (!IsCurrent()) return;
                models = await ReadProviderModelsAsync(client, token);
            }
            if (!IsCurrent()) return;
            if (provider == QwenProvider && (models.Any(model => !QwenAiDefaults.IsWorkspaceModel(model.Id)) ||
                models.Select(model => model.Id).Distinct(StringComparer.Ordinal).Count() != models.Count))
                throw new LocalAiException("invalid_models", "API 服务返回的模型列表无效。");
            if (models.Count == 0) throw new LocalAiException("invalid_models", "本机模型服务没有返回可用模型。");
            AiModels.Clear();
            foreach (var model in models) AiModels.Add(model.Id);
            if (provider == CodexProvider) SetLearningModels(AiModels);
            NotifyChatRoleModelCatalogChanged();
            var selected = previousModel is not null && (AiModels.Contains(previousModel) ||
                provider == CodexProvider && previousModel == LocalAiDefaults.PreferredModelId) ? previousModel :
                provider == CodexProvider && _preferredCodexModel is { } savedCodex && AiModels.Contains(savedCodex) ? savedCodex :
                provider == QwenProvider && ApiConnection.Current?.Model is { } saved && AiModels.Contains(saved) ? saved :
                provider == QwenProvider && AiModels.Contains(QwenAiDefaults.ModelId) ? QwenAiDefaults.ModelId :
                AiModels.Contains(LocalAiDefaults.PreferredModelId) ? LocalAiDefaults.PreferredModelId : AiModels.First();
            if (_selectedAiModel != selected) ResetScopeAppendForSettingsChange();
            _selectedAiModel = selected;
            OnPropertyChanged(nameof(SelectedAiModel));
            AiRuntimeStatus = AiModels.Contains(selected)
                ? $"已连接 · {models.Count} 个模型"
                : $"已连接 · 列表里没有 {selected}，请选择其他模型";
            SetConnectionState(provider, AiConnectionState.Connected, $"{models.Count} 个模型可用");
            // Micro-probe Structured Outputs capability for custom/unknown OpenAI-compatible endpoints
            // without blocking model catalog loading. Verified official endpoints return immediately.
            if (provider == QwenProvider && client is QwenAiClient qwenApiClient && !string.IsNullOrWhiteSpace(selected))
                _ = qwenApiClient.ProbeStructuredOutputAsync(selected, _lifetime.Token);
            if (WorkspaceNoticeMessage.Contains("模型", StringComparison.Ordinal) ||
                WorkspaceNoticeMessage.Contains("Codex", StringComparison.Ordinal) ||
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
            var selected = provider == CodexProvider && previousModel == LocalAiDefaults.PreferredModelId
                ? LocalAiDefaults.PreferredModelId : null;
            if (_selectedAiModel != selected) ResetScopeAppendForSettingsChange();
            _selectedAiModel = selected;
            OnPropertyChanged(nameof(SelectedAiModel));
            AiRuntimeStatus = exception is LocalAiException or CliProxyRuntimeException ? exception.Message :
                provider == QwenProvider ? "千问未能连接，请检查 API Key 或网络后重试。" : "Codex 未能连接，请确认已登录后重试。";
            SetConnectionState(provider, exception is LocalAiException { Code: "authentication_failed" or "credential_unavailable" }
                ? AiConnectionState.SignedOut : AiConnectionState.Failed, AiRuntimeStatus);
            SetWorkspaceNotice(AiRuntimeStatus);
            RefreshLocalAiAvailability();
        }
        finally
        {
            if (ReferenceEquals(_aiModelCatalogCancellation, cancellation)) _aiModelCatalogCancellation = null;
            cancellation.Dispose();
        }
    }

    private static async Task<IReadOnlyList<AiModel>> ReadProviderModelsAsync(ILocalAiClient client, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await client.GetModelsAsync(token); }
            catch (LocalAiException exception) when (exception.Code == "invalid_models" && attempt < 2)
            { await Task.Delay(TimeSpan.FromSeconds(attempt + 1), token); }
        }
    }

    public void ConfigureDirectCodexClient(ILocalAiClient client, FullReadAiService fullRead)
    {
        _directCodexClient = client ?? throw new ArgumentNullException(nameof(client));
        _directCodexFullRead = fullRead ?? throw new ArgumentNullException(nameof(fullRead));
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
                if (!await _configureQwenKey(_lifetime.Token)) return;
                if (IsQwenProvider) ResetScopeAppendForSettingsChange();
                NotifyConnectionCards();
                if (IsQwenProvider) await ConnectAiModelAsync();
            }
            catch (OperationCanceledException) { AiRuntimeStatus = "已取消，原有 Key 未改变。"; }
            catch (Exception) { AiRuntimeStatus = "API 连接未能安全保存。"; SetWorkspaceNotice(AiRuntimeStatus); }
        }, () => !_aiBusy && !_disposed);
        OnPropertyChanged(nameof(AiProviders));
        OnPropertyChanged(nameof(ConfigureQwenKeyCommand));
    }
}
