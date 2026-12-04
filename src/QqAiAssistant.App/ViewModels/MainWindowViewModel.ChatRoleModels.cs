using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.ViewModels;

public sealed record AiRoleProviderChoice(string Value, string Label);

public sealed partial class MainWindowViewModel
{
    private ILocalAiClient? _directApiClient;
    private AiRoleModelSetting _chatRoutingModelSetting = AiRoleModelSetting.DefaultFastRole;
    private AiRoleModelSetting _chatAcademicImportModelSetting = AiRoleModelSetting.DefaultFastRole;
    private string _chatRoutingModelText = AiRoleModelSetting.DefaultFastRole.ModelId ?? string.Empty;
    private string _chatAcademicImportModelText = AiRoleModelSetting.DefaultFastRole.ModelId ?? string.Empty;
    private IReadOnlyList<string>? _chatRoutingModelOptionsCache;
    private IReadOnlyList<string>? _chatAcademicImportModelOptionsCache;
    private Func<AiRoleModelSetting, AiRoleModelSetting, Task>? _saveChatRoleModels;
    private AiRoleModelSetting _savedChatRoutingModel = AiRoleModelSetting.DefaultFastRole;
    private AiRoleModelSetting _savedChatAcademicImportModel = AiRoleModelSetting.DefaultFastRole;
    private long _chatRoleSaveVersion;
    private long _chatRoleCommittedVersion;
    private string _chatRoleModelsStatus = string.Empty;
    private RelayCommand? _saveChatRoleModelsCommand;
    private RelayCommand? _resetChatRoleModelsCommand;

    public IReadOnlyList<AiRoleProviderChoice> ChatRoleProviderChoices { get; } =
    [
        new(AiRoleModelSetting.FollowProvider, "跟随当前主服务"),
        new(AiRoleModelSetting.CodexProviderKey, "Codex 订阅"),
        new(AiRoleModelSetting.ApiProviderKey, "API Key 服务")
    ];

    internal AiRoleModelSetting ChatRoutingModelSetting => _chatRoutingModelSetting;
    internal AiRoleModelSetting ChatAcademicImportModelSetting => _chatAcademicImportModelSetting;

    public string ChatRoutingProvider
    {
        get => _chatRoutingModelSetting.Provider;
        set
        {
            var normalized = value is AiRoleModelSetting.CodexProviderKey or AiRoleModelSetting.ApiProviderKey
                ? value : AiRoleModelSetting.FollowProvider;
            if (_chatRoutingModelSetting.Provider == normalized) return;
            var nextModel = DefaultModelForRoleProvider(normalized, _chatRoutingModelSetting.ModelId);
            var nextEffort = CoerceRoleEffort(normalized, nextModel, _chatRoutingModelSetting.ReasoningEffort);
            _chatRoutingModelSetting = AiRoleModelSetting.Normalize(normalized, nextModel, nextEffort);
            _chatRoutingModelText = _chatRoutingModelSetting.ModelId ?? string.Empty;
            _chatRoutingModelOptionsCache = null;
            NotifyChatRoutingRoleChanged(refreshModelOptions: true);
        }
    }

    public string ChatRoutingModelId
    {
        get => _chatRoutingModelText;
        set
        {
            var raw = value ?? string.Empty;
            if (string.Equals(_chatRoutingModelText, raw, StringComparison.Ordinal)) return;
            _chatRoutingModelText = raw;
            var trimmed = string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
            var nextEffort = CoerceRoleEffort(_chatRoutingModelSetting.Provider, trimmed, _chatRoutingModelSetting.ReasoningEffort);
            _chatRoutingModelSetting = _chatRoutingModelSetting with { ModelId = trimmed, ReasoningEffort = nextEffort };
            // Never refresh ItemsSource (ChatRoutingModelOptions) during text entry or WPF resets the editable ComboBox caret/text.
            NotifyChatRoutingRoleChanged(refreshModelOptions: false);
        }
    }

    public string ChatRoutingEffort
    {
        get => _chatRoutingModelSetting.ReasoningEffort ?? "none";
        set
        {
            if (string.IsNullOrWhiteSpace(value) || _chatRoutingModelSetting.ReasoningEffort == value) return;
            if (!ReasoningEffortPolicy.IsCapturedValue(value)) return;
            _chatRoutingModelSetting = _chatRoutingModelSetting with { ReasoningEffort = value };
            OnPropertyChanged(nameof(ChatRoutingEffort));
        }
    }

    public IReadOnlyList<string> ChatRoutingModelOptions =>
        _chatRoutingModelOptionsCache ??= GetRoleModelSuggestions(_chatRoutingModelSetting.Provider);
    public IReadOnlyList<AiReasoningOption> ChatRoutingEffortOptions =>
        GetRoleEffortOptions(_chatRoutingModelSetting.Provider, _chatRoutingModelSetting.ModelId);

    public string ChatAcademicImportProvider
    {
        get => _chatAcademicImportModelSetting.Provider;
        set
        {
            var normalized = value is AiRoleModelSetting.CodexProviderKey or AiRoleModelSetting.ApiProviderKey
                ? value : AiRoleModelSetting.FollowProvider;
            if (_chatAcademicImportModelSetting.Provider == normalized) return;
            var nextModel = DefaultModelForRoleProvider(normalized, _chatAcademicImportModelSetting.ModelId);
            var nextEffort = CoerceRoleEffort(normalized, nextModel, _chatAcademicImportModelSetting.ReasoningEffort);
            _chatAcademicImportModelSetting = AiRoleModelSetting.Normalize(normalized, nextModel, nextEffort);
            _chatAcademicImportModelText = _chatAcademicImportModelSetting.ModelId ?? string.Empty;
            _chatAcademicImportModelOptionsCache = null;
            NotifyChatAcademicImportRoleChanged(refreshModelOptions: true);
        }
    }

    public string ChatAcademicImportModelId
    {
        get => _chatAcademicImportModelText;
        set
        {
            var raw = value ?? string.Empty;
            if (string.Equals(_chatAcademicImportModelText, raw, StringComparison.Ordinal)) return;
            _chatAcademicImportModelText = raw;
            var trimmed = string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
            var nextEffort = CoerceRoleEffort(_chatAcademicImportModelSetting.Provider, trimmed, _chatAcademicImportModelSetting.ReasoningEffort);
            _chatAcademicImportModelSetting = _chatAcademicImportModelSetting with { ModelId = trimmed, ReasoningEffort = nextEffort };
            NotifyChatAcademicImportRoleChanged(refreshModelOptions: false);
        }
    }

    public string ChatAcademicImportEffort
    {
        get => _chatAcademicImportModelSetting.ReasoningEffort ?? "none";
        set
        {
            if (string.IsNullOrWhiteSpace(value) || _chatAcademicImportModelSetting.ReasoningEffort == value) return;
            if (!ReasoningEffortPolicy.IsCapturedValue(value)) return;
            _chatAcademicImportModelSetting = _chatAcademicImportModelSetting with { ReasoningEffort = value };
            OnPropertyChanged(nameof(ChatAcademicImportEffort));
        }
    }

    public IReadOnlyList<string> ChatAcademicImportModelOptions =>
        _chatAcademicImportModelOptionsCache ??= GetRoleModelSuggestions(_chatAcademicImportModelSetting.Provider);
    public IReadOnlyList<AiReasoningOption> ChatAcademicImportEffortOptions =>
        GetRoleEffortOptions(_chatAcademicImportModelSetting.Provider, _chatAcademicImportModelSetting.ModelId);

    public string ChatRoleModelsStatus
    {
        get => _chatRoleModelsStatus;
        private set => SetProperty(ref _chatRoleModelsStatus, value);
    }

    public RelayCommand SaveChatRoleModelsCommand => _saveChatRoleModelsCommand ??= new(() =>
    {
        if (_disposed) return;
        var routing = AiRoleModelSetting.Normalize(
            _chatRoutingModelSetting.Provider, _chatRoutingModelSetting.ModelId, _chatRoutingModelSetting.ReasoningEffort);
        var import = AiRoleModelSetting.Normalize(
            _chatAcademicImportModelSetting.Provider, _chatAcademicImportModelSetting.ModelId, _chatAcademicImportModelSetting.ReasoningEffort);
        _chatRoutingModelSetting = routing;
        _chatAcademicImportModelSetting = import;
        _chatRoutingModelText = routing.ModelId ?? string.Empty;
        _chatAcademicImportModelText = import.ModelId ?? string.Empty;
        NotifyChatRoutingRoleChanged(refreshModelOptions: false);
        NotifyChatAcademicImportRoleChanged(refreshModelOptions: false);
        _ = PersistChatRoleModelsAsync(routing, import, reset: false);
    }, () => !_disposed && !_aiBusy);

    public RelayCommand ResetChatRoleModelsCommand => _resetChatRoleModelsCommand ??= new(() =>
    {
        if (_disposed) return;
        _chatRoutingModelSetting = AiRoleModelSetting.DefaultFastRole;
        _chatAcademicImportModelSetting = AiRoleModelSetting.DefaultFastRole;
        _chatRoutingModelText = _chatRoutingModelSetting.ModelId ?? string.Empty;
        _chatAcademicImportModelText = _chatAcademicImportModelSetting.ModelId ?? string.Empty;
        _chatRoutingModelOptionsCache = null;
        _chatAcademicImportModelOptionsCache = null;
        NotifyChatRoutingRoleChanged(refreshModelOptions: true);
        NotifyChatAcademicImportRoleChanged(refreshModelOptions: true);
        _ = PersistChatRoleModelsAsync(_chatRoutingModelSetting, _chatAcademicImportModelSetting, reset: true);
    }, () => !_disposed && !_aiBusy);

    private async Task PersistChatRoleModelsAsync(AiRoleModelSetting routing, AiRoleModelSetting import, bool reset)
    {
        var version = ++_chatRoleSaveVersion;
        try
        {
            if (_saveChatRoleModels is { } save) await save(routing, import);
            if (_disposed || version < _chatRoleCommittedVersion) return;
            _chatRoleCommittedVersion = version;
            _savedChatRoutingModel = routing;
            _savedChatAcademicImportModel = import;
            if (version == _chatRoleSaveVersion)
                ChatRoleModelsStatus = reset ? "已恢复默认（GPT-6.1 Terra · 关闭思考）。" : "已保存分环节模型设置，下一轮对话立即生效。";
            OnPropertyChanged(nameof(ChatRoutingModelSetting));
            OnPropertyChanged(nameof(ChatAcademicImportModelSetting));
        }
        catch (Exception)
        {
            if (!_disposed && version == _chatRoleSaveVersion)
                ChatRoleModelsStatus = reset ? "未能保存默认设置，请重试。" : "未能保存分环节模型设置，请检查本地权限后重试。";
        }
    }

    internal void ConfigureDirectApiClient(ILocalAiClient client)
    {
        _directApiClient = client ?? throw new ArgumentNullException(nameof(client));
    }

    internal void ConfigureChatRoleModels(AiRoleModelSetting routing, AiRoleModelSetting academicImport,
        Action<AiRoleModelSetting, AiRoleModelSetting>? save)
        => ConfigureChatRoleModelPersistence(routing, academicImport, (route, import) =>
        {
            save?.Invoke(route, import);
            return Task.CompletedTask;
        });

    internal void ConfigureChatRoleModelPersistence(AiRoleModelSetting routing, AiRoleModelSetting academicImport,
        Func<AiRoleModelSetting, AiRoleModelSetting, Task> save)
    {
        _chatRoutingModelSetting = _savedChatRoutingModel = AiRoleModelSetting.Normalize(routing.Provider, routing.ModelId, routing.ReasoningEffort);
        _chatAcademicImportModelSetting = _savedChatAcademicImportModel = AiRoleModelSetting.Normalize(academicImport.Provider, academicImport.ModelId, academicImport.ReasoningEffort);
        _chatRoutingModelText = _chatRoutingModelSetting.ModelId ?? string.Empty;
        _chatAcademicImportModelText = _chatAcademicImportModelSetting.ModelId ?? string.Empty;
        _saveChatRoleModels = save;
        _chatRoutingModelOptionsCache = null;
        _chatAcademicImportModelOptionsCache = null;
        NotifyChatRoutingRoleChanged(refreshModelOptions: true);
        NotifyChatAcademicImportRoleChanged(refreshModelOptions: true);
    }

    internal void CopyChatRoleModelsFrom(MainWindowViewModel primary)
    {
        if (_disposed || ReferenceEquals(primary, this)) return;
        _chatRoutingModelSetting = primary._savedChatRoutingModel;
        _chatAcademicImportModelSetting = primary._savedChatAcademicImportModel;
        _chatRoutingModelText = _chatRoutingModelSetting.ModelId ?? string.Empty;
        _chatAcademicImportModelText = _chatAcademicImportModelSetting.ModelId ?? string.Empty;
        _chatRoutingModelOptionsCache = null;
        _chatAcademicImportModelOptionsCache = null;
        NotifyChatRoutingRoleChanged(refreshModelOptions: true);
        NotifyChatAcademicImportRoleChanged(refreshModelOptions: true);
    }

    internal (ILocalAiClient Client, string ModelId, string? ReasoningEffort, string EffortLabel, bool IsApiProvider)
        ResolveChatRoleTarget(AiRoleModelSetting setting, ILocalAiClient fallbackClient, string fallbackModel,
            string? fallbackEffort, bool isRouting)
    {
        var wantsCodex = setting.Provider == AiRoleModelSetting.CodexProviderKey;
        var wantsApi = setting.Provider == AiRoleModelSetting.ApiProviderKey;
        var useApi = wantsApi || (!wantsCodex && IsQwenProvider);
        var client = wantsApi
            ? (_directApiClient ?? _qwenClient ?? fallbackClient)
            : wantsCodex
                ? (_directCodexClient ?? _codexClient ?? fallbackClient)
                : fallbackClient;

        string resolvedModel;
        if (wantsApi)
        {
            resolvedModel = !string.IsNullOrWhiteSpace(setting.ModelId) && QwenAiDefaults.IsWorkspaceModel(setting.ModelId)
                ? setting.ModelId!
                : ApiConnection.Current?.Model ?? (useApi ? fallbackModel : QwenAiDefaults.ModelId);
        }
        else if (wantsCodex)
        {
            var hasLiveCodexClient = _directCodexClient is not null || _codexClient is not null;
            resolvedModel = !string.IsNullOrWhiteSpace(setting.ModelId) &&
                            (hasLiveCodexClient || AiModels.Count == 0 || AiModels.Contains(setting.ModelId))
                ? setting.ModelId!
                : fallbackModel;
        }
        else if (useApi)
        {
            // Follow active API service: use a custom non-Codex model if set, otherwise follow the active API model.
            resolvedModel = !string.IsNullOrWhiteSpace(setting.ModelId) &&
                            !CodexCliAiClient.IsSupportedModelId(setting.ModelId) &&
                            QwenAiDefaults.IsWorkspaceModel(setting.ModelId)
                ? setting.ModelId!
                : fallbackModel;
        }
        else
        {
            // Follow active Codex service: use configured model when available in the active catalog,
            // preserving synthetic unit-test models when the test fixture does not list gpt-6.1-terra.
            resolvedModel = !string.IsNullOrWhiteSpace(setting.ModelId) &&
                            (AiModels.Count == 0 || AiModels.Contains(setting.ModelId))
                ? setting.ModelId!
                : fallbackModel;
        }

        string? resolvedEffort;
        if (string.IsNullOrWhiteSpace(resolvedModel))
        {
            resolvedEffort = fallbackEffort;
        }
        else
        {
            var options = ReasoningEffortPolicy.GetOptions(useApi, resolvedModel);
            if (!string.IsNullOrWhiteSpace(setting.ReasoningEffort) &&
                options.Any(option => option.Value == setting.ReasoningEffort))
            {
                resolvedEffort = setting.ReasoningEffort;
            }
            else if (isRouting)
            {
                resolvedEffort = ReasoningEffortPolicy.ChatRoutingEffort(useApi, resolvedModel, fallbackEffort);
            }
            else
            {
                resolvedEffort = fallbackEffort is not null && options.Any(option => option.Value == fallbackEffort)
                    ? fallbackEffort
                    : options.FirstOrDefault(option => option.Value == "none")?.Value
                      ?? options.FirstOrDefault()?.Value
                      ?? fallbackEffort;
            }
        }

        var effortLabel = ReasoningOptionLabel(useApi, resolvedModel, resolvedEffort);
        return (client, resolvedModel, resolvedEffort, effortLabel, useApi);
    }

    private string? DefaultModelForRoleProvider(string provider, string? currentModel) => provider switch
    {
        AiRoleModelSetting.ApiProviderKey => !string.IsNullOrWhiteSpace(currentModel) &&
            !CodexCliAiClient.IsSupportedModelId(currentModel)
                ? currentModel
                : ApiConnection.Current?.Model ?? QwenAiDefaults.ModelId,
        AiRoleModelSetting.CodexProviderKey => !string.IsNullOrWhiteSpace(currentModel) &&
            CodexCliAiClient.IsSupportedModelId(currentModel)
                ? currentModel
                : LocalAiDefaults.PreferredModelId,
        _ => string.IsNullOrWhiteSpace(currentModel) ? LocalAiDefaults.PreferredModelId : currentModel
    };

    private string CoerceRoleEffort(string provider, string? modelId, string? desiredEffort)
    {
        var options = GetRoleEffortOptions(provider, modelId);
        if (!string.IsNullOrWhiteSpace(desiredEffort) && options.Any(option => option.Value == desiredEffort))
            return desiredEffort;
        return options.FirstOrDefault(option => option.Value == "none")?.Value
            ?? options.FirstOrDefault()?.Value
            ?? "low";
    }

    private IReadOnlyList<string> GetRoleModelSuggestions(string provider)
    {
        var isApi = provider == AiRoleModelSetting.ApiProviderKey ||
                    (provider == AiRoleModelSetting.FollowProvider && IsQwenProvider);
        if (isApi)
        {
            var list = new List<string>();
            if (ApiConnection.Current?.Model is { Length: > 0 } saved) list.Add(saved);
            foreach (var model in AiModels)
                if (QwenAiDefaults.IsWorkspaceModel(model) && !list.Contains(model, StringComparer.Ordinal))
                    list.Add(model);
            if (!list.Contains(QwenAiDefaults.ModelId, StringComparer.Ordinal)) list.Add(QwenAiDefaults.ModelId);
            if (!list.Contains(QwenAiDefaults.FlashModelId, StringComparer.Ordinal)) list.Add(QwenAiDefaults.FlashModelId);
            return list;
        }
        var codexList = new List<string>();
        if (!IsQwenProvider)
        {
            foreach (var model in AiModels)
                if (!string.IsNullOrWhiteSpace(model) && !codexList.Contains(model, StringComparer.Ordinal))
                    codexList.Add(model);
        }
        foreach (var model in CodexCliAiClient.SupportedModelIds)
            if (!codexList.Contains(model, StringComparer.Ordinal))
                codexList.Add(model);
        return codexList;
    }

    internal void NotifyChatRoleModelCatalogChanged()
    {
        _chatRoutingModelOptionsCache = null;
        _chatAcademicImportModelOptionsCache = null;
        OnPropertyChanged(nameof(ChatRoutingModelOptions));
        OnPropertyChanged(nameof(ChatRoutingEffortOptions));
        OnPropertyChanged(nameof(ChatAcademicImportModelOptions));
        OnPropertyChanged(nameof(ChatAcademicImportEffortOptions));
    }

    private IReadOnlyList<AiReasoningOption> GetRoleEffortOptions(string provider, string? modelId)
    {
        var isApi = provider == AiRoleModelSetting.ApiProviderKey ||
                    (provider == AiRoleModelSetting.FollowProvider && IsQwenProvider);
        var effectiveModel = string.IsNullOrWhiteSpace(modelId)
            ? (isApi ? ApiConnection.Current?.Model ?? QwenAiDefaults.ModelId : LocalAiDefaults.PreferredModelId)
            : modelId.Trim();
        var options = ReasoningEffortPolicy.GetOptions(isApi, effectiveModel);
        return options.Count > 0 ? options : [new AiReasoningOption("none", "关闭思考")];
    }

    private static string ReasoningOptionLabel(bool isApi, string modelId, string? effort)
    {
        if (string.IsNullOrWhiteSpace(effort)) return "默认";
        if (!string.IsNullOrWhiteSpace(modelId))
        {
            var matched = ReasoningEffortPolicy.GetOptions(isApi, modelId)
                .FirstOrDefault(option => option.Value == effort);
            if (matched is not null) return matched.Label;
        }
        return effort switch
        {
            "none" => "关闭思考",
            "low" => "低",
            "medium" => "中",
            "high" => "高",
            "xhigh" => "超高",
            "max" => "最高",
            _ => effort
        };
    }

    private void NotifyChatRoutingRoleChanged(bool refreshModelOptions = false)
    {
        OnPropertyChanged(nameof(ChatRoutingProvider));
        OnPropertyChanged(nameof(ChatRoutingModelId));
        OnPropertyChanged(nameof(ChatRoutingEffort));
        if (refreshModelOptions) OnPropertyChanged(nameof(ChatRoutingModelOptions));
        OnPropertyChanged(nameof(ChatRoutingEffortOptions));
    }

    private void NotifyChatAcademicImportRoleChanged(bool refreshModelOptions = false)
    {
        OnPropertyChanged(nameof(ChatAcademicImportProvider));
        OnPropertyChanged(nameof(ChatAcademicImportModelId));
        OnPropertyChanged(nameof(ChatAcademicImportEffort));
        if (refreshModelOptions) OnPropertyChanged(nameof(ChatAcademicImportModelOptions));
        OnPropertyChanged(nameof(ChatAcademicImportEffortOptions));
    }
}
