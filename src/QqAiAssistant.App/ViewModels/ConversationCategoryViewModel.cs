using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.ViewModels;

public sealed class ConversationCategoryViewModel : ObservableObject
{
    private string _name;
    private bool _isExpanded;
    private int _count;
    private int _selectedCount;
    private int _mediaAssociatedCount;
    private ConversationMediaMode? _mediaMode = ConversationMediaMode.None;
    private readonly Action<ConversationCategoryViewModel> _expandedChanged;

    internal ConversationCategoryViewModel(string id, string name, bool isBuiltIn, bool expanded,
        Action<ConversationCategoryViewModel> expandedChanged, Action<bool> select, Action<ConversationMediaMode>? associateMedia = null)
    {
        Id = id;
        _name = name;
        IsBuiltIn = isBuiltIn;
        _isExpanded = expanded;
        _expandedChanged = expandedChanged;
        SelectAllCommand = new RelayCommand(() => select(true));
        ClearSelectionCommand = new RelayCommand(() => select(false));
        // Cycles the whole category through the same three modes; a mixed category starts again at 按需读取.
        ToggleMediaAssociationCommand = new RelayCommand(() => associateMedia?.Invoke(_mediaMode is { } mode
                ? GroupOptionViewModel.NextMediaMode(mode) : ConversationMediaMode.OnDemand),
            () => associateMedia is not null && _count > 0);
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
    public RelayCommand ToggleMediaAssociationCommand { get; }
    public int MediaAssociatedCount => _mediaAssociatedCount;

    /// <summary>True when every listed conversation gives its images and files to the model, false when none does, null when some do.</summary>
    public bool? MediaAssociationState => _mediaAssociatedCount == 0 ? false : _mediaAssociatedCount >= _count ? true : null;

    /// <summary>The mode every listed conversation shares, or null when they differ.</summary>
    public ConversationMediaMode? MediaMode => _mediaMode;

    public string MediaAssociationToolTip => _mediaMode is { } mode ? GroupOptionViewModel.MediaModeLabel(mode) : "图片和文件 · 本组设置不一";

    internal void UpdateCounts(int count, int selectedCount)
    {
        if (_count == count && _selectedCount == selectedCount) return;
        SetProperty(ref _count, count, nameof(Count));
        SetProperty(ref _selectedCount, selectedCount, nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectionSummary));
        RaiseMediaAssociationChanged();
    }

    internal void UpdateMediaModes(int associated, ConversationMediaMode? common)
    {
        var countChanged = SetProperty(ref _mediaAssociatedCount, associated, nameof(MediaAssociatedCount));
        var modeChanged = SetProperty(ref _mediaMode, common, nameof(MediaMode));
        if (countChanged || modeChanged) RaiseMediaAssociationChanged();
    }

    private void RaiseMediaAssociationChanged()
    {
        OnPropertyChanged(nameof(MediaAssociationState));
        OnPropertyChanged(nameof(MediaMode));
        OnPropertyChanged(nameof(MediaAssociationToolTip));
        ToggleMediaAssociationCommand.NotifyCanExecuteChanged();
    }
}
