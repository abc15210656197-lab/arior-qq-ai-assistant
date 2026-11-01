namespace QqAiAssistant.SourceProbe;

/// <summary>PID lifetimes prevent an unrelated reused PID from inheriting the tested tree.</summary>
internal sealed class TraceProcessCatalog(int maximumInstances = 10000)
{
    private readonly List<ProcessInstance> _instances = [];
    private readonly Dictionary<int, ProcessInstance> _active = [];
    private readonly Dictionary<int, List<ProcessInstance>> _byPid = [];

    public long LimitEvents { get; private set; }
    public int RootInstances { get; private set; }
    public int TreeInstances { get; private set; }
    public bool RootWasRundownOnly { get; private set; }

    public void Start(int pid, int parentPid, double time, bool rundown)
    {
        if (pid <= 0) return;
        if (rundown && _active.ContainsKey(pid)) return;
        if (_active.Remove(pid, out var previous)) previous.End = Math.Min(previous.End, time);
        if (_instances.Count == maximumInstances) { LimitEvents++; return; }
        var instance = new ProcessInstance(pid, parentPid, rundown ? 0 : time, rundown);
        _instances.Add(instance);
        _active[pid] = instance;
        if (!_byPid.TryGetValue(pid, out var list)) _byPid[pid] = list = [];
        list.Add(instance);
    }

    public void Stop(int pid, double time)
    {
        if (_active.Remove(pid, out var instance)) instance.End = time;
    }

    public bool SelectTree(int rootPid)
    {
        var roots = _instances.Where(instance => instance.Pid == rootPid).ToArray();
        RootInstances = roots.Length;
        if (roots.Length != 1) return false;
        roots[0].Included = true;
        RootWasRundownOnly = roots[0].Rundown;
        // A child must have started during its parent's observed lifetime.
        // Rundown-only children have an unknown start and are not guessed into
        // a parent that started after the trace began.
        var pending = new Queue<ProcessInstance>();
        pending.Enqueue(roots[0]);
        while (pending.TryDequeue(out var parent))
        {
            foreach (var child in _instances)
            {
                if (child.Included || child.ParentPid != parent.Pid || child.Start < parent.Start || child.Start > parent.End) continue;
                child.Included = true;
                pending.Enqueue(child);
            }
        }
        TreeInstances = _instances.Count(instance => instance.Included);
        return true;
    }

    public bool Contains(int pid, double time) => _byPid.TryGetValue(pid, out var instances) &&
        instances.Any(instance => instance.Included && time >= instance.Start && time < instance.End);

    private sealed class ProcessInstance(int pid, int parentPid, double start, bool rundown)
    {
        public int Pid { get; } = pid;
        public int ParentPid { get; } = parentPid;
        public double Start { get; } = start;
        public double End { get; set; } = double.PositiveInfinity;
        public bool Rundown { get; } = rundown;
        public bool Included { get; set; }
    }
}
