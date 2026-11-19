namespace QqAiAssistant.App.ViewModels;

public sealed class ConversationGroupingSettingsRow : ObservableObject
{
    private IReadOnlyList<ConversationGroupingAssignmentViewModel> _members = [];
    private string _nameDraft;
    private bool _isExpanded;

    internal ConversationGroupingSettingsRow(ConversationCategoryViewModel category,
        Action<ConversationCategoryViewModel, string> rename, Func<ConversationCategoryViewModel, string, bool> canRename,
        Action<ConversationCategoryViewModel> delete)
    {
        Category = category;
        _nameDraft = category.Name;
        RenameCommand = new(() => rename(category, NameDraft), () => canRename(category, NameDraft));
        DeleteCommand = new(() => delete(category), () => !category.IsBuiltIn);
    }

    public ConversationCategoryViewModel Category { get; }
    public IReadOnlyList<ConversationGroupingAssignmentViewModel> Members => _members;
    public int MemberCount => _members.Count;
    public bool CanDelete => !Category.IsBuiltIn;
    public bool CanRename => Category.Id != "friends";
    public RelayCommand RenameCommand { get; }
    public RelayCommand DeleteCommand { get; }

    public string NameDraft
    {
        get => _nameDraft;
        set
        {
            if (SetProperty(ref _nameDraft, value)) RenameCommand.NotifyCanExecuteChanged();
        }
    }

    public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }

    internal void UpdateMembers(IReadOnlyList<ConversationGroupingAssignmentViewModel> members)
    {
        if (_members.SequenceEqual(members)) return;
        var countChanged = _members.Count != members.Count;
        SetProperty(ref _members, members, nameof(Members));
        if (countChanged) OnPropertyChanged(nameof(MemberCount));
    }
}
