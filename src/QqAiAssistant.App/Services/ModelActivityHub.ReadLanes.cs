using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services;

public sealed record ModelActivityReadLane(string NodeKey, int Number, string? CallId);

public sealed partial class ModelActivityHub
{
    private const int ReadLaneCount = 3;
    private static readonly AsyncLocal<ReadLaneLease?> CurrentReadLane = new();
    private readonly List<ReadRun> _readRuns = [];
    private readonly Dictionary<CallEntry, ReadLaneLease> _readLaneCalls = [];

    internal ReadRun BeginReadRun()
    {
        var run = new ReadRun(this);
        lock (_gate) _readRuns.Add(run);
        return run;
    }

    private void TrackReadLaneCall(CallEntry entry)
    {
        if (entry.CallKind is not (TokenAuditCallKind.ChatFullReadExtraction or TokenAuditCallKind.ChatFullReadQuoteRepair) ||
            CurrentReadLane.Value is not { } lane || !_readRuns.Contains(lane.Run) ||
            !ReferenceEquals(lane.Run.Occupants[lane.Index], lane))
            return;

        _readLaneCalls.Add(entry, lane);
        lane.Calls.Add(entry);
        lane.Run.HasSplit |= lane.Run.Occupants.All(occupant => occupant is { Calls.Count: > 0 });
    }

    private void ForgetReadLaneCall(CallEntry entry)
    {
        if (_readLaneCalls.Remove(entry, out var lane)) lane.Calls.Remove(entry);
    }

    private ModelActivityReadLane[] CaptureReadLanes() =>
        _readRuns.Where(run => run.HasSplit).SelectMany(run => run.Keys.Select((key, index) =>
            new ModelActivityReadLane(key, index + 1, run.Occupants[index]?.Calls.FirstOrDefault()?.CallId))).ToArray();

    internal sealed class ReadRun(ModelActivityHub hub) : IDisposable
    {
        internal readonly string[] Keys = CreateKeys();
        internal readonly ReadLaneLease?[] Occupants = new ReadLaneLease?[ReadLaneCount];
        internal bool HasSplit;

        private static string[] CreateKeys()
        {
            var id = Guid.NewGuid().ToString("N");
            return Enumerable.Range(1, ReadLaneCount).Select(number => $"Chat:read:{id}:{number}").ToArray();
        }

        internal IDisposable? EnterLane()
        {
            lock (hub._gate)
            {
                if (!hub._readRuns.Contains(this)) return null;
                var index = Array.IndexOf(Occupants, null);
                if (index < 0) return null;

                var lane = new ReadLaneLease(hub, this, index, CurrentReadLane.Value);
                Occupants[index] = lane;
                CurrentReadLane.Value = lane;
                return lane;
            }
        }

        public void Dispose()
        {
            lock (hub._gate)
            {
                if (!hub._readRuns.Remove(this) || !HasSplit) return;
                hub._version++;
            }
            hub.RaiseChanged();
        }
    }

    internal sealed class ReadLaneLease(ModelActivityHub hub, ReadRun run, int index, ReadLaneLease? previous) : IDisposable
    {
        internal ReadRun Run => run;
        internal int Index => index;
        internal List<CallEntry> Calls { get; } = [];

        public void Dispose()
        {
            if (ReferenceEquals(CurrentReadLane.Value, this)) CurrentReadLane.Value = previous;
            lock (hub._gate)
            {
                if (!ReferenceEquals(run.Occupants[index], this)) return;
                run.Occupants[index] = null;
                if (!run.HasSplit || Calls.Count == 0) return;
                hub._version++;
            }
            hub.RaiseChanged();
        }
    }
}
