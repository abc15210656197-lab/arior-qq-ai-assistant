using System.Collections.ObjectModel;
using QqAiAssistant.App.Services;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.ViewModels;

/// <summary>The 时间与补查 board: categories, one coverage bar per chat, and per-segment backfill.</summary>
public sealed partial class MainWindowViewModel
{
    private readonly ObservableCollection<CoverageBoardCategoryViewModel> _coverageBoard = [];
    private readonly Dictionary<string, CoverageBoardCategoryViewModel> _coverageBoardById = new(StringComparer.Ordinal);
    private ReadOnlyObservableCollection<CoverageBoardCategoryViewModel>? _coverageBoardView;
    private bool _coverageBoardVisible;
    private bool _coverageBoardDirty;
    // True when every category must be read again; false when only categories marked stale (an ignore toggle) are.
    private bool _coverageBoardFullRefresh;
    private bool _coverageBoardReading;
    private long _coverageBoardVersion;
    private CancellationTokenSource? _coverageBoardReadCancellation;
    private CancellationTokenSource? _coverageBoardDebounce;
    private CoverageBarSegment? _coverageBoardSelection;
    private string _coverageBoardDetails = string.Empty;
    private string _coverageBoardStatus = string.Empty;
    private AsyncRelayCommand? _retryCoverageBoardSegmentCommand;
    private RelayCommand? _closeCoverageBoardDetailsCommand;
    private CoverageBarSegmentCommand? _selectCoverageBoardSegmentCommand;

    public ReadOnlyObservableCollection<CoverageBoardCategoryViewModel> CoverageBoardCategories => _coverageBoardView ??= new(_coverageBoard);
    public string CoverageBoardDetails { get => _coverageBoardDetails; private set => SetProperty(ref _coverageBoardDetails, value); }
    public bool HasCoverageBoardDetails => CoverageBoardDetails.Length > 0;
    public string CoverageBoardStatus { get => _coverageBoardStatus; private set => SetProperty(ref _coverageBoardStatus, value); }
    public string RetryCoverageBoardSegmentLabel => _coverageBoardSelection is { GroupIds.Count: > 1 } selected
        ? $"补查这段（{Math.Min(selected.GroupIds.Count, MaximumSelectedGroups)} 个会话）" : "补查这段";
    public Task CoverageBoardRefreshTask { get; private set; } = Task.CompletedTask;

    public AsyncRelayCommand RetryCoverageBoardSegmentCommand => _retryCoverageBoardSegmentCommand ??= new(
        () => _coverageBoardSelection is { } selected ? RetryCoverageBoardSegmentAsync(selected) : Task.CompletedTask,
        () => !_disposed && !_aiBusy && _coverageBoardSelection is { GroupIds.Count: > 0 } && _liveSession is IArchiveRefreshSession);
    public RelayCommand CloseCoverageBoardDetailsCommand => _closeCoverageBoardDetailsCommand ??= new(() => SelectCoverageBoardSegment(null));
    public System.Windows.Input.ICommand SelectCoverageBoardSegmentCommand => _selectCoverageBoardSegmentCommand ??= new CoverageBarSegmentCommand(SelectCoverageBoardSegment);

    /// <summary>全部选 / 全部清: every chat on the board, with the same limits as a category checkbox.</summary>
    public RelayCommand SelectAllCoverageBoardCommand => _selectAllCoverageBoardCommand ??= new(() =>
        SetConversationSelection(_coverageBoard.SelectMany(category => category.Rows).Select(row => row.Conversation).ToArray(), true));
    public RelayCommand ClearCoverageBoardSelectionCommand => _clearCoverageBoardSelectionCommand ??= new(() =>
        SetConversationSelection(_coverageBoard.SelectMany(category => category.Rows).Select(row => row.Conversation).ToArray(), false));
    private RelayCommand? _selectAllCoverageBoardCommand;
    private RelayCommand? _clearCoverageBoardSelectionCommand;

    /// <summary>The board reads coverage only while it is on screen.</summary>
    public bool IsCoverageBoardVisible
    {
        get => _coverageBoardVisible;
        set
        {
            if (!SetProperty(ref _coverageBoardVisible, value)) return;
            if (value)
            {
                RefreshCoverageBoardStructure();
                QueueCoverageBoardRefresh(scopeChanged: true);
            }
            else
            {
                _coverageBoardReadCancellation?.Cancel();
                _coverageBoardDebounce?.Cancel();
            }
        }
    }

    public void SelectCoverageBoardSegment(CoverageBarSegment? segment)
    {
        _coverageBoardSelection = segment;
        if (segment is null) CoverageBoardDetails = string.Empty;
        else
        {
            var start = TimeZoneInfo.ConvertTime(segment.StartUtc, TimeRange.DisplayTimeZone);
            var end = TimeZoneInfo.ConvertTime(segment.EndUtc, TimeRange.DisplayTimeZone);
            CoverageBoardDetails = $"{segment.Title}\n{start:MM-dd HH:mm} — {end:MM-dd HH:mm} · {segment.Label}\n{segment.Detail}";
        }
        OnPropertyChanged(nameof(HasCoverageBoardDetails));
        OnPropertyChanged(nameof(RetryCoverageBoardSegmentLabel));
        _retryCoverageBoardSegmentCommand?.NotifyCanExecuteChanged();
    }

    // Called with the composer's refresh triggers (source, range, interaction) and after grouping changes.
    private void QueueCoverageBoardRefresh(bool scopeChanged)
    {
        if (_disposed || _coverageSource is null || !_coverageBoardVisible) return;
        _coverageBoardDirty = true;
        _coverageBoardFullRefresh = true;
        if (scopeChanged)
        {
            _coverageBoardVersion++;
            _coverageBoardReadCancellation?.Cancel();
            _coverageBoardDebounce?.Cancel();
            SelectCoverageBoardSegment(null);
            foreach (var category in _coverageBoard) category.IsStale = true;
            ShowCoverageBoardPlaceholders();
        }
        if (TimeRange.IsTimelineInteracting) return;
        if (!_coverageBoardReading) CoverageBoardRefreshTask = RefreshCoverageBoardLoopAsync();
    }

    /// <summary>
    /// An ignore toggle changes which chats the category's summary bar counts: show that bar as loading and
    /// read the category again, leaving the other categories alone.
    /// </summary>
    private void QueueCoverageBoardCategoryRefresh(GroupOptionViewModel conversation)
    {
        if (_disposed || _coverageSource is null || !_coverageBoardVisible || !TimeRange.IsValid) return;
        var category = _coverageBoard.FirstOrDefault(item => item.Contains(conversation));
        if (category is null) return;
        category.IsStale = true;
        // Details of this category's summary, or of any block naming this chat, are about to change.
        if (_coverageBoardSelection is { } selected &&
            (category.Summary.Contains(selected) || selected.GroupIds.Contains(conversation.GroupId))) SelectCoverageBoardSegment(null);
        category.ShowSummaryPlaceholder(TimeRange.StartUtcInclusive, TimeRange.EndUtcExclusive, CoverageTimelineState.Loading,
            "正在重新读取这个分组的状态；读完前显示为加载中。");
        _coverageBoardDirty = true;
        if (TimeRange.IsTimelineInteracting) return;
        if (!_coverageBoardReading) CoverageBoardRefreshTask = RefreshCoverageBoardLoopAsync();
    }

    private void ShowCoverageBoardPlaceholders()
    {
        if (!TimeRange.IsValid)
        {
            CoverageBoardStatus = "请选择有效时间范围，查看各会话的收录状态";
            foreach (var category in _coverageBoard) category.ShowPlaceholder(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(1),
                CoverageTimelineState.Unknown, "时间范围无效");
            return;
        }
        if (_coverageSource is null)
        {
            // Nothing will be read, so nothing is loading.
            CoverageBoardStatus = "未连接 QQ 来源，暂无收录状态";
            foreach (var category in _coverageBoard) category.ShowPlaceholder(TimeRange.StartUtcInclusive, TimeRange.EndUtcExclusive,
                CoverageTimelineState.Unknown, "未连接 QQ 来源，暂无收录状态。");
            return;
        }
        CoverageBoardStatus = "正在读取各会话的状态…";
        foreach (var category in _coverageBoard.Where(item => item.IsStale))
            category.ShowPlaceholder(TimeRange.StartUtcInclusive, TimeRange.EndUtcExclusive, CoverageTimelineState.Loading,
                "正在读取这段时间的状态；读完前显示为加载中。");
    }

    private async Task RefreshCoverageBoardLoopAsync()
    {
        _coverageBoardReading = true;
        try
        {
            while (_coverageBoardDirty && !_disposed && _coverageBoardVisible)
            {
                if (TimeRange.IsTimelineInteracting) break;
                _coverageBoardDirty = false;
                using (var debounce = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
                {
                    _coverageBoardDebounce = debounce;
                    try { await Task.Delay(500, debounce.Token); }
                    catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested) { continue; }
                    finally { if (ReferenceEquals(_coverageBoardDebounce, debounce)) _coverageBoardDebounce = null; }
                }
                if (_disposed || !_coverageBoardVisible || TimeRange.IsTimelineInteracting || !TimeRange.IsValid) continue;
                _coverageBoardDirty = false;
                var full = _coverageBoardFullRefresh;
                _coverageBoardFullRefresh = false;
                var version = _coverageBoardVersion;
                var start = TimeRange.StartUtcInclusive;
                var end = TimeRange.EndUtcExclusive;
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                _coverageBoardReadCancellation = cancellation;
                var failed = 0;
                try
                {
                    // Expanded categories first: those are the bars the user is looking at.
                    foreach (var category in _coverageBoard.OrderBy(item => item.IsExpanded ? 0 : 1).ToArray())
                    {
                        // Hidden or re-scoped part-way through a pass: no further category is read.
                        cancellation.Token.ThrowIfCancellationRequested();
                        // After an ignore toggle only the stale categories are read again.
                        if (!full && !category.IsStale) continue;
                        var members = category.Rows.Take(MaximumSelectedGroups)
                            .Select(row => (row.Conversation.GroupId, row.Conversation.DisplayName)).ToArray();
                        if (members.Length == 0) continue;
                        var name = category.Category.Name;
                        var ignored = category.IgnoredGroupIds(MaximumSelectedGroups);
                        try
                        {
                            var snapshot = await _coverageSource!.ReadCoverageTimelineAsync(
                                new QueryScope(members.Select(member => member.GroupId), start, end),
                                CoverageTimelinePlanner.DisplayBucketCount, cancellation.Token);
                            var layout = await Task.Run(() => CoverageBoardRuns.Build(CoverageTimelinePlanner.Build(snapshot), name, members, ignored),
                                cancellation.Token);
                            cancellation.Token.ThrowIfCancellationRequested();
                            if (_disposed || version != _coverageBoardVersion) break;
                            // A change to the ignored chats during the read leaves this layout out of date: keep the
                            // category loading and read it again in the next pass.
                            if (!_coverageBoard.Contains(category)) continue;
                            if (ignored.SetEquals(category.IgnoredGroupIds(MaximumSelectedGroups))) category.Apply(layout);
                            else { category.IsStale = true; _coverageBoardDirty = true; }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception)
                        {
                            failed++;
                            if (version == _coverageBoardVersion)
                                category.ShowPlaceholder(start, end, CoverageTimelineState.Unknown, "状态暂未读取成功；灰色表示尚未核对，可稍后重试。");
                        }
                    }
                    if (!_disposed && version == _coverageBoardVersion)
                        CoverageBoardStatus = failed == 0 ? CoverageBoardScopeLabel(start, end) : $"{failed} 个分组的状态暂未读取成功，可稍后重试";
                }
                catch (OperationCanceledException) { }
                finally { if (ReferenceEquals(_coverageBoardReadCancellation, cancellation)) _coverageBoardReadCancellation = null; }
            }
        }
        catch (OperationCanceledException) { }
        finally { _coverageBoardReading = false; }
    }

    private string CoverageBoardScopeLabel(DateTimeOffset start, DateTimeOffset end)
    {
        var left = TimeZoneInfo.ConvertTime(start, TimeRange.DisplayTimeZone);
        var right = TimeZoneInfo.ConvertTime(end, TimeRange.DisplayTimeZone);
        return $"{left:MM-dd HH:mm} → {right:MM-dd HH:mm} · {_coverageBoard.Sum(item => item.Rows.Count)} 个会话 · 点色条查看详情";
    }

    /// <summary>Mirrors the grouping: one board category per non-empty category, in the grouping's order.</summary>
    private void RefreshCoverageBoardStructure()
    {
        if (!_groupingInitialized || !_coverageBoardVisible) return;
        var members = Groups.ToLookup(CategoryId, StringComparer.Ordinal);
        var desired = new List<CoverageBoardCategoryViewModel>();
        var changed = false;
        foreach (var category in ConversationCategoryChoices)
        {
            var list = members[category.Id].ToArray();
            if (list.Length == 0) continue;
            if (!_coverageBoardById.TryGetValue(category.Id, out var board) || !ReferenceEquals(board.Category, category))
                _coverageBoardById[category.Id] = board = new(category, list.Any(item => item.IsSelected),
                    SetCoverageBoardCategorySelection);
            if (board.SetMembers(list)) { board.IsStale = true; changed = true; }
            desired.Add(board);
        }
        foreach (var key in _coverageBoardById.Keys.Where(key => desired.All(item => item.Id != key)).ToArray()) _coverageBoardById.Remove(key);
        if (!_coverageBoard.SequenceEqual(desired))
        {
            _coverageBoard.Clear();
            foreach (var item in desired) _coverageBoard.Add(item);
        }
        if (!changed) return;
        ShowCoverageBoardPlaceholders();
        QueueCoverageBoardRefresh(false);
    }

    private void RefreshCoverageBoardSelection()
    {
        foreach (var category in _coverageBoard) category.RefreshSelection();
    }

    private void SetCoverageBoardCategorySelection(CoverageBoardCategoryViewModel category, bool selected) =>
        SetConversationSelection(category.Rows.Select(row => row.Conversation).ToArray(), selected);

    private Task RetryCoverageBoardSegmentAsync(CoverageBarSegment segment)
    {
        var version = _coverageBoardVersion;
        var exact = new QueryScope(segment.GroupIds.Take(MaximumSelectedGroups), segment.StartUtc, segment.EndUtc);
        return RetryCoverageRangeAsync(exact, () => version == _coverageBoardVersion);
    }
}
