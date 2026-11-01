using QqAiAssistant.App.Models;
using QqAiAssistant.App.Services;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly SemaphoreSlim _archiveSyncOperation = new(1, 1);
    private CancellationTokenSource? _automaticArchiveSync;
    private CancellationTokenSource? _manualArchiveSync;
    private TaskCompletionSource<bool>? _archivedOnlyDecision;
    private Guid? _archivedOnlyGeneration;
    private long _readinessVersion;
    private string? _automaticQueuedScopeKey;
    private bool _preparingQuestionRange;
    private bool _manualArchiveSyncRunning;
    private bool _automaticSyncPaused;
    private string _autoSyncStatus = "提问或刷新前核对来源请求区段；已归档不等于 QQ 历史完整。";
    private string _autoSyncIssueDetails = string.Empty;
    private bool _questionUsedArchivedOnly;

    public string AutoSyncStatus { get => _autoSyncStatus; private set => SetProperty(ref _autoSyncStatus, value); }
    public string AutoSyncIssueDetails { get => _autoSyncIssueDetails; private set => SetProperty(ref _autoSyncIssueDetails, value); }
    public bool CanContinueWithArchived => _archivedOnlyDecision is not null && !_disposed;
    public bool QuestionUsedArchivedOnly { get => _questionUsedArchivedOnly; private set => SetProperty(ref _questionUsedArchivedOnly, value); }
    public RelayCommand ContinueWithArchivedCommand { get; private set; } = null!;
    public RelayCommand RetrySyncFromNoticeCommand { get; private set; } = null!;
    public AsyncRelayCommand RefreshMessagesCommand { get; private set; } = null!;
    public Task AutomaticArchiveSyncTask { get; private set; } = Task.CompletedTask;
    internal TimeSpan QuestionReadinessWait { get; set; } = TimeSpan.FromSeconds(15);

    private void InitializeArchiveSync()
    {
        TimeRange.PropertyChanged += OnArchiveTimelineInteractionChanged;
        _lifetime.Token.Register(() => TimeRange.PropertyChanged -= OnArchiveTimelineInteractionChanged);
        ContinueWithArchivedCommand = new RelayCommand(() =>
        {
            if (_archivedOnlyDecision is not { } decision || _archivedOnlyGeneration is not { } generation ||
                !IsCurrentGeneration(generation)) return;
            if (decision.TrySetResult(true)) IsSettingsVisible = false;
        }, () => CanContinueWithArchived);
        RefreshMessagesCommand = new AsyncRelayCommand(RefreshMessagesAsync,
            () => !_disposed && !_aiBusy && !IsStorageManagementBusy && _liveSession is IArchiveRefreshSession);
        RetrySyncFromNoticeCommand = new RelayCommand(() =>
        {
            if (_archivedOnlyDecision is { } decision && _archivedOnlyGeneration is { } generation && IsCurrentGeneration(generation))
                decision.TrySetResult(false); // Retry inside the original question operation, never a second AI request.
            else if (RefreshMessagesCommand.CanExecute(null)) RefreshMessagesCommand.Execute(null);
        }, () => CanRetrySyncFromNotice);
    }

    private void OnArchiveTimelineInteractionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(TimeRangeViewModel.IsTimelineInteracting) || _disposed) return;
        if (TimeRange.IsTimelineInteracting)
        { _automaticArchiveSync?.Cancel(); _automaticQueuedScopeKey = null; }
        else ScheduleAutomaticRangeSync();
    }

    /// <summary>Call before StartAiOperation and before capturing its scope generation.</summary>
    public void PrepareQuestionRange()
    {
        _preparingQuestionRange = true;
        try { TimeRange.RefreshFollowingNow(); }
        finally { _preparingQuestionRange = false; }
    }

    public async Task<bool> EnsureArchiveReadyForQuestionAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _automaticSyncPaused = false;
        QuestionUsedArchivedOnly = false;
        if (!SyncBeforeAsk)
        {
            QuestionUsedArchivedOnly = true;
            AutoSyncStatus = "发送前补查已关闭；本次仅按已有归档回答。";
            return true;
        }
        if (_liveSession is not IArchiveReadinessSession readiness) return true;
        var active = _liveSession.ScopeManager.GetCurrent();
        if (active is null) return false;
        var version = _readinessVersion;
        // Sending a question does not cancel a user's ongoing backfill. If its
        // captured operation is busy, this question uses the available archive.
        if (_aiBusy) SetAiStage("核对所选消息");
        ArchiveRangeReadiness result;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(QuestionReadinessWait);
        try
        {
            result = await SynchronizeCapturedRangeAsync(readiness, active.Scope, wait.Token, questionPreflight: true).WaitAsync(wait.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        { result = new(false, active.Scope.GroupIds.Select(key => new ArchiveSyncIssue(key, HistoryFailureCode.SourceTimeout)).ToArray()); }
        catch (Exception exception)
        { result = new(false, active.Scope.GroupIds.Select(key => new ArchiveSyncIssue(key, HistoryFailureClassifier.Classify(exception))).ToArray()); }
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed || version != _readinessVersion || !IsCurrentGeneration(active.Generation)) return false;
        // An unrelated startup/backfill failure cannot widen this question's captured authorization.
        result = result with { Issues = result.Issues.Where(item => active.Scope.ConversationIds.Contains(item.ScopeKey)).ToArray(),
            Warnings = result.Warnings.Where(item => active.Scope.ConversationIds.Contains(item.ScopeKey)).ToArray() };
        RefreshArchiveAvailability(force: true);
        if (result.NothingRequested)
        {
            AutoSyncIssueDetails = string.Empty;
            AutoSyncStatus = "所选时段尚未到来，没有可向来源补查的区段；本次按已有归档回答。";
            return true;
        }
        if (result.RequestsFinished)
        {
            AutoSyncIssueDetails = DescribeWarnings(result);
            AutoSyncStatus = result.Warnings.Count == 0 ? "所选区段的来源补查请求已结束；不保证 QQ 保留了完整历史。" :
                "来源翻页已结束，但有消息内容冲突；已有原文保留，回答会标明不确定性。";
            SetWorkspaceNotice(result.Warnings.Count == 0 ? string.Empty : AutoSyncStatus, isError: false);
            return true;
        }
        _ = DescribeUnfinished(result);
        QuestionUsedArchivedOnly = true;
        AutoSyncStatus = result.BackgroundBusy ? "后台仍在补查；本题先按已有归档回答，部分历史尚未核对。" :
            "部分历史尚未核对；本题先按已有归档回答，可稍后手动重试同步。";
        SetWorkspaceNotice(AutoSyncStatus, isError: false);
        return true;
    }

    private async Task RefreshMessagesAsync()
    {
        if (_liveSession is not IArchiveRefreshSession refresh || _disposed || IsStorageManagementBusy) return;
        _automaticSyncPaused = false;
        PrepareQuestionRange();
        if (!TimeRange.IsValid)
        {
            AutoSyncStatus = "请先填写有效的参考时间，再刷新。";
            SetWorkspaceNotice(AutoSyncStatus);
            return;
        }
        QueryScope? scope = IsInboxMode && ActiveConversation is { } active
            ? new QueryScope([active.GroupId], TimeRange.StartUtcInclusive, TimeRange.EndUtcExclusive)
            : CaptureSelectedLocalScope();
        if (scope is null)
        {
            AutoSyncStatus = "请先选择会话和有效时间，再刷新。";
            SetWorkspaceNotice(AutoSyncStatus);
            return;
        }
        var version = _readinessVersion;
        _automaticArchiveSync?.Cancel();
        _manualArchiveSync?.Cancel();
        _manualArchiveSync?.Dispose();
        _manualArchiveSync = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = _manualArchiveSync.Token;
        _manualArchiveSyncRunning = true;
        try
        {
            var result = await SynchronizeCapturedRangeAsync(refresh, scope, token, forcedRefresh: refresh);
            if (_disposed || version != _readinessVersion) return;
            if (result.NothingRequested)
            {
                AutoSyncIssueDetails = string.Empty;
                AutoSyncStatus = "所选时段尚未到来，没有发出来源请求；已有本地记录照常显示。";
                RefreshArchiveAvailability(force: true);
                if (IsInboxMode && IsInboxForeground && ActiveConversation is not null)
                    await LoadInboxPageAsync(older: false);
                return;
            }
            AutoSyncStatus = result.RequestsFinished
                ? result.Warnings.Count == 0
                    ? "来源补查请求已结束，正在显示最新本地归档；不保证 QQ 历史完整。"
                    : "来源翻页已结束；存在消息内容冲突，保留原文并在引用中标记不确定性。"
                : DescribeUnfinished(result) + " 已有本地记录仍保留；需要登录时请手动点连接。";
            AutoSyncIssueDetails = result.RequestsFinished ? DescribeWarnings(result) : AutoSyncIssueDetails;
            SetWorkspaceNotice(!result.RequestsFinished || result.Warnings.Count > 0
                    ? AutoSyncStatus + (AutoSyncIssueDetails.Length == 0 ? string.Empty : "\n" + AutoSyncIssueDetails)
                    : string.Empty,
                isError: !result.RequestsFinished);
            RefreshArchiveAvailability(force: true);
            if (IsInboxMode && IsInboxForeground && ActiveConversation is not null)
                await LoadInboxPageAsync(older: false);
        }
        catch (OperationCanceledException)
        {
            if (!_disposed && version == _readinessVersion)
            {
                AutoSyncStatus = "刷新已取消；已保存记录保留，本次没有发送 AI。";
                SetWorkspaceNotice(string.Empty, isError: false);
            }
        }
        catch (Exception exception)
        {
            if (!_disposed && version == _readinessVersion)
            {
                var code = HistoryFailureClassifier.Classify(exception);
                AutoSyncStatus = DescribeUnfinished(new(false, scope.GroupIds.Select(key =>
                    new ArchiveSyncIssue(key, code)).ToArray())) + " 已有归档保留，未发送 AI。";
                SetWorkspaceNotice(AutoSyncStatus + "\n" + AutoSyncIssueDetails);
            }
        }
        finally { _manualArchiveSyncRunning = false; }
    }

    private async Task<ArchiveRangeReadiness> SynchronizeCapturedRangeAsync(IArchiveReadinessSession readiness,
        QueryScope scope, CancellationToken cancellationToken, IArchiveRefreshSession? forcedRefresh = null, bool questionPreflight = false)
    {
        // Future portions cannot be synchronized. Query boundaries remain visible and unchanged.
        var now = TimeRange.CaptureUtcNow();
        var end = scope.EndUtcExclusive > now ? now : scope.EndUtcExclusive;
        if (end <= scope.StartUtcInclusive) return ArchiveRangeReadiness.NothingToRequest;
        var choices = scope.GroupIds.Select(key => new DesktopCollectionChoice(key,
            Groups.FirstOrDefault(item => item.GroupId == key)?.DisplayName ?? "所选会话", GroupCollectionMode.BackfillOnOpen)).ToArray();
        if (questionPreflight)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_archiveSyncOperation.Wait(0)) return new(false, choices.Select(item => new ArchiveSyncIssue(item.GroupId,
                HistoryFailureCode.StateInvalid)).ToArray()) { BackgroundBusy = true };
        }
        else await _archiveSyncOperation.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            AutoSyncIssueDetails = string.Empty;
            AutoSyncStatus = forcedRefresh is null
                ? $"正在核对并同步 {choices.Length} 个会话的缺少区段；只保存本机，尚未发送 AI。"
                : $"正在重新核对 {choices.Length} 个会话的来源历史；未完成断点继续，本次只保存本机。";
            if (questionPreflight && readiness is IQuestionArchiveReadinessSession question)
                return await question.EnsureQuestionArchiveRangeAsync(choices, scope.StartUtcInclusive, end, cancellationToken);
            return forcedRefresh is null
                ? await readiness.EnsureArchiveRangeAsync(choices, scope.StartUtcInclusive, end, cancellationToken)
                : await forcedRefresh.RefreshArchiveRangeAsync(choices, scope.StartUtcInclusive, end, cancellationToken);
        }
        finally { _archiveSyncOperation.Release(); }
    }

    private void ScheduleAutomaticRangeSync()
    {
        RefreshMessagesCommand?.NotifyCanExecuteChanged();
        if (RefreshMessagesCommand is null || !SyncBeforeAsk || TimeRange.IsTimelineInteracting || _startupOfflineSelected || _automaticSyncPaused || _preparingQuestionRange || _confirmingScope || _manualArchiveSyncRunning || _disposed || _aiBusy || IsStorageManagementBusy || !_isConnected ||
            _liveSession is not IArchiveReadinessSession readiness || CaptureSelectedLocalScope() is not { } scope) return;
        var key = ScopeKey(scope);
        if (key == _automaticQueuedScopeKey) return;
        // Resolve now only for a changed user reference, not for each realtime
        // catalog/status event. Otherwise incoming messages could cancel their
        // own background synchronization by constantly advancing the scope.
        // A manually confirmed scope is never moved here: that would revoke the user's
        // consent behind their back; the next question asks for the moved range instead.
        if (_autoAuthorizeSelectedScope || _liveSession.ScopeManager.GetCurrent() is null) PrepareQuestionRange();
        var resolvedScope = CaptureSelectedLocalScope();
        if (resolvedScope is null) return;
        scope = resolvedScope;
        key = ScopeKey(scope);
        _automaticQueuedScopeKey = key;
        _automaticArchiveSync?.Cancel();
        _automaticArchiveSync?.Dispose();
        _automaticArchiveSync = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var token = _automaticArchiveSync.Token;
        var version = _readinessVersion;
        AutomaticArchiveSyncTask = SynchronizeAfterSelectionAsync();
        async Task SynchronizeAfterSelectionAsync()
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(600), token);
                token.ThrowIfCancellationRequested();
                if (_aiBusy || IsStorageManagementBusy || version != _readinessVersion) return;
                var result = await SynchronizeCapturedRangeAsync(readiness, scope, token);
                if (_disposed || token.IsCancellationRequested || version != _readinessVersion) return;
                if (result.NothingRequested)
                {
                    AutoSyncIssueDetails = string.Empty;
                    AutoSyncStatus = "当前参考区段尚未到来，没有发出来源请求。";
                    return;
                }
                AutoSyncStatus = result.RequestsFinished
                    ? result.Warnings.Count == 0
                        ? "当前参考区段的来源请求已结束；QQ 历史仍可能缺失。"
                        : "当前参考区段已完成来源翻页；存在内容冲突，AI 引用会说明不确定性。"
                    : DescribeUnfinished(result) + " 提问前会再次核对；不会自动上传 AI。";
                AutoSyncIssueDetails = result.RequestsFinished ? DescribeWarnings(result) : AutoSyncIssueDetails;
                SetWorkspaceNotice(!result.RequestsFinished || result.Warnings.Count > 0
                        ? AutoSyncStatus + (AutoSyncIssueDetails.Length == 0 ? string.Empty : "\n" + AutoSyncIssueDetails)
                        : string.Empty,
                    isError: !result.RequestsFinished);
                RefreshArchiveAvailability(force: true);
            }
            catch (OperationCanceledException) { }
            catch (Exception exception)
            {
                if (!_disposed && !token.IsCancellationRequested && version == _readinessVersion)
                {
                    AutoSyncStatus = $"自动同步未完成：{FailureReason(HistoryFailureClassifier.Classify(exception))}。";
                    SetWorkspaceNotice(AutoSyncStatus);
                }
            }
        }
    }

    private QueryScope? CaptureSelectedLocalScope() => SelectedCount is >= 1 and <= MaximumSelectedGroups && TimeRange.IsValid
        ? new QueryScope(Groups.Where(item => item.IsSelected).Select(item => item.GroupId),
            TimeRange.StartUtcInclusive, TimeRange.EndUtcExclusive) : null;

    private static string ScopeKey(QueryScope scope) => string.Join('|', scope.GroupIds.Order(StringComparer.Ordinal)) +
        $"/{scope.StartUtcInclusive.UtcTicks}/{scope.EndUtcExclusive.UtcTicks}";

    private string DescribeUnfinished(ArchiveRangeReadiness result)
    {
        var issues = result.Issues.GroupBy(item => item.ScopeKey, StringComparer.Ordinal).Select(item => item.First()).ToArray();
        var names = issues.Select(item => Groups.FirstOrDefault(group => group.GroupId == item.ScopeKey)?.DisplayName ?? "所选会话").ToArray();
        AutoSyncIssueDetails = string.Join("\n", issues.Select((item, index) =>
            $"{index + 1}. {names[index]}：{FailureReason(item.ErrorCode)} [{item.ErrorCode}]" +
            (item.IsCoolingDown ? " · 重复失败已冷却，保留归档与断点；手动重试可解除" : string.Empty)));
        return $"{issues.Length} 个会话的补查未完成" + (names.Length == 0 ? "。" : $"：{string.Join("、", names.Take(5))}{(names.Length > 5 ? "等（完整名单及原因见同步详情）" : string.Empty)}。");
    }

    private string DescribeWarnings(ArchiveRangeReadiness result)
    {
        if (result.Warnings.Count == 0) return string.Empty;
        var distinct = result.Warnings.Select(item => item.ScopeKey).Distinct(StringComparer.Ordinal).ToArray();
        var names = distinct.Select(key => Groups.FirstOrDefault(group => group.GroupId == key)?.DisplayName ?? "所选会话").ToArray();
        return $"内容存在冲突的会话：{string.Join("、", names)}。已保留原文；冲突版本未覆盖，并会在原文引用中标为不确定。";
    }

    private string FailureReason(HistoryFailureCode code) => code switch
    {
        HistoryFailureCode.MessageIdentityConflict => "同一条消息返回了不同内容；已保留原文、隔离冲突版本并继续其他消息",
        HistoryFailureCode.StorageWriteDenied => "D 盘存储保护条件未满足，写入已停止",
        HistoryFailureCode.InvalidData => "来源或本地数据格式核验未通过",
        HistoryFailureCode.AccessDenied => "本地存储权限不满足",
        HistoryFailureCode.StorageIo => "本地存储读写失败",
        HistoryFailureCode.CursorMissing => "来源没有提供下一批的位置；已保存记录保留，尚未确认核对结束",
        HistoryFailureCode.CursorRepeated => "来源重复返回同一翻页位置，未能继续前进；已保留记录，可稍后从最新消息重新核对",
        HistoryFailureCode.Incomplete => "本轮尚未得到明确的结束信号；已有记录保留，不表示断网或历史完整",
        HistoryFailureCode.SourceTimeout => "QQ 历史请求超时；已保存批次保留，可稍后续查",
        HistoryFailureCode.SourceTransport => "本机 QQ 历史通道传输失败；请检查后台连接后重试",
        HistoryFailureCode.SourceHttpRejected => "本机历史接口拒绝请求；请查看错误代码，不必反复扫码",
        HistoryFailureCode.SourceApiRejected => "QQ 来源拒绝历史查询；已保存记录保留，可稍后重试",
        HistoryFailureCode.SourceUnsupported => "当前 QQ 接口不支持这项历史查询；实时连接不代表旧消息可查",
        HistoryFailureCode.RateLimitDeferred => "为减少对 QQ 的请求，本轮暂缓补查这个会话；已保存断点，稍后自动续传或可手动补查",
        HistoryFailureCode.SourceNoHistoryAnchor => "当前内核尚无这个会话的翻页起点（启动后还没收到它的新消息）；收到新消息后可再补查，已有归档保留",
        HistoryFailureCode.SourcePayloadTooLarge => "来源单批响应超过安全上限，未将截断数据作为成功归档",
        HistoryFailureCode.SourceInvalidJson => "来源响应格式损坏，未能读取这一批",
        HistoryFailureCode.SourceInvalidShape => "来源响应字段不符合预期，未能读取这一批",
        HistoryFailureCode.SourceIdentityMismatch => "来源账号或会话身份不一致，已停止此批以免串入其他会话",
        HistoryFailureCode.SourceInvalidMessage => "来源消息未通过格式或身份校验，已有原文保留",
        HistoryFailureCode.SourceUnavailable => _isConnected
            ? "QQ 已连接，但来源接口或历史翻页未完成；已写入页保留，可重试续查"
            : "QQ 尚未连接，补查没有开始；先连接 QQ 再同步",
        HistoryFailureCode.InvalidRequest => "会话或时间参数未通过校验",
        HistoryFailureCode.StateInvalid => "任务状态未就绪，或前序失败后尚未尝试此会话",
        _ => "本轮未能完成；已有归档保留"
    };

    private bool IsCurrentGeneration(Guid generation)
    {
        try { _liveSession!.ScopeManager.GetActive(generation); return true; }
        catch (Exception exception) when (exception is NoActiveScopeException or StaleScopeException) { return false; }
    }

    private void InvalidateArchiveReadiness()
    {
        var wasWaiting = _archivedOnlyDecision is not null;
        var wasRefreshing = _manualArchiveSyncRunning;
        _readinessVersion++;
        _automaticQueuedScopeKey = null;
        _automaticArchiveSync?.Cancel();
        _manualArchiveSync?.Cancel();
        _archivedOnlyDecision?.TrySetResult(false);
        _archivedOnlyDecision = null;
        _archivedOnlyGeneration = null;
        NotifyArchivedDecision();
        if ((wasWaiting || wasRefreshing) && !_disposed)
        {
            AutoSyncIssueDetails = string.Empty;
            AutoSyncStatus = wasWaiting
                ? "参考范围或授权已改变；已取消旧范围的继续选项，请按当前范围重新提问。"
                : "参考范围或授权已改变；已取消当前刷新，请按新范围重新刷新。";
            SetWorkspaceNotice(AutoSyncStatus, isError: false);
        }
    }

    private void NotifyArchivedDecision()
    {
        OnPropertyChanged(nameof(CanContinueWithArchived));
        OnPropertyChanged(nameof(CanCancelFromNotice));
        OnPropertyChanged(nameof(CanRetrySyncFromNotice));
        ContinueWithArchivedCommand?.NotifyCanExecuteChanged();
        RetrySyncFromNoticeCommand?.NotifyCanExecuteChanged();
    }
}
