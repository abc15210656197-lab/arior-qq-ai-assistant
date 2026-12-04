using System.Collections.ObjectModel;
using QqAiAssistant.App.Services;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly ObservableCollection<ConversationCategoryViewModel> _conversationCategories = [];
    private readonly ObservableCollection<ConversationGroupingAssignmentViewModel> _groupingAssignments = [];
    private readonly Dictionary<string, string> _conversationCategoryAssignments = new(StringComparer.Ordinal);
    private readonly HashSet<string> _bulkIgnoredGroupIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ConversationSidebarRowViewModel> _conversationSidebarRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ConversationSidebarRowViewModel> _categorySidebarRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ConversationGroupingSettingsRow> _settingsCards = new(StringComparer.Ordinal);
    private readonly ObservableCollection<ConversationSidebarRowViewModel> _sidebarRows = [];
    private IReadOnlyList<ConversationGroupingSettingsRow> _settingsGroupingRows = [];
    private bool _groupingDragActive;
    private ConversationCategoryViewModel? _friendsCategory;
    private ConversationCategoryViewModel? _selectedManagedCategory;
    private string _newCategoryName = string.Empty;
    private string _groupingStatus = string.Empty;
    private bool _groupingInitialized;
    private bool _loadingGrouping;
    private string? _groupingAccountKey;
    private IConversationGroupingPreferences? _groupingPreferences;
    private bool _groupingPersistenceAvailable;
    private long _groupingSaveVersion;

    public ReadOnlyObservableCollection<ConversationCategoryViewModel> ConversationCategories { get; private set; } = null!;
    public ReadOnlyObservableCollection<ConversationGroupingAssignmentViewModel> GroupingAssignments { get; private set; } = null!;
    public IReadOnlyList<ConversationCategoryViewModel> ConversationCategoryChoices => _friendsCategory is null
        ? _conversationCategories.ToArray() : _conversationCategories.Append(_friendsCategory).ToArray();
    public IReadOnlyList<ConversationSidebarRowViewModel> SidebarRows { get; private set; } = [];
    public IReadOnlyList<ConversationGroupingSettingsRow> SettingsGroupingRows => _settingsGroupingRows;
    public RelayCommand CreateCategoryCommand { get; private set; } = null!;
    public RelayCommand RenameCategoryCommand { get; private set; } = null!;
    public RelayCommand DeleteCategoryCommand { get; private set; } = null!;
    public RelayCommand OpenAcademicGroupNatureSettingsCommand { get; private set; } = null!;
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
        SidebarRows = new ReadOnlyObservableCollection<ConversationSidebarRowViewModel>(_sidebarRows);
        CreateCategoryCommand = new(CreateConversationCategory, () => _conversationCategories.Count < 32 && IsValidCategoryName(NewCategoryName));
        RenameCategoryCommand = new(RenameConversationCategory, () => SelectedManagedCategory is { } category && CanRenameConversationCategory(category, NewCategoryName));
        DeleteCategoryCommand = new(DeleteConversationCategory, () => SelectedManagedCategory is { IsBuiltIn: false });
        OpenAcademicGroupNatureSettingsCommand = new(() => OpenConversationGrouping());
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
            _bulkIgnoredGroupIds.Clear();
            _bulkIgnoredGroupIds.UnionWith(state.BulkIgnoredGroupIds);
            foreach (var group in Groups) group.IsBulkSelectionIgnored = _bulkIgnoredGroupIds.Contains(group.GroupId);
            LoadMediaAssociations(state.MediaAssociations);
            _categorySidebarRows.Clear();
            _settingsCards.Clear();
            _groupingAssignments.Clear();
            LoadGroupingDiscovery(state.Discovery);
            foreach (var category in state.Categories)
                _conversationCategories.Add(CreateCategory(category.Id, category.Name, category.IsBuiltIn,
                    !state.CollapsedCategoryIds.Contains(category.Id)));
            _friendsCategory = CreateCategory("friends", "好友私聊", true, !state.CollapsedCategoryIds.Contains("friends"));
            var categoryIds = ConversationCategoryChoices.Select(category => category.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var assignment in state.Assignments)
                if (categoryIds.Contains(assignment.Value))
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
            RefreshSidebarRows();
            SaveConversationGrouping();
        }, selected => SetCategorySelection(id, selected), mode => SetCategoryMediaAssociation(id, mode));

    private void RefreshConversationGrouping()
    {
        if (!_groupingInitialized) return;
        var categories = ConversationCategoryChoices.ToDictionary(category => category.Id, StringComparer.Ordinal);
        var assignments = _groupingAssignments.ToDictionary(item => item.Conversation.GroupId, StringComparer.Ordinal);
        var availableKeys = new HashSet<string>(StringComparer.Ordinal);
        var addedAssignment = ObserveGroupingDiscovery();
        foreach (var group in Groups)
        {
            if (!availableKeys.Add(group.GroupId)) continue;
            if (!_conversationCategoryAssignments.TryGetValue(group.GroupId, out var categoryId) ||
                !categories.TryGetValue(categoryId, out var category))
            {
                categoryId = _pendingGroupingScopeKeys.Contains(group.GroupId) ? "unclassified" :
                    group.Kind == ConversationKind.Private ? "friends" : ConversationGroupClassifier.Classify(group.DisplayName, group.Remark);
                if (!categories.TryGetValue(categoryId, out category)) category = categories["unclassified"];
                _conversationCategoryAssignments[group.GroupId] = category.Id;
                addedAssignment = true;
            }
            if (!assignments.TryGetValue(group.GroupId, out var assignment))
            {
                assignment = new(group, category, MoveConversationCategory, ConfirmPendingGroupingAssignment);
                _groupingAssignments.Add(assignment);
            }
            else assignment.SetCategory(category);
            assignment.SetPending(_pendingGroupingScopeKeys.Contains(group.GroupId));
        }
        for (var index = _groupingAssignments.Count - 1; index >= 0; index--)
            if (!availableKeys.Contains(_groupingAssignments[index].Conversation.GroupId)) _groupingAssignments.RemoveAt(index);
        foreach (var key in _conversationSidebarRows.Keys.Where(key => !availableKeys.Contains(key)).ToArray()) _conversationSidebarRows.Remove(key);
        ApplyMediaAssociations();
        RefreshSidebarRows();
        if (addedAssignment) SaveConversationGrouping();
        RefreshMediaAssociationCounts();
        OnPropertyChanged(nameof(SelectionHasMediaAssociation));
        RefreshGroupingDiscoveryProperties();
        RefreshSettingsGroupingRows();
        RefreshMemoryConversationSelection();
        RefreshCoverageBoardStructure();
        AcademicGroupsChanged?.Invoke();
    }

    private void RefreshSidebarRows()
    {
        var visible = FilteredConversations.ToLookup(CategoryId, StringComparer.Ordinal);
        var rows = new List<ConversationSidebarRowViewModel>();
        foreach (var category in _conversationCategories.Append(_friendsCategory!))
        {
            var members = visible[category.Id].ToArray();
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
        if (_sidebarRows.SequenceEqual(rows)) return;

        // Remove vanished rows before inserting or moving anything. A fold only removes
        // its members, so the other categories keep their realized containers and scroll anchor.
        var desired = rows.ToHashSet();
        for (var index = _sidebarRows.Count - 1; index >= 0; index--)
            if (!desired.Contains(_sidebarRows[index])) _sidebarRows.RemoveAt(index);

        var retained = _sidebarRows.ToHashSet();
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (index < _sidebarRows.Count && ReferenceEquals(_sidebarRows[index], row)) continue;
            if (retained.Contains(row)) _sidebarRows.Move(_sidebarRows.IndexOf(row), index);
            else _sidebarRows.Insert(index, row);
        }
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
        RefreshCoverageBoardSelection();
    }

    private void SetCategorySelection(string categoryId, bool selected) =>
        SetConversationSelection(FilteredConversations.Where(item => CategoryId(item) == categoryId).ToArray(), selected);

    private void SetConversationSelection(IReadOnlyList<GroupOptionViewModel> members, bool selected)
    {
        _suspendSelectionUpdates = true;
        try
        {
            var remaining = Math.Max(0, MaximumSelectedGroups - SelectedCount);
            foreach (var conversation in members)
            {
                if (selected && conversation.IsBulkSelectionIgnored) continue;
                if (selected && !conversation.IsSelected && remaining-- <= 0) break;
                conversation.IsSelected = selected;
            }
        }
        finally { _suspendSelectionUpdates = false; }
        ClearResults();
        UpdateScopeForNextQuestion();
        OnPropertyChanged(nameof(SelectedCount));
        RefreshCategorySelection();
        RefreshSearchAvailability();
        StatusMessage = $"已选择 {SelectedCount} 个参考会话；全部会话收件不受此选择影响。";
    }

    private void UpdateBulkSelectionIgnore(GroupOptionViewModel group)
    {
        if (_loadingGrouping || _disposed) return;
        if (group.IsBulkSelectionIgnored)
        {
            _bulkIgnoredGroupIds.Add(group.GroupId);
            group.IsSelected = false;
            if (HasActiveQuestion && _chatScopeManager?.GetCurrent()?.Scope.GroupIds.Contains(group.GroupId) == true)
            {
                RevokeScope();
                ApplyAutomaticAuthorization();
            }
        }
        else _bulkIgnoredGroupIds.Remove(group.GroupId);
        // The board's summary bar counts only chats that are not ignored: read this category again.
        QueueCoverageBoardCategoryRefresh(group);
        SaveConversationGrouping();
        RefreshMemoryConversationSelection();
        AcademicGroupsChanged?.Invoke();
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

    private void RefreshSettingsGroupingRows()
    {
        var members = VisibleGroupingAssignments.ToLookup(item => item.SelectedCategory.Id, StringComparer.Ordinal);
        var rows = new List<ConversationGroupingSettingsRow>();
        foreach (var category in ConversationCategoryChoices)
        {
            if (!_settingsCards.TryGetValue(category.Id, out var row))
                _settingsCards[category.Id] = row = new(category, RenameConversationCategory, CanRenameConversationCategory, DeleteConversationCategory);
            row.UpdateMembers(members[category.Id].ToArray());
            rows.Add(row);
        }
        if (_settingsGroupingRows.SequenceEqual(rows)) return;
        _settingsGroupingRows = rows;
        OnPropertyChanged(nameof(SettingsGroupingRows));
    }

    internal bool BeginGroupingDrag(ConversationGroupingAssignmentViewModel assignment)
    {
        if (_disposed || _groupingDragActive || !_groupingAssignments.Contains(assignment)) return false;
        _groupingDragActive = true;
        return true;
    }

    internal bool CanDropGroupingAssignment(ConversationGroupingAssignmentViewModel assignment, ConversationCategoryViewModel category) =>
        !_disposed && _groupingDragActive && _groupingAssignments.Contains(assignment) &&
        !ReferenceEquals(assignment.SelectedCategory, category) && ConversationCategoryChoices.Contains(category);

    internal void FinishGroupingDrag(ConversationGroupingAssignmentViewModel assignment, ConversationCategoryViewModel? target)
    {
        if (!_groupingDragActive) return;
        try
        {
            if (target is null || !CanDropGroupingAssignment(assignment, target)) return;
            MoveConversationCategory(assignment, target);
            if (_settingsCards.TryGetValue(target.Id, out var card)) card.IsExpanded = true;
            ShowOnlyPendingConversationGrouping = false;
        }
        finally
        {
            _groupingDragActive = false;
        }
    }

    public void OpenConversationGrouping(GroupOptionViewModel? conversation = null)
    {
        var owner = NavigateToWorkspaceOwner();
        if (!ReferenceEquals(owner, this))
        {
            owner.OpenConversationGrouping(conversation is null ? null : owner.Groups.FirstOrDefault(group => group.GroupId == conversation.GroupId));
            return;
        }
        ShowOnlyPendingConversationGrouping = false;
        if (conversation is not null)
        {
            SelectedManagedCategory = _conversationCategories.FirstOrDefault(item => item.Id == CategoryId(conversation));
            if (_settingsCards.TryGetValue(CategoryId(conversation), out var card)) card.IsExpanded = true;
        }
        SettingsPageIndex = SettingsGroupingPage;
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
        RefreshSettingsGroupingRows();
        _settingsCards[category.Id].IsExpanded = true;
        SelectedManagedCategory = category;
        GroupingStatus = $"已新建“{category.Name}”。";
        RefreshCategoryCommands();
        SaveConversationGrouping();
    }

    private bool CanRenameConversationCategory(ConversationCategoryViewModel category, string name) =>
        category.Id != "friends" && _conversationCategories.Contains(category) &&
        IsValidCategoryName(name, category.Id) && !string.Equals(category.Name, name.Trim(), StringComparison.Ordinal);

    private void RenameConversationCategory() => RenameConversationCategory(SelectedManagedCategory, NewCategoryName);

    private void RenameConversationCategory(ConversationCategoryViewModel? category, string name)
    {
        if (category is null || !CanRenameConversationCategory(category, name)) return;
        category.Name = name.Trim();
        if (_settingsCards.TryGetValue(category.Id, out var card)) card.NameDraft = category.Name;
        GroupingStatus = "分组已重命名。";
        RefreshCategoryCommands();
        SaveConversationGrouping();
    }

    private void DeleteConversationCategory() => DeleteConversationCategory(SelectedManagedCategory);

    private void DeleteConversationCategory(ConversationCategoryViewModel? category)
    {
        if (category is not { IsBuiltIn: false } || !_conversationCategories.Contains(category)) return;
        foreach (var key in _conversationCategoryAssignments.Where(item => item.Value == category.Id).Select(item => item.Key).ToArray())
            _conversationCategoryAssignments[key] = "unclassified";
        _conversationCategories.Remove(category);
        OnPropertyChanged(nameof(ConversationCategoryChoices));
        _categorySidebarRows.Remove(category.Id);
        _settingsCards.Remove(category.Id);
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
        foreach (var card in _settingsCards.Values) card.RenameCommand.NotifyCanExecuteChanged();
    }

    private void SaveConversationGrouping() => _ = SaveConversationGroupingAsync();

    private async Task SaveConversationGroupingAsync()
    {
        const string saveError = "本次分组已生效，但未能保存到 D 盘；下次启动可能无法恢复，请重试。";
        if (_disposed || _loadingGrouping || _groupingPreferences is not { } preferences || _groupingAccountKey is not { } account) return;
        if (!_groupingPersistenceAvailable)
        {
            GroupingStatus = "本次分组仅临时生效；原分组文件未能安全读取，已保留原文件。";
            return;
        }
        var version = ++_groupingSaveVersion;
        try
        {
            await preferences.SaveAsync(account, CaptureConversationGrouping());
            if (!_disposed && version == _groupingSaveVersion && account == _groupingAccountKey && GroupingStatus == saveError)
                GroupingStatus = string.Empty;
        }
        catch
        {
            if (_disposed || version != _groupingSaveVersion || account != _groupingAccountKey) return;
            GroupingStatus = saveError;
            AddApplicationNotice(GroupingStatus);
        }
    }

    private ConversationGroupingState CaptureConversationGrouping() => new(
        _conversationCategories.Select(item => new ConversationCategory(item.Id, item.Name, item.IsBuiltIn)).ToArray(),
        new Dictionary<string, string>(_conversationCategoryAssignments, StringComparer.Ordinal),
        _conversationCategories.Append(_friendsCategory!).Where(item => !item.IsExpanded).Select(item => item.Id).ToHashSet(StringComparer.Ordinal))
    {
        Discovery = CaptureGroupingDiscovery(),
        BulkIgnoredGroupIds = _bulkIgnoredGroupIds.ToHashSet(StringComparer.Ordinal),
        MediaAssociations = new Dictionary<string, ConversationMediaMode>(_mediaAssociations, StringComparer.Ordinal)
    };

    internal void CopyChatGroupingFrom(MainWindowViewModel source, bool preserveLocalChoices = false)
    {
        if (_disposed) return;
        var snapshot = source.CaptureConversationGrouping();
        if (!preserveLocalChoices)
        {
            LoadConversationGrouping(snapshot);
            return;
        }
        var local = CaptureConversationGrouping();
        if (snapshot.Categories.SequenceEqual(local.Categories) &&
            snapshot.BulkIgnoredGroupIds.SetEquals(local.BulkIgnoredGroupIds) &&
            snapshot.MediaAssociations.Count == local.MediaAssociations.Count &&
            snapshot.MediaAssociations.All(item => local.MediaAssociations.TryGetValue(item.Key, out var value) && value == item.Value) &&
            snapshot.Assignments.Count == local.Assignments.Count &&
            snapshot.Assignments.All(item => local.Assignments.GetValueOrDefault(item.Key) == item.Value)) return;

        // Applying the shared classification keeps this window's expanded categories. Paperclip choices are one
        // shared setting per conversation (saved by the workspace owner), so they follow the shared state.
        LoadConversationGrouping(snapshot with { CollapsedCategoryIds = local.CollapsedCategoryIds });
        foreach (var group in Groups.Where(group => group.IsBulkSelectionIgnored && !local.BulkIgnoredGroupIds.Contains(group.GroupId)))
            UpdateBulkSelectionIgnore(group);
    }
}
