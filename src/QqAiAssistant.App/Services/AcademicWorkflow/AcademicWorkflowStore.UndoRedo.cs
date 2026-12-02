using System.Text.Json;
using System.Text.Json.Nodes;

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

    private sealed record RecordDelta<T>(string Id, T? Before, T? After) where T : class;

    private sealed record UndoRecord(
        string Label,
        RecordDelta<AcademicItem>[] Items,
        RecordDelta<AcademicKnowledgeCard>[] Knowledge,
        RecordDelta<AcademicOpenFragment>[] Fragments);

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

            var itemDeltas = DiffById(beforeItems, _state.Items, item => item.Id);
            var knowledgeDeltas = DiffById(beforeKnowledge, _state.KnowledgeCards ?? [], card => card.Id);
            var fragmentDeltas = DiffById(beforeFragments, _state.OpenFragments ?? [], frag => frag.Id);

            if (itemDeltas.Length == 0 && knowledgeDeltas.Length == 0 && fragmentDeltas.Length == 0)
                return;

            _undoStack.Add(new UndoRecord(label, itemDeltas, knowledgeDeltas, fragmentDeltas));
            if (_undoStack.Count > MaximumUndoHistory)
                _undoStack.RemoveAt(0);
            _redoStack.Clear();
        }
    }

    public string? Undo() => MoveHistory(_undoStack, _redoStack, undo: true);

    public string? Redo() => MoveHistory(_redoStack, _undoStack, undo: false);

    private string? MoveHistory(List<UndoRecord> from, List<UndoRecord> to, bool undo)
    {
        lock (_sync)
        {
            if (from.Count == 0) return null;
            var record = from[^1];
            var next = _state;
            if (record.Items.Length > 0)
            {
                var items = ApplyDeltas(next.Items, record.Items, item => item.Id, undo);
                if (items.Length > MaximumItems || !Unique(items.Select(item => item.Id)) ||
                    items.Any(item => !ValidItemDisposition(item) || !ValidRegistration(item.Value) ||
                        !ValidStoredProposalReview(item) || !ValidStandaloneReview(item.StandaloneReview)))
                    throw HistoryConflict();
                next = next with { Items = items };
            }
            if (record.Knowledge.Length > 0)
            {
                var cards = ApplyDeltas(next.KnowledgeCards ?? [], record.Knowledge, card => card.Id, undo);
                if (cards.Length > MaximumKnowledgeCards || cards.Any(card => !card.IsValid) ||
                    !Unique(cards.Select(card => card.Id))) throw HistoryConflict();
                next = next with { KnowledgeCards = cards.Length == 0 ? null : cards };
            }
            if (record.Fragments.Length > 0)
            {
                var fragments = ApplyDeltas(next.OpenFragments ?? [], record.Fragments, fragment => fragment.Id, undo);
                if (!ValidOpenFragments(fragments) || !Unique(fragments.Select(fragment => fragment.Source.MessageId)) ||
                    fragments.GroupBy(fragment => fragment.Source.GroupId).Any(group => group.Count() > MaximumOpenFragmentsPerGroup))
                    throw HistoryConflict();
                next = next with { OpenFragments = fragments.Length == 0 ? null : fragments };
            }

            Persist(next);
            from.RemoveAt(from.Count - 1);
            to.Add(record);
            return record.Label;
        }
    }

    private static T[] ApplyDeltas<T>(T[] rows, RecordDelta<T>[] deltas, Func<T, string> getId, bool undo)
        where T : class
    {
        var updated = rows.ToList();
        foreach (var delta in deltas)
        {
            var expected = undo ? delta.After : delta.Before;
            var target = undo ? delta.Before : delta.After;
            var index = updated.FindIndex(row => getId(row) == delta.Id);
            var current = index < 0 ? null : updated[index];
            if (!Equals(current, expected))
                target = MergeHistoryChange(current, expected, target);

            if (target is null) updated.RemoveAt(index);
            else if (index < 0) updated.Add(target);
            else updated[index] = target;
        }
        return updated.ToArray();
    }

    // Compare persisted fields structurally: reopened collections and copied evidence can have different references.
    // Keep nested records and arrays atomic so restoring an older schedule cannot splice parts of two schedules.
    private static T? MergeHistoryChange<T>(T? current, T? expected, T? target) where T : class
    {
        var live = JsonSerializer.SerializeToNode(current, JsonOptions);
        var prior = JsonSerializer.SerializeToNode(expected, JsonOptions);
        if (JsonNode.DeepEquals(live, prior)) return target;
        if (live is not JsonObject merged || prior is not JsonObject original || target is null)
            throw HistoryConflict();

        var desired = JsonSerializer.SerializeToNode(target, JsonOptions)!.AsObject();
        foreach (var field in original.Select(pair => pair.Key).Union(desired.Select(pair => pair.Key)))
        {
            if (JsonNode.DeepEquals(original[field], desired[field])) continue;
            if (!JsonNode.DeepEquals(merged[field], original[field])) throw HistoryConflict();
            if (desired.TryGetPropertyValue(field, out var value)) merged[field] = value?.DeepClone();
            else merged.Remove(field);
        }
        return merged.Deserialize<T>(JsonOptions) ?? throw HistoryConflict();
    }

    private static InvalidOperationException HistoryConflict() =>
        new("这条记录已发生新的变更，本次撤销或重做未执行，以保留最新内容。");

    private static RecordDelta<TItem>[] DiffById<TItem>(
        IReadOnlyList<TItem> before,
        IReadOnlyList<TItem> after,
        Func<TItem, string> getId)
        where TItem : class
    {
        var beforeMap = new Dictionary<string, TItem>(before.Count, StringComparer.Ordinal);
        foreach (var b in before) beforeMap[getId(b)] = b;

        var afterMap = new Dictionary<string, TItem>(after.Count, StringComparer.Ordinal);
        foreach (var a in after) afterMap[getId(a)] = a;

        var deltas = new List<RecordDelta<TItem>>();
        foreach (var (id, b) in beforeMap)
        {
            if (!afterMap.TryGetValue(id, out var a))
                deltas.Add(new(id, b, null));
            else if (!Equals(b, a))
                deltas.Add(new(id, b, a));
        }
        foreach (var (id, a) in afterMap)
        {
            if (!beforeMap.ContainsKey(id))
                deltas.Add(new(id, null, a));
        }
        return deltas.ToArray();
    }
}
