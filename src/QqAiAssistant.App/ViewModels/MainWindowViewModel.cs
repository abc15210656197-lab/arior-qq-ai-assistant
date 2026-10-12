using System.Collections.ObjectModel;
using System.ComponentModel;
using QqAiAssistant.App.Models;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.ViewModels;

public sealed class MainWindowViewModel : ObservableObject
{
    public const int MaximumSelectedGroups = 3;
    public const int MaximumQueryLength = 200;

    private readonly LocalMessageQueryService _queryService;
    private readonly TimeZoneInfo _displayTimeZone;
    private readonly ObservableCollection<SearchHitViewModel> _mutableResults = [];
    private bool _isRejectingSelection;
    private bool _isHelpVisible = true;
    private string _searchText = string.Empty;
    private string _statusMessage = "默认不处理任何群。请选择 1～3 个群并输入关键词。";

    public MainWindowViewModel(
        LocalMessageQueryService queryService,
        IEnumerable<GroupOptionViewModel> groups,
        TimeRangeViewModel timeRange,
        TimeZoneInfo? displayTimeZone = null)
    {
        _queryService = queryService ??
            throw new ArgumentNullException(nameof(queryService));
        ArgumentNullException.ThrowIfNull(groups);
        TimeRange = timeRange ?? throw new ArgumentNullException(nameof(timeRange));
        _displayTimeZone = displayTimeZone ?? TimeRange.DisplayTimeZone;

        var groupArray = groups.ToArray();
        if (groupArray.Any(group => group is null))
        {
            throw new ArgumentException("Group options cannot contain null.", nameof(groups));
        }
        if (groupArray.Select(group => group.GroupId).Distinct(StringComparer.Ordinal).Count() !=
            groupArray.Length)
        {
            throw new ArgumentException("Group IDs must be unique.", nameof(groups));
        }
        if (groupArray.Count(group => group.IsSelected) > MaximumSelectedGroups)
        {
            throw new ArgumentException(
                $"At most {MaximumSelectedGroups} groups can be selected.",
                nameof(groups));
        }

        var mutableGroups = new ObservableCollection<GroupOptionViewModel>(groupArray);
        Groups = new ReadOnlyObservableCollection<GroupOptionViewModel>(mutableGroups);
        Results = new ReadOnlyObservableCollection<SearchHitViewModel>(_mutableResults);
        SearchCommand = new RelayCommand(Search, () => CanSearch);
        ShowHelpCommand = new RelayCommand(() => IsHelpVisible = true);
        DismissHelpCommand = new RelayCommand(() => IsHelpVisible = false);

        foreach (var group in Groups)
        {
            group.PropertyChanged += OnGroupPropertyChanged;
        }
        TimeRange.RangeChanged += OnTimeRangeChanged;
    }

    public ReadOnlyObservableCollection<GroupOptionViewModel> Groups { get; }

    public TimeRangeViewModel TimeRange { get; }

    public ReadOnlyObservableCollection<SearchHitViewModel> Results { get; }

    public RelayCommand SearchCommand { get; }

    public RelayCommand ShowHelpCommand { get; }

    public RelayCommand DismissHelpCommand { get; }

    public bool IsHelpVisible
    {
        get => _isHelpVisible;
        private set => SetProperty(ref _isHelpVisible, value);
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value ?? string.Empty))
            {
                return;
            }

            ClearResults();
            RefreshSearchAvailability();
            var queryMessage = string.IsNullOrWhiteSpace(_searchText)
                ? "请输入关键词后再搜索。"
                : _searchText.Trim().Length > MaximumQueryLength
                    ? $"关键词不能超过 {MaximumQueryLength} 个字符。"
                    : "关键词已更改，请重新搜索。";
            StatusMessage = WithActiveValidation(queryMessage);
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public int SelectedCount => Groups.Count(group => group.IsSelected);

    public bool CanSearch =>
        SelectedCount is >= 1 and <= MaximumSelectedGroups &&
        TimeRange.IsValid &&
        !string.IsNullOrWhiteSpace(SearchText) &&
        SearchText.Trim().Length <= MaximumQueryLength;

    public string TimeRangeExplanation => TimeRange.RangeExplanation;

    private void Search()
    {
        if (!CanSearch)
        {
            return;
        }

        var scope = new QueryScope(
            Groups.Where(group => group.IsSelected).Select(group => group.GroupId),
            TimeRange.StartUtcInclusive,
            TimeRange.EndUtcExclusive);
        var hits = _queryService.Search(scope, SearchText.Trim());

        _mutableResults.Clear();
        foreach (var hit in hits)
        {
            _mutableResults.Add(new SearchHitViewModel(hit, _displayTimeZone));
        }

        StatusMessage = hits.Count == 0
            ? "当前群聊和时间范围内没有找到匹配原文。"
            : $"找到 {hits.Count} 条原文；结束时刻不包含在查询内。";
    }

    private void OnGroupPropertyChanged(
        object? sender,
        PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName != nameof(GroupOptionViewModel.IsSelected) ||
            sender is not GroupOptionViewModel group ||
            _isRejectingSelection)
        {
            return;
        }

        if (SelectedCount > MaximumSelectedGroups)
        {
            _isRejectingSelection = true;
            try
            {
                group.CollectionMode = GroupCollectionMode.None;
            }
            finally
            {
                _isRejectingSelection = false;
            }

            StatusMessage = WithActiveValidation(
                "最多只能选择 3 个群；刚才的群已恢复为“不处理”。");
        }
        else
        {
            var groupMessage = SelectedCount == 0
                ? "当前没有处理任何群。"
                : $"已选择 {SelectedCount} 个群；模式说明会显示完整性和在线要求。";
            StatusMessage = WithActiveValidation(groupMessage);
        }

        ClearResults();
        OnPropertyChanged(nameof(SelectedCount));
        RefreshSearchAvailability();
    }

    private void OnTimeRangeChanged(object? sender, EventArgs eventArgs)
    {
        ClearResults();
        RefreshSearchAvailability();
        var rangeMessage = TimeRange.IsValid
            ? "时间范围已更改，请重新搜索；结束时刻本身不包含。"
            : TimeRange.ValidationMessage;
        StatusMessage = WithActiveValidation(rangeMessage);
    }

    private void ClearResults()
    {
        if (_mutableResults.Count != 0)
        {
            _mutableResults.Clear();
        }
    }

    private void RefreshSearchAvailability()
    {
        OnPropertyChanged(nameof(CanSearch));
        SearchCommand.NotifyCanExecuteChanged();
    }

    private string WithActiveValidation(string message)
    {
        var messages = new List<string>();
        if (!TimeRange.IsValid)
        {
            messages.Add(TimeRange.ValidationMessage);
        }

        var trimmedQuery = SearchText.Trim();
        if (trimmedQuery.Length == 0)
        {
            messages.Add("请输入关键词后再搜索。");
        }
        else if (trimmedQuery.Length > MaximumQueryLength)
        {
            messages.Add($"关键词不能超过 {MaximumQueryLength} 个字符。");
        }

        if (!messages.Contains(message, StringComparer.Ordinal))
        {
            messages.Add(message);
        }

        return string.Join(' ', messages);
    }
}
