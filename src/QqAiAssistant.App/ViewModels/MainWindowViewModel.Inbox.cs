using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.ViewModels;

public enum InboxTimelineChangeKind
{
    Reset,
    PrependOlder,
    AppendNewer,
    ContextJump
}

public sealed partial class MainWindowViewModel
{
    private string _conversationFilter = "全部";
    private string _conversationSearch = string.Empty;
    private IReadOnlyList<GroupOptionViewModel>? _filteredConversations;
    private bool _isInboxMode = true;
    private bool _isInboxForeground = true;
    private bool _suspendSelectionUpdates;
    private GroupOptionViewModel? _activeConversation;
    private CancellationTokenSource? _inboxPageCancellation;
    private CancellationTokenSource? _inboxMentionCancellation;
    private IReadOnlyList<InboxMessageViewModel>? _pendingInboxMentionRows;
    private readonly HashSet<InboxMessageViewModel> _requestedInboxMentionRows = [];
    private string? _inboxOlderCursor;
    private string? _inboxListConversationId;
    private bool _inboxLoading;
    private bool _inboxRefreshPending;
    private bool _isInboxMessageContext;
    private bool _inboxContextReadPending;
    private bool _inboxBatchReadPending;
    private InboxMonitorBatch? _inboxMonitorBatch;
    private readonly Dictionary<string, DateTimeOffset?> _catalogLastMessageUtc = new(StringComparer.Ordinal);
    private long _inboxPageVersion;
    private string _inboxStatus = "点左侧会话名称，浏览本机已保存的原文；不会上传 AI，也不会发送 QQ 已读回执。";

    private sealed record InboxMonitorBatch(string GroupId, string[] RequestedIds, string[] AvailableIds, int AnchorIndex)
    {
        public IReadOnlySet<string> RequestedIdSet { get; } = RequestedIds.ToHashSet(StringComparer.Ordinal);
    }

    public IReadOnlyList<string> ConversationFilters { get; } = ["全部", "群聊", "好友"];
    public ObservableCollection<InboxMessageViewModel> InboxMessages { get; } = [];
    /// <summary>Chronological (oldest-top, newest-bottom) QQ-style stream mirroring <see cref="InboxMessages"/>.</summary>
    public ObservableCollection<InboxMessageViewModel> InboxTimelineMessages { get; } = [];
    internal event Action? InboxTimelineWillPrepend;
    internal event Action<InboxTimelineChangeKind>? InboxTimelineChanged;
    public Task InboxRefreshTask { get; private set; } = Task.CompletedTask;
    public RelayCommand ShowInboxCommand { get; private set; } = null!;
    public RelayCommand ShowAiCommand { get; private set; } = null!;
    public RelayCommand SelectAllConversationsCommand { get; private set; } = null!;
    public RelayCommand ClearConversationSelectionCommand { get; private set; } = null!;
    public AsyncRelayCommand StartAllCollectionCommand { get; private set; } = null!;
    public AsyncRelayCommand LoadOlderInboxCommand { get; private set; } = null!;
    public AsyncRelayCommand RefreshInboxCommand { get; private set; } = null!;
    public bool IsInboxMode
    {
        get => _isInboxMode;
        internal set
        {
            if (_disposed) return;
            if (value) IsMemoryManagementVisible = false;
            if (!SetProperty(ref _isInboxMode, value)) return;
            if (!value)
            {
                // Leaving the inbox must also cancel an already-started read before its local unread write.
                _inboxPageVersion++;
                CancelInboxPageRead();
                _inboxLoading = false;
                _inboxRefreshPending = false;
                ClearInboxMonitorBatch();
                LoadOlderInboxCommand?.NotifyCanExecuteChanged();
                RefreshInboxCommand?.NotifyCanExecuteChanged();
            }
            OnPropertyChanged(nameof(IsAiMode));
        }
    }
    public bool IsAiMode => !IsInboxMode && !IsMemoryManagementVisible;
    public string InboxStatus { get => _inboxStatus; private set => SetProperty(ref _inboxStatus, value); }
    public string InboxTitle => ActiveConversation?.NameAndRemark ?? "选择一个会话查看 QQ 消息";
    public bool HasActiveConversation => ActiveConversation is not null;
    public bool IsActiveConversationPrivate => ActiveConversation?.Kind == ConversationKind.Private;
    public string InboxKindBadge => ActiveConversation is null ? string.Empty
        : ActiveConversation.Kind == ConversationKind.Private ? "好友私聊" : "群聊";
    public string InboxHeaderInitial => InboxMessageViewModel.ExtractInitial(ActiveConversation?.NameAndRemark ?? "Q");
    public bool HasInboxMessages => InboxTimelineMessages.Count > 0;
    public bool IsInboxEmpty => InboxTimelineMessages.Count == 0;
    public bool CanLoadOlderInbox => !_disposed && !_inboxLoading && _inboxOlderCursor is not null;
    public bool ShowNoOlderInboxHint => InboxTimelineMessages.Count > 0 && _inboxOlderCursor is null && !_inboxLoading;
    public bool HasAttachmentNotice => IsAttachmentBusy || !string.IsNullOrWhiteSpace(AttachmentStatus);
    public bool HasInboxMonitorBatch => _inboxMonitorBatch is not null;
    public bool CanGoToPreviousInboxBatchMessage => !_inboxLoading && _inboxMonitorBatch is { AnchorIndex: > 0 };
    public bool CanGoToNextInboxBatchMessage => !_inboxLoading && _inboxMonitorBatch is { } batch &&
        batch.AnchorIndex + 1 < batch.AvailableIds.Length;
    public string InboxMonitorBatchPosition => _inboxMonitorBatch is { } batch
        ? $"本批原消息 {batch.AnchorIndex + 1} / {batch.AvailableIds.Length}" : string.Empty;
    internal long InboxPageVersion => _inboxPageVersion;
    internal InboxMessageViewModel? InboxContextMentionAnchor => _inboxMonitorBatch is { } batch
        ? InboxTimelineMessages.FirstOrDefault(row => row.MessageId == batch.AvailableIds[batch.AnchorIndex])
        : InboxTimelineMessages.FirstOrDefault(row => row.IsReferenceTarget);
    public string ConversationCatalogSummary => _liveSession is IConversationDesktopSession &&
        Groups.All(item => !item.HasVerifiedConversation)
        ? $"已缓存 {Groups.Count} 个归档群 · 尚未连接完整通讯录"
        : $"{Groups.Count(item => item.Kind == ConversationKind.Group)} 个群 · {Groups.Count(item => item.Kind == ConversationKind.Private)} 位好友 / 私聊";
    public bool IsInboxForeground
    {
        get => _isInboxForeground;
        set
        {
            if (_disposed) return;
            if (!SetProperty(ref _isInboxForeground, value)) return;
            if (!value)
            {
                // The session checks this token after its background read and before writing local unread state.
                _inboxPageVersion++;
                CancelInboxPageRead();
                _inboxLoading = false;
                _inboxRefreshPending = false;
                LoadOlderInboxCommand?.NotifyCanExecuteChanged();
                RefreshInboxCommand?.NotifyCanExecuteChanged();
            }
            else if (IsInboxMode && !_inboxLoading && !IsInboxMessageContext && ActiveConversation is not null)
                InboxRefreshTask = LoadInboxPageAsync(older: false);
        }
    }
    // A stable ItemsSource preserves native containers/scroll position when only
    // message counts change. Rebuild membership only for directory/filter changes.
    public IReadOnlyList<GroupOptionViewModel> FilteredConversations => _filteredConversations ??= FilterConversations();
    private GroupOptionViewModel[] FilterConversations() => Groups.Where(item =>
        (_conversationFilter == "全部" || (_conversationFilter == "群聊") == (item.Kind == ConversationKind.Group)) &&
        (string.IsNullOrWhiteSpace(_conversationSearch) ||
         item.NameAndRemark.Contains(_conversationSearch, StringComparison.OrdinalIgnoreCase) ||
         item.GroupId.Contains(_conversationSearch, StringComparison.OrdinalIgnoreCase))).ToArray();
    private void RefreshFilteredConversations()
    {
        var next = FilterConversations();
        if (_filteredConversations is { } previous && previous.Count == next.Length &&
            previous.Where((item, index) => !ReferenceEquals(item, next[index])).Any() == false)
        {
            RefreshConversationGrouping();
            return;
        }
        _filteredConversations = next;
        OnPropertyChanged(nameof(FilteredConversations));
        RefreshConversationGrouping();
    }
    public string ConversationFilter
    {
        get => _conversationFilter;
        set { if (ConversationFilters.Contains(value) && SetProperty(ref _conversationFilter, value)) RefreshFilteredConversations(); }
    }
    public string ConversationSearch
    {
        get => _conversationSearch;
        set { if (SetProperty(ref _conversationSearch, value ?? string.Empty)) RefreshFilteredConversations(); }
    }
    public GroupOptionViewModel? ActiveConversation
    {
        get => _activeConversation;
        set
        {
            if (_disposed) return;
            if (!SetActiveInboxConversation(value) && !IsInboxMessageContext && !_inboxContextReadPending) return;
            _inboxRefreshPending = false;
            IsInboxMode = true;
            InboxRefreshTask = LoadInboxPageAsync(older: false);
        }
    }

    public bool IsInboxMessageContext
    {
        get => _isInboxMessageContext;
        private set => SetProperty(ref _isInboxMessageContext, value);
    }

    private bool SetActiveInboxConversation(GroupOptionViewModel? conversation)
    {
        if (!SetProperty(ref _activeConversation, conversation, nameof(ActiveConversation))) return false;
        OnPropertyChanged(nameof(InboxTitle));
        OnPropertyChanged(nameof(HasActiveConversation));
        OnPropertyChanged(nameof(IsActiveConversationPrivate));
        OnPropertyChanged(nameof(InboxKindBadge));
        OnPropertyChanged(nameof(InboxHeaderInitial));
        return true;
    }

    private string? ResolveInboxSelfAccountId() =>
        ActiveConversation?.AccountId ??
        Groups.Select(item => item.AccountId).FirstOrDefault(id => !string.IsNullOrEmpty(id));

    private InboxMessageViewModel CreateInboxRow(CanonicalMessage message, bool isReferenceTarget = false) =>
        new(message, _displayTimeZone, isReferenceTarget, ResolveInboxSelfAccountId(),
            ActiveConversation?.Kind == ConversationKind.Private || message.Conversation?.Kind == ConversationKind.Private)
        {
            IsMonitorBatchTarget = _inboxMonitorBatch is { } batch && batch.GroupId == message.GroupId &&
                batch.RequestedIdSet.Contains(message.MessageId)
        };

    private void NotifyInboxChromeState()
    {
        OnPropertyChanged(nameof(HasInboxMessages));
        OnPropertyChanged(nameof(IsInboxEmpty));
        OnPropertyChanged(nameof(CanLoadOlderInbox));
        OnPropertyChanged(nameof(ShowNoOlderInboxHint));
        OnPropertyChanged(nameof(HasInboxMonitorBatch));
        OnPropertyChanged(nameof(CanGoToPreviousInboxBatchMessage));
        OnPropertyChanged(nameof(CanGoToNextInboxBatchMessage));
        OnPropertyChanged(nameof(InboxMonitorBatchPosition));
    }

    private void SyncInboxTimeline(InboxTimelineChangeKind kind)
    {
        if (kind == InboxTimelineChangeKind.PrependOlder)
            InboxTimelineWillPrepend?.Invoke();

        // Mirror InboxMessages (newest-first) in chronological order (oldest-top, newest-bottom),
        // keeping exact InboxMessageViewModel instances so image preview bindings and ScrollIntoView work seamlessly.
        var chronological = new InboxMessageViewModel[InboxMessages.Count];
        for (var index = 0; index < InboxMessages.Count; index++)
            chronological[index] = InboxMessages[InboxMessages.Count - 1 - index];

        // Resolve reply quotes and day dividers across the visible window.
        var byMessageId = new Dictionary<string, InboxMessageViewModel>(chronological.Length, StringComparer.Ordinal);
        foreach (var row in chronological) byMessageId[row.MessageId] = row;

        var todayLocal = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, _displayTimeZone).Date;
        DateTime? previousDate = null;
        foreach (var row in chronological)
        {
            row.ResolveReplyQuote(byMessageId);
            var localDate = row.LocalTimestamp.Date;
            if (previousDate is null || previousDate.Value != localDate)
            {
                row.SetDateDivider(true, FormatInboxDateDivider(localDate, todayLocal));
                previousDate = localDate;
            }
            else
            {
                row.SetDateDivider(false, string.Empty);
            }
        }

        if (kind == InboxTimelineChangeKind.PrependOlder && InboxTimelineMessages.Count > 0 &&
            chronological.Length > InboxTimelineMessages.Count &&
            ReferenceEquals(chronological[^InboxTimelineMessages.Count], InboxTimelineMessages[0]))
        {
            var prependCount = chronological.Length - InboxTimelineMessages.Count;
            for (var index = 0; index < prependCount; index++)
                InboxTimelineMessages.Insert(index, chronological[index]);
        }
        else if (kind == InboxTimelineChangeKind.AppendNewer)
        {
            // A verified merge keeps every existing row in order, including when
            // a newly archived message falls between two already visible messages.
            for (var index = 0; index < chronological.Length; index++)
                if (index == InboxTimelineMessages.Count || !ReferenceEquals(InboxTimelineMessages[index], chronological[index]))
                    InboxTimelineMessages.Insert(index, chronological[index]);
        }
        else
        {
            InboxTimelineMessages.Clear();
            foreach (var row in chronological) InboxTimelineMessages.Add(row);
        }

        NotifyInboxChromeState();
        InboxTimelineChanged?.Invoke(kind);
    }

    internal static string FormatInboxDateDivider(DateTime localDate, DateTime todayLocal)
    {
        if (localDate == todayLocal) return "今天";
        if (localDate == todayLocal.AddDays(-1)) return "昨天";
        var weekday = localDate.DayOfWeek switch
        {
            DayOfWeek.Monday => "周一",
            DayOfWeek.Tuesday => "周二",
            DayOfWeek.Wednesday => "周三",
            DayOfWeek.Thursday => "周四",
            DayOfWeek.Friday => "周五",
            DayOfWeek.Saturday => "周六",
            _ => "周日"
        };
        return localDate.Year == todayLocal.Year
            ? $"{localDate.Month}月{localDate.Day}日 {weekday}"
            : $"{localDate.Year}年{localDate.Month}月{localDate.Day}日";
    }

    internal Task<InboxMessageViewModel?> NavigateToInboxMessageAsync(string? groupId, string messageId)
    {
        var navigation = ReadInboxMessageContextAsync(groupId, messageId);
        InboxRefreshTask = navigation;
        return navigation;
    }

    internal Task<InboxMessageViewModel?> NavigateToInboxBatchAsync(string groupId, IReadOnlyList<string> messageIds)
    {
        if (_disposed || string.IsNullOrWhiteSpace(groupId)) return Task.FromResult<InboxMessageViewModel?>(null);
        var requestedIds = messageIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
        if (requestedIds.Length == 0) return Task.FromResult<InboxMessageViewModel?>(null);

        IsInboxMode = true;
        ClearInboxMonitorBatch();
        SetActiveInboxConversation(Groups.FirstOrDefault(item => item.GroupId == groupId));
        ResetInboxPage();
        IsInboxMessageContext = false;
        InboxStatus = "正在定位本批次的本机原消息…";
        var navigation = ReadInboxMessageContextAsync(groupId, null, requestedIds);
        InboxRefreshTask = navigation;
        return navigation;
    }

    internal Task<InboxMessageViewModel?> MoveInboxBatchAnchorAsync(int offset)
    {
        if (_disposed || _inboxLoading || _inboxMonitorBatch is not { } batch ||
            ActiveConversation?.GroupId != batch.GroupId) return Task.FromResult<InboxMessageViewModel?>(null);
        var index = batch.AnchorIndex + offset;
        if (index < 0 || index >= batch.AvailableIds.Length) return Task.FromResult<InboxMessageViewModel?>(null);
        var messageId = batch.AvailableIds[index];
        var shown = InboxTimelineMessages.FirstOrDefault(row => row.IsMonitorBatchTarget && row.MessageId == messageId);
        if (shown is not null)
        {
            _inboxMonitorBatch = batch with { AnchorIndex = index };
            NotifyInboxChromeState();
            return Task.FromResult<InboxMessageViewModel?>(shown);
        }
        var navigation = ReadInboxMessageContextAsync(batch.GroupId, messageId, batch.RequestedIds);
        InboxRefreshTask = navigation;
        return navigation;
    }

    internal void ClearInboxMonitorNavigation()
    {
        if (_inboxBatchReadPending)
        {
            _inboxPageVersion++;
            CancelInboxPageRead();
            _inboxLoading = false;
            LoadOlderInboxCommand.NotifyCanExecuteChanged();
            RefreshInboxCommand.NotifyCanExecuteChanged();
        }
        ClearInboxMonitorBatch();
        NotifyInboxChromeState();
    }

    private void ClearInboxMonitorBatch()
    {
        if (_inboxMonitorBatch is null) return;
        _inboxMonitorBatch = null;
        foreach (var row in InboxMessages) row.IsMonitorBatchTarget = false;
        NotifyInboxChromeState();
    }

    private async Task<InboxMessageViewModel?> ReadInboxMessageContextAsync(string? groupId, string? messageId,
        string[]? batchMessageIds = null)
    {
        // An explicit citation can arrive just before its modal owner regains activation.
        // The exact-context read never changes unread state.
        if (_disposed) return null;
        var version = ++_inboxPageVersion;
        CancelInboxPageRead();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _inboxPageCancellation = cancellation;
        var token = cancellation.Token;
        _inboxLoading = true;
        _inboxRefreshPending = false;
        _inboxContextReadPending = true;
        _inboxBatchReadPending = batchMessageIds is not null;
        LoadOlderInboxCommand.NotifyCanExecuteChanged();
        RefreshInboxCommand.NotifyCanExecuteChanged();
        NotifyInboxChromeState();
        try
        {
            DesktopInboxMessageContext? context = null;
            var readFailed = false;
            try
            {
                if (batchMessageIds is not null && groupId is not null && _liveSession is IInboxBatchMessageContextSession batchSession)
                    context = await batchSession.ReadInboxBatchMessageContextAsync(groupId, batchMessageIds, messageId, token);
                else if (batchMessageIds is null && messageId is not null && _liveSession is IInboxMessageContextSession session)
                    context = await session.ReadInboxMessageContextAsync(groupId, messageId, token);
            }
            catch (Exception exception) when (exception is not OperationCanceledException) { readFailed = true; }
            token.ThrowIfCancellationRequested();
            if (_disposed || version != _inboxPageVersion) return null;
            var scopeKey = groupId ?? context?.ScopeKey;
            var anchorId = batchMessageIds is null ? messageId : context?.AnchorMessageId;
            var conversation = Groups.FirstOrDefault(item => item.GroupId == scopeKey);
            var availableBatchIds = batchMessageIds is not null && context is not null
                ? context.BatchMessageIds.Intersect(batchMessageIds, StringComparer.Ordinal).ToArray() : [];
            var anchorIndex = Array.IndexOf(availableBatchIds, anchorId);
            var anchor = context?.ScopeKey == scopeKey && (batchMessageIds is null || anchorIndex >= 0)
                ? context?.Page.Messages.FirstOrDefault(item => item.MessageId == anchorId && item.GroupId == scopeKey)
                : null;
            if (context is null || anchor is null)
            {
                if (batchMessageIds is not null)
                {
                    var notice = readFailed ? "本批原消息暂时无法读取。" : "本机归档中找不到本批原消息。";
                    SetWorkspaceNotice(notice, isError: false);
                    if (_inboxMonitorBatch is not null) return null;
                    InboxStatus = notice;
                    if (conversation is null) return null;
                    var fallback = LoadInboxPageAsync(older: false);
                    var fallbackVersion = _inboxPageVersion;
                    await fallback;
                    if (fallbackVersion == _inboxPageVersion && ActiveConversation?.GroupId == groupId)
                        InboxStatus = notice + (HasInboxMessages ? " 已打开该会话的最近消息。" : string.Empty);
                    return null;
                }
                if (conversation is null)
                {
                    SetWorkspaceNotice(readFailed ? "这条引用的本地原文暂时无法读取。" :
                        "当前归档中找不到这条引用的原消息。", isError: false);
                    return null;
                }
                SetActiveInboxConversation(conversation);
                IsInboxMode = true;
                IsInboxMessageContext = false;
                SetWorkspaceNotice(readFailed ? "原消息暂时无法读取，已切换到该会话。" :
                    "本机未找到这条原消息，已打开该会话的最近消息。", isError: false);
                await LoadInboxPageAsync(older: false);
                return null;
            }

            // Catalog snapshots can lag the archive. A verified source can open independently
            // of sidebar membership and must not add a conversation to the selected AI scope.
            conversation ??= new GroupOptionViewModel(new DesktopGroup(anchor.GroupId, anchor.GroupDisplayName,
                anchor.Conversation is { } identity ? new ConversationDescriptor(identity, anchor.GroupDisplayName) : null));
            SetActiveInboxConversation(conversation);
            IsInboxMessageContext = true;
            IsInboxMode = true;
            _inboxMonitorBatch = batchMessageIds is null
                ? null : new(conversation.GroupId, batchMessageIds, availableBatchIds, anchorIndex);
            InboxMessages.Clear();
            // The conversation change clears the old preview scope. Register only
            // the accepted context page, before its rows can request previews.
            context.ActivateImagePreviews?.Invoke();
            _inboxListConversationId = conversation.GroupId;
            _inboxOlderCursor = context.Page.OlderCursor;
            InboxMessageViewModel? target = null;
            foreach (var message in context.Page.Messages.Where(item => item.GroupId == scopeKey)
                .OrderByDescending(item => item.ServerTimestampUtc)
                .ThenByDescending(item => item.MessageId, StringComparer.Ordinal))
            {
                var isAnchor = message.MessageId == anchorId;
                var row = CreateInboxRow(message, batchMessageIds is null && isAnchor);
                if (isAnchor) target = row;
                InboxMessages.Add(row);
            }
            SyncInboxTimeline(InboxTimelineChangeKind.ContextJump);
            SetInboxPageStatus(context.Page);
            return target;
        }
        catch (OperationCanceledException) { return null; }
        finally
        {
            if (ReferenceEquals(_inboxPageCancellation, cancellation)) _inboxPageCancellation = null;
            if (version == _inboxPageVersion)
            {
                _inboxLoading = false;
                _inboxContextReadPending = false;
                _inboxBatchReadPending = false;
                LoadOlderInboxCommand.NotifyCanExecuteChanged();
                RefreshInboxCommand.NotifyCanExecuteChanged();
                NotifyInboxChromeState();
            }
        }
    }

    private void InitializeInbox()
    {
        // The primary workspace is a conversation; native inbox remains one tab away.
        _isInboxMode = false;
        ShowInboxCommand = new RelayCommand(() =>
        {
            var wasInbox = IsInboxMode;
            IsInboxMode = true;
            if (!wasInbox && IsInboxForeground && ActiveConversation is not null) InboxRefreshTask = LoadInboxPageAsync(older: false);
        }, () => !_disposed);
        ShowAiCommand = new RelayCommand(() => { IsMemoryManagementVisible = false; IsInboxMode = false; }, () => !_disposed);
        SelectAllConversationsCommand = new RelayCommand(() => SetVisibleSelection(true));
        ClearConversationSelectionCommand = new RelayCommand(() => SetVisibleSelection(false));
        StartAllCollectionCommand = new AsyncRelayCommand(async () =>
        {
            if (_liveSession is not IConversationDesktopSession session) return;
            try
            {
                if (!_isConnected) await ConnectAsync();
                if (_disposed || !_isConnected) return;
                if (!AutoReceiveEnabled)
                {
                    AutoReceiveEnabled = true;
                    await ReceptionPreferenceTask;
                }
                else await ApplyReceptionPreferenceAsync(_receptionVersion);
                StatusMessage = ReceptionHealth.State == ReceptionHealthState.Failed
                    ? "全部会话收件未能启动，请检查 QQ 连接；已有本地归档保留。"
                    : "全部当前群与好友会话已开始存入本机；学业助手按独立授权处理通知。";
            }
            catch (OperationCanceledException) { StatusMessage = "全部会话收件已取消；已有归档保留。"; }
            catch (Exception) { StatusMessage = "全部会话收件未能启动，请连接 QQ 后重试；未发送任何 QQ 消息。"; }
        }, () => !_disposed && !_startupReceptionConnecting && _liveSession is IConversationDesktopSession);
        LoadOlderInboxCommand = new AsyncRelayCommand(() => LoadInboxPageAsync(older: true),
            () => !_disposed && !_inboxLoading && _inboxOlderCursor is not null);
        RefreshInboxCommand = new AsyncRelayCommand(() => LoadInboxPageAsync(older: false),
            () => !_disposed && !_inboxLoading && ActiveConversation is not null);
        if (_liveSession is IConversationDesktopSession inbox) inbox.CatalogChanged += OnSessionCatalogChanged;
    }

    private void SetVisibleSelection(bool selected)
    {
        _suspendSelectionUpdates = true;
        try
        {
            foreach (var conversation in FilteredConversations.ToArray())
                if (!selected || !conversation.IsBulkSelectionIgnored) conversation.IsSelected = selected;
        }
        finally { _suspendSelectionUpdates = false; }
        ClearResults();
        UpdateScopeForNextQuestion();
        OnPropertyChanged(nameof(SelectedCount));
        RefreshCategorySelection();
        RefreshSearchAvailability();
        StatusMessage = $"已选择 {SelectedCount} 个参考会话；全部会话收件不受此选择影响。";
    }

    private void OnSessionCatalogChanged(IReadOnlyList<DesktopGroup> catalog)
    {
        if (_disposed) return;
        var incoming = catalog.ToDictionary(item => item.GroupId, StringComparer.Ordinal);
        var selectedBefore = Groups.Where(item => item.IsSelected).Select(item => item.GroupId).ToHashSet(StringComparer.Ordinal);
        var refreshActive = false;
        var filterInputsChanged = false;
        var catalogSummaryChanged = false;
        var activeTitleChanged = false;
        var selectedDataChanged = false;
        // In-place updates preserve object identity, current checkbox selection, and an unchanged AI scope.
        foreach (var existing in _mutableGroups.ToArray())
        {
            if (incoming.Remove(existing.GroupId, out var updated))
            {
                // Own messages do not increase unread. Data changes, not only unread changes,
                // must invalidate the active page; saving its local read marker must not loop.
                var hasPreviousMessageUtc = _catalogLastMessageUtc.TryGetValue(existing.GroupId, out var previousMessageUtc);
                refreshActive |= ReferenceEquals(ActiveConversation, existing) &&
                    (updated.ArchivedMessages != existing.ArchivedMessages ||
                     (hasPreviousMessageUtc && updated.LastMessageUtc != previousMessageUtc) ||
                     updated.UnreadMessages > existing.UnreadMessages);
                selectedDataChanged |= existing.IsSelected &&
                    (!hasPreviousMessageUtc || updated.ArchivedMessages != existing.ArchivedMessages ||
                     updated.LastMessageUtc != previousMessageUtc);
                _catalogLastMessageUtc[existing.GroupId] = updated.LastMessageUtc;
                var previousName = existing.NameAndRemark;
                var previousKind = existing.Kind;
                var previousVerified = existing.HasVerifiedConversation;
                existing.Update(updated);
                filterInputsChanged |= previousName != existing.NameAndRemark || previousKind != existing.Kind;
                catalogSummaryChanged |= previousKind != existing.Kind || previousVerified != existing.HasVerifiedConversation;
                activeTitleChanged |= ReferenceEquals(ActiveConversation, existing) && previousName != existing.NameAndRemark;
            }
            else
            {
                existing.PropertyChanged -= OnGroupPropertyChanged;
                _catalogLastMessageUtc.Remove(existing.GroupId);
                _mutableGroups.Remove(existing);
                filterInputsChanged = catalogSummaryChanged = true;
                if (ReferenceEquals(ActiveConversation, existing))
                {
                    if (IsMemoryManagementVisible) SetActiveInboxConversation(null);
                    else ActiveConversation = null;
                }
            }
        }
        foreach (var item in incoming.Values)
        {
            var option = new GroupOptionViewModel(item) { IsBulkSelectionIgnored = _bulkIgnoredGroupIds.Contains(item.GroupId) };
            option.PropertyChanged += OnGroupPropertyChanged;
            _mutableGroups.Add(option);
            if (ActiveConversation?.GroupId == item.GroupId) SetActiveInboxConversation(option);
            filterInputsChanged = catalogSummaryChanged = true;
            _catalogLastMessageUtc[item.GroupId] = item.LastMessageUtc;
        }
        if (!selectedBefore.SetEquals(Groups.Where(item => item.IsSelected).Select(item => item.GroupId)))
        {
            ClearResults();
            RevokeScope();
            ApplyAutomaticAuthorization();
            OnPropertyChanged(nameof(SelectedCount));
        }
        if (filterInputsChanged) RefreshFilteredConversations();
        if (catalogSummaryChanged) AutomaticAttachmentScopesChanged?.Invoke();
        RefreshMemoryConversationSelection();
        if (catalogSummaryChanged) OnPropertyChanged(nameof(ConversationCatalogSummary));
        if (activeTitleChanged) OnPropertyChanged(nameof(InboxTitle));
        RefreshSearchAvailability();
        // New data invalidates only the local count, not a running AI generation. The count
        // reads the archive under its lock, and a catalog push follows every inbox open and
        // every finished backfill conversation: re-read only when a selected chat changed.
        // A changed selection or time range is a new key and refreshes regardless. A count still
        // being read is also null: forcing it again on every push would restart it indefinitely.
        RefreshArchiveAvailability(force: selectedDataChanged || catalogSummaryChanged ||
            _archiveSnapshot is null && !_archiveAvailabilityLoading);
        if (refreshActive && !IsInboxMessageContext)
        {
            // A catalog event can arrive after the current read took its snapshot. Retain
            // one trailing refresh instead of losing the final update in a quiet chat.
            _inboxRefreshPending = true;
            if (IsInboxMode && IsInboxForeground && !_inboxLoading)
                InboxRefreshTask = LoadInboxPageAsync(older: false);
        }
    }

    private async Task LoadInboxPageAsync(bool older)
    {
        if (_disposed) return;
        var version = ++_inboxPageVersion;
        CancelInboxPageRead();
        _inboxLoading = false;
        LoadOlderInboxCommand?.NotifyCanExecuteChanged();
        RefreshInboxCommand?.NotifyCanExecuteChanged();
        // Keep the displayed rows whenever the newest page can be merged without a hidden gap.
        var mergeNewest = !older && !IsInboxMessageContext && InboxMessages.Count != 0 && IsInboxForeground &&
            ActiveConversation?.GroupId is { } listed && listed == _inboxListConversationId;
        if (!older)
        {
            IsInboxMessageContext = false;
            ClearInboxMonitorBatch();
        }
        if (!older && !mergeNewest)
        {
            ResetInboxPage();
        }
        if (!IsInboxForeground)
        {
            InboxStatus = "窗口未在前台；新消息保留本地未读，回到收件箱时再读取。";
            return;
        }
        if (_liveSession is not IConversationDesktopSession session || ActiveConversation is not { } active)
        {
            InboxStatus = "选择会话后显示本机原文；连接并收件或补查后才会有新消息。";
            return;
        }
        // This read owns the source until its asynchronous work has completed.
        // A replacement only detaches/cancels it; early returns leave no disposed
        // source in the shared field for later tab/foreground changes to cancel.
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _inboxPageCancellation = cancellation;
        var token = cancellation.Token;
        var cursor = older ? _inboxOlderCursor : null;
        _inboxRefreshPending = false;
        _inboxLoading = true;
        LoadOlderInboxCommand?.NotifyCanExecuteChanged();
        RefreshInboxCommand?.NotifyCanExecuteChanged();
        NotifyInboxChromeState();
        try
        {
            var page = await session.ReadInboxPageAsync(active.GroupId, cursor, token);
            token.ThrowIfCancellationRequested();
            if (_disposed || version != _inboxPageVersion || ActiveConversation?.GroupId != active.GroupId) return;
            // Storage keeps its chronological, opaque-cursor contract. The inbox alone
            // presents newest first; older pages extend the bottom without moving the head.
            var ordered = page.Messages.OrderByDescending(item => item.ServerTimestampUtc)
                .ThenByDescending(item => item.MessageId, StringComparer.Ordinal).ToArray();
            if (older)
            {
                var existing = InboxMessages.Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal);
                foreach (var message in ordered.Where(item => existing.Add(item.MessageId)))
                    InboxMessages.Add(CreateInboxRow(message));
                _inboxOlderCursor = page.OlderCursor;
                SyncInboxTimeline(InboxTimelineChangeKind.PrependOlder);
            }
            else
            {
                CanonicalMessage[]? merged = null;
                if (mergeNewest && session is IInboxWindowCountSession counter && NewMessagesReachingHead(ordered) is { } added)
                {
                    // Check for newly archived rows beyond the overlap with this page.
                    // A missing oldest anchor or an unexplained count restarts the page.
                    var windowCount = await counter.CountInboxWindowAsync(active.GroupId, InboxMessages[^1].MessageId, token);
                    token.ThrowIfCancellationRequested();
                    if (_disposed || version != _inboxPageVersion || ActiveConversation?.GroupId != active.GroupId) return;
                    if (windowCount == InboxMessages.Count + added.Length) merged = added;
                }
                if (merged is not null)
                {
                    InsertNewestFirst(merged);
                    if (ordered[^1].MessageId == InboxMessages[^1].MessageId)
                        _inboxOlderCursor = page.OlderCursor;
                    if (merged.Length > 0) SyncInboxTimeline(InboxTimelineChangeKind.AppendNewer);
                }
                else
                {
                    InboxMessages.Clear();
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var message in ordered.Where(item => seen.Add(item.MessageId)))
                        InboxMessages.Add(CreateInboxRow(message));
                    _inboxOlderCursor = page.OlderCursor;
                    SyncInboxTimeline(InboxTimelineChangeKind.Reset);
                }
                _inboxListConversationId = active.GroupId;
            }
            SetInboxPageStatus(page);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (version == _inboxPageVersion) InboxStatus = "本地原文读取失败；未上传消息，请检查 D 盘。"; }
        finally
        {
            if (ReferenceEquals(_inboxPageCancellation, cancellation)) _inboxPageCancellation = null;
            if (version == _inboxPageVersion)
            {
                _inboxLoading = false;
                LoadOlderInboxCommand?.NotifyCanExecuteChanged();
                RefreshInboxCommand?.NotifyCanExecuteChanged();
                NotifyInboxChromeState();
                if (_inboxRefreshPending && !_disposed && IsInboxMode && IsInboxForeground &&
                    ActiveConversation?.GroupId == active.GroupId)
                {
                    // Await the coalesced read so callers observing the current refresh
                    // also observe the newest snapshot, without parallel page loads.
                    var trailingRefresh = LoadInboxPageAsync(older: false);
                    InboxRefreshTask = trailingRefresh;
                    await trailingRefresh;
                }
            }
        }
    }

    private void SetInboxPageStatus(DesktopInboxPage page)
    {
        InboxStatus = IsInboxMessageContext ? $"原消息与前后文 · {InboxMessages.Count} 条本地消息"
            : InboxMessages.Count == 0
                ? "此会话暂无本地消息。点“连接并自动收件”获取新消息，或勾选并补查所选历史。"
                : $"已显示 {InboxMessages.Count} 条本地原文；{(_inboxOlderCursor is null ? "已无更早本地记录（不代表 QQ 历史完整）。" : "可加载更早本地记录。")}";
        if (page.Notice is not null) InboxStatus += " " + page.Notice;
    }

    private void ResetInboxPage()
    {
        InboxMessages.Clear();
        InboxTimelineMessages.Clear();
        _inboxOlderCursor = null;
        _inboxListConversationId = null;
        NotifyInboxChromeState();
    }

    private void CancelInboxPageRead()
    {
        var cancellation = _inboxPageCancellation;
        _inboxPageCancellation = null;
        _inboxContextReadPending = false;
        _inboxBatchReadPending = false;
        cancellation?.Cancel();

        var mentions = _inboxMentionCancellation;
        _inboxMentionCancellation = null;
        _pendingInboxMentionRows = null;
        _requestedInboxMentionRows.Clear();
        mentions?.Cancel();
    }

    internal void ResolveVisibleInboxMentions(IReadOnlyList<InboxMessageViewModel> rows)
    {
        if (_disposed || !IsInboxMode || !IsInboxForeground || _liveSession is not LiveDesktopSession session ||
            ActiveConversation is not { Kind: ConversationKind.Group } group) return;
        _pendingInboxMentionRows = rows;
        if (_inboxMentionCancellation is null)
            _ = ResolvePendingInboxMentionsAsync(session, group.GroupId, _inboxPageVersion);
    }

    private async Task ResolvePendingInboxMentionsAsync(LiveDesktopSession session, string scopeKey, long version)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _inboxMentionCancellation = cancellation;
        var token = cancellation.Token;
        try
        {
            while (_pendingInboxMentionRows is { } visibleRows)
            {
                _pendingInboxMentionRows = null;
                var rows = visibleRows.Where(row => row.HasUnresolvedMentions && InboxTimelineMessages.Contains(row) &&
                    _requestedInboxMentionRows.Add(row)).ToArray();
                if (rows.Length == 0) continue;
                var originals = rows.Select(row => row.Message).ToArray();
                var resolved = await session.ResolveInboxMentionNamesAsync(scopeKey, originals, token);
                if (token.IsCancellationRequested || _disposed || version != _inboxPageVersion ||
                    !IsInboxMode || !IsInboxForeground || ActiveConversation?.GroupId != scopeKey) return;

                var changed = new Dictionary<string, InboxMessageViewModel>(StringComparer.Ordinal);
                for (var index = 0; index < rows.Length; index++)
                    if (InboxTimelineMessages.Contains(rows[index]) && rows[index].ApplyMentionDisplayNames(originals[index], resolved[index]))
                        changed[rows[index].MessageId] = rows[index];
                if (changed.Count != 0)
                    foreach (var row in InboxTimelineMessages)
                        if (row.ReplyQuote is { ReferencedMessageId: { } id } quote && changed.TryGetValue(id, out var target))
                            quote.ApplyResolved(target);
            }
        }
        catch (Exception) { /* This optional lookup leaves the archived QQ numbers available. */ }
        finally
        {
            if (ReferenceEquals(_inboxMentionCancellation, cancellation))
                _inboxMentionCancellation = null;
        }
    }

    /// <summary>New page rows when the overlap starts at the shown head and stays contiguous.</summary>
    private CanonicalMessage[]? NewMessagesReachingHead(IReadOnlyList<CanonicalMessage> newestFirst)
    {
        var existing = InboxMessages.Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var added = new List<CanonicalMessage>();
        var shownIndex = 0;
        foreach (var message in newestFirst)
        {
            if (!seen.Add(message.MessageId)) continue;
            if (!existing.Contains(message.MessageId))
            {
                added.Add(message);
                continue;
            }
            if (InboxMessages[shownIndex].MessageId != message.MessageId) return null;
            shownIndex++;
        }
        return shownIndex == 0 ? null : added.ToArray();
    }

    private void InsertNewestFirst(IEnumerable<CanonicalMessage> messages)
    {
        foreach (var message in messages)
        {
            var index = 0;
            while (index < InboxMessages.Count && IsNewerFirst(InboxMessages[index], message)) index++;
            InboxMessages.Insert(index, CreateInboxRow(message));
        }

        static bool IsNewerFirst(InboxMessageViewModel shown, CanonicalMessage message) =>
            shown.ServerTimestampUtc > message.ServerTimestampUtc ||
            (shown.ServerTimestampUtc == message.ServerTimestampUtc &&
             string.CompareOrdinal(shown.MessageId, message.MessageId) > 0);
    }
}

public enum InboxTextRunKind
{
    Text,
    Mention,
    Link,
    Badge
}

public sealed record InboxTextRun(InboxTextRunKind Kind, string Text, Uri? Uri = null)
{
    public bool IsCurrentGroupCard { get; init; }
}

public sealed class InboxReplyQuoteViewModel : ObservableObject
{
    private string _senderName = "回复消息";
    private string _previewText = "引用了更早的一条消息";
    private bool _canJumpToQuoted;

    public InboxReplyQuoteViewModel(string? referencedMessageId, string? nativeId)
    {
        ReferencedMessageId = referencedMessageId;
        NativeId = nativeId;
    }

    public string? ReferencedMessageId { get; }
    public string? NativeId { get; }
    public string SenderName { get => _senderName; private set => SetProperty(ref _senderName, value); }
    public string PreviewText { get => _previewText; private set => SetProperty(ref _previewText, value); }
    public bool CanJumpToQuoted { get => _canJumpToQuoted; private set => SetProperty(ref _canJumpToQuoted, value); }

    internal void ApplyResolved(InboxMessageViewModel? target)
    {
        if (target is null)
        {
            SenderName = "回复消息";
            PreviewText = "引用了更早的一条消息";
            CanJumpToQuoted = false;
            return;
        }
        SenderName = target.SenderDisplayName;
        PreviewText = target.BuildQuoteSnippet();
        CanJumpToQuoted = true;
    }
}

public sealed record InboxFileCardViewModel(
    InboxAttachmentOption Option,
    string FileName,
    string ExtensionBadge,
    string BadgeColorHex,
    string SizeText);

public sealed record InboxLinkCardViewModel(
    string Title,
    string Host,
    string SiteName,
    Uri Uri);

public enum InboxSpecialCardKind
{
    Forward,
    Voice,
    Video,
    Notice
}

public sealed record InboxSpecialCardViewModel(
    InboxSpecialCardKind Kind,
    string Title,
    string Subtitle,
    string FooterLabel);

public sealed class InboxMessageViewModel : ObservableObject
{
    private static readonly string[] AvatarPalette =
    [
        "#7A3B76", // Soft Plum
        "#9A7439", // Academic Gold
        "#4A5E8C", // Slate Indigo
        "#3F756C", // Sage Teal
        "#9B4D64", // Rose Clay
        "#8C5E3C", // Warm Bronze
        "#6B528E", // Muted Violet
        "#4C7055"  // Botanical Green
    ];

    private CanonicalMessage _message;
    private readonly IReadOnlyList<InboxAttachmentOption> _attachmentOptions;
    private readonly IReadOnlyList<InboxAttachmentOption> _imageAttachments;
    private readonly IReadOnlyList<InboxFileCardViewModel> _fileAttachments;
    private readonly IReadOnlyList<InboxLinkCardViewModel> _linkCards;
    private readonly IReadOnlyList<InboxSpecialCardViewModel> _specialCards;
    private IReadOnlyList<InboxTextRun> _bodyRuns;
    private bool _showDateDivider;
    private bool _isMonitorBatchTarget;
    private string _dateDividerText = string.Empty;

    public InboxMessageViewModel(CanonicalMessage message, TimeZoneInfo displayTimeZone, bool isReferenceTarget = false,
        string? selfAccountId = null, bool isPrivateConversation = false)
    {
        _message = message;
        IsReferenceTarget = isReferenceTarget;
        LocalTimestamp = TimeZoneInfo.ConvertTime(message.ServerTimestampUtc, displayTimeZone);
        var effectiveSelfId = !string.IsNullOrWhiteSpace(selfAccountId) ? selfAccountId : message.Conversation?.AccountId;
        IsSelf = !string.IsNullOrWhiteSpace(effectiveSelfId) &&
            string.Equals(message.SenderId, effectiveSelfId, StringComparison.Ordinal);
        IsGroupMessage = !isPrivateConversation && message.Conversation?.Kind != ConversationKind.Private;
        AvatarInitial = ExtractInitial(message.SenderDisplayName);
        AvatarColorHex = IsSelf ? "#6A005E" : PickAvatarColor(message.SenderId);

        var nowLocal = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, displayTimeZone);
        TimestampLabel = LocalTimestamp.Year == nowLocal.Year
            ? LocalTimestamp.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : LocalTimestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        FullTimestampText = LocalTimestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        Header = $"{message.SenderDisplayName} · {FullTimestampText}";

        var allAttachments = new List<InboxAttachmentOption>();
        var images = new List<InboxAttachmentOption>();
        var files = new List<InboxFileCardViewModel>();
        var links = new List<InboxLinkCardViewModel>();
        var seenLinks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var specials = new List<InboxSpecialCardViewModel>();
        var runs = new List<InboxTextRun>();
        InboxReplyQuoteViewModel? replyQuote = null;

        foreach (var element in message.Elements)
        {
            switch (element.Kind)
            {
                case MessageElementKind.ReplyReference:
                    if (replyQuote is null)
                    {
                        element.Attributes.TryGetValue("message_id", out var refMsgId);
                        element.Attributes.TryGetValue("native_id", out var nativeId);
                        replyQuote = new InboxReplyQuoteViewModel(refMsgId, nativeId);
                    }
                    break;

                case MessageElementKind.Image:
                {
                    var option = new InboxAttachmentOption(message.MessageId, element.Position, "图片", true, message.GroupId);
                    allAttachments.Add(option);
                    images.Add(option);
                    break;
                }

                case MessageElementKind.File:
                {
                    var option = new InboxAttachmentOption(message.MessageId, element.Position, element.Text, false, message.GroupId);
                    allAttachments.Add(option);
                    var cleanName = StripFileBracket(element.Text);
                    var (badge, color) = ResolveFileBadge(cleanName);
                    var sizeText = FormatFileSize(element.Attributes.GetValueOrDefault("size"));
                    files.Add(new InboxFileCardViewModel(option, cleanName, badge, color, sizeText));
                    break;
                }

                case MessageElementKind.Mention:
                {
                    if (runs.Count > 0 && !runs[^1].Text.EndsWith(' ') && !runs[^1].Text.EndsWith('\n'))
                        runs.Add(new InboxTextRun(InboxTextRunKind.Text, " "));
                    runs.Add(MentionRun(element));
                    break;
                }

                case MessageElementKind.Link:
                {
                    var visible = SourceTextEncoding.GetVisibleText(element);
                    var rawUrl = element.Attributes.GetValueOrDefault("url");
                    if (rawUrl is not null && AnswerLinkPolicy.TryGetWebUri(rawUrl, out var uri) && uri is not null &&
                        !AnswerLinkPolicy.IsQqAttachmentHost(uri))
                    {
                        if (seenLinks.Add(uri.AbsoluteUri))
                        {
                            var title = LinkDisplayFormatter.FormatCardTitle(visible, uri, maxLength: 42);
                            var host = LinkDisplayFormatter.ShortHost(uri);
                            var site = LinkDisplayFormatter.FriendlySiteName(uri);
                            links.Add(new InboxLinkCardViewModel(title, host, site, uri));
                        }
                    }
                    else
                    {
                        AppendTextWithLinks(visible, runs, links, seenLinks);
                    }
                    break;
                }

                case MessageElementKind.Text:
                {
                    var visible = SourceTextEncoding.GetVisibleText(element);
                    AppendTextWithLinks(visible, runs, links, seenLinks);
                    break;
                }

                case MessageElementKind.Unknown:
                {
                    var visible = SourceTextEncoding.GetVisibleText(element);
                    var segType = element.Attributes.GetValueOrDefault("segment_type");
                    if (visible == "[合并转发]" || string.Equals(segType, "forward", StringComparison.OrdinalIgnoreCase))
                    {
                        specials.Add(new InboxSpecialCardViewModel(
                            InboxSpecialCardKind.Forward,
                            $"{message.SenderDisplayName} 的聊天记录",
                            "包含合并转发的多条群聊/私聊记录",
                            "聊天记录"));
                    }
                    else if (string.Equals(segType, "record", StringComparison.OrdinalIgnoreCase))
                    {
                        specials.Add(new InboxSpecialCardViewModel(
                            InboxSpecialCardKind.Voice,
                            "语音消息",
                            "QQ 语音（归档未保存音频波形）",
                            "语音"));
                    }
                    else if (string.Equals(segType, "video", StringComparison.OrdinalIgnoreCase))
                    {
                        specials.Add(new InboxSpecialCardViewModel(
                            InboxSpecialCardKind.Video,
                            "短视频消息",
                            "QQ 视频片段",
                            "视频"));
                    }
                    else if (string.Equals(segType, "poke", StringComparison.OrdinalIgnoreCase))
                    {
                        specials.Add(new InboxSpecialCardViewModel(
                            InboxSpecialCardKind.Notice,
                            "戳了戳消息",
                            string.Empty,
                            "互动"));
                    }
                    else
                    {
                        var friendly = segType?.ToLowerInvariant() switch
                        {
                            "face" or "mface" or "marketface" => "[QQ 表情]",
                            "json" or "xml" => "[卡片消息]",
                            "markdown" => "[富文本消息]",
                            "rps" => "[猜拳]",
                            "dice" => "[掷骰子]",
                            "location" => "[位置分享]",
                            _ when visible == "[空消息]" => "[空消息]",
                            _ when visible == "[未解析消息段]" => "[特殊消息]",
                            _ => visible
                        };
                        runs.Add(new InboxTextRun(InboxTextRunKind.Badge, friendly));
                    }
                    break;
                }
            }
        }

        TrimEdgeRuns(runs);
        _attachmentOptions = allAttachments.ToArray();
        _imageAttachments = images.ToArray();
        _fileAttachments = files.ToArray();
        _linkCards = links.ToArray();
        _specialCards = specials.ToArray();
        _bodyRuns = runs.ToArray();
        ReplyQuote = replyQuote;
    }

    internal CanonicalMessage Message => _message;
    internal bool HasUnresolvedMentions => IsGroupMessage && _message.Elements.Any(element =>
        element.QqMentionDisplayName is null && QqMention.TryGetTargetId(element, out var target) && target != QqMention.All);
    public string MessageId => _message.MessageId;
    public string SenderId => _message.SenderId;
    public string SenderDisplayName => _message.SenderDisplayName;
    public bool IsSelf { get; }
    public bool IsGroupMessage { get; }
    public bool ShowSenderName => !IsSelf && IsGroupMessage;
    public string AvatarInitial { get; }
    public string AvatarColorHex { get; }
    public bool IsReferenceTarget { get; }
    public bool IsMonitorBatchTarget
    {
        get => _isMonitorBatchTarget;
        internal set => SetProperty(ref _isMonitorBatchTarget, value);
    }
    public DateTimeOffset ServerTimestampUtc => _message.ServerTimestampUtc;
    public DateTimeOffset LocalTimestamp { get; }
    public string TimestampLabel { get; }
    public string FullTimestampText { get; }
    public string Header { get; }
    public string OriginalText => _message.VisibleText;
    public string CopyableText => string.Concat(_message.Elements.Select(QqMention.DisplayText));
    public bool HasBodyText => _message.Elements.Any(item => item.Kind != MessageElementKind.Image);
    public IReadOnlyList<InboxAttachmentOption> AttachmentOptions => _attachmentOptions;
    public IReadOnlyList<InboxAttachmentOption> ImageAttachments => _imageAttachments;
    public IReadOnlyList<InboxFileCardViewModel> FileAttachments => _fileAttachments;
    public IReadOnlyList<InboxLinkCardViewModel> LinkCards => _linkCards;
    public IReadOnlyList<InboxSpecialCardViewModel> SpecialCards => _specialCards;
    public IReadOnlyList<InboxTextRun> BodyRuns => _bodyRuns;
    public InboxReplyQuoteViewModel? ReplyQuote { get; }
    public bool HasReplyQuote => ReplyQuote is not null;
    public bool HasBodyRuns => _bodyRuns.Count > 0;
    public bool HasTextBubble => HasBodyRuns || HasReplyQuote;
    public bool HasImageAttachments => _imageAttachments.Count > 0;
    public bool HasFileAttachments => _fileAttachments.Count > 0;
    public bool HasLinkCards => _linkCards.Count > 0;
    public bool HasSpecialCards => _specialCards.Count > 0;
    public bool ShowDateDivider { get => _showDateDivider; private set => SetProperty(ref _showDateDivider, value); }
    public string DateDividerText { get => _dateDividerText; private set => SetProperty(ref _dateDividerText, value); }
    public string AttachmentHint => _message.Elements.Any(item => item.Kind is MessageElementKind.File or MessageElementKind.Image)
        ? "预览仅在本机显示；点“用于提问”选择后，随问题交给模型。" : string.Empty;

    internal void SetDateDivider(bool show, string text)
    {
        ShowDateDivider = show;
        DateDividerText = text;
    }

    internal void ResolveReplyQuote(IReadOnlyDictionary<string, InboxMessageViewModel> loadedById)
    {
        if (ReplyQuote is null) return;
        InboxMessageViewModel? target = null;
        if (!string.IsNullOrEmpty(ReplyQuote.ReferencedMessageId))
            loadedById.TryGetValue(ReplyQuote.ReferencedMessageId, out target);
        ReplyQuote.ApplyResolved(target);
    }

    internal bool ApplyMentionDisplayNames(CanonicalMessage original, CanonicalMessage resolved)
    {
        if (ReferenceEquals(original, resolved) || !ReferenceEquals(_message, original) ||
            resolved.MessageId != original.MessageId || resolved.GroupId != original.GroupId) return false;

        var mentions = resolved.Elements.Where(element => element.Kind == MessageElementKind.Mention).Select(MentionRun).ToArray();
        if (mentions.Length != _bodyRuns.Count(run => run.Kind == InboxTextRunKind.Mention)) return false;
        var index = 0;
        _bodyRuns = _bodyRuns.Select(run => run.Kind == InboxTextRunKind.Mention ? mentions[index++] : run).ToArray();
        _message = resolved;
        OnPropertyChanged(nameof(BodyRuns));
        OnPropertyChanged(nameof(CopyableText));
        return true;
    }

    private static InboxTextRun MentionRun(MessageElement element) => new(InboxTextRunKind.Mention, QqMention.DisplayText(element))
    {
        IsCurrentGroupCard = element.IsCurrentQqMentionDisplayName
    };

    internal string BuildQuoteSnippet()
    {
        if (_bodyRuns.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var run in _bodyRuns) sb.Append(run.Text);
            var singleLine = sb.ToString().Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (singleLine.Length > 0) return LinkDisplayFormatter.Truncate(singleLine, 56);
        }
        if (_imageAttachments.Count > 0) return _imageAttachments.Count == 1 ? "[图片]" : $"[{_imageAttachments.Count} 张图片]";
        if (_fileAttachments.Count > 0) return $"[文件] {_fileAttachments[0].FileName}";
        if (_linkCards.Count > 0) return $"[链接] {_linkCards[0].Title}";
        if (_specialCards.Count > 0) return $"[{_specialCards[0].FooterLabel}] {_specialCards[0].Title}";
        return LinkDisplayFormatter.Truncate(OriginalText.Replace('\r', ' ').Replace('\n', ' ').Trim(), 56);
    }

    internal static string ExtractInitial(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Q";
        foreach (var ch in name.Trim())
        {
            if (char.IsLetterOrDigit(ch)) return char.ToUpperInvariant(ch).ToString();
        }
        return name.Trim()[0].ToString();
    }

    private static string PickAvatarColor(string senderId)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var ch in senderId) hash = (hash ^ ch) * 16777619u;
            return AvatarPalette[hash % (uint)AvatarPalette.Length];
        }
    }

    private static void AppendTextWithLinks(string text, List<InboxTextRun> runs, List<InboxLinkCardViewModel> links,
        HashSet<string> seenLinks)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (text.IndexOf("http://", StringComparison.OrdinalIgnoreCase) < 0 &&
            text.IndexOf("https://", StringComparison.OrdinalIgnoreCase) < 0)
        {
            runs.Add(new InboxTextRun(InboxTextRunKind.Text, text));
            return;
        }

        var cursor = 0;
        foreach (Match match in LinkDisplayFormatter.UrlPattern.Matches(text))
        {
            if (match.Index > cursor)
                runs.Add(new InboxTextRun(InboxTextRunKind.Text, text[cursor..match.Index]));
            var raw = LinkDisplayFormatter.TrimUrlPunctuation(match.Value);
            var trailing = match.Value[raw.Length..];
            if (AnswerLinkPolicy.TryGetWebUri(raw, out var uri) && uri is not null &&
                !AnswerLinkPolicy.IsQqAttachmentHost(uri))
            {
                runs.Add(new InboxTextRun(InboxTextRunKind.Link, raw, uri));
                if (seenLinks.Add(uri.AbsoluteUri))
                {
                    var host = LinkDisplayFormatter.ShortHost(uri);
                    var site = LinkDisplayFormatter.FriendlySiteName(uri);
                    links.Add(new InboxLinkCardViewModel(site, host, site, uri));
                }
            }
            else
            {
                runs.Add(new InboxTextRun(InboxTextRunKind.Text, raw));
            }
            if (trailing.Length > 0)
                runs.Add(new InboxTextRun(InboxTextRunKind.Text, trailing));
            cursor = match.Index + match.Length;
        }
        if (cursor < text.Length)
            runs.Add(new InboxTextRun(InboxTextRunKind.Text, text[cursor..]));
    }

    private static void TrimEdgeRuns(List<InboxTextRun> runs)
    {
        while (runs.Count > 0 && runs[0].Kind == InboxTextRunKind.Text)
        {
            var trimmed = runs[0].Text.TrimStart('\r', '\n');
            if (trimmed.Length == 0) { runs.RemoveAt(0); continue; }
            if (trimmed.Length != runs[0].Text.Length) runs[0] = runs[0] with { Text = trimmed };
            break;
        }
        while (runs.Count > 0 && runs[^1].Kind == InboxTextRunKind.Text)
        {
            var trimmed = runs[^1].Text.TrimEnd('\r', '\n');
            if (trimmed.Length == 0) { runs.RemoveAt(runs.Count - 1); continue; }
            if (trimmed.Length != runs[^1].Text.Length) runs[^1] = runs[^1] with { Text = trimmed };
            break;
        }
    }

    private static string StripFileBracket(string text)
    {
        const string prefix = "[文件 ";
        if (text.StartsWith(prefix, StringComparison.Ordinal) && text.EndsWith(']') && text.Length > prefix.Length + 1)
            return text[prefix.Length..^1].Trim();
        return text.Trim();
    }

    private static (string Badge, string ColorHex) ResolveFileBadge(string fileName)
    {
        var ext = Path.GetExtension(fileName).TrimStart('.').ToUpperInvariant();
        return ext switch
        {
            "PDF" => ("PDF", "#C43E3E"),
            "DOC" or "DOCX" => ("DOC", "#2C6BB2"),
            "XLS" or "XLSX" or "CSV" => ("XLS", "#298055"),
            "PPT" or "PPTX" => ("PPT", "#C86228"),
            "ZIP" or "RAR" or "7Z" or "TAR" or "GZ" => ("ZIP", "#A8834A"),
            "TXT" or "MD" or "JSON" or "XML" or "LOG" => ("TXT", "#6A005E"),
            "MP4" or "MOV" or "MKV" or "AVI" => ("VID", "#6B4E9A"),
            "MP3" or "WAV" or "M4A" or "FLAC" => ("AUD", "#3E7A74"),
            _ => (ext.Length is >= 2 and <= 4 && ext.All(char.IsAsciiLetterOrDigit) ? ext : "FILE", "#6E6670")
        };
    }

    private static string FormatFileSize(string? rawSize)
    {
        if (string.IsNullOrWhiteSpace(rawSize)) return "QQ 群文件";
        return long.TryParse(rawSize.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) && bytes >= 0
            ? MainWindowViewModel.FormatLibraryBytes(bytes)
            : "QQ 群文件";
    }
}

public sealed class InboxAttachmentOption(string messageId, int position, string displayName,
    bool isImage = false, string? conversationId = null) : ObservableObject
{
    public string MessageId { get; } = messageId;
    public int Position { get; } = position;
    public string DisplayName { get; } = displayName;
    public bool IsImage { get; } = isImage;
    public string? ConversationId { get; } = conversationId;
    private System.Windows.Media.Imaging.BitmapSource? _previewSource;
    private bool _isPreviewLoading;
    private string _previewStatus = string.Empty;
    public System.Windows.Media.Imaging.BitmapSource? PreviewSource
    {
        get => _previewSource;
        internal set { if (SetProperty(ref _previewSource, value)) { OnPropertyChanged(nameof(HasPreview)); OnPropertyChanged(nameof(NeedsPreview)); } }
    }
    public bool HasPreview => PreviewSource is not null;
    public bool NeedsPreview => IsImage && !HasPreview;
    public bool IsPreviewLoading
    {
        get => _isPreviewLoading;
        internal set { if (SetProperty(ref _isPreviewLoading, value)) OnPropertyChanged(nameof(PreviewActionLabel)); }
    }
    public string PreviewStatus { get => _previewStatus; internal set => SetProperty(ref _previewStatus, value); }
    public string PreviewActionLabel => IsPreviewLoading ? "正在载入图片…" : PreviewStatus.Length == 0 ? "加载图片" : "重试加载图片";
}
