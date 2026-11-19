using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly HashSet<string> _knownGroupingScopeKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingGroupingScopeKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _notifiedGroupingScopeKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _groupingPromptScopeKeys = new(StringComparer.Ordinal);
    private bool _groupingDiscoveryInitialized;
    private bool _showOnlyPendingConversationGrouping;
    public RelayCommand OpenPendingConversationGroupingCommand { get; private set; } = null!;
    public RelayCommand DeferConversationGroupingCommand { get; private set; } = null!;
    public int PendingConversationGroupingCount => Groups.Count(item => _pendingGroupingScopeKeys.Contains(item.GroupId));
    public bool HasPendingConversationGrouping => PendingConversationGroupingCount > 0;
    public bool HasNewConversationGroupingPrompt => Groups.Any(item => _groupingPromptScopeKeys.Contains(item.GroupId) && _pendingGroupingScopeKeys.Contains(item.GroupId));
    public string NewConversationGroupingPromptText => $"发现 {Groups.Count(item => _groupingPromptScopeKeys.Contains(item.GroupId) && _pendingGroupingScopeKeys.Contains(item.GroupId))} 个新会话待分类";
    public string PendingConversationGroupingBadge => $"待分类 {PendingConversationGroupingCount}";
    public bool ShowOnlyPendingConversationGrouping
    {
        get => _showOnlyPendingConversationGrouping;
        set
        {
            if (!SetProperty(ref _showOnlyPendingConversationGrouping, value)) return;
            OnPropertyChanged(nameof(VisibleGroupingAssignments));
            RefreshSettingsGroupingRows();
            if (value)
            {
                foreach (var card in SettingsGroupingRows.Where(card => card.MemberCount > 0))
                    card.IsExpanded = true;
            }
        }
    }
    public IReadOnlyList<ConversationGroupingAssignmentViewModel> VisibleGroupingAssignments => _groupingAssignments
        .Where(item => !ShowOnlyPendingConversationGrouping || _pendingGroupingScopeKeys.Contains(item.Conversation.GroupId)).ToArray();

    private void InitializeGroupingDiscoveryCommands()
    {
        // Like the other settings entries, open the page in the window that owns the workspace.
        OpenPendingConversationGroupingCommand = new(() =>
        {
            var owner = NavigateToWorkspaceOwner();
            owner._groupingPromptScopeKeys.Clear(); owner.ShowOnlyPendingConversationGrouping = true;
            owner.SettingsPageIndex = SettingsGroupingPage; owner.IsSettingsVisible = true; owner.RefreshGroupingDiscoveryProperties();
            if (!ReferenceEquals(owner, this)) { _groupingPromptScopeKeys.Clear(); RefreshGroupingDiscoveryProperties(); }
        }, () => !_disposed && HasPendingConversationGrouping);
        DeferConversationGroupingCommand = new(() =>
        {
            _groupingPromptScopeKeys.Clear(); RefreshGroupingDiscoveryProperties(); SaveConversationGrouping();
        }, () => !_disposed && HasNewConversationGroupingPrompt);
    }
    private void LoadGroupingDiscovery(ConversationGroupingDiscoveryState? discovery)
    {
        _knownGroupingScopeKeys.Clear(); _pendingGroupingScopeKeys.Clear(); _notifiedGroupingScopeKeys.Clear(); _groupingPromptScopeKeys.Clear();
        _groupingDiscoveryInitialized = discovery is not null;
        if (discovery is null) return;
        _knownGroupingScopeKeys.UnionWith(discovery.KnownScopeKeys);
        _pendingGroupingScopeKeys.UnionWith(discovery.PendingScopeKeys);
        _notifiedGroupingScopeKeys.UnionWith(discovery.NotifiedScopeKeys);
    }
    private bool ObserveGroupingDiscovery()
    {
        if (!_groupingPersistenceAvailable || _groupingAccountKey is null) return false;
        var verified = Groups.Where(item => item.HasVerifiedConversation && item.IsCurrent).ToArray();
        if (!_groupingDiscoveryInitialized)
        {
            if (verified.Length == 0) return false;
            // First upgrade establishes a baseline rather than asking about every old contact.
            _knownGroupingScopeKeys.UnionWith(Groups.Where(item => item.HasVerifiedConversation).Select(item => item.GroupId));
            _knownGroupingScopeKeys.UnionWith(_conversationCategoryAssignments.Keys);
            _groupingDiscoveryInitialized = true;
            return true;
        }
        var changed = false;
        foreach (var item in verified)
            if (_knownGroupingScopeKeys.Add(item.GroupId)) { _pendingGroupingScopeKeys.Add(item.GroupId); changed = true; }
        foreach (var item in Groups.Where(item => _pendingGroupingScopeKeys.Contains(item.GroupId)))
            if (_notifiedGroupingScopeKeys.Add(item.GroupId)) { _groupingPromptScopeKeys.Add(item.GroupId); changed = true; }
        return changed;
    }
    private void CompleteGroupingDiscovery(string key)
    { _pendingGroupingScopeKeys.Remove(key); _notifiedGroupingScopeKeys.Remove(key); _groupingPromptScopeKeys.Remove(key); }
    private void ConfirmPendingGroupingAssignment(ConversationGroupingAssignmentViewModel assignment)
    {
        if (!_groupingAssignments.Contains(assignment)) return;
        CompleteGroupingDiscovery(assignment.Conversation.GroupId);
        RefreshConversationGrouping(); SaveConversationGrouping();
        GroupingStatus = "已确认这个会话的分类。";
    }
    private ConversationGroupingDiscoveryState? CaptureGroupingDiscovery() => !_groupingDiscoveryInitialized ? null :
        new(_knownGroupingScopeKeys, _pendingGroupingScopeKeys, _notifiedGroupingScopeKeys);
    private void RefreshGroupingDiscoveryProperties()
    {
        foreach (var name in new[] { nameof(PendingConversationGroupingCount), nameof(HasPendingConversationGrouping),
            nameof(HasNewConversationGroupingPrompt), nameof(NewConversationGroupingPromptText), nameof(PendingConversationGroupingBadge), nameof(VisibleGroupingAssignments) }) OnPropertyChanged(name);
        OpenPendingConversationGroupingCommand?.NotifyCanExecuteChanged(); DeferConversationGroupingCommand?.NotifyCanExecuteChanged();
    }
}
