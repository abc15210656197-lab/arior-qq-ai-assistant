using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.ViewModels;

public sealed class AcademicMentionOption(
    string id,
    string title,
    string kindLabel,
    string scheduleLabel,
    string folderLabel,
    string searchText,
    string categoryKey = "Pending",
    string metaLine = "",
    DateTimeOffset sortUtc = default) : ObservableObject
{
    private bool _isHighlighted;

    public string Id { get; } = id;
    public string Title { get; } = title;
    public string KindLabel { get; } = kindLabel;
    public string ScheduleLabel { get; } = scheduleLabel;
    public string FolderLabel { get; } = folderLabel;
    public string SearchText { get; } = searchText;
    public string CategoryKey { get; } = categoryKey;
    public string MetaLine { get; } = metaLine;
    public bool HasMetaLine => MetaLine.Length > 0;
    public DateTimeOffset SortUtc { get; } = sortUtc;
    public bool IsHighlighted
    {
        get => _isHighlighted;
        set => SetProperty(ref _isHighlighted, value);
    }
}

public sealed class AcademicMentionCategoryTab(string key, string label, int count, bool isSelected) : ObservableObject
{
    private int _count = count;
    private bool _isSelected = isSelected;

    public string Key { get; } = key;
    public string Label { get; } = label;
    public int Count
    {
        get => _count;
        set
        {
            if (!SetProperty(ref _count, value)) return;
            OnPropertyChanged(nameof(DisplayText));
        }
    }
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
    public string DisplayText => _count > 0 ? $"{Label} {_count}" : Label;
}

public sealed record AcademicMentionChip(
    string Id,
    string Title,
    string ToolTip,
    RelayCommand RemoveCommand);

public sealed record AcademicChatReferenceChip(
    string ItemId,
    string Title,
    RelayCommand FocusCommand);

public sealed class AcademicChatProposalViewModel : ObservableObject
{
    private readonly Func<AcademicChatImportProposal, AcademicItemDisposition, Task<AcademicItem>> _commit;
    private readonly Action<AcademicItem>? _onCommitted;
    private readonly Func<bool> _canCommit;
    private bool _busy;
    private string _statusText = string.Empty;
    private bool _resolved;
    internal event Action? ResolutionChanged;

    internal AcademicChatProposalViewModel(
        AcademicChatImportProposal proposal,
        Func<AcademicChatImportProposal, AcademicItemDisposition, Task<AcademicItem>> commit,
        Action<AcademicItem>? onCommitted = null,
        ChatHistoryAcademicProposal? savedState = null,
        Func<bool>? canCommit = null)
    {
        Proposal = proposal;
        _commit = commit;
        _onCommitted = onCommitted;
        _canCommit = canCommit ?? (() => true);
        SavedState = savedState ?? new ChatHistoryAcademicProposal(proposal);
        _resolved = SavedState.Status != ChatHistoryAcademicProposalStatus.Pending;
        _statusText = ResolutionLabel(SavedState.Status, proposal, proposal.TargetDisposition);
        ActionBadge = proposal.Action == AcademicChatProposalAction.Update
            ? (proposal.PlaceOnCalendar ? "修改并挂载周历"
                : proposal.TargetDisposition == AcademicItemDisposition.Held ? "修改并挂起"
                : "修改已有事项")
            : proposal.PlaceOnCalendar
                ? "新建并挂载周历"
                : proposal.Kind switch
                {
                    AcademicItemKind.Event => "新建日程",
                    AcademicItemKind.Notice => "新建通知",
                    _ => "新建待办"
                };
        ApplyUpdateLabel = proposal.PlaceOnCalendar
            ? "确认修改并挂载"
            : proposal.TargetDisposition == AcademicItemDisposition.Held
                ? "确认修改并挂起"
                : "确认应用修改";
        SaveToHeldLabel = proposal.PlaceOnCalendar ? "挂起并挂载周历" : "直接挂起";
        Title = proposal.Title;
        TargetLabel = string.IsNullOrWhiteSpace(proposal.TargetItemTitle) ? string.Empty : $"原事项：{proposal.TargetItemTitle}";
        var displayDate = proposal.PlaceOnCalendar ? (proposal.CalendarDate ?? proposal.Date) : proposal.Date;
        var displayTime = proposal.PlaceOnCalendar ? (proposal.CalendarTime ?? proposal.Time) : proposal.Time;
        var displayEndTime = proposal.PlaceOnCalendar && proposal.CalendarTime is not null && proposal.CalendarTime != proposal.Time
            ? null : proposal.EndTime;
        var timing = new AcademicCandidate(proposal.Title, proposal.Kind, proposal.Evidence,
            Date: displayDate, Time: displayDate is null ? null : displayTime, EndTime: displayEndTime,
            DateRole: proposal.PlaceOnCalendar ? AcademicDateRole.Start
                : proposal.Kind == AcademicItemKind.Task ? AcademicDateRole.Deadline : AcademicDateRole.Start)
            { UndatedTime = displayDate is null ? displayTime : null };
        DateLabel = displayDate is { } date ? AcademicDrawer.FormatCompactCardDay(date) :
            proposal.Kind == AcademicItemKind.Notice ? "知晓通知" : "未定日期";
        TimeLabel = proposal.Kind == AcademicItemKind.Notice && displayDate is null && displayTime is null
            ? string.Empty : AcademicDrawer.ScheduleTimeLabel(timing);
        MetaLine = string.Join(" · ", new[] { proposal.Course, proposal.Location }.Where(value => !string.IsNullOrWhiteSpace(value)));
        Details = proposal.Details ?? string.Empty;
        ChangeSummary = proposal.ChangeSummary ?? string.Empty;

        SaveToPendingCommand = new AsyncRelayCommand(() => PendingCommit = CommitAsync(AcademicItemDisposition.Pending),
            () => !_busy && !_resolved && IsCreate && _canCommit());
        SaveToHeldCommand = new AsyncRelayCommand(() => PendingCommit = CommitAsync(AcademicItemDisposition.Held),
            () => !_busy && !_resolved && IsCreate && _canCommit());
        ApplyUpdateCommand = new AsyncRelayCommand(() => PendingCommit = CommitAsync(
                proposal.TargetDisposition is AcademicItemDisposition.Held or AcademicItemDisposition.Pending
                    ? proposal.TargetDisposition.Value
                    : AcademicItemDisposition.Pending),
            () => !_busy && !_resolved && IsUpdate && _canCommit());
        DismissCommand = new RelayCommand(() =>
        {
            if (_busy || _resolved) return;
            _resolved = true;
            SavedState = new(Proposal, ChatHistoryAcademicProposalStatus.Dismissed);
            StatusText = ResolutionLabel(SavedState.Status, Proposal, null);
            ResolutionChanged?.Invoke();
            NotifyState();
        }, () => !_busy && !_resolved);
    }

    internal AcademicChatImportProposal Proposal { get; }
    internal ChatHistoryAcademicProposal SavedState { get; private set; }
    internal Task PendingCommit { get; private set; } = Task.CompletedTask;
    public string ActionBadge { get; }
    public string ApplyUpdateLabel { get; }
    public string SaveToHeldLabel { get; }
    public string Title { get; }
    public string DateLabel { get; }
    public string TimeLabel { get; }
    public string TargetLabel { get; }
    public bool HasTarget => TargetLabel.Length > 0;
    public string MetaLine { get; }
    public bool HasMeta => MetaLine.Length > 0;
    public string Details { get; }
    public bool HasDetails => Details.Length > 0;
    public string ChangeSummary { get; }
    public bool HasChangeSummary => ChangeSummary.Length > 0;
    public bool IsCreate => Proposal.Action == AcademicChatProposalAction.Create;
    public bool IsUpdate => Proposal.Action == AcademicChatProposalAction.Update;
    public bool IsPending => !_resolved;
    public bool IsResolved => _resolved;
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public AsyncRelayCommand SaveToPendingCommand { get; }
    public AsyncRelayCommand SaveToHeldCommand { get; }
    public AsyncRelayCommand ApplyUpdateCommand { get; }
    public RelayCommand DismissCommand { get; }

    private async Task CommitAsync(AcademicItemDisposition target)
    {
        if (_busy || _resolved || !_canCommit()) return;
        _busy = true;
        StatusText = "正在保存…";
        NotifyState();
        try
        {
            var saved = await _commit(Proposal, target);
            var disposition = saved.GetDisposition();
            var status = IsUpdate ? ChatHistoryAcademicProposalStatus.Updated
                : disposition == AcademicItemDisposition.Held ? ChatHistoryAcademicProposalStatus.SavedHeld
                : ChatHistoryAcademicProposalStatus.SavedPending;
            _resolved = true;
            SavedState = new(Proposal, status, saved.Id, saved.Value.DisplayTitle ?? saved.Value.Title);
            StatusText = ResolutionLabel(status, Proposal, disposition);
            ResolutionChanged?.Invoke();
            _onCommitted?.Invoke(saved);
        }
        catch (Exception error)
        {
            StatusText = "保存失败：" + error.Message;
        }
        finally
        {
            _busy = false;
            NotifyState();
        }
    }

    private static string ResolutionLabel(ChatHistoryAcademicProposalStatus status, AcademicChatImportProposal proposal,
        AcademicItemDisposition? disposition) => status switch
    {
        ChatHistoryAcademicProposalStatus.Dismissed => "已放弃",
        ChatHistoryAcademicProposalStatus.SavedPending => "✓ 已存入待确认",
        ChatHistoryAcademicProposalStatus.SavedHeld => proposal.PlaceOnCalendar ? "✓ 已挂起并挂载到周历" : "✓ 已直接挂起",
        ChatHistoryAcademicProposalStatus.Updated => proposal.PlaceOnCalendar ? "✓ 已更新并挂载到周历"
            : disposition == AcademicItemDisposition.Held ? "✓ 已更新并挂起" : "✓ 已更新原事项",
        _ => string.Empty
    };

    private void NotifyState()
    {
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(IsResolved));
        SaveToPendingCommand.NotifyCanExecuteChanged();
        SaveToHeldCommand.NotifyCanExecuteChanged();
        ApplyUpdateCommand.NotifyCanExecuteChanged();
        DismissCommand.NotifyCanExecuteChanged();
    }
}

public sealed partial class MainWindowViewModel
{
    private static readonly (string Key, string Label)[] MentionCategoryOrder =
    [
        ("Held", "挂起"),
        ("Pending", "待确认"),
        ("Read", "已读"),
        ("Unrelated", "与我无关"),
        ("All", "全部")
    ];

    private readonly ObservableCollection<AcademicMentionChip> _mentionedAcademicItems = [];
    private readonly ObservableCollection<AcademicMentionOption> _academicMentionSuggestions = [];
    private readonly ObservableCollection<AcademicMentionCategoryTab> _academicMentionCategories = [];
    private AcademicMentionOption[] _allFilteredAcademicMentions = [];
    private string _selectedAcademicMentionCategory = "Held";
    private bool _academicMentionCategoryUserChosen;
    private bool _isAcademicMentionPopupOpen;
    private int _selectedAcademicMentionIndex;
    private Dispatcher? _academicMentionDispatcher;
    private AcademicWorkflowController? _academicMentionSource;
    private int _academicMentionRefreshQueued;
    private string? _academicMentionQuery;

    public event Action<string>? FocusAcademicItemRequested;

    public ReadOnlyObservableCollection<AcademicMentionChip> MentionedAcademicItems { get; private set; } = null!;
    public ReadOnlyObservableCollection<AcademicMentionOption> AcademicMentionSuggestions { get; private set; } = null!;
    public ReadOnlyObservableCollection<AcademicMentionCategoryTab> AcademicMentionCategories { get; private set; } = null!;
    public bool HasMentionedAcademicItems => _mentionedAcademicItems.Count > 0;
    public bool HasAcademicMentionSuggestions => _academicMentionSuggestions.Count > 0;
    public bool IsAcademicMentionEmpty => _academicMentionSuggestions.Count == 0;
    public string SelectedAcademicMentionCategory
    {
        get => _selectedAcademicMentionCategory;
        private set => SetProperty(ref _selectedAcademicMentionCategory, value);
    }
    public bool IsAcademicMentionPopupOpen
    {
        get => _isAcademicMentionPopupOpen;
        private set
        {
            if (_isAcademicMentionPopupOpen == value) return;
            if (_academicMentionSource is not null) _academicMentionSource.Changed -= OnAcademicMentionSourceChanged;
            _academicMentionSource = value ? _academicFeedback : null;
            if (_academicMentionSource is not null) _academicMentionSource.Changed += OnAcademicMentionSourceChanged;
            SetProperty(ref _isAcademicMentionPopupOpen, value);
        }
    }
    public int SelectedAcademicMentionIndex
    {
        get => _selectedAcademicMentionIndex;
        set
        {
            if (!SetProperty(ref _selectedAcademicMentionIndex, value)) return;
            UpdateMentionHighlights();
        }
    }
    public AsyncRelayCommand ImportToAcademicCommand { get; private set; } = null!;

    public bool CanImportToAcademic => IsAiAvailable && !_disposed && !_historyDraining && !_aiBusy &&
        !IsAttachmentBusy && !IsFileLibraryBusy && !IsStorageManagementBusy && !IsSharedStorageBusy &&
        HasAvailableAiModel && _academicFeedback is not null &&
        (!string.IsNullOrWhiteSpace(AiQuestion) || HasAttachments);

    private void UpdateMentionHighlights()
    {
        for (var i = 0; i < _academicMentionSuggestions.Count; i++)
            _academicMentionSuggestions[i].IsHighlighted = i == _selectedAcademicMentionIndex;
    }

    private void InitializeAcademicChat()
    {
        _academicMentionDispatcher = Dispatcher.FromThread(Thread.CurrentThread);
        MentionedAcademicItems = new(_mentionedAcademicItems);
        AcademicMentionSuggestions = new(_academicMentionSuggestions);
        AcademicMentionCategories = new(_academicMentionCategories);
        foreach (var (key, label) in MentionCategoryOrder)
            _academicMentionCategories.Add(new AcademicMentionCategoryTab(key, label, 0, key == _selectedAcademicMentionCategory));
        ImportToAcademicCommand = new AsyncRelayCommand(ImportToAcademicAsync, () => CanImportToAcademic);
    }

    private void NotifyAcademicChatCommands()
    {
        OnPropertyChanged(nameof(CanImportToAcademic));
        ImportToAcademicCommand?.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasMentionedAcademicItems));
        OnPropertyChanged(nameof(HasAttachmentStrip));
        OnPropertyChanged(nameof(AiQuestionHint));
    }

    private void OnAcademicMentionSourceChanged()
    {
        if (_academicMentionDispatcher is not { HasShutdownStarted: false } dispatcher ||
            Interlocked.Exchange(ref _academicMentionRefreshQueued, 1) != 0) return;
        _ = dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref _academicMentionRefreshQueued, 0);
            if (_isAcademicMentionPopupOpen) UpdateAcademicMentionFilter(_academicMentionQuery, liveRefresh: true);
        }, DispatcherPriority.Background);
    }

    public void UpdateAcademicMentionFilter(string? query) => UpdateAcademicMentionFilter(query, liveRefresh: false);

    private void UpdateAcademicMentionFilter(string? query, bool liveRefresh)
    {
        if (_disposed || _academicFeedback is not { } workflow)
        {
            CloseAcademicMentionPopup();
            return;
        }
        var wasOpen = _isAcademicMentionPopupOpen;
        if (!wasOpen)
        {
            _selectedAcademicMentionCategory = "Held";
            _academicMentionCategoryUserChosen = false;
        }
        _academicMentionQuery = query;
        var items = workflow.ReadMentionableItemsWithFolders();
        var pinned = _mentionedAcademicItems.Select(chip => chip.Id).ToHashSet(StringComparer.Ordinal);
        var needle = (query ?? string.Empty).Trim();
        var refreshed = items
            .Where(entry => !pinned.Contains(entry.Item.Id))
            .Select(entry => ToMentionOption(entry.Item, entry.Folder))
            .Where(option => needle.Length == 0 ||
                option.SearchText.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (liveRefresh && _allFilteredAcademicMentions.Select(MentionDisplayKey)
                .SequenceEqual(refreshed.Select(MentionDisplayKey))) return;
        _allFilteredAcademicMentions = refreshed;
        if (!liveRefresh && _allFilteredAcademicMentions.Length == 0)
        {
            _academicMentionSuggestions.Clear();
            OnPropertyChanged(nameof(HasAcademicMentionSuggestions));
            OnPropertyChanged(nameof(IsAcademicMentionEmpty));
            _selectedAcademicMentionIndex = -1;
            OnPropertyChanged(nameof(SelectedAcademicMentionIndex));
            IsAcademicMentionPopupOpen = false;
            return;
        }

        // Default to 挂起 first; if the user hasn't manually picked a tab and the active tab has 0 matches,
        // fall back cleanly to the first non-empty category (or 全部 when searching).
        if (!_academicMentionCategoryUserChosen)
        {
            if (needle.Length > 0 && CountMentionsInCategory(_selectedAcademicMentionCategory) == 0)
                _selectedAcademicMentionCategory = "All";
            else if (CountMentionsInCategory(_selectedAcademicMentionCategory) == 0)
            {
                var firstNonEmpty = MentionCategoryOrder.FirstOrDefault(cat => CountMentionsInCategory(cat.Key) > 0);
                if (!string.IsNullOrEmpty(firstNonEmpty.Key))
                    _selectedAcademicMentionCategory = firstNonEmpty.Key;
            }
        }

        ApplyMentionCategoryView(preserveSelection: liveRefresh);
        IsAcademicMentionPopupOpen = true;
    }

    public void SelectAcademicMentionCategory(string categoryKey)
    {
        if (string.IsNullOrWhiteSpace(categoryKey) || !MentionCategoryOrder.Any(cat => cat.Key == categoryKey)) return;
        _academicMentionCategoryUserChosen = true;
        SelectedAcademicMentionCategory = categoryKey;
        ApplyMentionCategoryView();
    }

    private int CountMentionsInCategory(string categoryKey) =>
        categoryKey == "All"
            ? _allFilteredAcademicMentions.Length
            : _allFilteredAcademicMentions.Count(option => option.CategoryKey == categoryKey);

    private static (string Id, string Search, string Metadata, string Folder, DateTimeOffset Time) MentionDisplayKey(
        AcademicMentionOption option) => (option.Id, option.SearchText, option.MetaLine, option.FolderLabel, option.SortUtc);

    private void ApplyMentionCategoryView(bool preserveSelection = false)
    {
        var previousId = preserveSelection && _selectedAcademicMentionIndex >= 0 &&
            _selectedAcademicMentionIndex < _academicMentionSuggestions.Count
                ? _academicMentionSuggestions[_selectedAcademicMentionIndex].Id : null;
        foreach (var tab in _academicMentionCategories)
        {
            tab.Count = CountMentionsInCategory(tab.Key);
            tab.IsSelected = tab.Key == _selectedAcademicMentionCategory;
        }
        OnPropertyChanged(nameof(SelectedAcademicMentionCategory));

        var visible = _selectedAcademicMentionCategory == "All"
            ? _allFilteredAcademicMentions
            : _allFilteredAcademicMentions.Where(option => option.CategoryKey == _selectedAcademicMentionCategory).ToArray();

        _academicMentionSuggestions.Clear();
        foreach (var option in visible) _academicMentionSuggestions.Add(option);
        OnPropertyChanged(nameof(HasAcademicMentionSuggestions));
        OnPropertyChanged(nameof(IsAcademicMentionEmpty));
        var previousIndex = previousId is null ? -1 : Array.FindIndex(visible, option => option.Id == previousId);
        _selectedAcademicMentionIndex = previousIndex >= 0 ? previousIndex : visible.Length > 0 ? 0 : -1;
        OnPropertyChanged(nameof(SelectedAcademicMentionIndex));
        UpdateMentionHighlights();
    }

    public void CloseAcademicMentionPopup()
    {
        IsAcademicMentionPopupOpen = false;
        _academicMentionQuery = null;
        SelectedAcademicMentionIndex = -1;
        _academicMentionCategoryUserChosen = false;
    }

    public void AddAcademicMention(AcademicMentionOption option)
    {
        ArgumentNullException.ThrowIfNull(option);
        if (_mentionedAcademicItems.Any(chip => chip.Id == option.Id)) return;
        if (_mentionedAcademicItems.Count >= 8) return;
        var id = option.Id;
        var tip = $"{option.KindLabel} · {option.FolderLabel}" + (option.ScheduleLabel.Length > 0 ? $" · {option.ScheduleLabel}" : "");
        _mentionedAcademicItems.Add(new AcademicMentionChip(id, option.Title, tip,
            new RelayCommand(() => RemoveAcademicMention(id))));
        CloseAcademicMentionPopup();
        NotifyAcademicChatCommands();
        RefreshLocalAiAvailability();
    }

    public void RemoveAcademicMention(string itemId)
    {
        var existing = _mentionedAcademicItems.FirstOrDefault(chip => chip.Id == itemId);
        if (existing is null) return;
        _mentionedAcademicItems.Remove(existing);
        NotifyAcademicChatCommands();
        RefreshLocalAiAvailability();
    }

    public void ClearMentionedAcademicItems()
    {
        if (_mentionedAcademicItems.Count == 0) return;
        _mentionedAcademicItems.Clear();
        NotifyAcademicChatCommands();
    }

    private IReadOnlyList<AcademicItem> ResolveMentionedItemsSnapshot()
    {
        if (_mentionedAcademicItems.Count == 0 || _academicFeedback is not { } workflow) return [];
        var ids = _mentionedAcademicItems.Select(chip => chip.Id).ToHashSet(StringComparer.Ordinal);
        return workflow.ReadMentionableItems().Where(item => ids.Contains(item.Id)).ToArray();
    }

    private IReadOnlyDictionary<string, MentionedSourceDetail> ResolveMentionedSourceDetails(
        IReadOnlyList<AcademicItem> mentionedItems, QueryScope? sourceScope) =>
        _liveSession is LiveDesktopSession liveSession
            ? ReadMentionedSourceDetails(mentionedItems, sourceScope, liveSession.ReadAcademicSourceForBoundAccount)
            : new Dictionary<string, MentionedSourceDetail>(StringComparer.Ordinal);

    internal static IReadOnlyDictionary<string, MentionedSourceDetail> ReadMentionedSourceDetails(
        IReadOnlyList<AcademicItem> mentionedItems, QueryScope? sourceScope, Func<AcademicSource, CanonicalMessage?> read)
    {
        var result = new Dictionary<string, MentionedSourceDetail>(StringComparer.Ordinal);
        if (sourceScope is null) return result;

        foreach (var source in mentionedItems
            .SelectMany(item => item.Sources)
            .Where(source => sourceScope.Contains(source.GroupId, source.SentAtUtc))
            .GroupBy(source => source.MessageId, StringComparer.Ordinal)
            .Where(group => group.Select(source => (source.GroupId, source.SentAtUtc)).Distinct().Take(2).Count() == 1)
            .Select(group => group.First())
            .Take(12))
        {
            CanonicalMessage? original;
            try { original = read(source); }
            catch { continue; }
            if (original is null || original.MessageId != source.MessageId || original.GroupId != source.GroupId ||
                original.ServerTimestampUtc != source.SentAtUtc) continue;

            var text = FormatMentionedMessageText(original, out var resources);
            var sender = string.IsNullOrWhiteSpace(original.SenderDisplayName) ? null : original.SenderDisplayName.Trim();
            var groupName = string.IsNullOrWhiteSpace(source.GroupName)
                ? (string.IsNullOrWhiteSpace(original.GroupDisplayName) ? source.GroupId : original.GroupDisplayName)
                : source.GroupName;
            result[source.MessageId] = new MentionedSourceDetail(
                source.MessageId,
                source.GroupId,
                groupName,
                sender,
                original.ServerTimestampUtc,
                text,
                resources);
        }
        return result;
    }

    private static string FormatMentionedMessageText(CanonicalMessage message, out IReadOnlyList<AiSourceResource> resources)
    {
        var sb = new StringBuilder();
        var list = new List<AiSourceResource>();
        foreach (var element in message.Elements.OrderBy(e => e.Position))
        {
            switch (element.Kind)
            {
                case MessageElementKind.Text:
                    if (!string.IsNullOrEmpty(element.Text)) sb.Append(element.Text);
                    break;
                case MessageElementKind.Mention:
                    if (!string.IsNullOrWhiteSpace(element.Text)) sb.Append(element.Text);
                    break;
                case MessageElementKind.Link:
                    var url = element.Attributes.GetValueOrDefault("url");
                    var label = string.IsNullOrWhiteSpace(element.Text) ? (url ?? "链接") : element.Text.Trim();
                    sb.Append(string.IsNullOrWhiteSpace(url) ? label : $"{label} ({url})");
                    if (!string.IsNullOrWhiteSpace(url))
                        list.Add(new AiSourceResource(label, url, "链接", element.Position));
                    break;
                case MessageElementKind.Image:
                    var imgTitle = string.IsNullOrWhiteSpace(element.Text) ? "图片" : element.Text.Trim();
                    sb.Append($"[{imgTitle}]");
                    list.Add(new AiSourceResource(imgTitle, null, "图片", element.Position));
                    break;
                case MessageElementKind.File:
                    var fileName = element.Attributes.GetValueOrDefault("name")
                        ?? element.Attributes.GetValueOrDefault("file_name")
                        ?? (string.IsNullOrWhiteSpace(element.Text) ? "文件" : element.Text.Trim());
                    sb.Append($"[文件：{fileName}]");
                    list.Add(new AiSourceResource(fileName, null, "文件", element.Position));
                    break;
                default:
                    if (!string.IsNullOrWhiteSpace(element.Text)) sb.Append(element.Text);
                    break;
            }
        }
        resources = list;
        return sb.ToString().Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
    }

    private static List<AiEvidence> BuildMentionedItemEvidence(
        IReadOnlyList<AcademicItem> mentionedItems,
        IReadOnlyDictionary<string, MentionedSourceDetail>? sourceDetails, QueryScope? sourceScope)
    {
        var evidence = new List<AiEvidence>();
        if (mentionedItems.Count == 0) return evidence;
        var summaryText = ClampEvidenceText(AcademicChatImportService.BuildMentionContextBlock(mentionedItems, sourceDetails, sourceScope));
        if (!string.IsNullOrWhiteSpace(summaryText))
            evidence.Add(new AiEvidence("mentioned-items", summaryText, "用户 @ 提及的已有学业事项"));
        if (sourceDetails is { Count: > 0 })
        {
            var beijing = TimeSpan.FromHours(8);
            foreach (var detail in sourceDetails.Values)
            {
                var fullText = ClampEvidenceText(detail.FullText);
                if (string.IsNullOrWhiteSpace(fullText)) continue;
                var sender = string.IsNullOrWhiteSpace(detail.SenderName) ? "群成员" : detail.SenderName;
                var sentLocal = detail.SentAtUtc.ToOffset(beijing);
                var label = $"{detail.GroupName} · {sender} · {sentLocal:yyyy-MM-dd HH:mm}";
                evidence.Add(new AiEvidence(
                    detail.MessageId,
                    fullText,
                    label,
                    new AiSourceMetadata(detail.GroupName, sender, detail.SentAtUtc, detail.Resources)
                    {
                        GroupId = detail.GroupId
                    }));
            }
        }
        return evidence;
    }

    private static string ClampEvidenceText(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var clean = text.Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
        var maxChars = LocalAiClient.MaximumEvidenceCharacters - 64;
        if (clean.Length <= maxChars) return clean;
        var cut = char.IsHighSurrogate(clean[maxChars - 1]) ? maxChars - 1 : maxChars;
        return clean[..cut] + "…（内容已截断）";
    }

    private static AcademicMentionOption ToMentionOption(AcademicItem item, AcademicItemDisposition disposition)
    {
        var v = item.Value;
        var title = AcademicItemTitle.Display(item);
        var kind = v.Kind switch { AcademicItemKind.Task => "待办", AcademicItemKind.Notice => "通知", _ => "日程" };
        var categoryKey = disposition switch
        {
            AcademicItemDisposition.Held => "Held",
            AcademicItemDisposition.Read => "Read",
            AcademicItemDisposition.Unrelated => "Unrelated",
            _ => "Pending"
        };
        var folder = disposition switch
        {
            AcademicItemDisposition.Held => item.GetCalendarItem() is not null ? "挂起 · 周历" : "挂起",
            AcademicItemDisposition.Read => "已读",
            AcademicItemDisposition.Unrelated => "与我无关",
            _ => "待确认"
        };
        var schedule = v.Date is { } d
            ? AcademicDrawer.FormatCompactCardDay(d) + (v.Time is { } t ? " " + AcademicClockTime.Format(t) : "")
            : v.ScheduleWording ?? (v.Kind == AcademicItemKind.Notice ? "知晓通知" : "未定日期");
        var sourceGroup = item.Sources.OrderBy(source => source.IsCommunity).FirstOrDefault()?.GroupName;
        var meta = string.Join(" · ", new[] { v.Course, v.Location, sourceGroup }
            .Where(part => !string.IsNullOrWhiteSpace(part)).Distinct(StringComparer.Ordinal));
        var search = $"{title} {v.Course} {v.Location} {sourceGroup} {v.Details} {schedule} {kind} {folder}";
        var sortUtc = AcademicWorkflowController.MentionRecencyUtc(item);
        return new AcademicMentionOption(item.Id, title, kind, schedule, folder, search, categoryKey, meta, sortUtc);
    }

    private IReadOnlyList<AcademicChatContextTurn> CaptureRecentAcademicChatContext()
    {
        var turns = new List<AcademicChatContextTurn>();
        foreach (var turn in GetCurrentEligibleHistoryTurns().TakeLast(6))
        {
            if (!string.IsNullOrWhiteSpace(turn.Question))
                turns.Add(new AcademicChatContextTurn("user", turn.Question, turn.StartedAtUtc));
            if (!string.IsNullOrWhiteSpace(turn.Answer))
                turns.Add(new AcademicChatContextTurn("assistant", turn.Answer, turn.CompletedAtUtc));
        }
        return turns;
    }

    private AcademicChatReferenceChip CreateAcademicReferenceChip(string itemId, string title) =>
        new(itemId, title, new RelayCommand(() => FocusAcademicItemRequested?.Invoke(itemId)));

    private void RestoreMentionedAcademicChips(IReadOnlyList<AcademicMentionChip> previousChips)
    {
        if (previousChips.Count == 0 || _mentionedAcademicItems.Count > 0) return;
        foreach (var chip in previousChips) _mentionedAcademicItems.Add(chip);
        NotifyAcademicChatCommands();
        RefreshLocalAiAvailability();
    }

    private async Task ImportToAcademicAsync()
    {
        if (!CanImportToAcademic || _localAiClient is null || _academicFeedback is null) return;
        var rawInput = AiQuestion.Trim();
        var model = SelectedAiModel ?? string.Empty;
        var attached = AttachedDocuments.ToArray();
        var capturedAttachments = attached.Select(item => item.Info).ToArray();
        var questionImages = attached.Where(item => AttachmentWorkspace.IsImageFormat(item.Info.Format)).ToArray();
        var capturedMentionChips = _mentionedAcademicItems.ToArray();
        var mentionedItems = ResolveMentionedItemsSnapshot();
        var recentTurns = CaptureRecentAcademicChatContext();
        var sourceScope = _chatScopeManager?.GetCurrent()?.Scope;
        var displayQuestion = rawInput.Length > 0
            ? $"[整理为学业事项] {rawInput}"
            : "整理为学业事项";
        if (mentionedItems.Count > 0 && rawInput.Length == 0 && questionImages.Length == 0)
            displayQuestion += "（关联：" + string.Join("、", mentionedItems.Select(i => "@" + (i.Value.DisplayTitle ?? i.Value.Title))) + "）";

        var isDirectCodexModel = !IsQwenProvider && model.Length > 0 && _directCodexClient is not null;
        var client = isDirectCodexModel ? _directCodexClient! : _localAiClient;
        var ensureRuntime = isDirectCodexModel ? null : _ensureAiRuntime;
        var reasoningEffort = CaptureAiReasoningEffort();
        var effort = AiEffortLabel;
        var capturedWorkspace = _attachmentWorkspace;

        AiQuestion = string.Empty;
        _failedAiDraft = string.Empty;
        OnPropertyChanged(nameof(HasRecoverableAiDraft));
        ClearMentionedAcademicItems();
        var detachedAttachments = DetachAttachmentsForSend();
        var attachmentsFinalized = false;

        var token = StartAiOperation(question: true);
        AiPendingQuestion = displayQuestion;
        PendingQuestionImages = questionImages;
        AiAnswer = string.Empty;
        AiCitations = string.Empty;
        AiEvidenceNotice = string.Empty;
        SetAiStage("正在解析为学业事项预览");
        AiLoadingDetail = "只生成待确认预览卡片，点击确认前不会改动日程。";

        try
        {
            if (!await BeginPendingChatTurnAsync(displayQuestion, includeInModelContext: false))
            {
                PreserveAiDraft(rawInput);
                RestoreMentionedAcademicChips(capturedMentionChips);
                RestoreDetachedAttachments(detachedAttachments);
                attachmentsFinalized = true;
                return;
            }
            token.ThrowIfCancellationRequested();
            await RunAcademicImportCoreAsync(rawInput, displayQuestion, capturedAttachments, mentionedItems,
                recentTurns, client, ensureRuntime, model, reasoningEffort, effort, capturedWorkspace, token,
                questionImages: questionImages, sourceScope: sourceScope);
            FinalizeDetachedAttachments(detachedAttachments);
            attachmentsFinalized = true;
        }
        catch (OperationCanceledException)
        {
            PreserveAiDraft(rawInput);
            RestoreMentionedAcademicChips(capturedMentionChips);
            RestoreDetachedAttachments(detachedAttachments);
            attachmentsFinalized = true;
            AiRuntimeStatus = "已取消整理，可恢复输入内容。";
            RecordAiFailure(displayQuestion, AiRuntimeStatus, cancelled: true);
        }
        catch (Exception error)
        {
            PreserveAiDraft(rawInput);
            RestoreMentionedAcademicChips(capturedMentionChips);
            RestoreDetachedAttachments(detachedAttachments);
            attachmentsFinalized = true;
            if (error is IAiQuestionBudgetFailure failure) ReportAiBudgetFailure(failure);
            AiRuntimeStatus = error is LocalAiException or CliProxyRuntimeException or AiQuestionBudgetException
                ? error.Message
                : "未能完成事项解析，可恢复输入后重试。";
            AiEvidenceNotice = AiRuntimeStatus;
            RecordAiFailure(displayQuestion, AiRuntimeStatus, cancelled: false);
            SetWorkspaceNotice(AiRuntimeStatus);
        }
        finally
        {
            if (!attachmentsFinalized) FinalizeDetachedAttachments(detachedAttachments);
            await MarkPendingChatTurnInterruptedAsync();
            await ChatHistorySaveTask;
            FinishAiOperation();
            PendingQuestionImages = [];
        }
    }

    private async Task RunAcademicImportCoreAsync(
        string rawInput,
        string displayQuestion,
        IReadOnlyList<AttachmentDocumentInfo> capturedAttachments,
        IReadOnlyList<AcademicItem> mentionedItems,
        IReadOnlyList<AcademicChatContextTurn> recentTurns,
        ILocalAiClient client,
        Func<CancellationToken, Task>? ensureRuntime,
        string model,
        string? reasoningEffort,
        string effort,
        IAttachmentWorkspace? capturedWorkspace,
        CancellationToken token,
        IReadOnlyList<AiEvidence>? archiveEvidence = null,
        IReadOnlyList<AttachedDocumentViewModel>? questionImages = null, QueryScope? sourceScope = null,
        AiQuestionBudgetLedger? budget = null)
    {
        var priorCardUsage = archiveEvidence is { Count: > 0 } ? budget?.Snapshot : null;
        budget ??= IsAiBudgetConfigured ? new(CaptureAiBudgetSettings(), request => LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request)) : null;
        var workflow = _academicFeedback ?? throw new InvalidOperationException("Academic workflow is not configured.");
        AiLoadingHeadline = "正在整理学业事项";
        SetAiStage("正在解析为学业事项预览");
        AiLoadingDetail = "只生成待确认预览卡片，点击确认前不会改动日程。";
        if (ensureRuntime is not null) await ensureRuntime(token);
        var resolvedImport = ResolveChatRoleTarget(_chatAcademicImportModelSetting, client, model, reasoningEffort, isRouting: false);
        var importClient = resolvedImport.Client;
        var importModel = resolvedImport.ModelId;
        var importReasoningEffort = resolvedImport.ReasoningEffort;
        var importEffortLabel = resolvedImport.EffortLabel;

        IReadOnlyList<HarnessImageAsset> imageAssets = [];
        try
        {
            if (capturedAttachments.Count > 0)
            {
                SetAiStage("正在读取附加材料", ChatLocalPreparation.PreparingAttachments);
                EnterAiLoadingStep("academic_docs", AiLoadingStepKind.Media,
                    "正在读取附加材料…", "已读取附加材料");
            }
            var inputs = await PrepareSelectedAttachmentInputsAsync(capturedAttachments, capturedWorkspace,
                importClient, importModel, streamPdfPages: false, token);
            imageAssets = inputs.Images;
            var attachmentEvidence = inputs.Evidence;
            if (inputs.StreamedFiles.Count > 0)
                throw new LocalAiException("attachment_requires_full_read", "所选大文件须通过全量总结逐批读取。");
            if (capturedAttachments.Count > 0) CompleteAiLoadingStep("academic_docs");
            // Group-chat messages an answer was built on, each with its own citation (group, time, sender).
            if (archiveEvidence is { Count: > 0 }) attachmentEvidence = [.. archiveEvidence, .. attachmentEvidence];

            // When PublicWebEnabled is active and the pasted text contains public URLs (e.g., activity notices/posts),
            // fetch their public page text & poster OCR so extraction captures exact dates, times, and locations.
            if (PublicWebEnabled && AcademicNoticeMaterialReader.ContainsPublicUrl(rawInput))
            {
                SetAiStage("正在解析输入中的公开网页链接");
                EnterAiLoadingStep("academic_web", AiLoadingStepKind.Web,
                    "正在读取输入中的公开网页链接…", "已读取公开网页链接内容");
                try
                {
                    var syntheticNotice = new AcademicNotice(
                        new AcademicSource("chat-import-link", "chat-import", "对话输入", DateTimeOffset.UtcNow),
                        rawInput) { ReadsWebLinks = true };
                    var webResults = await AcademicNoticeMaterialReader.Create(CaptureAttachmentReadingOptions)
                        .ReadBatchAsync([syntheticNotice], token);
                    if (webResults.TryGetValue("chat-import-link", out var fetchedMaterials) && fetchedMaterials.Count > 0)
                    {
                        var webEvidence = new List<AiEvidence>();
                        var idx = 0;
                        foreach (var mat in fetchedMaterials)
                        {
                            if (mat.LinkedMaterialUnread || string.IsNullOrWhiteSpace(mat.Text)) continue;
                            idx++;
                            var title = mat.LinkedMaterial?.Title ?? "公开网页";
                            webEvidence.Add(new AiEvidence($"chat-web-{idx}", mat.Text, $"公开网页链接内容 · {title}"));
                        }
                        if (webEvidence.Count > 0)
                            attachmentEvidence = [.. attachmentEvidence, .. webEvidence];
                        CompleteAiLoadingStep("academic_web", webEvidence.Count > 0
                            ? $"已读取 {webEvidence.Count} 份公开网页链接内容"
                            : "已尝试读取公开网页（暂无可提取正文）");
                    }
                    else
                    {
                        CompleteAiLoadingStep("academic_web", "已检查链接（暂无公开网页正文）");
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch
                {
                    CompleteAiLoadingStep("academic_web", "公开网页链接读取未成功，继续按原文整理");
                }
            }

            var workspaceMemory = await Task.Run(ReadWorkspaceMemoryForQuestion, token);
            SetAiStage("正在整理学业事项预览卡片");
            EnterAiLoadingStep("academic_parse", AiLoadingStepKind.Arrange,
                "正在提取并生成待确认预览卡片…", "已生成学业事项预览卡片",
                "点击确认前不会改动日程");
            var mentionedSourceDetails = await Task.Run(() => ResolveMentionedSourceDetails(mentionedItems, sourceScope), token);
            var parsed = await AcademicChatImportService.ParseAsync(
                importClient, importModel, importReasoningEffort, rawInput, attachmentEvidence, imageAssets,
                mentionedItems, workspaceMemory, token, recentTurns, mentionedSourceDetails, sourceScope,
                (request, sendToken) => CompleteExplicitInputsAsync(importClient, request, imageAssets, budget, sendToken));

            token.ThrowIfCancellationRequested();
            if (priorCardUsage is not null && budget is not null)
            {
                // The archive answer already owns the earlier stages in its saved turn.
                var currentUsage = budget.Snapshot;
                _answerTokenUsage = parsed.TokenUsage;
                _answerModelRequests = currentUsage.StartedRequests - priorCardUsage.StartedRequests;
                _answerUsageRequests = currentUsage.UsageReportedRequests - priorCardUsage.UsageReportedRequests;
            }
            else if (budget is null) RecordAdditionalModelUsage(parsed.TokenUsage);
            else CaptureRoutingUsage(budget);

            var referencedChips = new ObservableCollection<AcademicChatReferenceChip>(
                mentionedItems.Select(item => CreateAcademicReferenceChip(item.Id, item.Value.DisplayTitle ?? item.Value.Title)));
            var account = _chatHistoryStore?.AccountId;
            var proposalViewModels = new ObservableCollection<AcademicChatProposalViewModel>(
                parsed.Proposals.Select(p => new AcademicChatProposalViewModel(
                    p,
                    (proposal, targetDisposition) => workflow.ApplyChatImportProposalAsync(
                        proposal, targetDisposition, importModel, parsed.RawModelOutput, parsed.ContextSummary, account),
                    saved =>
                    {
                        var title = saved.Value.DisplayTitle ?? saved.Value.Title;
                        if (!referencedChips.Any(chip => chip.ItemId == saved.Id))
                            referencedChips.Add(CreateAcademicReferenceChip(saved.Id, title));
                    })));

            AiAnswer = parsed.Reply;
            AiEvidenceNotice = proposalViewModels.Count > 0
                ? $"对话随手录入 · 已生成 {proposalViewModels.Count} 张预览卡片（请核对后点击确认入账）"
                : "对话随手录入 · 未识别出需入账的学业事项";
            AppendSelectedAttachmentNotices(inputs);
            AiRuntimeStatus = "预览卡片已生成，确认后才会写入学业日程。";
            AddChatTurn(displayQuestion, $"{importModel} · {importEffortLabel} · 事项录入", null, token,
                mediaScope: new ChatHistoryMediaScope(capturedAttachments.Select(item => item.Id).ToArray(), false, false),
                includeInModelContext: false, academicProposals: proposalViewModels,
                referencedAcademicItems: referencedChips, isAcademicChatContext: true, questionImages: questionImages,
                academicImport: proposalViewModels.Count == 0 ? null : new(
                    importModel, parsed.RawModelOutput, parsed.ContextSummary,
                    proposalViewModels.Select(card => card.SavedState).ToArray(),
                    referencedChips.Select(chip => new ChatHistoryAcademicReference(chip.ItemId, chip.Title)).ToArray()));
        }
        finally
        {
            foreach (var image in imageAssets) image.Dispose();
        }
    }

    private const int MaximumArchiveImportSources = 40;
    private const int MaximumArchiveImportCharacters = 24_000;

    /// <summary>
    /// After "把群里说的……记下来" was answered from the group chats, turns the messages the answer was built on into
    /// preview cards, as the advanced option asks. The answer stays even when this step fails.
    /// </summary>
    private async Task RecordFromArchiveAnswerAsync(string question, IReadOnlyList<AiEvidence>? sources,
        IReadOnlyList<AcademicItem> mentionedItems, IReadOnlyList<AcademicChatContextTurn> recentTurns, ILocalAiClient client,
        Func<CancellationToken, Task>? ensureRuntime, string model, string? reasoningEffort, string effort,
        IAttachmentWorkspace? workspace, CancellationToken token, QueryScope? sourceScope, AiQuestionBudgetLedger? budget)
    {
        var evidence = new List<AiEvidence>();
        var characters = 0;
        foreach (var source in sources ?? Array.Empty<AiEvidence>())
        {
            if (source.MessageId.StartsWith("attachment_", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(source.Text)) continue;
            if (evidence.Count == MaximumArchiveImportSources || characters + source.Text.Length > MaximumArchiveImportCharacters) break;
            evidence.Add(source);
            characters += source.Text.Length;
        }
        if (evidence.Count == 0)
        {
            AiRuntimeStatus += "\n回答没有引用群聊原文，未生成预览卡片。";
            return;
        }
        var displayQuestion = $"[整理为学业事项] {question}";
        try
        {
            if (!await BeginPendingChatTurnAsync(displayQuestion, includeInModelContext: false)) return;
            // The cards count their own model usage; the answer above already recorded its own.
            _answerTokenUsage = null;
            _answerModelRequests = 0;
            _answerUsageRequests = 0;
            await RunAcademicImportCoreAsync(question, displayQuestion, [], mentionedItems, recentTurns, client, ensureRuntime,
                model, reasoningEffort, effort, workspace, token, evidence, sourceScope: sourceScope, budget: budget);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            AiRuntimeStatus = (error is LocalAiException or CliProxyRuntimeException or AiQuestionBudgetException ? error.Message : "未能根据找到的原文生成预览卡片。") +
                " 上面的回答已保留。";
            SetWorkspaceNotice(AiRuntimeStatus);
        }
    }

    private void RecordAdditionalModelUsage(AiTokenUsage? usage)
    {
        _answerModelRequests++;
        if (usage is null) return;
        _answerUsageRequests++;
        if (_answerTokenUsage is null)
        {
            _answerTokenUsage = usage;
            return;
        }
        var prior = _answerTokenUsage;
        var cachedCount = prior.CachedInputReportedRequests + usage.CachedInputReportedRequests;
        _answerTokenUsage = new AiTokenUsage(
            checked(prior.InputTokens + usage.InputTokens),
            checked(prior.OutputTokens + usage.OutputTokens),
            checked(prior.TotalTokens + usage.TotalTokens))
        {
            CachedInputTokens = cachedCount == 0
                ? null
                : checked((prior.CachedInputTokens ?? 0) + (usage.CachedInputTokens ?? 0)),
            CachedInputReportedRequests = cachedCount
        };
    }

    private async Task AskWithExplicitInputsOnlyAsync(string question, IReadOnlyList<AcademicItem> mentionedItems,
        IReadOnlyList<AttachmentDocumentInfo> capturedAttachments, CancellationToken token,
        IReadOnlyList<AttachedDocumentViewModel>? questionImages = null, AiQuestionBudgetLedger? budget = null)
    {
        var model = SelectedAiModel ?? string.Empty;
        var isDirectCodexModel = !IsQwenProvider && model.Length > 0 && _directCodexClient is not null;
        var client = isDirectCodexModel ? _directCodexClient! : _localAiClient!;
        var ensureRuntime = isDirectCodexModel ? null : _ensureAiRuntime;
        var reasoningEffort = CaptureAiReasoningEffort();
        var effort = AiEffortLabel;
        var version = _aiOperationVersion;

        if (ensureRuntime is not null) await ensureRuntime(token);
        IReadOnlyList<HarnessImageAsset> imageAssets = [];
        var answerStage = mentionedItems.Count > 0 ? "正在结合 @ 提及的事项回答" : "正在结合附加材料回答";
        try
        {
            if (capturedAttachments.Count > 0) SetAiStage("正在读取附加材料", ChatLocalPreparation.PreparingAttachments);
            var inputs = await PrepareSelectedAttachmentInputsAsync(capturedAttachments, _attachmentWorkspace,
                client, model, streamPdfPages: false, token);
            imageAssets = inputs.Images;
            if (inputs.StreamedFiles.Count > 0)
                throw new LocalAiException("attachment_requires_full_read", "所选大文件须通过全量总结逐批读取。");

            var evidence = BuildMentionedItemEvidence(mentionedItems, sourceDetails: null, sourceScope: null);
            var seenIds = new HashSet<string>(evidence.Select(e => e.MessageId), StringComparer.Ordinal);
            foreach (var item in inputs.Evidence)
            {
                if (seenIds.Add(item.MessageId)) evidence.Add(item);
            }

            budget ??= IsAiBudgetConfigured ? new(CaptureAiBudgetSettings(), request => LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request)) : null;
            var workspaceMemory = await Task.Run(ReadWorkspaceMemoryForQuestion, token);
            var academicConversation = GetCurrentChatConversationContext();
            var request = new AiRequest(model, question, evidence)
            {
                ConversationTurns = academicConversation,
                ReasoningEffort = reasoningEffort,
                WorkspaceMemory = workspaceMemory,
                MaximumOutputTokens = AiQuestionBudgetSettings.DefaultMaximumOutputTokens
            };
            AiLoadingHeadline = mentionedItems.Count > 0 ? "正在结合提及事项回答" : "正在结合附加材料回答";
            SetAiStage(answerStage);
            EnterAiLoadingStep("mentioned_answer", AiLoadingStepKind.Memory,
                mentionedItems.Count > 0
                    ? $"正在结合 @ 提及的 {mentionedItems.Count} 条学业事项组织回答…"
                    : "正在结合所附图片或文件组织回答…",
                mentionedItems.Count > 0
                    ? $"已结合 @ 提及的 {mentionedItems.Count} 条事项完成回答"
                    : "已结合所附材料完成回答");
            var progress = new Progress<AiStreamingProgress>(update =>
            {
                if (_disposed || !_aiBusy || version != _aiOperationVersion || token.IsCancellationRequested) return;
                if (update.HasContent)
                {
                    AiStreamingText = update.Text;
                    UpdateAiLoadingStep(detail: update.ReceivedCharacters > 0 ? $"已接收 {update.ReceivedCharacters:N0} 字符" : null);
                }
                else if (update.Stage is { Length: > 0 } stage)
                {
                    SetAiStage(stage);
                    UpdateAiLoadingStep(activeTitle: stage + "…");
                }
            });
            var mediaScope = new ChatHistoryMediaScope(capturedAttachments.Select(item => item.Id).ToArray(), false, false);
            var attachedTextUnits = inputs.Evidence.Count(IsAttachedDocumentText);
            ChatHistoryMediaReceipt? receipt = null;
            var response = await CompleteExplicitInputsAsync(client, request, imageAssets, budget, token, progress,
                (session, delivered) => receipt = CaptureMediaReceipt(session, imageAssets, mediaScope, attachedTextUnits,
                    delivered, explicitPdfPageIds: inputs.PdfPageImageIds));
            if (response.Status != AiCompletionStatus.Completed || string.IsNullOrWhiteSpace(response.Answer))
                throw new LocalAiException("incomplete", "回答未完整返回，可恢复问题后重试。");
            if (budget is null) RecordAdditionalModelUsage(response.Usage);
            else CaptureRoutingUsage(budget);
            AiAnswer = response.Answer;
            AiEvidenceNotice = mentionedItems.Count > 0
                ? $"基于 @ 提及的 {mentionedItems.Count} 条学业事项回答（未读取额外 QQ 归档）。"
                : "基于用户附加的图片或文件回答（未读取额外 QQ 归档）。";
            AppendSelectedAttachmentNotices(inputs);
            AiRuntimeStatus = "回答已完成。";
            var referencedChips = mentionedItems.Count == 0
                ? null
                : new ObservableCollection<AcademicChatReferenceChip>(
                    mentionedItems.Select(item => CreateAcademicReferenceChip(item.Id, item.Value.DisplayTitle ?? item.Value.Title)));
            var modeTag = mentionedItems.Count > 0 ? "@事项问答" : "附件问答";
            AddChatTurn(question, $"{model} · {effort} · {modeTag}", null, token,
                sources: evidence, mediaScope: mediaScope, mediaReceipt: receipt,
                includeInModelContext: false, referencedAcademicItems: referencedChips, isAcademicChatContext: true,
                questionImages: questionImages);
        }
        finally
        {
            foreach (var image in imageAssets) image.Dispose();
        }
    }

    private async Task<AiCompletion> CompleteExplicitInputsAsync(ILocalAiClient client, AiRequest request,
        IReadOnlyList<HarnessImageAsset> images, AiQuestionBudgetLedger? budget, CancellationToken token,
        IProgress<AiStreamingProgress>? progress = null,
        Action<IHarnessQuestionSession?, IReadOnlySet<string>?>? recordDelivery = null)
    {
        // Custom API role clients use the same account's image-enabled question transport.
        if (images.Count > 0 && client is QwenAiClient && _qwenClient is IHarnessQuestionLifecycle)
        {
            client = _qwenClient;
            await client.GetModelsAsync(token);
        }
        if (client is CodexCliAiClient direct && images.Count > 0) client = direct.WithImages(images);
        foreach (var image in images) image.VerifySource?.Invoke(token);
        request = request with { MaximumOutputTokens = budget?.Settings.MaximumOutputTokens ?? request.MaximumOutputTokens };
        if (client is not IHarnessQuestionLifecycle lifecycle)
        {
            budget?.SizeWith(client);
            if (images.Count > 0 && client is not CodexCliAiClient)
                throw new LocalAiException("image_reader_unavailable", "当前服务不能发送所选图片。");
            var answer = await CompleteChatRouteRequestAsync(client, request, budget, null, token, progress);
            recordDelivery?.Invoke(null, (client as CodexCliAiClient)?.ReadVisualSourceIds);
            return answer;
        }

        var current = _chatScopeManager?.GetCurrent();
        var options = new HarnessQuestionOptions(current?.Generation ?? Guid.NewGuid(), request.ModelId, request.ReasoningEffort,
            budget?.NextHarnessLimit() ?? 0, Assets: images,
            MaximumOutputTokens: request.MaximumOutputTokens ?? AiQuestionBudgetSettings.DefaultMaximumOutputTokens)
        {
            ExplicitInputIds = current is null ? request.Evidence.Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal) : null
        };
        await using var session = await lifecycle.BeginQuestionAsync(options, token);
        budget?.Track(session);
        try
        {
            var answer = await CompleteChatRouteRequestAsync(session, request, null, current?.Generation, token, progress);
            recordDelivery?.Invoke(session, session.ReadVisualSourceIds);
            return answer;
        }
        catch (Exception error) when (error is not OperationCanceledException && CaptureHarnessBudgetFailure(session) is { } failure)
        {
            throw new AiQuestionBudgetException(failure.Code, failure.Message, budget?.Snapshot ?? failure.BudgetStatus, error);
        }
        finally
        {
            budget?.Seal(session);
            CaptureQuestionUsage(budget, session);
        }
    }

    internal static string CreateClipboardImageTempPath()
    {
        var tempDir = Path.Combine(@"D:\QQ-AI-Assistant\Temp");
        Directory.CreateDirectory(tempDir);
        return Path.Combine(tempDir, $"clipboard-{Guid.NewGuid():N}.png");
    }
}
