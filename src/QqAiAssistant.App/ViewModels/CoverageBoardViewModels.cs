using System.Collections.ObjectModel;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.ViewModels;

/// <summary>One coloured run of a bar: adjacent buckets that share a state, with the conversations it covers.</summary>
public sealed record CoverageBarSegment(DateTimeOffset StartUtc, DateTimeOffset EndUtc, CoverageTimelineState State,
    string Title, IReadOnlyList<string> GroupIds, string Detail)
{
    public string Label => CoverageTimelinePlanner.Label(State);
}

/// <summary>A conversation category in the 时间与补查 board: a summary bar, and one bar per chat when expanded.</summary>
public sealed class CoverageBoardCategoryViewModel : ObservableObject
{
    private readonly Action<CoverageBoardCategoryViewModel, bool> _select;
    private readonly ObservableCollection<CoverageBoardRowViewModel> _rows = [];
    private IReadOnlyList<CoverageBarSegment> _summary = [];
    private bool _isExpanded;
    private int _selectedCount;

    internal CoverageBoardCategoryViewModel(ConversationCategoryViewModel category, bool expanded,
        Action<CoverageBoardCategoryViewModel, bool> select)
    {
        Category = category;
        _isExpanded = expanded;
        _select = select;
        Rows = new(_rows);
        ToggleSelectionCommand = new(() =>
        {
            // Chats left out of bulk selection never join a select-all, so "all selected" means all the others:
            // once they are, the click clears instead of repeating a select-all that changes nothing.
            _select(this, _rows.Any(row => !row.Conversation.IsSelected && !row.Conversation.IsBulkSelectionIgnored));
            // The checkbox has already toggled itself; restate the actual state.
            OnPropertyChanged(nameof(SelectionState));
        });
    }

    public ConversationCategoryViewModel Category { get; }
    public string Id => Category.Id;
    public ReadOnlyObservableCollection<CoverageBoardRowViewModel> Rows { get; }
    public IReadOnlyList<CoverageBarSegment> Summary { get => _summary; private set => SetProperty(ref _summary, value); }
    internal bool IsStale { get; set; } = true;

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    public string SelectionSummary => $"已选 {_selectedCount}/{_rows.Count}";

    /// <summary>Checked when every chat here is selected, unchecked when none is, mixed otherwise.</summary>
    public bool? SelectionState => _selectedCount == 0 ? false : _selectedCount >= _rows.Count ? true : null;

    /// <summary>The category checkbox: selects every selectable chat unless all already are, then clears them.</summary>
    public RelayCommand ToggleSelectionCommand { get; }

    internal IReadOnlyList<string> GroupIds => _rows.Select(row => row.Conversation.GroupId).ToArray();

    /// <summary>Updates the members in place; returns true when the set of chats changed.</summary>
    /// <remarks>Rows keep their order: a chat moving up the sidebar after a new message does not rebuild or reorder the board.</remarks>
    internal bool SetMembers(IReadOnlyList<GroupOptionViewModel> members)
    {
        var wanted = members.ToHashSet();
        var changed = false;
        for (var index = _rows.Count - 1; index >= 0; index--)
            if (!wanted.Contains(_rows[index].Conversation)) { _rows.RemoveAt(index); changed = true; }
        var present = _rows.Select(row => row.Conversation).ToHashSet();
        foreach (var member in members.Where(member => !present.Contains(member)))
        {
            _rows.Add(new CoverageBoardRowViewModel(member));
            changed = true;
        }
        RefreshSelection();
        return changed;
    }

    internal void RefreshSelection()
    {
        var selected = _rows.Count(row => row.Conversation.IsSelected);
        if (selected == _selectedCount && _rows.Count > 0) { OnPropertyChanged(nameof(SelectionSummary)); return; }
        _selectedCount = selected;
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(SelectionState));
    }

    /// <summary>Shows every bar of this category as one placeholder run until its read completes.</summary>
    internal void ShowPlaceholder(DateTimeOffset start, DateTimeOffset end, CoverageTimelineState state, string reason)
    {
        ShowSummaryPlaceholder(start, end, state, reason);
        foreach (var row in _rows)
            row.Segments = [new(start, end, state, row.Conversation.DisplayName, [row.Conversation.GroupId], reason)];
    }

    /// <summary>Shows only the summary bar as one placeholder run; the chats' own bars stay as they are.</summary>
    /// <remarks>Like the built summary, it names only chats that are not ignored, so a retry from it skips them.</remarks>
    internal void ShowSummaryPlaceholder(DateTimeOffset start, DateTimeOffset end, CoverageTimelineState state, string reason) =>
        Summary = [new(start, end, state, Category.Name,
            _rows.Where(row => !row.Conversation.IsBulkSelectionIgnored).Select(row => row.Conversation.GroupId).ToArray(), reason)];

    /// <summary>Ids of the chats left out of bulk selection among the first <paramref name="limit"/> rows (the ones a read covers).</summary>
    internal HashSet<string> IgnoredGroupIds(int limit) => _rows.Take(limit)
        .Where(row => row.Conversation.IsBulkSelectionIgnored).Select(row => row.Conversation.GroupId).ToHashSet(StringComparer.Ordinal);

    internal bool Contains(GroupOptionViewModel conversation) => _rows.Any(row => ReferenceEquals(row.Conversation, conversation));

    internal void Apply(CoverageBoardLayout layout)
    {
        IsStale = false;
        Summary = layout.Summary;
        foreach (var row in _rows)
            if (layout.Rows.TryGetValue(row.Conversation.GroupId, out var segments)) row.Segments = segments;
    }
}

public sealed class CoverageBoardRowViewModel(GroupOptionViewModel conversation) : ObservableObject
{
    private IReadOnlyList<CoverageBarSegment> _segments = [];
    public GroupOptionViewModel Conversation { get; } = conversation;
    public IReadOnlyList<CoverageBarSegment> Segments { get => _segments; internal set => SetProperty(ref _segments, value); }
}

internal sealed record CoverageBoardLayout(IReadOnlyList<CoverageBarSegment> Summary,
    IReadOnlyDictionary<string, IReadOnlyList<CoverageBarSegment>> Rows);

/// <summary>Merges the planner's buckets into runs, so a bar is a few blocks rather than 144 slivers.</summary>
internal static class CoverageBoardRuns
{
    /// <param name="excluded">Chats left out of the summary bar (ignored chats); they still get their own bar.</param>
    internal static CoverageBoardLayout Build(IReadOnlyList<CoverageTimelineSegment> segments, string name,
        IReadOnlyList<(string GroupId, string DisplayName)> members, IReadOnlySet<string>? excluded = null)
    {
        var indexed = segments.Select(segment => segment.Conversations
            .GroupBy(item => item.ScopeKey, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal)).ToArray();
        var ids = members.Select(member => member.GroupId).ToArray();
        var rows = members.ToDictionary(member => member.GroupId,
            member => ForConversation(segments, indexed, member.GroupId, member.DisplayName), StringComparer.Ordinal);
        return new(Summary(segments, indexed, name, ids, excluded ?? new HashSet<string>()), rows);
    }

    private static IReadOnlyList<CoverageBarSegment> ForConversation(IReadOnlyList<CoverageTimelineSegment> segments,
        IReadOnlyList<Dictionary<string, CoverageTimelineConversationStatus>> indexed, string id, string displayName)
    {
        var runs = new List<CoverageBarSegment>();
        var index = 0;
        while (index < segments.Count)
        {
            var first = indexed[index].GetValueOrDefault(id);
            var state = first?.State ?? CoverageTimelineState.Unknown;
            var end = index + 1;
            var archived = first?.ArchivedMessages ?? 0;
            while (end < segments.Count && (indexed[end].GetValueOrDefault(id)?.State ?? CoverageTimelineState.Unknown) == state)
            {
                archived += indexed[end].GetValueOrDefault(id)?.ArchivedMessages ?? 0;
                end++;
            }
            var reason = first?.Reason is { Length: > 0 } text ? text : CoverageTimelinePlanner.Label(state);
            if (state == CoverageTimelineState.RequestFinished)
            {
                // A single green run can cover a later bucket with a separate integrity or retry warning.
                var reasons = Enumerable.Range(index, end - index)
                    .SelectMany(position => indexed[position].GetValueOrDefault(id)?.Reason.Split('\n',
                        StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [])
                    .Distinct(StringComparer.Ordinal).ToArray();
                if (reasons.Length > 0) reason = string.Join("\n", reasons);
            }
            runs.Add(new(segments[index].StartUtc, segments[end - 1].EndUtc, state, displayName, [id], $"{reason}\n本段归档 {archived} 条"));
            index = end;
        }
        return runs;
    }

    private static IReadOnlyList<CoverageBarSegment> Summary(IReadOnlyList<CoverageTimelineSegment> segments,
        IReadOnlyList<Dictionary<string, CoverageTimelineConversationStatus>> indexed, string name, IReadOnlyList<string> allIds,
        IReadOnlySet<string> excluded)
    {
        var runs = new List<CoverageBarSegment>();
        var ids = excluded.Count == 0 ? allIds : allIds.Where(id => !excluded.Contains(id)).ToArray();
        var ignored = allIds.Count - ids.Count;
        var title = ignored == 0 ? $"{name} · {ids.Count} 个会话" : $"{name} · {ids.Count} 个会话（已忽略 {ignored} 个）";
        if (segments.Count == 0) return runs;
        if (ids.Count == 0)
        {
            runs.Add(new(segments[0].StartUtc, segments[^1].EndUtc, CoverageTimelineState.Unknown, title, ids,
                "这个分组里的会话都已忽略，不计入这条总览；各会话自己的色条仍可查看。"));
            return runs;
        }
        // Without ignored chats the planner's own aggregate applies; with them the state is recomputed from the rest.
        CoverageTimelineState StateAt(int position) => ignored == 0 ? segments[position].State : Effective(indexed[position], ids);
        var index = 0;
        while (index < segments.Count)
        {
            var state = StateAt(index);
            var end = index + 1;
            while (end < segments.Count && StateAt(end) == state) end++;
            // Each chat counts once, by its least settled state across the run.
            var counts = ids.Select(id =>
                {
                    var states = Enumerable.Range(index, end - index).Select(position => indexed[position].GetValueOrDefault(id))
                        .OfType<CoverageTimelineConversationStatus>().ToArray();
                    return states.Length == 0 ? CoverageTimelineState.Unknown : CoverageTimelinePlanner.Aggregate(states);
                })
                .GroupBy(item => item).OrderBy(group => Order(group.Key))
                .Select(group => $"{CoverageTimelinePlanner.Label(group.Key)} {group.Count()}");
            runs.Add(new(segments[index].StartUtc, segments[end - 1].EndUtc, state, title, ids, string.Join("\n", counts)));
            index = end;
        }
        return runs;
    }

    private static CoverageTimelineState Effective(Dictionary<string, CoverageTimelineConversationStatus> bucket, IReadOnlyList<string> ids)
    {
        var states = ids.Select(id => bucket.GetValueOrDefault(id)).OfType<CoverageTimelineConversationStatus>().ToArray();
        return states.Length == 0 ? CoverageTimelineState.Unknown : CoverageTimelinePlanner.Aggregate(states);
    }

    private static int Order(CoverageTimelineState state) => state switch
    {
        CoverageTimelineState.Failed => 0, CoverageTimelineState.Synchronizing => 1, CoverageTimelineState.NeedsContinuation => 2,
        CoverageTimelineState.Loading => 3, CoverageTimelineState.Unknown => 4, CoverageTimelineState.Archived => 5, _ => 6
    };
}

/// <summary>Hands a clicked bar block to the board.</summary>
internal sealed class CoverageBarSegmentCommand(Action<CoverageBarSegment> execute) : System.Windows.Input.ICommand
{
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => parameter is CoverageBarSegment;
    public void Execute(object? parameter) { if (parameter is CoverageBarSegment segment) execute(segment); }
}
