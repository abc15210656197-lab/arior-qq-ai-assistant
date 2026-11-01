using System.Collections.ObjectModel;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int HistoryPageSize = 20;
    private IChatHistoryStore? _chatHistoryStore;
    private ChatHistorySession? _currentHistorySession;
    private ChatHistoryTurn? _pendingHistoryTurn;
    private ChatHistorySession? _selectedHistorySession;
    private readonly SemaphoreSlim _historyWriteGate = new(1, 1);
    private long? _olderHistorySequence;
    private long _historyReadVersion;
    private bool _historyVisible;
    private string _historyStatus = "对话会保留在本机；尚未连接加密历史存储。";
    private string _conversationContextNotice = string.Empty;
    private bool _chatHistoryLastSaveSucceeded = true;
    private bool _finishingHistoryOpen;
    private bool _historyDraining;

    public ObservableCollection<ChatHistorySession> HistorySessions { get; } = [];
    public RelayCommand OpenHistoryCommand { get; private set; } = null!;
    public RelayCommand CloseHistoryCommand { get; private set; } = null!;
    public RelayCommand NewChatCommand { get; private set; } = null!;
    public AsyncRelayCommand OpenSelectedHistoryCommand { get; private set; } = null!;
    public AsyncRelayCommand RefreshHistoryCommand { get; private set; } = null!;
    public AsyncRelayCommand LoadMoreHistorySessionsCommand { get; private set; } = null!;
    public AsyncRelayCommand LoadOlderChatTurnsCommand { get; private set; } = null!;
    public Task ChatHistorySaveTask { get; private set; } = Task.CompletedTask;
    public Task HistoryRefreshTask { get; private set; } = Task.CompletedTask;
    public string ChatHistoryStatus { get => _historyStatus; private set => SetProperty(ref _historyStatus, value); }
    public string ConversationContextNotice { get => _conversationContextNotice; private set => SetProperty(ref _conversationContextNotice, value); }
    public bool ChatHistoryLastSaveSucceeded { get => _chatHistoryLastSaveSucceeded; private set => SetProperty(ref _chatHistoryLastSaveSucceeded, value); }
    public string? CurrentChatSessionId => _currentHistorySession?.SessionId;
    public bool HasOlderChatTurns => _olderHistorySequence.HasValue;
    public bool IsHistoryVisible
    {
        get => _historyVisible;
        set
        {
            // Leaving a page invalidates even a read started while the page was
            // already hidden (for example a history read followed by settings).
            if (!value && !_finishingHistoryOpen) _historyReadVersion++;
            if (!SetProperty(ref _historyVisible, value)) return;
            if (value) IsSettingsVisible = false;
            OnPropertyChanged(nameof(IsWorkspaceVisible));
            RefreshChatProperties();
        }
    }
    public ChatHistorySession? SelectedHistorySession
    {
        get => _selectedHistorySession;
        set { if (SetProperty(ref _selectedHistorySession, value)) OpenSelectedHistoryCommand?.NotifyCanExecuteChanged(); }
    }

    private void InitializeChatHistory()
    {
        OpenHistoryCommand = new RelayCommand(() =>
        {
            IsSettingsVisible = false;
            IsHistoryVisible = true;
            HistoryRefreshTask = RefreshHistorySessionsAsync();
        }, () => !_disposed);
        CloseHistoryCommand = new RelayCommand(() => IsHistoryVisible = false);
        NewChatCommand = new RelayCommand(StartNewChat, () => !_disposed && !_aiBusy && !IsStorageManagementBusy);
        OpenSelectedHistoryCommand = new AsyncRelayCommand(() =>
            HistoryRefreshTask = OpenHistorySessionAsync(SelectedHistorySession),
            () => !_disposed && !_aiBusy && !IsStorageManagementBusy && SelectedHistorySession is not null && _chatHistoryStore is not null);
        RefreshHistoryCommand = new AsyncRelayCommand(() => RefreshHistorySessionsAsync(), () => !_disposed && _chatHistoryStore is not null);
        LoadMoreHistorySessionsCommand = new AsyncRelayCommand(() => RefreshHistorySessionsAsync(append: true),
            () => !_disposed && _chatHistoryStore is not null && HistorySessions.Count is > 0 and < 5000);
        LoadOlderChatTurnsCommand = new AsyncRelayCommand(() => HistoryRefreshTask = LoadOlderChatTurnsAsync(),
            () => !_disposed && !_aiBusy && !IsStorageManagementBusy && _chatHistoryStore is not null && _olderHistorySequence.HasValue);
    }

    /// <summary>Load the history list without opening an old conversation, changing a draft, or restoring AI consent.</summary>
    public void ConfigureChatHistory(IChatHistoryStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _chatHistoryStore = store;
        _historyReadVersion++;
        // A new desktop session starts with its fresh chat. Old conversations open only by an explicit action.
        HistoryRefreshTask = RefreshHistorySessionsAsync();
        RefreshHistoryCommand.NotifyCanExecuteChanged();
        RefreshHistoryCommands();
    }

    public async Task<bool> BeginPendingChatTurnAsync(string question, QueryScope? scope = null)
    {
        if (_disposed || IsStorageManagementBusy || _historyDraining || string.IsNullOrWhiteSpace(question)) return false;
        // A late history read must not replace a newer, already-completed fast
        // local answer merely because IsAiBusy has returned to false.
        _historyReadVersion++;
        var now = TimeRange.CaptureUtcNow();
        string? account;
        try { account = _chatHistoryStore?.AccountId; }
        catch { ReportHistoryFailure(); return false; }
        EnsureCurrentChatSession(question, now);
        _currentHistorySession = _currentHistorySession! with
        {
            UpdatedAtUtc = now,
            TurnCount = _currentHistorySession!.TurnCount + 1
        };
        _pendingHistoryTurn = new(Guid.NewGuid().ToString("N"), question, string.Empty, string.Empty,
            string.Empty, string.Empty, [], CaptureHistoryScope(account, scope ?? _liveSession?.ScopeManager.GetCurrent()?.Scope),
            now, null, 0, null, 0, 0, ChatHistoryTurnStatus.Pending);
        if (_chatHistoryStore is null) return true;
        ChatHistorySaveTask = PersistChatTurnAsync(_currentHistorySession!, _pendingHistoryTurn);
        await ChatHistorySaveTask;
        return ChatHistoryLastSaveSucceeded;
    }

    /// <summary>Call from the request finally path; completed turns already cleared the pending entry.</summary>
    public async Task MarkPendingChatTurnInterruptedAsync()
    {
        if (_pendingHistoryTurn is not { } pending || _currentHistorySession is not { } session) return;
        _pendingHistoryTurn = null;
        var interrupted = pending with
        {
            Status = ChatHistoryTurnStatus.Interrupted,
            TokenUsage = _aiBusy ? _answerTokenUsage : pending.TokenUsage,
            ModelRequests = _aiBusy ? _answerModelRequests : pending.ModelRequests,
            UsageReportedRequests = _aiBusy ? _answerUsageRequests : pending.UsageReportedRequests,
            ElapsedTicks = _aiBusy ? _aiStopwatch?.Elapsed.Ticks ?? pending.ElapsedTicks : pending.ElapsedTicks,
            EvidenceNotice = _aiBusy ? AiEvidenceNotice : pending.EvidenceNotice
        };
        if (_chatHistoryStore is not null)
        {
            ChatHistorySaveTask = PersistChatTurnAsync(session, interrupted);
            await ChatHistorySaveTask;
        }
    }

    /// <summary>Async shutdown barrier: cancel the request before marking pending work and draining durable writes.</summary>
    public async Task DrainChatHistoryAsync()
    {
        _historyDraining = true;
        _historyReadVersion++;
        _aiOperation?.Cancel();
        await MarkPendingChatTurnInterruptedAsync();
        while (true)
        {
            var saving = ChatHistorySaveTask;
            await saving;
            if (ReferenceEquals(saving, ChatHistorySaveTask)) break;
        }
    }

    public IReadOnlyList<AiConversationTurn> GetConversationContext(QueryScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        string? account;
        try { account = _chatHistoryStore?.AccountId; }
        catch { ConversationContextNotice = "历史账号未能核验；本次不携带旧对话。"; return []; }
        if (account is null) { ConversationContextNotice = "没有可核验的本地历史账号；本次不携带旧对话。"; return []; }
        var eligible = ChatTurns.Where(turn => turn.HistoryStatus == ChatHistoryTurnStatus.Completed &&
            turn.ScopeSnapshot is { } saved && saved.AccountId == account &&
            saved.ToQueryScope().IsCoverageSubsetOf(scope))
            .Select(turn => new AiConversationTurn(turn.Question, turn.Answer)).ToArray();
        var captured = LocalAiRequestSizer.CaptureConversationTurns(eligible);
        ConversationContextNotice = captured.Count == 0 ? "本次不携带旧对话；不同会话或超出当前范围的历史已隔离。" :
            $"最多参考最近 {captured.Count} 轮合规对话；实际随本次输入预算调整，旧回答不是 QQ 原文证据。" +
            (captured.Count < eligible.Length ? "更早对话仅保存在历史中，未随本次发送。" : string.Empty);
        return captured;
    }

    private static ChatHistoryScope? CaptureHistoryScope(string? account, QueryScope? scope) =>
        account is null || scope is null ? null : ChatHistoryScope.Capture(account, scope);

    private void EnsureCurrentChatSession(string question, DateTimeOffset now)
    {
        if (_currentHistorySession is not null) return;
        var title = question.Trim();
        _currentHistorySession = new(Guid.NewGuid().ToString("N"), title[..Math.Min(title.Length, 60)], now, now, 0);
        OnPropertyChanged(nameof(CurrentChatSessionId));
    }

    private void StartNewChat()
    {
        if (_disposed || _aiBusy || IsStorageManagementBusy) return;
        ClearSelectedAttachments();
        _historyReadVersion++;
        _currentHistorySession = null;
        _pendingHistoryTurn = null;
        _olderHistorySequence = null;
        InvalidateLocalAiAnswer();
        ChatTurns.Clear();
        IsHistoryVisible = false;
        IsInboxMode = false;
        ChatHistoryStatus = "新对话；原来的对话仍在历史中。";
        ConversationContextNotice = string.Empty;
        OnPropertyChanged(nameof(CurrentChatSessionId));
        RefreshHistoryCommands();
    }

    private void RecordCompletedChatTurn(ChatTurnViewModel turn)
    {
        var now = turn.CompletedAtUtc ?? TimeRange.CaptureUtcNow();
        EnsureCurrentChatSession(turn.Question, turn.StartedAtUtc ?? now);
        var session = _currentHistorySession! with
        {
            UpdatedAtUtc = now,
            TurnCount = _currentHistorySession!.TurnCount + (_pendingHistoryTurn is null ? 1 : 0)
        };
        _currentHistorySession = session;
        _pendingHistoryTurn = null;
        if (_chatHistoryStore is null) return;
        var stored = new ChatHistoryTurn(turn.TurnId, turn.Question, turn.Answer, turn.Citations,
            turn.EvidenceNotice, turn.ModelLabel, turn.Sources?.ToArray() ?? [], turn.ScopeSnapshot,
            turn.StartedAtUtc ?? now, now, turn.Elapsed.Ticks, turn.TokenUsage, turn.ModelRequests,
            turn.UsageReportedRequests, ChatHistoryTurnStatus.Completed);
        ChatHistorySaveTask = PersistChatTurnAsync(session, stored);
    }

    private const string HistorySaveFailure = "历史保存失败；当前回答仍显示，尚未确认重启后可恢复。";
    private const string HistoryLimitReached = "问答历史已达保存上限（10 万轮、256 MiB 或 5000 个对话），已有历史未删除；";
    private void ReportHistoryFailure(bool limitReached = false, bool pending = false)
    {
        ChatHistoryLastSaveSucceeded = false;
        // A pending turn is saved before the question is sent; failing there means nothing was sent.
        var limitText = HistoryLimitReached + (pending ? "本次提问未发送，问题草稿保留。" : "这一轮未保存，当前回答仍显示。");
        ChatHistoryStatus = limitReached ? limitText : HistorySaveFailure;
        SetWorkspaceNotice(limitReached ? limitText : HistorySaveFailure + " 请检查 D 盘后重试；没有输出敏感数据。");
    }

    private async Task PersistChatTurnAsync(ChatHistorySession session, ChatHistoryTurn turn)
    {
        var store = _chatHistoryStore;
        if (store is null) return;
        await _historyWriteGate.WaitAsync();
        try
        {
            await Task.Run(() => store.SaveTurn(session, turn));
            if (_disposed || !ReferenceEquals(store, _chatHistoryStore)) return;
            ChatHistoryLastSaveSucceeded = true;
            ChatHistoryStatus = "对话已加密保存在 D 盘；不会自动重发。";
            var existing = HistorySessions.FirstOrDefault(item => item.SessionId == session.SessionId);
            if (existing is not null) HistorySessions.Remove(existing);
            HistorySessions.Insert(0, session);
        }
        catch (QqAiAssistant.Platform.Windows.Storage.ChatHistoryLimitException)
        { if (!_disposed) ReportHistoryFailure(limitReached: true, pending: turn.Status == ChatHistoryTurnStatus.Pending); }
        catch { if (!_disposed) ReportHistoryFailure(); }
        finally { _historyWriteGate.Release(); }
    }

    private async Task RefreshHistorySessionsAsync(bool append = false)
    {
        if (_chatHistoryStore is not { } store || _disposed) return;
        var version = ++_historyReadVersion;
        var offset = append ? HistorySessions.Count : 0;
        try
        {
            var sessions = await Task.Run(() => store.ListSessions(offset, HistoryPageSize));
            if (_disposed || version != _historyReadVersion || !ReferenceEquals(store, _chatHistoryStore)) return;
            if (!append) HistorySessions.Clear();
            foreach (var session in sessions)
                if (HistorySessions.All(item => item.SessionId != session.SessionId)) HistorySessions.Add(session);
            ChatHistoryStatus = HistorySessions.Count == 0 ? "暂无已保存对话。" : $"已显示 {HistorySessions.Count} 个本地对话；点击继续，不会自动发送。";
            SelectedHistorySession ??= HistorySessions.FirstOrDefault();
        }
        catch { if (!_disposed && version == _historyReadVersion) { ChatHistoryStatus = "历史未能读取；没有删除已有记录。"; SetWorkspaceNotice(ChatHistoryStatus); } }
        RefreshHistoryCommands();
    }

    private async Task OpenHistorySessionAsync(ChatHistorySession? session, bool closeHistory = true)
    {
        if (session is null || _chatHistoryStore is not { } store || _disposed || _aiBusy || IsStorageManagementBusy) return;
        var version = ++_historyReadVersion;
        try
        {
            var page = await Task.Run(() => store.ReadTurns(session.SessionId, count: HistoryPageSize));
            if (_disposed || _aiBusy || IsStorageManagementBusy || version != _historyReadVersion || !ReferenceEquals(store, _chatHistoryStore)) return;
            _currentHistorySession = session;
            _pendingHistoryTurn = null;
            _olderHistorySequence = page.OlderSequence;
            ClearSelectedAttachments();
            InvalidateLocalAiAnswer();
            ChatTurns.Clear();
            foreach (var turn in page.Turns) ChatTurns.Add(ToViewModel(turn));
            if (closeHistory)
            {
                _finishingHistoryOpen = true;
                try { IsHistoryVisible = false; }
                finally { _finishingHistoryOpen = false; }
            }
            IsInboxMode = false;
            ChatHistoryStatus = $"已恢复 {page.Turns.Count} 条本地问答" + (page.OlderSequence.HasValue ? "；更早问答可继续加载。" : "。");
            OnPropertyChanged(nameof(CurrentChatSessionId));
        }
        catch { if (!_disposed && version == _historyReadVersion) { ChatHistoryStatus = "这段历史未能读取；现有对话保留，未自动重发。"; SetWorkspaceNotice(ChatHistoryStatus); } }
        RefreshHistoryCommands();
    }

    private async Task LoadOlderChatTurnsAsync()
    {
        if (_disposed || _aiBusy || IsStorageManagementBusy) return;
        if (_chatHistoryStore is not { } store || _currentHistorySession is not { } session || _olderHistorySequence is not { } before) return;
        var version = _historyReadVersion;
        try
        {
            var page = await Task.Run(() => store.ReadTurns(session.SessionId, before, HistoryPageSize));
            if (_disposed || _aiBusy || IsStorageManagementBusy || version != _historyReadVersion || _currentHistorySession?.SessionId != session.SessionId) return;
            foreach (var turn in page.Turns.Reverse())
                if (ChatTurns.All(item => item.TurnId != turn.TurnId)) ChatTurns.Insert(0, ToViewModel(turn));
            _olderHistorySequence = page.OlderSequence;
            ChatHistoryStatus = $"当前已加载 {ChatTurns.Count} 条问答；其余仍保存在加密历史中。";
        }
        catch { if (!_disposed) { ChatHistoryStatus = "更早对话未能读取；当前回答保留。"; SetWorkspaceNotice(ChatHistoryStatus); } }
        RefreshHistoryCommands();
    }

    private static ChatTurnViewModel ToViewModel(ChatHistoryTurn turn) => new(turn.Question,
        turn.Status == ChatHistoryTurnStatus.Completed ? turn.Answer : "上次请求没有完成；未自动重发。可重新输入问题继续。",
        turn.Citations, turn.EvidenceNotice, turn.ModelLabel, turn.Sources)
    {
        TurnId = turn.TurnId, StartedAtUtc = turn.StartedAtUtc, CompletedAtUtc = turn.CompletedAtUtc,
        ScopeSnapshot = turn.Scope, HistoryStatus = turn.Status == ChatHistoryTurnStatus.Pending ? ChatHistoryTurnStatus.Interrupted : turn.Status,
        Elapsed = TimeSpan.FromTicks(turn.ElapsedTicks), TokenUsage = turn.TokenUsage,
        ModelRequests = turn.ModelRequests, UsageReportedRequests = turn.UsageReportedRequests
    };

    private void RefreshHistoryCommands()
    {
        OnPropertyChanged(nameof(HasOlderChatTurns));
        NewChatCommand?.NotifyCanExecuteChanged();
        OpenSelectedHistoryCommand?.NotifyCanExecuteChanged();
        LoadMoreHistorySessionsCommand?.NotifyCanExecuteChanged();
        LoadOlderChatTurnsCommand?.NotifyCanExecuteChanged();
    }
}
