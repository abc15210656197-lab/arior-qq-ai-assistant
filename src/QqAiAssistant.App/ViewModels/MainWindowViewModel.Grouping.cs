using System.Collections.ObjectModel;
using QqAiAssistant.App.Services;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly ObservableCollection<ConversationCategoryViewModel> _conversationCategories = [];
    private readonly ObservableCollection<ConversationGroupingAssignmentViewModel> _groupingAssignments = [];
    private readonly Dictionary<string, string> _conversationCategoryAssignments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ConversationSidebarRowViewModel> _conversationSidebarRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ConversationSidebarRowViewModel> _categorySidebarRows = new(StringComparer.Ordinal);
    private IReadOnlyList<ConversationSidebarRowViewModel> _sidebarRows = [];
    private ConversationCategoryViewModel? _friendsCategory;
    private ConversationCategoryViewModel? _selectedManagedCategory;
    private string _newCategoryName = string.Empty;
    private string _groupingStatus = string.Empty;
    private bool _groupingInitialized;
    private bool _loadingGrouping;
    private string? _groupingAccountKey;
    private IConversationGroupingPreferences? _groupingPreferences;
    private bool _groupingPersistenceAvailable;

    public ReadOnlyObservableCollection<ConversationCategoryViewModel> ConversationCategories { get; private set; } = null!;
    public ReadOnlyObservableCollection<ConversationGroupingAssignmentViewModel> GroupingAssignments { get; private set; } = null!;
    public IReadOnlyList<ConversationCategoryViewModel> ConversationCategoryChoices => _friendsCategory is null
        ? _conversationCategories.ToArray() : _conversationCategories.Append(_friendsCategory).ToArray();
    public IReadOnlyList<ConversationSidebarRowViewModel> SidebarRows => _sidebarRows;
    public RelayCommand CreateCategoryCommand { get; private set; } = null!;
    public RelayCommand RenameCategoryCommand { get; private set; } = null!;
    public RelayCommand DeleteCategoryCommand { get; private set; } = null!;
    public string GroupingStatus { get => _groupingStatus; private set => SetProperty(ref _groupingStatus, value); }
    public string NewCategoryName
    {
        get => _newCategoryName;
        set
        {
            if (!SetProperty(ref _newCategoryName, value ?? string.Empty)) return;
            RefreshCategoryCommands();
        }
    }
    public ConversationCategoryViewModel? SelectedManagedCategory
    {
        get => _selectedManagedCategory;
        set
        {
            if (!SetProperty(ref _selectedManagedCategory, value)) return;
            NewCategoryName = value?.Name ?? string.Empty;
            RefreshCategoryCommands();
        }
    }

    private void InitializeConversationGrouping()
    {
        ConversationCategories = new(_conversationCategories);
        GroupingAssignments = new(_groupingAssignments);
        CreateCategoryCommand = new(CreateConversationCategory, () => _conversationCategories.Count < 32 && IsValidCategoryName(NewCategoryName));
        RenameCategoryCommand = new(RenameConversationCategory, () => SelectedManagedCategory is not null && IsValidCategoryName(NewCategoryName, SelectedManagedCategory.Id));
        DeleteCategoryCommand = new(DeleteConversationCategory, () => SelectedManagedCategory is { IsBuiltIn: false });
        InitializeGroupingDiscoveryCommands();
        _groupingInitialized = true;
        LoadConversationGrouping(ConversationGroupingDefaults.CreateState());
    }

    public void ConfigureConversationGrouping(string accountKey, IConversationGroupingPreferences preferences)
    {
        if (_disposed) return;
        ArgumentException.ThrowIfNullOrWhiteSpace(accountKey);
        ArgumentNullException.ThrowIfNull(preferences);
        if (string.Equals(_groupingAccountKey, accountKey, StringComparison.Ordinal) && _groupingPreferences is not null) return;
        _groupingPreferences = preferences;
        _groupingAccountKey = accountKey;
        _groupingPersistenceAvailable = false;
        try
        {
            var state = preferences.Load(accountKey);
            _groupingPersistenceAvailable = true;
            LoadConversationGrouping(state);
            SaveConversationGrouping();
        }
        catch
        {
            LoadConversationGrouping(ConversationGroupingDefaults.CreateState());
            GroupingStatus = "分组设置未能读取；已按群名临时分类，请检查 D 盘后重试。";
            AddApplicationNotice(GroupingStatus);
        }
    }

    private void LoadConversationGrouping(ConversationGroupingState state)
    {
        _loadingGrouping = true;
        try
        {
            _conversationCategories.Clear();
            _conversationCategoryAssignments.Clear();
            _categorySidebarRows.Clear();
            _groupingAssignments.Clear();
            LoadGroupingDiscovery(state.Discovery);
            foreach (var category in state.Categories)
                _conversationCategories.Add(CreateCategory(category.Id, category.Name, category.IsBuiltIn,
                    !state.CollapsedCategoryIds.Contains(category.Id)));
            _friendsCategory = CreateCategory("friends", "好友私聊", true, !state.CollapsedCategoryIds.Contains("friends"));
            foreach (var assignment in state.Assignments)
                if (ConversationCategoryChoices.Any(category => category.Id == assignment.Value))
                    _conversationCategoryAssignments[assignment.Key] = assignment.Value;
            SelectedManagedCategory = _conversationCategories.FirstOrDefault();
            RefreshConversationGrouping();
            OnPropertyChanged(nameof(ConversationCategoryChoices));
        }
        finally { _loadingGrouping = false; }
    }

    private ConversationCategoryViewModel CreateCategory(string id, string name, bool builtIn, bool expanded) =>
        new(id, name, builtIn, expanded, _ =>
        {
            RefreshConversationGrouping();
            SaveConversationGrouping();
        }, selected => SetCategorySelection(id, selected));

    private void RefreshConversationGrouping()
    {
        if (!_groupingInitialized) return;
        var available = Groups.ToArray();
        var addedAssignment = ObserveGroupingDiscovery();
        foreach (var group in available)
        {
            if (!_conversationCategoryAssignments.TryGetValue(group.GroupId, out var categoryId) ||
                !ConversationCategoryChoices.Any(item => item.Id == categoryId))
            {
                categoryId = _pendingGroupingScopeKeys.Contains(group.GroupId) ? "unclassified" :
                    group.Kind == ConversationKind.Private ? "friends" : ConversationGroupClassifier.Classify(group.DisplayName, group.Remark);
                if (!ConversationCategoryChoices.Any(item => item.Id == categoryId)) categoryId = "unclassified";
                _conversationCategoryAssignments[group.GroupId] = categoryId;
                addedAssignment = true;
            }
            var category = ConversationCategoryChoices.First(item => item.Id == categoryId);
            var assignment = _groupingAssignments.FirstOrDefault(item => item.Conversation.GroupId == group.GroupId);
            if (assignment is null) { assignment = new(group, category, MoveConversationCategory, ConfirmPendingGroupingAssignment); _groupingAssignments.Add(assignment); }
            else assignment.SetCategory(category);
            assignment.SetPending(_pendingGroupingScopeKeys.Contains(group.GroupId));
        }
        var availableKeys = available.Select(item => item.GroupId).ToHashSet(StringComparer.Ordinal);
        foreach (var removed in _groupingAssignments.Where(item => !availableKeys.Contains(item.Conversation.GroupId)).ToArray())
            _groupingAssignments.Remove(removed);
        var currentKeys = Groups.Select(item => item.GroupId).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _conversationSidebarRows.Keys.Where(key => !currentKeys.Contains(key)).ToArray()) _conversationSidebarRows.Remove(key);
        var visible = FilteredConversations;
        var rows = new List<ConversationSidebarRowViewModel>();
        foreach (var category in _conversationCategories.Append(_friendsCategory!))
        {
            var members = visible.Where(item => CategoryId(item) == category.Id).ToArray();
            category.UpdateCounts(members.Length, members.Count(item => item.IsSelected));
            if (members.Length == 0) continue;
            if (!_categorySidebarRows.TryGetValue(category.Id, out var header))
                _categorySidebarRows[category.Id] = header = new(category);
            rows.Add(header);
            if (!category.IsExpanded) continue;
            foreach (var member in members)
            {
                if (!_conversationSidebarRows.TryGetValue(member.GroupId, out var row))
                    _conversationSidebarRows[member.GroupId] = row = new(member);
                rows.Add(row);
            }
        }
        if (!_sidebarRows.SequenceEqual(rows))
        {
            _sidebarRows = rows.ToArray();
            OnPropertyChanged(nameof(SidebarRows));
        }
        if (addedAssignment) SaveConversationGrouping();
        RefreshGroupingDiscoveryProperties();
    }

    private string CategoryId(GroupOptionViewModel conversation) => _conversationCategoryAssignments.GetValueOrDefault(
        conversation.GroupId, conversation.Kind == ConversationKind.Private ? "friends" : "unclassified");

    private void RefreshCategorySelection()
    {
        if (!_groupingInitialized) return;
        foreach (var category in _conversationCategories.Append(_friendsCategory!))
        {
            var members = FilteredConversations.Where(item => CategoryId(item) == category.Id).ToArray();
            category.UpdateCounts(members.Length, members.Count(item => item.IsSelected));
        }
    }

    private void SetCategorySelection(string categoryId, bool selected)
    {
        var members = FilteredConversations.Where(item => CategoryId(item) == categoryId).ToArray();
        _suspendSelectionUpdates = true;
        try
        {
            var remaining = Math.Max(0, MaximumSelectedGroups - SelectedCount);
            foreach (var conversation in members)
            {
                if (selected && !conversation.IsSelected && remaining-- <= 0) break;
                conversation.IsSelected = selected;
            }
        }
        finally { _suspendSelectionUpdates = false; }
        ClearResults();
        if (IsLive) { RevokeScope(); ApplyAutomaticAuthorization(); }
        OnPropertyChanged(nameof(SelectedCount));
        RefreshCategorySelection();
        RefreshSearchAvailability();
        StatusMessage = $"已选择 {SelectedCount} 个参考会话；全部会话收件不受此选择影响。";
    }

    private void MoveConversationCategory(ConversationGroupingAssignmentViewModel assignment, ConversationCategoryViewModel category)
    {
        if (!ConversationCategoryChoices.Contains(category)) return;
        _conversationCategoryAssignments[assignment.Conversation.GroupId] = category.Id;
        CompleteGroupingDiscovery(assignment.Conversation.GroupId);
        assignment.SetCategory(category);
        RefreshConversationGrouping();
        GroupingStatus = $"已移入“{category.Name}”。";
        SaveConversationGrouping();
    }

    public void OpenConversationGrouping(GroupOptionViewModel? conversation = null)
    {
        ShowOnlyPendingConversationGrouping = false;
        if (conversation is not null)
            SelectedManagedCategory = _conversationCategories.FirstOrDefault(item => item.Id == CategoryId(conversation));
        SettingsPageIndex = 5;
        IsSettingsVisible = true;
    }

    private bool IsValidCategoryName(string? name, string? exceptId = null)
    {
        var trimmed = name?.Trim();
        return trimmed is { Length: >= 1 and <= 24 } && !trimmed.Any(char.IsControl) &&
            !_conversationCategories.Any(item => item.Id != exceptId && string.Equals(item.Name, trimmed, StringComparison.OrdinalIgnoreCase)) &&
            !string.Equals(trimmed, "好友私聊", StringComparison.OrdinalIgnoreCase);
    }

    private void CreateConversationCategory()
    {
        var category = CreateCategory("custom-" + Guid.NewGuid().ToString("N"), NewCategoryName.Trim(), false, true);
        _conversationCategories.Add(category);
        OnPropertyChanged(nameof(ConversationCategoryChoices));
        SelectedManagedCategory = category;
        GroupingStatus = $"已新建“{category.Name}”。";
        RefreshCategoryCommands();
        SaveConversationGrouping();
    }

    private void RenameConversationCategory()
    {
        if (SelectedManagedCategory is not { } category) return;
        category.Name = NewCategoryName.Trim();
        GroupingStatus = "分组已重命名。";
        RefreshCategoryCommands();
        SaveConversationGrouping();
    }

    private void DeleteConversationCategory()
    {
        if (SelectedManagedCategory is not { IsBuiltIn: false } category) return;
        foreach (var key in _conversationCategoryAssignments.Where(item => item.Value == category.Id).Select(item => item.Key).ToArray())
            _conversationCategoryAssignments[key] = "unclassified";
        _conversationCategories.Remove(category);
        OnPropertyChanged(nameof(ConversationCategoryChoices));
        _categorySidebarRows.Remove(category.Id);
        SelectedManagedCategory = _conversationCategories.First(item => item.Id == "unclassified");
        RefreshConversationGrouping();
        GroupingStatus = "分组已删除，其中的会话已移入待分类。";
        RefreshCategoryCommands();
        SaveConversationGrouping();
    }

    private void RefreshCategoryCommands()
    {
        CreateCategoryCommand?.NotifyCanExecuteChanged();
        RenameCategoryCommand?.NotifyCanExecuteChanged();
        DeleteCategoryCommand?.NotifyCanExecuteChanged();
    }

    private void SaveConversationGrouping()
    {
        if (_loadingGrouping || _groupingPreferences is null || _groupingAccountKey is null) return;
        if (!_groupingPersistenceAvailable)
        {
            GroupingStatus = "本次分组仅临时生效；原分组文件未能安全读取，已保留原文件。";
            return;
        }
        try
        {
            _groupingPreferences.Save(_groupingAccountKey, new(
                _conversationCategories.Select(item => new ConversationCategory(item.Id, item.Name, item.IsBuiltIn)).ToArray(),
                new Dictionary<string, string>(_conversationCategoryAssignments, StringComparer.Ordinal),
                _conversationCategories.Append(_friendsCategory!).Where(item => !item.IsExpanded).Select(item => item.Id).ToHashSet(StringComparer.Ordinal))
                { Discovery = CaptureGroupingDiscovery() });
        }
        catch
        {
            GroupingStatus = "本次分组已生效，但未能保存到 D 盘；下次启动可能无法恢复，请重试。";
            AddApplicationNotice(GroupingStatus);
        }
    }
}
