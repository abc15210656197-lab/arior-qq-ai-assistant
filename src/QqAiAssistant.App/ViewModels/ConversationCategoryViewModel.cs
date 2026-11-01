namespace QqAiAssistant.App.ViewModels;

public sealed class ConversationCategoryViewModel : ObservableObject
{
    private string _name;
    private bool _isExpanded;
    private int _count;
    private int _selectedCount;
    private readonly Action<ConversationCategoryViewModel> _expandedChanged;

    internal ConversationCategoryViewModel(string id, string name, bool isBuiltIn, bool expanded,
        Action<ConversationCategoryViewModel> expandedChanged, Action<bool> select)
    {
        Id = id;
        _name = name;
        IsBuiltIn = isBuiltIn;
        _isExpanded = expanded;
        _expandedChanged = expandedChanged;
        SelectAllCommand = new RelayCommand(() => select(true));
        ClearSelectionCommand = new RelayCommand(() => select(false));
    }

    public string Id { get; }
    public string Name { get => _name; internal set => SetProperty(ref _name, value); }
    public bool IsBuiltIn { get; }
    public bool IsExpanded
    {
        get => _isExpanded;
        set { if (SetProperty(ref _isExpanded, value)) _expandedChanged(this); }
    }
    public int Count => _count;
    public int SelectedCount => _selectedCount;
    public string SelectionSummary => $"{_selectedCount}/{_count}";
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }

    internal void UpdateCounts(int count, int selectedCount)
    {
        if (_count == count && _selectedCount == selectedCount) return;
        SetProperty(ref _count, count, nameof(Count));
        SetProperty(ref _selectedCount, selectedCount, nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectionSummary));
    }
}
