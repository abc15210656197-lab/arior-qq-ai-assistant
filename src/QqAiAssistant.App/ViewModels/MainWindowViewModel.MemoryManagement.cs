namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private bool _memoryManagementVisible;
    private string? _selectedMemoryGroupId;
    private string? _monitorMemoryGroupId;

    public RelayCommand OpenMemoryManagementCommand { get; private set; } = null!;
    public RelayCommand CloseMemoryManagementCommand { get; private set; } = null!;
    public bool IsMemoryManagementVisible
    {
        get => _memoryManagementVisible;
        set
        {
            if (_disposed || !SetProperty(ref _memoryManagementVisible, value)) return;
            if (value)
            {
                IsSettingsVisible = false;
                IsHistoryVisible = false;
                IsInboxMode = false; // Also cancels in-flight inbox reads before their unread writes.
            }
            else _monitorMemoryGroupId = null;
            RefreshMemoryConversationSelection();
            OnPropertyChanged(nameof(IsAiMode));
            OnPropertyChanged(nameof(IsMemoryDataVisible));
        }
    }
    public bool IsMemoryDataVisible => IsSettingsVisible || IsMemoryManagementVisible;
    public string? SelectedMemoryGroupId
    {
        get => _selectedMemoryGroupId;
        private set => SetProperty(ref _selectedMemoryGroupId, value);
    }

    /// <summary>Uses the shared conversation sidebar without opening or marking original messages as read.</summary>
    public void SelectMemoryConversation(GroupOptionViewModel conversation)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        if (_disposed || !IsMemoryManagementVisible || !Groups.Contains(conversation) ||
            !conversation.IsGroup || conversation.IsBulkSelectionIgnored) return;
        if (_monitorMemoryGroupId != conversation.GroupId) _monitorMemoryGroupId = null;
        SelectedMemoryGroupId = conversation.GroupId;
        RefreshMemoryConversationSelection();
    }

    internal bool OpenMonitorGroupMemory(string groupId)
    {
        if (_disposed || !CanManageWorkspace || !Groups.Any(group => group.GroupId == groupId &&
            group.IsGroup && !group.IsBulkSelectionIgnored)) return false;

        // Install the exact target before the window shows the memory page.
        _monitorMemoryGroupId = groupId;
        SelectedMemoryGroupId = groupId;
        var alreadyOpen = IsMemoryManagementVisible;
        IsMemoryManagementVisible = true;
        if (alreadyOpen) RefreshMemoryConversationSelection();
        return true;
    }

    internal void ClearMonitorGroupMemoryTarget() => _monitorMemoryGroupId = null;

    private void InitializeMemoryManagement()
    {
        OpenMemoryManagementCommand = new RelayCommand(() => NavigateToWorkspaceOwner().IsMemoryManagementVisible = true, () => !_disposed);
        CloseMemoryManagementCommand = new RelayCommand(() => IsMemoryManagementVisible = false, () => !_disposed);
    }

    private void RefreshMemoryConversationSelection()
    {
        var eligible = Groups.Where(group => group.IsGroup && !group.IsBulkSelectionIgnored).ToArray();
        if (_monitorMemoryGroupId is { } requested)
            SelectedMemoryGroupId = eligible.Any(group => group.GroupId == requested) ? requested : null;
        else if (!eligible.Any(group => group.GroupId == SelectedMemoryGroupId))
            SelectedMemoryGroupId = IsMemoryManagementVisible
                ? (eligible.FirstOrDefault(group => ReferenceEquals(group, ActiveConversation)) ?? eligible.FirstOrDefault())?.GroupId
                : null;
        foreach (var group in Groups)
            group.IsMemorySelected = IsMemoryManagementVisible && group.GroupId == SelectedMemoryGroupId;
    }
}
