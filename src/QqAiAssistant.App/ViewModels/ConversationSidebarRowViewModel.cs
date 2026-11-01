namespace QqAiAssistant.App.ViewModels;

/// <summary>One flat virtualized list retains conversation identity while categories fold.</summary>
public sealed class ConversationSidebarRowViewModel
{
    internal ConversationSidebarRowViewModel(ConversationCategoryViewModel category) => Category = category;
    internal ConversationSidebarRowViewModel(GroupOptionViewModel conversation) => Conversation = conversation;
    public ConversationCategoryViewModel? Category { get; }
    public GroupOptionViewModel? Conversation { get; }
    public bool IsHeader => Category is not null;
    public bool IsConversation => Conversation is not null;
}

public sealed class ConversationGroupingAssignmentViewModel : ObservableObject
{
    private ConversationCategoryViewModel _selectedCategory;
    private readonly Action<ConversationGroupingAssignmentViewModel, ConversationCategoryViewModel> _move;
    private bool _isPendingClassification;
    internal ConversationGroupingAssignmentViewModel(GroupOptionViewModel conversation,
        ConversationCategoryViewModel category,
        Action<ConversationGroupingAssignmentViewModel, ConversationCategoryViewModel> move,
        Action<ConversationGroupingAssignmentViewModel>? complete = null)
    { Conversation = conversation; _selectedCategory = category; _move = move;
      CompleteClassificationCommand = new(() => complete?.Invoke(this), () => _isPendingClassification && complete is not null); }

    public RelayCommand CompleteClassificationCommand { get; }
    public bool IsPendingClassification => _isPendingClassification;
    internal void SetPending(bool value)
    { if (SetProperty(ref _isPendingClassification, value, nameof(IsPendingClassification))) CompleteClassificationCommand.NotifyCanExecuteChanged(); }

    public GroupOptionViewModel Conversation { get; }
    public ConversationCategoryViewModel SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (value is not null && !ReferenceEquals(_selectedCategory, value)) _move(this, value);
        }
    }
    internal void SetCategory(ConversationCategoryViewModel category) =>
        SetProperty(ref _selectedCategory, category, nameof(SelectedCategory));
}
