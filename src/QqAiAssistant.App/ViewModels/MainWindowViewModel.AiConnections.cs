namespace QqAiAssistant.App.ViewModels;

public enum AiConnectionState { Unknown, Checking, Connected, SignedOut, Failed }

/// <summary>The two model connections shown in settings and in the composer: Codex CLI and the Qwen API key.</summary>
public sealed partial class MainWindowViewModel
{
    private AiConnectionState _codexConnection;
    private AiConnectionState _qwenConnection;
    private Func<bool>? _isQwenKeyConfigured;
    private Func<CancellationToken, Task<bool>>? _loginCodex;
    private AsyncRelayCommand? _loginCodexCommand;
    private bool _codexLoginRunning;

    public string AiProviderLabel => IsQwenProvider ? "API" : "Codex";
    /// <summary>The API connection's address host, shown under the API Key card.</summary>
    public string ApiConnectionHost => Services.LocalAi.ApiConnection.Current?.BaseUri.Host ?? "未设置接口地址";
    public AiConnectionState CodexConnection => _codexConnection;
    public AiConnectionState QwenConnection => _qwenConnection;
    public string CodexConnectionLabel => _codexConnection switch
    {
        AiConnectionState.Checking => "正在检测…",
        AiConnectionState.Connected => "已连接",
        AiConnectionState.SignedOut => "未登录",
        AiConnectionState.Failed => "连接失败",
        _ => _codexLoginRunning ? "等待登录完成…" : "未检测"
    };
    public string QwenConnectionLabel => _qwenConnection switch
    {
        AiConnectionState.Checking => "正在检测…",
        AiConnectionState.Connected => "已连接",
        AiConnectionState.SignedOut => "未设置",
        AiConnectionState.Failed => "连接失败",
        _ => IsQwenKeyConfigured ? "已设置" : "未设置"
    };
    public bool IsQwenKeyConfigured
    {
        get
        {
            try { return _isQwenKeyConfigured?.Invoke() == true; }
            catch { return false; }
        }
    }
    public string QwenKeyActionLabel => IsQwenKeyConfigured ? "修改连接" : "设置连接";
    /// <summary>One line from the last check of that connection: the model count or why it failed.</summary>
    public string CodexConnectionDetail { get; private set; } = string.Empty;
    public string QwenConnectionDetail { get; private set; } = string.Empty;

    public AsyncRelayCommand LoginCodexCommand => _loginCodexCommand ??= new(LoginCodexAsync,
        () => _loginCodex is not null && !_codexLoginRunning && !_aiBusy && !_disposed);

    internal void ConfigureCodexLogin(Func<CancellationToken, Task<bool>> login)
    {
        _loginCodex = login ?? throw new ArgumentNullException(nameof(login));
        LoginCodexCommand.NotifyCanExecuteChanged();
    }

    internal void ConfigureQwenKeyState(Func<bool> isConfigured)
    {
        _isQwenKeyConfigured = isConfigured ?? throw new ArgumentNullException(nameof(isConfigured));
        NotifyConnectionCards();
    }

    private async Task LoginCodexAsync()
    {
        if (_loginCodex is null || _disposed || _codexLoginRunning) return;
        _codexLoginRunning = true;
        LoginCodexCommand.NotifyCanExecuteChanged();
        NotifyConnectionCards();
        bool finished;
        try { finished = await _loginCodex(_lifetime.Token); }
        catch (OperationCanceledException) { finished = false; }
        catch (Exception) { finished = false; if (!_disposed && IsGlobalCodexProvider) AiRuntimeStatus = "未能打开 Codex 登录，请在 Codex 应用中登录后点「检测连接」。"; }
        finally
        {
            _codexLoginRunning = false;
            if (!_disposed) { LoginCodexCommand.NotifyCanExecuteChanged(); NotifyConnectionCards(); }
        }
        if (finished && !_disposed && !IsQwenProvider) await StartAiModelCatalogLoad();
    }

    private void SetConnectionState(string provider, AiConnectionState state, string detail = "")
    {
        if (provider == QwenProvider) { _qwenConnection = state; QwenConnectionDetail = detail; }
        else { _codexConnection = state; CodexConnectionDetail = detail; }
        NotifyConnectionCards();
    }

    private void NotifyConnectionCards()
    {
        foreach (var property in new[] { nameof(CodexConnection), nameof(QwenConnection), nameof(CodexConnectionLabel),
                     nameof(QwenConnectionLabel), nameof(IsQwenKeyConfigured), nameof(QwenKeyActionLabel),
                     nameof(CodexConnectionDetail), nameof(QwenConnectionDetail), nameof(AiProviderLabel), nameof(ApiConnectionHost),
                     nameof(AiRecipient), nameof(AiDataDisclosure), nameof(GlobalQwenBackgroundModelLabel) })
            OnPropertyChanged(property);
    }
}
