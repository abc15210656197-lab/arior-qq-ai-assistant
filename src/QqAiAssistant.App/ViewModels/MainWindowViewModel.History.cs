using System.Collections.ObjectModel;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Harness;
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
    private bool _savingFirstChatTurn;
    private Dictionary<string, ChatHistorySession>? _historyUpdatesDuringRead;

    public ObservableCollection<ChatHistorySession> HistorySessions { get; } = [];
    public RelayCommand OpenHistoryCommand { get; private set; } = null!;
    public RelayCommand CloseHistoryCommand { get; private set; } = null!;
    public RelayCommand NewChatCommand { get; private set; } = null!;
    public AsyncRelayCommand OpenSelectedHistoryCommand { get; private set; } = null!;
    public AsyncRelayCommand RefreshHistoryCommand { get; private set; } = null!;
    public AsyncRelayCommand LoadMoreHistorySessionsCommand { get; private set; } = null!;
    public AsyncRelayCommand LoadOlderChatTurnsCommand { get; private set; } = null!;
    public Task ChatHistorySaveTask { get; private set; } = Task.CompletedTask;
    internal bool HasPendingAcademicProposalCommit => PendingAcademicProposalCommits().Any();

    private IEnumerable<Task> PendingAcademicProposalCommits() => ChatTurns
        .Where(turn => turn.AcademicProposals is not null)
        .SelectMany(turn => turn.AcademicProposals!)
        .Select(card => card.PendingCommit)
        .Where(task => !task.IsCompleted);
    public Task HistoryRefreshTask { get; private set; } = Task.CompletedTask;
    public string ChatHistoryStatus { get => _historyStatus; private set => SetProperty(ref _historyStatus, value); }
    public string ConversationContextNotice { get => _conversationContextNotice; private set => SetProperty(ref _conversationContextNotice, value); }
    public bool ChatHistoryLastSaveSucceeded { get => _chatHistoryLastSaveSucceeded; private set => SetProperty(ref _chatHistoryLastSaveSucceeded, value); }
    public string? CurrentChatSessionId => _currentHistorySession?.SessionId;
    internal bool HasStartedChat => CurrentChatSessionId is not null && !_savingFirstChatTurn;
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
            if (value) { IsSettingsVisible = false; IsMemoryManagementVisible = false; }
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
        NewChatCommand = new RelayCommand(StartNewChat, CanStartNewChat);
        OpenSelectedHistoryCommand = new AsyncRelayCommand(() =>
            HistoryRefreshTask = OpenHistorySessionAsync(SelectedHistorySession),
            () => !_disposed && (_openHistoryThread is not null || !_aiBusy) && !IsStorageManagementBusy &&
                !IsSharedStorageBusy && SelectedHistorySession is not null && _chatHistoryStore is not null);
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

    public async Task<bool> BeginPendingChatTurnAsync(string question, QueryScope? scope = null, bool includeInModelContext = true)
    {
        if (_disposed || IsStorageManagementBusy || _historyDraining || string.IsNullOrWhiteSpace(question)) return false;
        // A late history read must not replace a newer, already-completed fast
        // local answer merely because IsAiBusy has returned to false.
        _historyReadVersion++;
        var now = TimeRange.CaptureUtcNow();
        string? account;
        try { account = _chatHistoryStore?.AccountId; }
        catch { ReportHistoryFailure(); return false; }
        var previousSession = _currentHistorySession;
        _savingFirstChatTurn = previousSession is null && _chatHistoryStore is not null;
        EnsureCurrentChatSession(question, now);
        _currentHistorySession = _currentHistorySession! with
        {
            UpdatedAtUtc = now,
            TurnCount = _currentHistorySession!.TurnCount + 1
        };
        _pendingHistoryTurn = new(Guid.NewGuid().ToString("N"), question, string.Empty, string.Empty,
            string.Empty, string.Empty, [], includeInModelContext
                ? CaptureHistoryScope(account, scope ?? _chatScopeManager?.GetCurrent()?.Scope) : null,
            now, null, 0, null, 0, 0, ChatHistoryTurnStatus.Pending);
        if (_chatHistoryStore is null) return true;
        ChatHistorySaveTask = PersistChatTurnAsync(_currentHistorySession!, _pendingHistoryTurn);
        await ChatHistorySaveTask;
        if (!ChatHistoryLastSaveSucceeded)
        {
            _currentHistorySession = previousSession;
            _pendingHistoryTurn = null;
            OnPropertyChanged(nameof(CurrentChatSessionId));
        }
        _savingFirstChatTurn = false;
        NewChatCommand.NotifyCanExecuteChanged();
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
            EvidenceNotice = _aiBusy ? AiEvidenceNotice : pending.EvidenceNotice,
            FullReadProgress = _aiBusy ? CaptureFullReadTimeline(ChatHistoryFullReadEnd.Cancelled) : pending.FullReadProgress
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
        await Task.WhenAll(PendingAcademicProposalCommits());
        _aiOperation?.Cancel();
        await MarkPendingChatTurnInterruptedAsync();
        while (true)
        {
            var saving = ChatHistorySaveTask;
            await saving;
            if (ReferenceEquals(saving, ChatHistorySaveTask)) break;
        }
        ClearSelectedAttachments();
        RevokeScope(preserveAnswer: true);
    }

    public IReadOnlyList<AiConversationTurn> GetConversationContext(QueryScope scope) =>
        GetConversationContext(scope, AttachedDocuments.Select(item => item.Info.Id).ToHashSet(StringComparer.OrdinalIgnoreCase),
            SelectionHasMediaAssociation, SelectionHasMediaAssociation);

    private IReadOnlyList<AiConversationTurn> GetConversationContext(QueryScope scope,
        IReadOnlySet<string> selectedAttachments, bool qqImages, bool qqFiles, IReadOnlySet<string>? mediaGroups = null)
        => GetRoutingConversationContext(scope, selectedAttachments, qqImages, qqFiles, includePublicWebTurns: false, mediaGroups);

    private IReadOnlyList<AiConversationTurn> GetRoutingConversationContext(QueryScope scope,
        IReadOnlySet<string> selectedAttachments, bool qqImages, bool qqFiles, bool includePublicWebTurns,
        IReadOnlySet<string>? mediaGroups = null)
    {
        var eligible = GetEligibleScopedHistoryTurns(scope, selectedAttachments, qqImages, qqFiles,
                includePublicWebTurns, mediaGroups ?? SelectedMediaGroupIds)
            .Select(turn => new AiConversationTurn(turn.Question, turn.Answer)).ToArray();
        var captured = LocalAiRequestSizer.CaptureConversationTurns(eligible);
        ConversationContextNotice = captured.Count == 0 ? "本次不携带旧对话；历史须符合当前会话、时间和附件选择。" :
            $"最多参考最近 {captured.Count} 轮合规对话；实际随本次输入预算调整，旧回答不是 QQ 原文证据。" +
            (captured.Count < eligible.Length ? "更早对话仅保存在历史中，未随本次发送。" : string.Empty);
        return captured;
    }

    private IEnumerable<ChatTurnViewModel> GetEligibleScopedHistoryTurns(QueryScope scope,
        IReadOnlySet<string> attachments, bool images, bool files, bool includeWeb, IReadOnlySet<string> mediaGroups)
    {
        string? account;
        try { account = _chatHistoryStore?.AccountId; }
        catch { return []; }
        if (account is null) return [];
        return ChatTurns.Where(turn =>
        {
            if (turn.HistoryStatus != ChatHistoryTurnStatus.Completed || string.IsNullOrWhiteSpace(turn.Answer) ||
                turn.HasReferencedAcademicItems) return false;
            var origin = turn.ScopeSnapshot;
            if (turn.IsAcademicChatContext || turn.IsPublicWebAnswer)
            {
                if (turn.IsAcademicChatContext && !CarriesAcademicContext(turn) || turn.IsPublicWebAnswer && !includeWeb) return false;
                origin = turn.ContextScope;
            }
            return origin is not null && origin.AccountId == account && origin.ToQueryScope().IsCoverageSubsetOf(scope) &&
                HarnessConversationHistory.SourcesRemainInScope(turn.Sources, scope) &&
                HarnessConversationHistory.MediaRemainsSelected(turn.MediaScope, turn.Sources, turn.EvidenceNotice,
                    attachments, images, files, mediaGroupIds: mediaGroups);
        });
    }

    private IEnumerable<ChatTurnViewModel> GetCurrentEligibleHistoryTurns()
    {
        if (_chatScopeManager?.GetCurrent()?.Scope is { } scope)
            return GetEligibleScopedHistoryTurns(scope,
                AttachedDocuments.Select(item => item.Info.Id).ToHashSet(StringComparer.OrdinalIgnoreCase),
                SelectionHasMediaAssociation, SelectionHasMediaAssociation, includeWeb: true, SelectedMediaGroupIds);
        if (SelectedCount != 0) return [];
        string? account;
        try { account = _chatHistoryStore?.AccountId; }
        catch { return []; }
        // With no chats selected, the user may follow up on the transcript already visible in this chat.
        return ChatTurns.Where(turn => turn.HistoryStatus == ChatHistoryTurnStatus.Completed &&
            !string.IsNullOrWhiteSpace(turn.Answer) &&
            ((turn.ScopeSnapshot ?? turn.ContextScope) is not { } saved || saved.AccountId == account));
    }

    private IReadOnlyList<AiConversationTurn> GetCurrentChatConversationContext() =>
        LocalAiRequestSizer.CaptureConversationTurns(GetCurrentEligibleHistoryTurns()
            .Select(turn => new AiConversationTurn(turn.Question, turn.Answer)).ToArray());

    private static ChatHistoryScope? CaptureHistoryScope(string? account, QueryScope? scope) =>
        account is null || scope is null ? null : ChatHistoryScope.Capture(account, scope);

    private bool TryReadPreviousMediaReceipt(out ChatHistoryMediaReceipt? receipt) =>
        TryReadPreviousMediaReceipt(out receipt, out _);

    private bool TryReadPreviousMediaReceipt(out ChatHistoryMediaReceipt? receipt, out bool publicWeb)
    {
        receipt = null;
        publicWeb = false;
        string? account;
        try { account = _chatHistoryStore?.AccountId; }
        catch { return false; }
        // A public-web answer has no QQ scope snapshot, but it is still the latest completed AI answer.
        var previous = ChatTurns.LastOrDefault(turn => turn.HistoryStatus == ChatHistoryTurnStatus.Completed &&
            turn.ModelRequests > 0 && (turn.IsPublicWebAnswer ||
                string.Equals(turn.ScopeSnapshot?.AccountId, account, StringComparison.Ordinal)));
        publicWeb = previous?.IsPublicWebAnswer == true;
        receipt = publicWeb ? null : previous?.MediaReceipt;
        return previous is not null;
    }

    private void EnsureCurrentChatSession(string question, DateTimeOffset now)
    {
        if (_currentHistorySession is not null) return;
        var title = question.Trim();
        _currentHistorySession = new(Guid.NewGuid().ToString("N"), title[..Math.Min(title.Length, 60)], now, now, 0);
        OnPropertyChanged(nameof(CurrentChatSessionId));
        NewChatCommand.NotifyCanExecuteChanged();
    }

    public event EventHandler? NewChatStarting;

    private bool CanStartNewChat() => !_disposed && !IsStorageManagementBusy && !IsSharedStorageBusy &&
        (_openChatWindow is not null ? HasStartedChat : !_aiBusy);

    private void StartNewChat()
    {
        if (!CanStartNewChat()) return;
        if (_openChatWindow is not null)
        {
            if (!_openChatWindow()) SetWorkspaceNotice("未能打开新对话，请稍后再试。");
            return;
        }
        NewChatStarting?.Invoke(this, EventArgs.Empty);
        ClearSelectedAttachments();
        _historyReadVersion++;
        _currentHistorySession = null;
        _pendingHistoryTurn = null;
        _olderHistorySequence = null;
        ClearLastAiFailure();
        ResetScopeAppendSession();
        InvalidateLocalAiAnswer();
        ChatTurns.Clear();
        IsHistoryVisible = false;
        IsMemoryManagementVisible = false;
        IsInboxMode = false;
        ChatHistoryStatus = "新对话；原来的对话仍在历史中。";
        ConversationContextNotice = string.Empty;
        OnPropertyChanged(nameof(CurrentChatSessionId));
        RefreshGreeting(DateTimeOffset.Now, force: true);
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
        TrackAcademicProposalChanges(session, turn);
        ChatHistorySaveTask = PersistChatTurnAsync(session, ToStoredTurn(turn));
    }

    private void TrackAcademicProposalChanges(ChatHistorySession session, ChatTurnViewModel turn)
    {
        if (_chatHistoryStore is not { } store || turn.AcademicImport is null || turn.AcademicProposals is null) return;
        foreach (var card in turn.AcademicProposals)
            card.ResolutionChanged += () =>
            {
                if (_disposed || !ReferenceEquals(_chatHistoryStore, store)) return;
                ChatHistorySaveTask = PersistChatTurnAsync(session, ToStoredTurn(turn), updateSessionList: false);
            };
    }

    private static ChatHistoryTurn ToStoredTurn(ChatTurnViewModel turn)
    {
        var now = turn.CompletedAtUtc ?? DateTimeOffset.UtcNow;
        return new ChatHistoryTurn(turn.TurnId, turn.Question, turn.Answer, turn.Citations,
            turn.EvidenceNotice, turn.ModelLabel, turn.Sources?.ToArray() ?? [], turn.ScopeSnapshot,
            turn.StartedAtUtc ?? now, now, turn.Elapsed.Ticks, turn.TokenUsage, turn.ModelRequests,
            turn.UsageReportedRequests, ChatHistoryTurnStatus.Completed)
        {
            MediaScope = turn.MediaScope,
            MediaReceipt = turn.MediaReceipt,
            PublicWebSources = turn.PublicWebSources,
            IsAcademicChatContext = turn.IsAcademicChatContext,
            AcademicImport = turn.AcademicImport is { } academic && turn.AcademicProposals is { } cards
                ? academic with { Proposals = cards.Select(card => card.SavedState).ToArray() } : null,
            ContextScope = turn.ContextScope,
            ProcessingSteps = turn.ProcessingSteps is { Count: > 0 } steps ? steps.ToArray() : null,
            FullReadProgress = turn.FullReadProgress,
            AnswerDraft = turn.AnswerDraft,
            ReviewFeedback = turn.IsReviewed ? turn.ReviewFeedback : null
        };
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

    private async Task PersistChatTurnAsync(ChatHistorySession session, ChatHistoryTurn turn, bool updateSessionList = true)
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
            if (!updateSessionList) return;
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
        var lateUpdates = new Dictionary<string, ChatHistorySession>(StringComparer.Ordinal);
        _historyUpdatesDuringRead = lateUpdates;
        try
        {
            var sessions = await Task.Run(() => store.ListSessions(offset, HistoryPageSize));
            if (_disposed || version != _historyReadVersion || !ReferenceEquals(store, _chatHistoryStore)) return;
            if (!append) HistorySessions.Clear();
            foreach (var session in sessions)
                if (HistorySessions.All(item => item.SessionId != session.SessionId)) HistorySessions.Add(session);
            foreach (var update in lateUpdates.Values) MergeHistorySession(update);
            ChatHistoryStatus = HistorySessions.Count == 0 ? "暂无已保存对话。" : $"已显示 {HistorySessions.Count} 个本地对话；点击继续，不会自动发送。";
            SelectedHistorySession ??= HistorySessions.FirstOrDefault();
        }
        catch { if (!_disposed && version == _historyReadVersion) { ChatHistoryStatus = "历史未能读取；没有删除已有记录。"; SetWorkspaceNotice(ChatHistoryStatus); } }
        finally { if (ReferenceEquals(_historyUpdatesDuringRead, lateUpdates)) _historyUpdatesDuringRead = null; }
        RefreshHistoryCommands();
    }

    internal void MergeSharedHistorySession(ChatHistorySession updated)
    {
        if (_historyUpdatesDuringRead is { } pending &&
            (!pending.TryGetValue(updated.SessionId, out var previous) || previous.UpdatedAtUtc <= updated.UpdatedAtUtc))
            pending[updated.SessionId] = updated;
        MergeHistorySession(updated);
        LoadMoreHistorySessionsCommand.NotifyCanExecuteChanged();
    }

    private void MergeHistorySession(ChatHistorySession updated)
    {
        var previous = HistorySessions.FirstOrDefault(item => item.SessionId == updated.SessionId);
        if (previous == updated || previous is not null && previous.UpdatedAtUtc > updated.UpdatedAtUtc) return;
        // Insert a recent save into the loaded range only. The next page uses this range as its offset.
        if (previous is null && HistorySessions.Count >= HistoryPageSize && HistorySessionComesBefore(HistorySessions[^1], updated)) return;
        var wasSelected = SelectedHistorySession?.SessionId == updated.SessionId;
        if (previous is not null) HistorySessions.Remove(previous);
        var index = 0;
        while (index < HistorySessions.Count && HistorySessionComesBefore(HistorySessions[index], updated)) index++;
        HistorySessions.Insert(index, updated);
        if (wasSelected) SelectedHistorySession = updated;
    }

    private static bool HistorySessionComesBefore(ChatHistorySession first, ChatHistorySession second) =>
        first.UpdatedAtUtc > second.UpdatedAtUtc || (first.UpdatedAtUtc == second.UpdatedAtUtc &&
        StringComparer.Ordinal.Compare(first.SessionId, second.SessionId) < 0);

    internal Task OpenSavedChatAsync(ChatHistorySession session) => OpenHistorySessionAsync(session, routeToThread: false);

    private async Task OpenHistorySessionAsync(ChatHistorySession? session, bool routeToThread = true)
    {
        if (session is null || _chatHistoryStore is not { } store || _disposed || IsStorageManagementBusy || IsSharedStorageBusy) return;
        if (routeToThread && _openHistoryThread is not null)
        {
            await _openHistoryThread(session);
            return;
        }
        if (_aiBusy) return;
        var version = ++_historyReadVersion;
        try
        {
            await ChatHistorySaveTask;
            var page = await Task.Run(() => store.ReadTurns(session.SessionId, count: HistoryPageSize));
            if (_disposed || _aiBusy || IsStorageManagementBusy || version != _historyReadVersion || !ReferenceEquals(store, _chatHistoryStore)) return;
            _currentHistorySession = session;
            _pendingHistoryTurn = null;
            _olderHistorySequence = page.OlderSequence;
            ClearSelectedAttachments();
            ClearLastAiFailure();
            ResetScopeAppendSession();
            InvalidateLocalAiAnswer();
            ChatTurns.Clear();
            foreach (var turn in page.Turns) ChatTurns.Add(ToViewModel(session, turn));
            _finishingHistoryOpen = true;
            try { IsHistoryVisible = false; }
            finally { _finishingHistoryOpen = false; }
            IsMemoryManagementVisible = false;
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
                if (ChatTurns.All(item => item.TurnId != turn.TurnId)) ChatTurns.Insert(0, ToViewModel(session, turn));
            _olderHistorySequence = page.OlderSequence;
            ChatHistoryStatus = $"当前已加载 {ChatTurns.Count} 条问答；其余仍保存在加密历史中。";
        }
        catch { if (!_disposed) { ChatHistoryStatus = "更早对话未能读取；当前回答保留。"; SetWorkspaceNotice(ChatHistoryStatus); } }
        RefreshHistoryCommands();
    }

    private ChatTurnViewModel ToViewModel(ChatHistorySession session, ChatHistoryTurn turn)
    {
        var view = ToViewModel(turn);
        if (turn.AcademicImport is not { } academic) return view;
        var store = _chatHistoryStore;
        var references = new ObservableCollection<AcademicChatReferenceChip>(
            academic.References.Select(reference => CreateAcademicReferenceChip(reference.ItemId, reference.Title)));
        void AddSavedReference(string id, string title)
        {
            if (references.All(chip => chip.ItemId != id)) references.Add(CreateAcademicReferenceChip(id, title));
        }

        var cards = new ObservableCollection<AcademicChatProposalViewModel>();
        foreach (var state in academic.Proposals)
        {
            cards.Add(new AcademicChatProposalViewModel(state.Proposal, (proposal, disposition) =>
                    _academicFeedback!.ApplyChatImportProposalAsync(
                        proposal, disposition, academic.ModelId, academic.RawModelOutput, academic.ContextSummary, store!.AccountId),
                item => AddSavedReference(item.Id, item.Value.DisplayTitle ?? item.Value.Title), state,
                canCommit: () => !_disposed && !_historyDraining && !IsStorageManagementBusy &&
                    store is not null && ReferenceEquals(store, _chatHistoryStore) && _academicFeedback is not null));
            if (state.SavedItemId is { } id && state.SavedItemTitle is { } title) AddSavedReference(id, title);
        }
        view = view with { AcademicImport = academic, AcademicProposals = cards, ReferencedAcademicItems = references };
        TrackAcademicProposalChanges(session, view);
        return view;
    }

    private static ChatTurnViewModel ToViewModel(ChatHistoryTurn turn) => new(turn.Question,
        turn.Status == ChatHistoryTurnStatus.Completed ? turn.Answer : "上次请求没有完成；未自动重发。可重新输入问题继续。",
        turn.Citations, turn.EvidenceNotice, turn.ModelLabel, turn.Sources)
    {
        TurnId = turn.TurnId, StartedAtUtc = turn.StartedAtUtc, CompletedAtUtc = turn.CompletedAtUtc,
        ScopeSnapshot = turn.Scope, HistoryStatus = turn.Status == ChatHistoryTurnStatus.Pending ? ChatHistoryTurnStatus.Interrupted : turn.Status,
        ContextScope = turn.ContextScope,
        AcademicScopeRecorded = turn.IsAcademicChatContext && turn.ContextScope is not null,
        AcademicScope = turn.IsAcademicChatContext ? turn.ContextScope?.ToQueryScope() : null,
        MediaScope = turn.MediaScope,
        MediaReceipt = turn.MediaReceipt,
        PublicWebSources = turn.PublicWebSources,
        IsAcademicChatContext = turn.IsAcademicChatContext,
        Elapsed = TimeSpan.FromTicks(turn.ElapsedTicks), TokenUsage = turn.TokenUsage,
        ModelRequests = turn.ModelRequests, UsageReportedRequests = turn.UsageReportedRequests,
        ProcessingSteps = turn.ProcessingSteps,
        FullReadProgress = turn.FullReadProgress,
        AnswerDraft = turn.AnswerDraft,
        ReviewFeedback = turn.ReviewFeedback,
        IsReviewed = turn.ReviewFeedback is not null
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
