using System.Collections.ObjectModel;
using QqAiAssistant.App.Services;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.ViewModels;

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
    private string? _inboxOlderCursor;
    private string? _inboxListConversationId;
    private bool _inboxOlderPagesLoaded;
    private bool _inboxLoading;
    private bool _inboxRefreshPending;
    private readonly Dictionary<string, DateTimeOffset?> _catalogLastMessageUtc = new(StringComparer.Ordinal);
    private long _inboxPageVersion;
    private string _inboxStatus = "点左侧会话名称，浏览本机已保存的原文；不会上传 AI，也不会发送 QQ 已读回执。";

    public IReadOnlyList<string> ConversationFilters { get; } = ["全部", "群聊", "好友"];
    public ObservableCollection<InboxMessageViewModel> InboxMessages { get; } = [];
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
        private set
        {
            if (_disposed) return;
            if (!SetProperty(ref _isInboxMode, value)) return;
            if (!value)
            {
                // Leaving the inbox must also cancel an already-started read before its local unread write.
                _inboxPageVersion++;
                CancelInboxPageRead();
                _inboxLoading = false;
                _inboxRefreshPending = false;
                LoadOlderInboxCommand?.NotifyCanExecuteChanged();
                RefreshInboxCommand?.NotifyCanExecuteChanged();
            }
            OnPropertyChanged(nameof(IsAiMode));
        }
    }
    public bool IsAiMode => !IsInboxMode;
    public string InboxStatus { get => _inboxStatus; private set => SetProperty(ref _inboxStatus, value); }
    public string InboxTitle => ActiveConversation?.NameAndRemark ?? "全部会话收件箱";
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
            else if (IsInboxMode && ActiveConversation is not null)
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
            if (!SetProperty(ref _activeConversation, value)) return;
            _inboxRefreshPending = false;
            OnPropertyChanged(nameof(InboxTitle));
            IsInboxMode = true;
            InboxRefreshTask = LoadInboxPageAsync(older: false);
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
        ShowAiCommand = new RelayCommand(() => IsInboxMode = false, () => !_disposed);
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
                StatusMessage = "全部当前群与好友会话已开始收件；不受查询群和时间筛选影响，不会自动上传 AI。";
            }
            catch (OperationCanceledException) { StatusMessage = "全部会话收件已取消；已有归档保留。"; }
            catch (Exception) { StatusMessage = "全部会话收件未能启动，请连接 QQ 后重试；未发送任何 QQ 消息。"; }
        }, () => !_disposed && _liveSession is IConversationDesktopSession);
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
            foreach (var conversation in FilteredConversations.ToArray()) conversation.IsSelected = selected;
        }
        finally { _suspendSelectionUpdates = false; }
        ClearResults();
        if (IsLive) { RevokeScope(); ApplyAutomaticAuthorization(); }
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
                if (ReferenceEquals(ActiveConversation, existing)) ActiveConversation = null;
            }
        }
        foreach (var item in incoming.Values)
        {
            var option = new GroupOptionViewModel(item);
            option.PropertyChanged += OnGroupPropertyChanged;
            _mutableGroups.Add(option);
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
        if (catalogSummaryChanged) OnPropertyChanged(nameof(ConversationCatalogSummary));
        if (activeTitleChanged) OnPropertyChanged(nameof(InboxTitle));
        RefreshSearchAvailability();
        // New data invalidates only the local count, not a running AI generation.
        RefreshArchiveAvailability(force: true);
        if (refreshActive)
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
        // A refresh keeps older pages the reader already loaded when the newest page can be
        // merged without a hidden gap; otherwise it restarts from the newest page.
        var mergeNewest = !older && _inboxOlderPagesLoaded && InboxMessages.Count != 0 && IsInboxForeground &&
            ActiveConversation?.GroupId is { } listed && listed == _inboxListConversationId;
        if (!older && !mergeNewest)
        {
            InboxMessages.Clear();
            _inboxOlderCursor = null;
            _inboxOlderPagesLoaded = false;
            _inboxListConversationId = null;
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
                    InboxMessages.Add(new InboxMessageViewModel(message, _displayTimeZone));
                _inboxOlderCursor = page.OlderCursor;
                _inboxOlderPagesLoaded = true;
            }
            else
            {
                CanonicalMessage[]? merged = null;
                if (mergeNewest && session is IInboxWindowCountSession counter && NewMessagesReachingHead(ordered) is { } added)
                {
                    // Counted after the page read. Messages are only ever added, so an exact count proves the
                    // shown window plus this page is every archived message from the oldest shown one on:
                    // more new messages than a page, or a backfill inside the window, restart instead.
                    var windowCount = await counter.CountInboxWindowAsync(active.GroupId, InboxMessages[^1].MessageId, token);
                    token.ThrowIfCancellationRequested();
                    if (_disposed || version != _inboxPageVersion || ActiveConversation?.GroupId != active.GroupId) return;
                    if (windowCount == InboxMessages.Count + added.Length) merged = added;
                }
                if (merged is not null) InsertNewestFirst(merged);
                else
                {
                    InboxMessages.Clear();
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var message in ordered.Where(item => seen.Add(item.MessageId)))
                        InboxMessages.Add(new InboxMessageViewModel(message, _displayTimeZone));
                    _inboxOlderCursor = page.OlderCursor;
                    _inboxOlderPagesLoaded = false;
                }
                _inboxListConversationId = active.GroupId;
            }
            InboxStatus = InboxMessages.Count == 0
                ? "此会话暂无本地消息。点“连接并自动收件”获取新消息，或勾选并补查所选历史。"
                : $"已显示 {InboxMessages.Count} 条本地原文；{(_inboxOlderCursor is null ? "已无更早本地记录（不代表 QQ 历史完整）。" : "可加载更早本地记录。")}";
            if (page.Notice is not null) InboxStatus += " " + page.Notice;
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

    private void CancelInboxPageRead()
    {
        var cancellation = _inboxPageCancellation;
        _inboxPageCancellation = null;
        cancellation?.Cancel();
    }

    /// <summary>The page's messages not shown yet, or null when the page no longer reaches the shown head.</summary>
    private CanonicalMessage[]? NewMessagesReachingHead(IReadOnlyList<CanonicalMessage> newestFirst)
    {
        var head = InboxMessages[0].MessageId;
        if (!newestFirst.Any(item => item.MessageId == head)) return null;
        var existing = InboxMessages.Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal);
        return newestFirst.Where(item => existing.Add(item.MessageId)).ToArray();
    }

    private void InsertNewestFirst(IEnumerable<CanonicalMessage> messages)
    {
        foreach (var message in messages)
        {
            var index = 0;
            while (index < InboxMessages.Count && IsNewerFirst(InboxMessages[index], message)) index++;
            InboxMessages.Insert(index, new InboxMessageViewModel(message, _displayTimeZone));
        }

        static bool IsNewerFirst(InboxMessageViewModel shown, CanonicalMessage message) =>
            shown.ServerTimestampUtc > message.ServerTimestampUtc ||
            (shown.ServerTimestampUtc == message.ServerTimestampUtc &&
             string.CompareOrdinal(shown.MessageId, message.MessageId) > 0);
    }
}

public sealed class InboxMessageViewModel(CanonicalMessage message, TimeZoneInfo displayTimeZone)
{
    private readonly IReadOnlyList<InboxAttachmentOption> _attachmentOptions = message.Elements
        .Where(item => item.Kind is MessageElementKind.File or MessageElementKind.Image)
        .Select(item => new InboxAttachmentOption(message.MessageId, item.Position,
            item.Kind == MessageElementKind.Image ? "图片" : item.Text,
            item.Kind == MessageElementKind.Image, message.GroupId)).ToArray();
    public string MessageId => message.MessageId;
    public DateTimeOffset ServerTimestampUtc => message.ServerTimestampUtc;
    public string Header => $"{message.SenderDisplayName} · {TimeZoneInfo.ConvertTime(message.ServerTimestampUtc, displayTimeZone):yyyy-MM-dd HH:mm:ss}";
    public string OriginalText => message.VisibleText;
    public bool HasBodyText => message.Elements.Any(item => item.Kind != MessageElementKind.Image);
    public IReadOnlyList<InboxAttachmentOption> AttachmentOptions => _attachmentOptions;
    public string AttachmentHint => message.Elements.Any(item => item.Kind is MessageElementKind.File or MessageElementKind.Image)
        ? "预览仅在本机显示；点“用于提问”选择后，随问题交给模型。" : string.Empty;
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
