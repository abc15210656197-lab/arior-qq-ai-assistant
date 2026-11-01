using System.Collections.ObjectModel;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private Func<QueryScope, LocalArchiveSnapshot>? _readArchiveSnapshot;
    private LocalArchiveSnapshot? _archiveSnapshot;
    private string? _archiveSnapshotKey;
    private long _archiveSnapshotVersion;
    private (QueryScope Scope, long Version)? _pendingArchiveAvailability;
    private bool _archiveAvailabilityLoading;
    private string _archiveAvailabilityText = "选择群聊和时间，查看可用归档";
    private string _archiveAvailabilityDetail = "本地归档不会自动变成今天的新消息。";
    private string _archivedRangeText = string.Empty;
    private string _aiPendingQuestion = string.Empty;
    private static readonly HashSet<string> CapabilityQuestions = new(StringComparer.Ordinal)
    {
        "你都能看到什么", "你能看到什么", "你可以看到什么", "你能看什么", "能看到什么",
        "看看当前可参考的范围", "当前可参考的范围", "你能做什么", "你都能做什么",
        "你有什么功能", "你有哪些功能", "你能读取哪些内容", "你能读取什么",
        "你可以读取哪些消息", "我能问什么", "你可以帮我什么", "whatcanyousee", "whatcanyoudo"
    };

    public ObservableCollection<ChatTurnViewModel> ChatTurns { get; } = [];
    public bool HasChatTurns => ChatTurns.Count != 0;
    public bool IsAiBusy => _aiBusy;
    public bool IsChatEmpty => !HasChatTurns && !_aiBusy;
    public string AiEffortLabel => SelectedAiReasoningOption?.Label ?? (IsQwenProvider ? "关闭思考" : "低");
    public string AiPendingQuestion { get => _aiPendingQuestion; private set => SetProperty(ref _aiPendingQuestion, value); }
    public string ArchiveAvailabilityText { get => _archiveAvailabilityText; private set => SetProperty(ref _archiveAvailabilityText, value); }
    public string ArchiveAvailabilityDetail { get => _archiveAvailabilityDetail; private set => SetProperty(ref _archiveAvailabilityDetail, value); }
    public string ArchivedRangeText { get => _archivedRangeText; private set => SetProperty(ref _archivedRangeText, value); }
    public RelayCommand UseArchivedRangeCommand { get; private set; } = null!;
    public AsyncRelayCommand RefreshArchiveAvailabilityCommand { get; private set; } = null!;
    public RelayCommand ShowScopeCommand { get; private set; } = null!;
    public RelayCommand FillSummaryQuestionCommand { get; private set; } = null!;
    public Task ArchiveAvailabilityRefreshTask { get; private set; } = Task.CompletedTask;

    public static bool IsCapabilityQuestion(string question)
    {
        var normalized = new string(question.Where(character => !char.IsWhiteSpace(character) &&
            !char.IsPunctuation(character)).ToArray()).ToLowerInvariant();
        return CapabilityQuestions.Contains(normalized);
    }

    private void InitializeChat(Func<QueryScope, LocalArchiveSnapshot>? readArchiveSnapshot)
    {
        InitializeChatHistory();
        _readArchiveSnapshot = readArchiveSnapshot;
        ChatTurns.CollectionChanged += (_, _) => RefreshChatProperties();
        UseArchivedRangeCommand = new RelayCommand(UseArchivedRange, () => !_disposed && !_aiBusy &&
            _archiveSnapshot is { SelectedGroupArchivedMessages: > 0, FirstArchivedUtc: not null, LastArchivedUtc: not null });
        RefreshArchiveAvailabilityCommand = new AsyncRelayCommand(async () =>
        {
            RefreshArchiveAvailability(force: true);
            await ArchiveAvailabilityRefreshTask;
        }, () => !_disposed && _readArchiveSnapshot is not null);
        ShowScopeCommand = new RelayCommand(() =>
        {
            AiQuestion = "你都能看到什么？";
            if (AskAiCommand.CanExecute(null)) AskAiCommand.Execute(null);
        }, () => IsAiAvailable && !_aiBusy && !_disposed);
        FillSummaryQuestionCommand = new RelayCommand(() => AiQuestion = "总结所选时间内的通知，并附原文出处。",
            () => !_aiBusy && !_disposed);
        RefreshArchiveAvailability();
    }

    private void RefreshChatProperties()
    {
        RefreshHistoryCommands();
        OnPropertyChanged(nameof(HasChatTurns));
        OnPropertyChanged(nameof(IsAiBusy));
        OnPropertyChanged(nameof(IsChatEmpty));
        UseArchivedRangeCommand?.NotifyCanExecuteChanged();
        ShowScopeCommand?.NotifyCanExecuteChanged();
        FillSummaryQuestionCommand?.NotifyCanExecuteChanged();
    }

    private void RefreshArchiveAvailability(bool force = false)
    {
        if (UseArchivedRangeCommand is null || _disposed) return;
        if (SelectedCount is < 1 or > MaximumSelectedGroups || !TimeRange.IsValid)
        {
            _archiveSnapshotVersion++;
            _archiveSnapshotKey = null;
            _archiveSnapshot = null;
            ArchiveAvailabilityText = "请选择群聊和有效时间";
            ArchiveAvailabilityDetail = "选定范围后会显示本机实际已归档的消息数量。";
            ArchivedRangeText = string.Empty;
            UseArchivedRangeCommand.NotifyCanExecuteChanged();
            return;
        }
        if (_readArchiveSnapshot is null)
        {
            ArchiveAvailabilityText = "归档数量将在提问时核对";
            return;
        }
        var groups = Groups.Where(group => group.IsSelected).Select(group => group.GroupId).Order(StringComparer.Ordinal).ToArray();
        var key = string.Join('|', groups) + $"/{TimeRange.StartUtcInclusive.UtcTicks}/{TimeRange.EndUtcExclusive.UtcTicks}";
        if (!force && key == _archiveSnapshotKey) return;
        _archiveSnapshotKey = key;
        var version = ++_archiveSnapshotVersion;
        _archiveSnapshot = null;
        ArchiveAvailabilityText = "正在核对本地归档…";
        ArchivedRangeText = string.Empty;
        UseArchivedRangeCommand.NotifyCanExecuteChanged();
        var scope = new QueryScope(groups, TimeRange.StartUtcInclusive, TimeRange.EndUtcExclusive);
        _pendingArchiveAvailability = (scope, version);
        if (!_archiveAvailabilityLoading) ArchiveAvailabilityRefreshTask = DrainArchiveAvailabilityAsync();
    }

    private async Task DrainArchiveAvailabilityAsync()
    {
        _archiveAvailabilityLoading = true;
        try
        {
            while (!_disposed && _pendingArchiveAvailability is { } pending)
            {
                _pendingArchiveAvailability = null;
                if (pending.Version != _archiveSnapshotVersion) continue;
                await LoadArchiveAvailabilityAsync(pending.Scope, pending.Version, _lifetime.Token);
            }
        }
        finally { _archiveAvailabilityLoading = false; }
    }

    private async Task LoadArchiveAvailabilityAsync(QueryScope scope, long version, CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await Task.Run(() => _readArchiveSnapshot!(scope), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed || version != _archiveSnapshotVersion) return;
            _archiveSnapshot = snapshot;
            ArchiveAvailabilityText = snapshot.ScopedMessages == 0 ? "当前范围暂无归档消息" : $"当前范围有 {snapshot.ScopedMessages} 条已归档消息";
            ArchiveAvailabilityDetail = snapshot.ScopedMessages == 0
                ? "这不是模型故障。请调整参考时间，或连接 QQ 后同步；不会自动扩大范围。"
                : "只参考左侧选定区段；已归档不代表历史完整。";
            ArchivedRangeText = snapshot.FirstArchivedUtc is { } first && snapshot.LastArchivedUtc is { } last
                ? $"所选群本机已有 {snapshot.SelectedGroupArchivedMessages} 条\n{TimeZoneInfo.ConvertTime(first, _displayTimeZone):yyyy-MM-dd HH:mm} ～ {TimeZoneInfo.ConvertTime(last, _displayTimeZone):yyyy-MM-dd HH:mm}（不保证完整）"
                : "所选群还没有本机归档，请先同步。";
            UseArchivedRangeCommand.NotifyCanExecuteChanged();
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (_disposed || version != _archiveSnapshotVersion) return;
            ArchiveAvailabilityText = "未能核对归档数量";
            ArchiveAvailabilityDetail = "没有读取或上传消息正文；请检查 D 盘后点刷新。";
        }
    }

    private void UseArchivedRange()
    {
        if (_archiveSnapshot?.FirstArchivedUtc is not { } first || _archiveSnapshot.LastArchivedUtc is not { } last) return;
        // An explicit click changes the visible range. Never change it on an empty search.
        var start = new DateTimeOffset(first.UtcTicks - first.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);
        var endTicks = last.UtcTicks - last.UtcTicks % TimeSpan.TicksPerMinute + TimeSpan.TicksPerMinute;
        TimeRange.SetRange(start, new DateTimeOffset(endTicks, TimeSpan.Zero));
    }

    private async Task AnswerCapabilitiesAsync(string question, CancellationToken cancellationToken)
    {
        var active = _liveSession!.ScopeManager.GetCurrent();
        if (active is null)
        {
            AiAnswer = "我能根据你选定的群聊 / 好友会话和时间，搜索本机已归档原文、回答问题并给出处。现在尚未选好有效范围，或 AI 只读授权已撤销，因此我不能读取消息。\n\n全部会话收件只把来源可提供的消息存到本机；我看不到未归档内容、QQ 未返回的历史或未解析的附件 / 网页正文，也不会替你发送 QQ 消息。请先在左侧勾选参考会话和时间。";
        }
        else
        {
            var scopedCount = _readArchiveSnapshot is null ? (long?)null :
                (await Task.Run(() => _readArchiveSnapshot(active.Scope), cancellationToken)).ScopedMessages;
            cancellationToken.ThrowIfCancellationRequested();
            _liveSession.ScopeManager.GetActive(active.Generation);
            var groupNames = string.Join("、", Groups.Where(group => active.Scope.GroupIds.Contains(group.GroupId)).Select(group => group.DisplayName));
            AiAnswer = $"我只能参考左侧选定的本机归档。\n参考会话：{groupNames}\n时间：{TimeRange.StartLocalText} 至 {TimeRange.EndLocalText}（结束不含）。\n" +
                (scopedCount.HasValue ? $"这个范围目前有 {scopedCount} 条已归档消息。\n" : "当前数量尚未核对。\n") +
                (scopedCount == 0 ? "普通提问前会尝试同步所选区段；连接失效时提示你连接，不会反复弹扫码。\n" : $"普通提问前会核对同步缺口，然后全量阅读这个范围的已归档文本，太长就分段全部处理；会发送所选范围全部文本给{AiRecipient}，历史仍可能缺失。\n") +
                "所选会话里的 QQ 图片和文件，在“+”菜单勾选“关联所选会话的图片/文件”后由模型按需读取（每题最多 4 张图片或 PDF 页）；取消勾选则本题不读取。\n" +
                "我不能看到未授权会话、未归档消息，也不能读取网页正文、操作 QQ 发消息。全部收件不等于全部历史完整可用；每次问题仍严格按选定会话和时间读取，旧对话不作为额外证据。";
        }
        cancellationToken.ThrowIfCancellationRequested();
        AiEvidenceNotice = "本地能力与范围说明；未读取或上传消息正文。";
        AiRuntimeStatus = "未调用模型，不消耗订阅额度。";
        AddChatTurn(question, "本地范围说明", active?.Generation, cancellationToken);
    }

    private void AddChatTurn(string question, string modelLabel, Guid? generation, CancellationToken cancellationToken,
        IReadOnlyList<QqAiAssistant.App.Services.LocalAi.AiEvidence>? sources = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (generation.HasValue) _liveSession!.ScopeManager.GetActive(generation.Value);
        var now = TimeRange.CaptureUtcNow();
        string? account = null;
        try { account = _chatHistoryStore?.AccountId; }
        catch { ReportHistoryFailure(); }
        var completed = new ChatTurnViewModel(question, AiAnswer, AiCitations, AiEvidenceNotice, modelLabel, sources)
        {
            TurnId = _pendingHistoryTurn?.TurnId ?? Guid.NewGuid().ToString("N"),
            StartedAtUtc = _pendingHistoryTurn?.StartedAtUtc ?? now,
            ScopeSnapshot = _pendingHistoryTurn?.Scope ?? CaptureHistoryScope(account, _liveSession?.ScopeManager.GetCurrent()?.Scope),
            CompletedAtUtc = now,
            Elapsed = _aiStopwatch?.Elapsed ?? TimeSpan.Zero,
            TokenUsage = _answerTokenUsage,
            ModelRequests = _answerModelRequests,
            UsageReportedRequests = _answerUsageRequests
        };
        ChatTurns.Add(completed);
        RecordCompletedChatTurn(completed);
        AddApplicationNotice($"回答完成 · {_aiStopwatch?.Elapsed.TotalSeconds ?? 0:F1} 秒");
    }
}
