namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed record AcademicUndoState(
    bool CanUndo,
    bool CanRedo,
    string? UndoLabel,
    string? RedoLabel);

public sealed partial class AcademicWorkflowStore
{
    private const int MaximumUndoHistory = 40;
    private readonly List<UndoRecord> _undoStack = [];
    private readonly List<UndoRecord> _redoStack = [];

    private sealed record ItemDelta(string Id, AcademicItem? Before, AcademicItem? After);
    private sealed record KnowledgeDelta(string Id, AcademicKnowledgeCard? Before, AcademicKnowledgeCard? After);
    private sealed record FragmentDelta(string Id, AcademicOpenFragment? Before, AcademicOpenFragment? After);

    private sealed record UndoRecord(
        string Label,
        ItemDelta[] Items,
        KnowledgeDelta[] Knowledge,
        FragmentDelta[] Fragments);

    public AcademicUndoState GetUndoState()
    {
        lock (_sync)
        {
            return new AcademicUndoState(
                CanUndo: _undoStack.Count > 0,
                CanRedo: _redoStack.Count > 0,
                UndoLabel: _undoStack.Count > 0 ? _undoStack[^1].Label : null,
                RedoLabel: _redoStack.Count > 0 ? _redoStack[^1].Label : null);
        }
    }

    /// <summary>
    /// Executes a user-initiated store mutation and captures a compact delta of changed items, knowledge cards,
    /// and open fragments so Undo/Redo never overwrites newer background QQ extractions or ledger runs.
    /// </summary>
    internal void RecordUserChange(string label, Action mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        lock (_sync)
        {
            var beforeItems = _state.Items;
            var beforeKnowledge = _state.KnowledgeCards ?? [];
            var beforeFragments = _state.OpenFragments ?? [];

            mutation();

            var itemDeltas = DiffById(beforeItems, _state.Items, item => item.Id,
                static (id, before, after) => new ItemDelta(id, before, after));
            var knowledgeDeltas = DiffById(beforeKnowledge, _state.KnowledgeCards ?? [], card => card.Id,
                static (id, before, after) => new KnowledgeDelta(id, before, after));
            var fragmentDeltas = DiffById(beforeFragments, _state.OpenFragments ?? [], frag => frag.Id,
                static (id, before, after) => new FragmentDelta(id, before, after));

            if (itemDeltas.Length == 0 && knowledgeDeltas.Length == 0 && fragmentDeltas.Length == 0)
                return;

            _undoStack.Add(new UndoRecord(label, itemDeltas, knowledgeDeltas, fragmentDeltas));
            if (_undoStack.Count > MaximumUndoHistory)
                _undoStack.RemoveAt(0);
            _redoStack.Clear();
        }
    }

    public string? Undo()
    {
        lock (_sync)
        {
            if (_undoStack.Count == 0) return null;
            var record = _undoStack[^1];
            _undoStack.RemoveAt(_undoStack.Count - 1);

            ApplyRecord(record, undo: true);

            _redoStack.Add(record);
            if (_redoStack.Count > MaximumUndoHistory)
                _redoStack.RemoveAt(0);
            return record.Label;
        }
    }

    public string? Redo()
    {
        lock (_sync)
        {
            if (_redoStack.Count == 0) return null;
            var record = _redoStack[^1];
            _redoStack.RemoveAt(_redoStack.Count - 1);

            ApplyRecord(record, undo: false);

            _undoStack.Add(record);
            if (_undoStack.Count > MaximumUndoHistory)
                _undoStack.RemoveAt(0);
            return record.Label;
        }
    }

    private void ApplyRecord(UndoRecord record, bool undo)
    {
        var next = _state;
        if (record.Items.Length > 0)
        {
            var items = next.Items.ToList();
            foreach (var delta in record.Items)
            {
                var target = undo ? delta.Before : delta.After;
                var idx = items.FindIndex(item => string.Equals(item.Id, delta.Id, StringComparison.Ordinal));
                if (target is null)
                {
                    if (idx >= 0) items.RemoveAt(idx);
                }
                else if (idx >= 0)
                {
                    items[idx] = target;
                }
                else
                {
                    items.Add(target);
                }
            }
            next = next with { Items = items.ToArray() };
        }

        if (record.Knowledge.Length > 0)
        {
            var cards = (next.KnowledgeCards ?? []).ToList();
            foreach (var delta in record.Knowledge)
            {
                var target = undo ? delta.Before : delta.After;
                var idx = cards.FindIndex(card => string.Equals(card.Id, delta.Id, StringComparison.Ordinal));
                if (target is null)
                {
                    if (idx >= 0) cards.RemoveAt(idx);
                }
                else if (idx >= 0)
                {
                    cards[idx] = target;
                }
                else
                {
                    cards.Add(target);
                }
            }
            next = next with { KnowledgeCards = cards.Count == 0 ? null : cards.ToArray() };
        }

        if (record.Fragments.Length > 0)
        {
            var fragments = (next.OpenFragments ?? []).ToList();
            foreach (var delta in record.Fragments)
            {
                var target = undo ? delta.Before : delta.After;
                var idx = fragments.FindIndex(frag => string.Equals(frag.Id, delta.Id, StringComparison.Ordinal));
                if (target is null)
                {
                    if (idx >= 0) fragments.RemoveAt(idx);
                }
                else if (idx >= 0)
                {
                    fragments[idx] = target;
                }
                else
                {
                    fragments.Add(target);
                }
            }
            next = next with { OpenFragments = fragments.Count == 0 ? null : fragments.ToArray() };
        }

        Persist(next);
    }

    private static TDelta[] DiffById<TItem, TDelta>(
        IReadOnlyList<TItem> before,
        IReadOnlyList<TItem> after,
        Func<TItem, string> getId,
        Func<string, TItem?, TItem?, TDelta> create)
        where TItem : class
    {
        var beforeMap = new Dictionary<string, TItem>(before.Count, StringComparer.Ordinal);
        foreach (var b in before) beforeMap[getId(b)] = b;

        var afterMap = new Dictionary<string, TItem>(after.Count, StringComparer.Ordinal);
        foreach (var a in after) afterMap[getId(a)] = a;

        var deltas = new List<TDelta>();
        foreach (var (id, b) in beforeMap)
        {
            if (!afterMap.TryGetValue(id, out var a))
                deltas.Add(create(id, b, null));
            else if (!Equals(b, a))
                deltas.Add(create(id, b, a));
        }
        foreach (var (id, a) in afterMap)
        {
            if (!beforeMap.ContainsKey(id))
                deltas.Add(create(id, null, a));
        }
        return deltas.ToArray();
    }
}
