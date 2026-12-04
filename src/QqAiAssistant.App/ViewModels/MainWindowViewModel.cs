using System.Collections.ObjectModel;
using System.ComponentModel;
using QqAiAssistant.App.Models;
using QqAiAssistant.App.Services;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Query;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Core.Storage;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    public const int MaximumSelectedGroups = ConversationLimits.MaximumSelected;
    public const int MaximumQueryLength = 200;

    private const int SearchPageSize = 20;
    private const string SearchingStatus = "正在本机搜索原文…";
    private readonly LocalMessageQueryService _queryService;
    private readonly TimeZoneInfo _displayTimeZone;
    private readonly ObservableCollection<SearchHitViewModel> _mutableResults = [];
    private readonly ObservableCollection<GroupOptionViewModel> _mutableGroups;
    private readonly ILiveDesktopSession? _liveSession;
    private readonly ActiveQueryScopeManager? _chatScopeManager;
    private readonly Func<QueryScope, bool>? _confirmAiScope;
    private readonly Action<bool>? _persistAutoAuthorizeSelectedScope;
    private readonly Func<CancellationToken, Task>? _ensureQqLogin;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _isConnected;
    private bool _allowContext;
    private bool _autoAuthorizeSelectedScope;
    private bool _disposed;
    private long _searchVersion;
    private long _latestSearchVersion;
    private bool _confirmingScope;
    private string _connectionStatus = "○ QQ 未连接";
    private string _collectorStatus = "○ NapCat 未启动";
    private string _authorizationStatus = "AI 未授权 · 本地搜索不会上传消息";
    private bool _isRejectingSelection;
    private bool _isHelpVisible = true;
    private string _searchText = string.Empty;
    private string _statusMessage = "请选择会话和参考时间；收件箱浏览、本地搜索不会上传消息。";
    private DesktopHistoryProgress _historyProgress = new(DesktopHistoryPhase.NotStarted);
    private string _historyFailureNoticeText = string.Empty;

    public MainWindowViewModel(
        LocalMessageQueryService queryService,
        IEnumerable<GroupOptionViewModel> groups,
        TimeRangeViewModel timeRange,
        TimeZoneInfo? displayTimeZone = null,
        ILiveDesktopSession? liveSession = null,
        Func<QueryScope, bool>? confirmAiScope = null,
        bool autoAuthorizeSelectedScope = false,
        Action<bool>? persistAutoAuthorizeSelectedScope = null,
        Func<CancellationToken, Task>? ensureQqLogin = null,
        Services.LocalAi.ILocalAiClient? aiClient = null,
        LocalAiEvidenceBuilder? aiEvidenceBuilder = null,
        Func<CancellationToken, Task>? ensureAiRuntime = null,
        Func<CancellationToken, Task<bool>>? loginAiSubscription = null,
        Func<QueryScope, LocalArchiveSnapshot>? readArchiveSnapshot = null,
        FullReadAiService? fullReadAiService = null,
        ActiveQueryScopeManager? chatScopeManager = null)
    {
        _queryService = queryService ??
            throw new ArgumentNullException(nameof(queryService));
        ArgumentNullException.ThrowIfNull(groups);
        TimeRange = timeRange ?? throw new ArgumentNullException(nameof(timeRange));
        _displayTimeZone = displayTimeZone ?? TimeRange.DisplayTimeZone;
        _liveSession = liveSession;
        _chatScopeManager = chatScopeManager ?? liveSession?.ScopeManager;
        _confirmAiScope = confirmAiScope;
        _persistAutoAuthorizeSelectedScope = persistAutoAuthorizeSelectedScope;
        _ensureQqLogin = ensureQqLogin;
        _autoAuthorizeSelectedScope = _liveSession is not null && autoAuthorizeSelectedScope;

        var groupArray = groups.ToArray();
        if (groupArray.Any(group => group is null))
        {
            throw new ArgumentException("Group options cannot contain null.", nameof(groups));
        }
        if (groupArray.Select(group => group.GroupId).Distinct(StringComparer.Ordinal).Count() !=
            groupArray.Length)
        {
            throw new ArgumentException("Group IDs must be unique.", nameof(groups));
        }
        if (groupArray.Count(group => group.IsSelected) > MaximumSelectedGroups)
        {
            throw new ArgumentException(
                $"At most {MaximumSelectedGroups} groups can be selected.",
                nameof(groups));
        }

        _mutableGroups = new ObservableCollection<GroupOptionViewModel>(groupArray);
        Groups = new ReadOnlyObservableCollection<GroupOptionViewModel>(_mutableGroups);
        Results = new ReadOnlyObservableCollection<SearchHitViewModel>(_mutableResults);
        // The search itself runs off the UI thread; overlapping runs are settled by _searchVersion.
        SearchCommand = new RelayCommand(() => SearchTask = SearchCoreAsync(), () => CanSearch);
        ShowHelpCommand = new RelayCommand(() => IsHelpVisible = true);
        DismissHelpCommand = new RelayCommand(() => IsHelpVisible = false);
        ConnectCommand = new AsyncRelayCommand(() => ConnectAsync(startInbox: true),
            () => IsLive && !IsAdditionalChatWindow && !_disposed && !_startupReceptionConnecting);
        ConnectCommand.CanExecuteChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ConnectButtonLabel));
            OnPropertyChanged(nameof(CanConnectFromNotice));
        };
        SynchronizeCommand = new AsyncRelayCommand(SynchronizeAsync, () => CanSynchronize);
        StopCollectionCommand = new RelayCommand(StopCollection, () => IsLive && !IsAdditionalChatWindow);
        AuthorizeCommand = new RelayCommand(Authorize, () => CanAuthorize);
        RevokeCommand = new RelayCommand(RevokeAuthorization, () => IsLive);
        if (_liveSession is not null)
        {
            _liveSession.StatusChanged += OnSessionStatusChanged;
            _statusMessage = "已有归档可直接选群、选时间查询，无需登录 QQ；只有获取新消息时才需连接。";
            _collectorStatus = "○ 采集未开始";
            if (_autoAuthorizeSelectedScope)
                _authorizationStatus = "默认自动授权已开启 · 请选择参考会话和有效时间；当前尚未授权任何范围";
        }

        foreach (var group in Groups)
        {
            group.PropertyChanged += OnGroupPropertyChanged;
        }
        TimeRange.RangeChanged += OnTimeRangeChanged;
        TimeRange.PropertyChanged += OnScopeAppendTimeRangePropertyChanged;
        PropertyChanged += OnScopeAppendQuestionStateChanged;
        InitializeLocalAi(aiClient, aiEvidenceBuilder, ensureAiRuntime, loginAiSubscription, fullReadAiService);
        InitializeChat(readArchiveSnapshot);
        SaveDisplayNameCommand = new RelayCommand(SaveDisplayName);
        InitializeInbox();
        InitializeArchiveSync();
        InitializeWorkspace();
        InitializeReasoning();
        InitializeConversationGrouping();
        InitializeSelectionCost();
        if (IsLive) _isHelpVisible = false;
    }

    public ReadOnlyObservableCollection<GroupOptionViewModel> Groups { get; }

    public TimeRangeViewModel TimeRange { get; }

    public ReadOnlyObservableCollection<SearchHitViewModel> Results { get; }

    public RelayCommand SearchCommand { get; }

    public RelayCommand ShowHelpCommand { get; }

    public RelayCommand DismissHelpCommand { get; }
    public AsyncRelayCommand ConnectCommand { get; }
    public AsyncRelayCommand SynchronizeCommand { get; }
    public RelayCommand StopCollectionCommand { get; }
    public RelayCommand AuthorizeCommand { get; }
    public RelayCommand RevokeCommand { get; }
    public bool IsLive => _liveSession is not null;
    public bool CanSynchronize => IsLive && _isConnected && !IsStorageManagementBusy && SelectedCount is >= 1 and <= MaximumSelectedGroups && TimeRange.IsValid;
    public bool CanAuthorize => IsLive && !_historyDraining && !_aiBusy && SelectedCount is >= 1 and <= MaximumSelectedGroups && TimeRange.IsValid &&
        (_autoAuthorizeSelectedScope || _confirmAiScope is not null);
    public string ConnectionStatus
    {
        get => _connectionStatus;
        private set
        {
            if (!SetProperty(ref _connectionStatus, value)) return;
            OnPropertyChanged(nameof(IsQqConnected)); OnPropertyChanged(nameof(ConnectionStatusText)); OnPropertyChanged(nameof(ConnectButtonLabel));
        }
    }
    public string CollectorStatus
    {
        get => _collectorStatus;
        private set
        {
            if (!SetProperty(ref _collectorStatus, value)) return;
            OnPropertyChanged(nameof(IsCollectorActive)); OnPropertyChanged(nameof(CollectorStatusText));
        }
    }
    // The statuses lead with ● (on) or ○ (off); settings show that as a coloured dot beside the plain text.
    public bool IsQqConnected => _connectionStatus.StartsWith('●');
    internal bool IsLiveConnected => _isConnected;
    public string ConnectionStatusText => _connectionStatus.TrimStart('●', '○', ' ');
    public string ConnectButtonLabel => ConnectCommand.IsRunning || _startupReceptionConnecting
        ? "正在连接 QQ…" : IsQqConnected ? "重新连接" : "连接 QQ";
    public bool IsCollectorActive => _collectorStatus.StartsWith('●');
    public string CollectorStatusText => _collectorStatus.TrimStart('●', '○', ' ');
    public DesktopHistoryProgress HistoryProgress
    {
        get => _historyProgress;
        private set
        {
            if (!SetProperty(ref _historyProgress, value)) return;
            OnPropertyChanged(nameof(HistoryStatus));
            RefreshWorkspaceStatus();
            if (value.Phase == DesktopHistoryPhase.Completed) AddApplicationNotice($"补查结束 · {value.Processed} 条已处理");
            else if (value.Phase == DesktopHistoryPhase.Failed)
            {
                // Startup owns continuation and retry. Its final summary records any window still outstanding.
                if (value.IsStartupBackfill && value.ErrorCode is HistoryFailureCode.Incomplete or HistoryFailureCode.SourceTimeout)
                    return;
                AddApplicationNotice(value.DisplayText);
                // The question pipeline presents its own archive decision if the selected route needs it.
                if (!value.IsSourceLimitation && !value.IsQuestionPreflight)
                {
                    _historyFailureNoticeText = HistoryFailureNotice(value);
                    SetWorkspaceNotice(_historyFailureNoticeText, isError: value.ErrorCode != HistoryFailureCode.Incomplete);
                }
            }
        }
    }
    private static string HistoryFailureNotice(DesktopHistoryProgress progress) =>
        progress.DisplayText + (progress.ErrorCode == HistoryFailureCode.Incomplete
            ? "\n当前会话仍有时段待核对，可继续补查；已有归档仍可使用。"
            : "\n可以检查 QQ 连接后重试；已有本地归档不会删除。");
    public string HistoryStatus => HistoryProgress.DisplayText;
    public string AuthorizationStatus { get => _authorizationStatus; private set => SetProperty(ref _authorizationStatus, value); }
    public string AiStatus => IsLive && _chatScopeManager!.GetCurrent() is not null
        ? _autoAuthorizeSelectedScope ? "● AI 范围已授权（自动）" : "● AI 范围已授权"
        : _autoAuthorizeSelectedScope ? "○ AI 待选有效范围（自动授权已开）" : "○ AI 未授权";
    public bool AutoAuthorizeSelectedScope
    {
        get => _autoAuthorizeSelectedScope;
        set
        {
            if (!IsLive || _disposed || value == _autoAuthorizeSelectedScope) return;
            SetAutomaticAuthorization(value);
        }
    }
    public bool AllowContext
    {
        get => _allowContext;
        set
        {
            if (!SetProperty(ref _allowContext, value)) return;
            RevokeScope();
            ApplyAutomaticAuthorization();
        }
    }
    public string ModeBanner => IsLive
        ? $"主号第三方接入仍有封号风险。AI 接收方：{AiRecipient}；来源历史可能不完整。附件解析、腾讯文档和 AstrBot 尚未启用。"
        : "脱敏演示 · 消息均为完全虚构的本地样例。当前可体验群聊与时间筛选、原文检索；真实 QQ 和 AI 接入尚未启用。";
    public string WindowTitle => IsLive ? "Arior" : "Arior（演示版）";
    public string CollectionTitle => IsLive ? "收录与 AI 授权分开控制" : "这次仅在内存中体验";
    public string CollectionExplanation => IsLive
        ? "全部会话收件与搜索 / AI 参考分开。连接 QQ 后开始全部收件；勾选仅决定补查和查询范围。关闭客户端会停止收件。"
        : "切换模式只演示设置；关闭窗口即退出，没有后台采集。";
    public string FooterText => IsLive ? _autoAuthorizeSelectedScope
        ? "D 盘加密归档 · 当前选中范围默认授权 AI（只读）" : "D 盘加密归档 · AI 需手动授权"
        : "本地演示 · 不保存消息与设置";
    public string AiHint => IsLive ? _autoAuthorizeSelectedScope
        ? "选好群与有效时间后，可在 Codex 中提问" : "授权下方范围后，可在 Codex 中提问"
        : "AI 总结 / 问答 · 等待后续接入";
    public string HelpGroupText => IsLive ? "左侧显示全部已缓存的群、好友和最近会话，可按名称、备注或号码查找。点名称浏览原文，勾选用于搜索或 AI 总结；可全选，不再限制 3 个。刷新目录需先连接 QQ。" : "左侧勾选会话。当前展示的群聊和消息均为虚构样例。";
    public string HelpTimeText => IsLive ? "按今天、近 3 天、近 7 天，或填写精确到分钟的参考区段。指定日期不代表 QQ 能提供完整历史。" : "选择今天、近 3 天、近 7 天，或用自定义文本与滑块精确到分钟。样例日期较早时，系统会说明并显示最新样例日。";
    public string HelpModeText => IsLive ? "点“连接并自动收件”后持续记录全部当前会话的新消息；暂停后点“继续全部收件”。切换参考会话和时间不会停止收件。“补查所选历史”逐页翻找并保存断点。电脑、QQ、NapCat 和客户端需保持运行；退出客户端将停止。" : "打开后补查尽力翻找来源可提供的历史；持续采集需要电脑和客户端保持在线。";
    public string HelpPrivacyText => IsLive ? $"本地搜索与同步不上传 AI。客户端提问会把所选会话和时间内全部已归档文本发送给 {AiRecipient}；超长时分段全读。同步失败须由你选择仅本次按已有归档回答。MCP 查询仍只返回命中片段。可以随时撤销，群成员资料不得对外分享。" : "当前 QQ、NapCat、AI 均未连接，模式只演示设置。";

    public bool IsHelpVisible
    {
        get => _isHelpVisible;
        private set => SetProperty(ref _isHelpVisible, value);
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value ?? string.Empty))
            {
                return;
            }

            ClearResults();
            RefreshSearchAvailability();
            var queryMessage = string.IsNullOrWhiteSpace(_searchText)
                ? "请输入关键词后再搜索。"
                : _searchText.Trim().Length > MaximumQueryLength
                    ? $"关键词不能超过 {MaximumQueryLength} 个字符。"
                    : "关键词已更改，请重新搜索。";
            StatusMessage = WithActiveValidation(queryMessage);
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public int SelectedCount => Groups.Count(group => group.IsSelected);

    public bool CanSearch =>
        SelectedCount is >= 1 and <= MaximumSelectedGroups &&
        TimeRange.IsValid &&
        !string.IsNullOrWhiteSpace(SearchText) &&
        SearchText.Trim().Length <= MaximumQueryLength;

    public string TimeRangeExplanation => TimeRange.RangeExplanation;

    /// <summary>The search started by the latest SearchCommand execution.</summary>
    public Task SearchTask { get; private set; } = Task.CompletedTask;

    private async Task SearchCoreAsync()
    {
        if (!CanSearch)
        {
            return;
        }

        var scope = new QueryScope(
            Groups.Where(group => group.IsSelected).Select(group => group.GroupId),
            TimeRange.StartUtcInclusive,
            TimeRange.EndUtcExclusive);
        var query = SearchText.Trim();
        var version = _latestSearchVersion = ++_searchVersion;
        StatusMessage = SearchingStatus;
        IReadOnlyList<MessageSearchHit> hits;
        // The archive read takes the shared archive lock, which a running backfill can hold;
        // keep it off the UI thread. One extra hit only reveals whether more matches exist.
        try { hits = await Task.Run(() => _queryService.Search(scope, query, SearchPageSize + 1)); }
        catch (Exception)
        {
            if (DiscardStaleSearch(version)) return;
            ClearResults();
            StatusMessage = "本地归档读取失败，未返回任何原文；请检查存储状态。";
            return;
        }
        if (DiscardStaleSearch(version)) return;

        _mutableResults.Clear();
        foreach (var hit in hits.Take(SearchPageSize))
        {
            _mutableResults.Add(new SearchHitViewModel(hit, _displayTimeZone));
        }

        StatusMessage = hits.Count == 0
            ? "当前群聊和时间范围内没有找到匹配原文。"
            : hits.Count > SearchPageSize
                ? $"显示最早的 {SearchPageSize} 条匹配原文；范围内还有更多，请缩小时间范围或换关键词。结束时刻不包含在查询内。"
                : $"找到 {hits.Count} 条原文；结束时刻不包含在查询内。";
    }

    private void OnGroupPropertyChanged(
        object? sender,
        PropertyChangedEventArgs eventArgs)
    {
        if (sender is not GroupOptionViewModel group) return;
        if (eventArgs.PropertyName == nameof(GroupOptionViewModel.IsBulkSelectionIgnored))
        {
            UpdateBulkSelectionIgnore(group);
            return;
        }
        if (eventArgs.PropertyName == nameof(GroupOptionViewModel.MediaMode))
        {
            if (group.IsSelected) ResetScopeAppendForSettingsChange();
            UpdateMediaAssociation(group);
            return;
        }
        if (eventArgs.PropertyName == nameof(GroupOptionViewModel.IsSelected)) OnPropertyChanged(nameof(SelectionHasMediaAssociation));
        if (!_suspendSelectionUpdates && eventArgs.PropertyName == nameof(GroupOptionViewModel.IsSelected)) RefreshCategorySelection();
        if (eventArgs.PropertyName != nameof(GroupOptionViewModel.CollectionMode) ||
            _isRejectingSelection)
        {
            return;
        }

        if (_suspendSelectionUpdates) return;

        if (SelectedCount > MaximumSelectedGroups)
        {
            _isRejectingSelection = true;
            try
            {
                group.CollectionMode = GroupCollectionMode.None;
            }
            finally
            {
                _isRejectingSelection = false;
            }

            StatusMessage = WithActiveValidation(
                $"已达本轮会话资源上限 {MaximumSelectedGroups}，请分批选择。");
        }
        else
        {
            var groupMessage = SelectedCount == 0
                ? "当前没有处理任何群。"
                : $"已选择 {SelectedCount} 个参考会话；全部会话收件不受此选择影响。";
            StatusMessage = WithActiveValidation(groupMessage);
        }

        ClearResults();
        UpdateScopeForNextQuestion();
        OnPropertyChanged(nameof(SelectedCount));
        RefreshSearchAvailability();
    }

    private void OnTimeRangeChanged(object? sender, EventArgs eventArgs)
    {
        RefreshWorkspaceStatus();
        ClearResults();
        // An automatic end-time refresh still renews authorization. The planner checks for changed originals before reuse.
        UpdateScopeForNextQuestion(preserveScopeAppendSession: _preparingQuestionRange);
        RefreshSearchAvailability();
        var rangeMessage = TimeRange.IsValid
            ? "时间范围已更改，请重新搜索；结束时刻本身不包含。"
            : TimeRange.ValidationMessage;
        StatusMessage = WithActiveValidation(rangeMessage);
    }

    /// <summary>A changed keyword, scope or selection cleared the results while this read ran.</summary>
    private bool DiscardStaleSearch(long version)
    {
        if (_disposed) return true;
        if (version == _searchVersion) return false;
        // A newer search owns the status; only a search cleared by a changed scope reports itself.
        if (version == _latestSearchVersion && StatusMessage == SearchingStatus)
            StatusMessage = "会话、时间或关键词已变化，本次搜索结果未显示；请重新搜索。";
        return true;
    }

    private void ClearResults()
    {
        _searchVersion++;
        if (_mutableResults.Count != 0)
        {
            _mutableResults.Clear();
        }
    }

    private void RefreshSearchAvailability()
    {
        // Every selection change ends here; the defaults only reset when the selection's kind changes.
        OnPropertyChanged(nameof(CanSearch));
        SearchCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanSynchronize));
        OnPropertyChanged(nameof(CanAuthorize));
        SynchronizeCommand.NotifyCanExecuteChanged();
        AuthorizeCommand.NotifyCanExecuteChanged();
        RefreshLocalAiAvailability();
        RefreshArchiveAvailability();
        ScheduleAutomaticRangeSync();
    }

    private async Task ConnectAsync(bool startInbox = false, bool loginAlreadyReady = false,
        CancellationToken? operationCancellation = null)
    {
        if (_liveSession is null || _disposed || _startupReceptionConnecting && !loginAlreadyReady) return;
        _startupOfflineSelected = false;
        _automaticSyncPaused = false;
        var cancellationToken = operationCancellation ?? _lifetime.Token;
        try
        {
            StatusMessage = "正在准备 QQ 登录并验证本机连接；不会发送 QQ 消息。已有归档不依赖此连接。";
            if (!loginAlreadyReady) SetWorkspaceNotice(StatusMessage, isError: false);
            if (!loginAlreadyReady && _ensureQqLogin is not null) await _ensureQqLogin(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var groups = await _liveSession.ConnectAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // A refresh merges in place. Only removing selected identities invalidates the scope.
            if (_liveSession is not IConversationDesktopSession { PublishesConnectedCatalog: true })
                OnSessionCatalogChanged(groups);
            _isConnected = true;
            OnPropertyChanged(nameof(SelectedCount));
            if (!loginAlreadyReady) ClearResults();
            var receptionFailed = false;
            if (startInbox && AutoReceiveEnabled && _liveSession is IConversationDesktopSession)
            {
                await ApplyReceptionPreferenceAsync(_receptionVersion, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                receptionFailed = ReceptionHealth.State is ReceptionHealthState.Failed or ReceptionHealthState.Paused;
                StatusMessage = !AutoReceiveEnabled
                    ? $"已加载 {groups.Count} 个会话；自动收件保持关闭。"
                    : receptionFailed
                        ? $"已加载 {groups.Count} 个群、好友和最近会话；自动收件尚未启动，请检查 QQ 连接。"
                        : $"已加载 {groups.Count} 个群、好友和最近会话，并按开关启用自动收件。";
            }
            else StatusMessage = $"已加载 {groups.Count} 个群、好友和最近会话。目录刷新保留查询选择；点名称可浏览本地原文。";
            if (!receptionFailed &&
                (WorkspaceNoticeMessage.Contains("QQ", StringComparison.OrdinalIgnoreCase) ||
                 WorkspaceNoticeMessage.Contains("来源", StringComparison.Ordinal) ||
                 WorkspaceNoticeMessage.Contains("补查", StringComparison.Ordinal)))
                SetWorkspaceNotice(string.Empty, isError: false);
        }
        catch (OperationCanceledException)
        {
            _isConnected = false;
            ConnectionStatus = "○ QQ 未连接";
            StatusMessage = "QQ 连接已取消；仍可查询已有归档。";
            if (!_disposed) SetWorkspaceNotice(StatusMessage, isError: false, autoDismiss: true);
            ApplyAutomaticAuthorization();
        }
        catch (Exception exception)
        {
            _isConnected = false;
            ConnectionStatus = "○ QQ 未连接";
            StatusMessage = DescribeQqConnectionFailure(exception);
            SetWorkspaceNotice(StatusMessage);
            ApplyAutomaticAuthorization();
        }
        finally { RefreshSearchAvailability(); RefreshWorkspaceStatus(); }
    }

    private static string DescribeQqConnectionFailure(Exception error) => error switch
    {
        StorageWriteDeniedException { Authorization.Mode: StorageOperatingMode.ReadOnly } =>
            "D 盘存储已进入只读保护，QQ 收件无法恢复。请清理空间并检查目录权限后重启 Arior；已有归档仍可查询。",
        StorageWriteDeniedException =>
            "D 盘当前不满足收件写入条件，QQ 收件尚未恢复。请检查存储空间后重试；已有归档仍可查询。",
        UnauthorizedAccessException =>
            "QQ 连接期间本机目录访问被拒绝。请检查 D 盘目录权限后重启 Arior；已有归档仍可查询。",
        System.IO.IOException =>
            "QQ 连接期间本机读写失败。请检查 D 盘空间和目录权限后重启 Arior；已有归档仍可查询。",
        QqAiAssistant.OneBotGateway.OneBotGatewayException { Failure: QqAiAssistant.OneBotGateway.OneBotGatewayFailure.IdentityMismatch } =>
            "QQ 当前账号与本机归档不一致。请切回原账号并重新连接；已有归档仍可查询。",
        NapCatLoginException => error.Message + " 已有归档仍可查询。",
        _ => "QQ 连接未就绪，未开始新消息收录；仍可查询已有归档。需要同步时请重新连接。"
    };

    private async Task SynchronizeAsync()
    {
        if (_liveSession is null || !CanSynchronize) return;
        PrepareQuestionRange();
        if (!CanSynchronize) return;
        var choices = Groups.Where(group => group.IsSelected).Select(group =>
            new DesktopCollectionChoice(group.GroupId, group.DisplayName, group.CollectionMode)).ToArray();
        try
        {
            HistoryProgress = new(DesktopHistoryPhase.Starting);
            StatusMessage = "正在尽力补查指定时间；补查停止后仍可能有历史缺口。";
            if (_liveSession is IReportingSynchronizeSession reporting)
            {
                var failureBefore = _historyFailureNoticeText;
                var result = await reporting.SynchronizeWithReadinessAsync(choices, TimeRange.StartUtcInclusive,
                    TimeRange.EndUtcExclusive, _lifetime.Token);
                // Per-conversation failures end without an exception and raise their own banner
                // through HistoryProgress. Only a fully finished run retires the banner of the
                // earlier failed run, matched exactly so reception or other notices stay.
                if (result.RequestsFinished && result.Issues.Count == 0 && failureBefore.Length != 0 &&
                    WorkspaceNoticeMessage == failureBefore)
                    SetWorkspaceNotice(string.Empty, isError: false);
            }
            else
                await _liveSession.SynchronizeAsync(choices, TimeRange.StartUtcInclusive, TimeRange.EndUtcExclusive, _lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            HistoryProgress = HistoryProgress with { Phase = DesktopHistoryPhase.Paused };
            StatusMessage = "采集任务已取消；已收录原文仍保留在加密归档。";
        }
        catch (Exception exception)
        {
            HistoryProgress = HistoryProgress with { Phase = DesktopHistoryPhase.Failed,
                ErrorCode = HistoryFailureClassifier.Classify(exception) };
            StatusMessage = HistoryStatus;
            SetWorkspaceNotice(StatusMessage + "\n已有本地归档保留；请检查 QQ 连接、时间范围和 D 盘后重试。");
        }
    }

    private void StopCollection()
    {
        var stoppedByPreference = !_disposed && AutoReceiveEnabled;
        if (!_disposed) AutoReceiveEnabled = false;
        _automaticSyncPaused = true;
        _automaticArchiveSync?.Cancel();
        _manualArchiveSync?.Cancel();
        if (!stoppedByPreference || _liveSession is IAutomaticReceptionSession) _liveSession?.StopCollection();
    }

    private void Authorize()
    {
        if (_liveSession is null || !CanAuthorize) return;
        ApplySelectedScope(useSavedConsent: _autoAuthorizeSelectedScope);
    }

    private void ApplySelectedScope(bool useSavedConsent)
    {
        if (_liveSession is null) return;
        var scope = new QueryScope(Groups.Where(group => group.IsSelected).Select(group => group.GroupId),
            TimeRange.StartUtcInclusive, TimeRange.EndUtcExclusive, AllowContext);
        var proposal = _chatScopeManager!.Propose(scope);
        if (proposal.RequiresExplicitConsent && !useSavedConsent && !ConfirmScopeWithUser(scope))
        {
            _chatScopeManager!.Revoke();
            ResetScopeAppendSession();
            AuthorizationStatus = "AI 授权已拒绝 · 不返回消息片段";
            OnPropertyChanged(nameof(AiStatus));
            return;
        }
        var confirmation = proposal.RequiresExplicitConsent ? _chatScopeManager!.Confirm(proposal) : null;
        var active = _chatScopeManager!.Apply(proposal, confirmation);
        AuthorizationStatus = $"已授权 {SelectedCount} 个会话 · {TimeRange.StartLocalText} ～ {TimeRange.EndLocalText}（结束不含） · 代次 {active.Generation.ToString("N")[..8]}" +
            (useSavedConsent ? " · 默认自动授权（只读，可关闭）" : string.Empty);
        OnPropertyChanged(nameof(AiStatus));
        RefreshLocalAiAvailability();
    }

    /// <summary>
    /// "截至此刻" moves the end to the question time, which revokes a manually confirmed scope.
    /// Ask once for the moved range instead of silently ignoring the click or widening consent.
    /// </summary>
    /// <summary>
    /// The consent dialog runs a nested message loop. Background range resolution must not move
    /// "截至此刻" meanwhile: that would revoke the pending proposal the user is answering.
    /// </summary>
    private bool ConfirmScopeWithUser(QueryScope scope)
    {
        _confirmingScope = true;
        try { return _confirmAiScope!(scope); }
        finally { _confirmingScope = false; }
    }

    private void ReconfirmMovedQuestionRange(bool hadScope)
    {
        if (!hadScope || _autoAuthorizeSelectedScope || _liveSession is null || _disposed ||
            _chatScopeManager!.GetCurrent() is not null) return;
        if (CanAuthorize)
        {
            try { ApplySelectedScope(useSavedConsent: false); }
            catch (Exception)
            {
                _chatScopeManager!.Revoke();
                AuthorizationStatus = "授权确认期间范围又有变化 · AI 保持撤销，请重新发送";
                OnPropertyChanged(nameof(AiStatus));
            }
        }
        if (_chatScopeManager!.GetCurrent() is null)
            SetWorkspaceNotice("“截至此刻”已把结束时间更新到本次提问时刻，新范围需要重新确认 AI 授权；问题未发送，草稿保留在输入框。",
                isError: false);
    }

    private void RevokeAuthorization()
    {
        if (IsLive) SetAutomaticAuthorization(false);
        else RevokeScope();
    }

    private void SetAutomaticAuthorization(bool enabled)
    {
        // Revoke first, including on persistence failure. A user revoke never
        // rearms on the next selection/time/context event.
        RevokeScope();
        if (!enabled) SetAutomaticPreference(false);
        try { _persistAutoAuthorizeSelectedScope?.Invoke(enabled); }
        catch (Exception)
        {
            SetAutomaticPreference(false);
            OnPropertyChanged(nameof(AutoAuthorizeSelectedScope));
            AuthorizationStatus = enabled
                ? "默认授权设置未能保存 · AI 保持撤销，请检查 D 盘配置"
                : "AI 已撤销且本次默认授权已关闭 · 保存失败，请检查 D 盘配置后再重启";
            OnPropertyChanged(nameof(AiStatus));
            return;
        }
        if (enabled) SetAutomaticPreference(true);
        RevokeScope();
        ApplyAutomaticAuthorization();
    }

    private void SetAutomaticPreference(bool value)
    {
        SetProperty(ref _autoAuthorizeSelectedScope, value, nameof(AutoAuthorizeSelectedScope));
        OnPropertyChanged(nameof(FooterText));
        OnPropertyChanged(nameof(AiHint));
        OnPropertyChanged(nameof(AiStatus));
        RefreshSearchAvailability();
    }

    private void ApplyAutomaticAuthorization()
    {
        if (!_autoAuthorizeSelectedScope || _historyDraining || _liveSession is null ||
            SelectedCount is < 1 or > MaximumSelectedGroups || !TimeRange.IsValid || _disposed) return;
        try
        {
            // The protected persistent preference is the user's prior consent;
            // keep the existing proposal/confirmation/generation checks intact.
            ApplySelectedScope(useSavedConsent: true);
        }
        catch (Exception)
        {
            _chatScopeManager!.Revoke();
            ResetScopeAppendSession();
            AuthorizationStatus = "当前范围未能自动授权 · AI 保持撤销，请重新选择有效范围";
            OnPropertyChanged(nameof(AiStatus));
        }
    }

    private void UpdateScopeForNextQuestion(bool preserveScopeAppendSession = false)
    {
        if (!IsLive) return;
        if (HasActiveQuestion)
        {
            _nextQuestionScopeChanged = true;
            AuthorizationStatus = "本轮继续使用发送时的授权范围；新选择用于下一轮。";
            return;
        }
        RevokeScope(preserveScopeAppendSession: preserveScopeAppendSession);
        ApplyAutomaticAuthorization();
    }

    private void RevokeScope(bool preserveAnswer = false, bool preserveScopeAppendSession = false)
    {
        ClearFullReadRetry();
        _nextQuestionScopeChanged = false;
        InvalidateArchiveReadiness();
        if (!preserveAnswer) InvalidateLocalAiAnswer(clearHistory: true);
        _chatScopeManager?.Revoke();
        if (!preserveScopeAppendSession) ResetScopeAppendSession();
        AuthorizationStatus = _autoAuthorizeSelectedScope
            ? "默认自动授权已开启 · 当前无有效授权范围，请选择群与有效时间"
            : "AI 未授权 · 本地搜索不会上传消息";
        OnPropertyChanged(nameof(AiStatus));
        RefreshLocalAiAvailability();
    }

    private void OnSessionStatusChanged(DesktopSessionStatus status)
    {
        ObserveReceptionHealthStatus(status);
        RecordReceptionDiagnostic(status);
        _isConnected = !_startupOfflineSelected && status.Connected;
        ConnectionStatus = _isConnected ? "● QQ 已连接" : "○ QQ 未连接";
        CollectorStatus = _startupOfflineSelected ? "○ 本次按本地归档进入" :
            AutoReceiveEnabled ? status.CollectorState : "○ 自动收件已关闭";
        if (!_startupOfflineSelected)
        {
            if (status.HistoryProgress is { } history)
            {
                HistoryProgress = history;
                if (ShowFullReadProgress && AiLocalPreparation == ChatLocalPreparation.CheckingArchive &&
                    history.ConversationScopeKey is { } key &&
                    _chatScopeManager?.GetCurrent()?.Scope.ConversationIds.Contains(key) == true)
                    FullReadTimeline.ReportArchiveRead(history);
            }
            StatusMessage = status.Message;
        }
        RefreshWorkspaceStatus();
        if (_chatScopeManager?.GetCurrent() is null)
            AuthorizationStatus = _autoAuthorizeSelectedScope
                ? "默认自动授权已开启 · 当前无有效授权范围，请选择群与有效时间"
                : "AI 未授权 · 本地搜索不会上传消息";
        OnPropertyChanged(nameof(AiStatus));
        RefreshSearchAvailability();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseAcademicMentionPopup();
        DisposeLearningSettings();
        _lifetime.Cancel();
        _receptionCancellation?.Cancel();
        _restoreReceptionCancellation?.Cancel();
        _automaticArchiveSync?.Cancel();
        DisposeLocalAiOperation();
        if (!IsAdditionalChatWindow) StopCollection();
        RevokeScope();
        _automaticArchiveSync?.Dispose();
        _manualArchiveSync?.Dispose();
        if (_liveSession is not null) _liveSession.StatusChanged -= OnSessionStatusChanged;
        if (_liveSession is IConversationDesktopSession inbox) inbox.CatalogChanged -= OnSessionCatalogChanged;
        CancelInboxPageRead();
        foreach (var group in Groups) group.PropertyChanged -= OnGroupPropertyChanged;
        TimeRange.RangeChanged -= OnTimeRangeChanged;
        TimeRange.PropertyChanged -= OnScopeAppendTimeRangePropertyChanged;
        PropertyChanged -= OnScopeAppendQuestionStateChanged;
        _lifetime.Dispose();
    }

    private string WithActiveValidation(string message)
    {
        var messages = new List<string>();
        if (!TimeRange.IsValid)
        {
            messages.Add(TimeRange.ValidationMessage);
        }

        var trimmedQuery = SearchText.Trim();
        if (trimmedQuery.Length == 0)
        {
            messages.Add("请输入关键词后再搜索。");
        }
        else if (trimmedQuery.Length > MaximumQueryLength)
        {
            messages.Add($"关键词不能超过 {MaximumQueryLength} 个字符。");
        }

        if (!messages.Contains(message, StringComparer.Ordinal))
        {
            messages.Add(message);
        }

        return string.Join(' ', messages);
    }
}
