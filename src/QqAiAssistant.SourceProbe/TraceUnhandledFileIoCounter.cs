namespace QqAiAssistant.SourceProbe;

/// <summary>Numeric event metadata only; no event payload, path, or account information.</summary>
internal readonly record struct TraceUnhandledFileIoKind(
    Guid ProviderGuid, Guid TaskGuid, ushort EventId, byte Opcode);

internal sealed record TraceUnhandledFileIoCount(
    TraceUnhandledFileIoKind Kind, long AllEvents, long TreeEvents);

/// <summary>
/// Retains the first bounded set of unknown event kinds, without interpreting their meaning.
/// Overflow counts events, not distinct kinds; overflowing kinds are never retained or evicted in.
/// </summary>
internal sealed class TraceUnhandledFileIoCounter
{
    public const int MaximumKinds = 64;
    private readonly Dictionary<TraceUnhandledFileIoKind, Counts> _kinds = [];

    public TraceUnhandledFileIoCounter(int capacity = MaximumKinds)
    {
        if (capacity is < 1 or > MaximumKinds)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        Capacity = capacity;
    }

    public int Capacity { get; }
    public int RetainedKinds => _kinds.Count;
    public long AllEvents { get; private set; }
    public long TreeEvents { get; private set; }
    public long OverflowAllEvents { get; private set; }
    public long OverflowTreeEvents { get; private set; }

    public void Observe(TraceUnhandledFileIoKind kind, bool inTree)
    {
        AllEvents = Increment(AllEvents);
        if (inTree) TreeEvents = Increment(TreeEvents);

        if (!_kinds.TryGetValue(kind, out var counts))
        {
            if (_kinds.Count == Capacity)
            {
                OverflowAllEvents = Increment(OverflowAllEvents);
                if (inTree) OverflowTreeEvents = Increment(OverflowTreeEvents);
                return;
            }
            counts = new Counts();
            _kinds.Add(kind, counts);
        }

        counts.AllEvents = Increment(counts.AllEvents);
        if (inTree) counts.TreeEvents = Increment(counts.TreeEvents);
    }

    // Snapshots contain immutable copies, not the live mutable count objects.
    public IReadOnlyList<TraceUnhandledFileIoCount> Snapshot() => _kinds
        .OrderBy(entry => entry.Key.ProviderGuid)
        .ThenBy(entry => entry.Key.TaskGuid)
        .ThenBy(entry => entry.Key.EventId)
        .ThenBy(entry => entry.Key.Opcode)
        .Select(entry => new TraceUnhandledFileIoCount(
            entry.Key, entry.Value.AllEvents, entry.Value.TreeEvents))
        .ToArray();

    private static long Increment(long value) => value == long.MaxValue ? long.MaxValue : value + 1;

    private sealed class Counts
    {
        public long AllEvents { get; set; }
        public long TreeEvents { get; set; }
    }
}
