namespace QqAiAssistant.SourceProbe;

/// <summary>Only numeric FileKeys referenced by supported target-tree operations.</summary>
internal sealed class TargetTraceFileReferences(int capacity)
{
    private readonly HashSet<ulong> _keys = [];
    private readonly int _capacity = capacity is > 0 and <= 9750
        ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));

    public int Count => _keys.Count;
    public long LimitEvents { get; private set; }

    public bool Add(ulong fileKey)
    {
        if (fileKey == 0) return false;
        if (_keys.Contains(fileKey)) return true;
        if (_keys.Count >= _capacity) { LimitEvents++; return false; }
        return _keys.Add(fileKey);
    }

    public bool Contains(ulong fileKey) => fileKey != 0 && _keys.Contains(fileKey);
}

/// <summary>
/// Names remain bounded independently of the numeric reference set. FileKey and
/// FileObject are distinct namespaces even when ETW reports equal pointer values.
/// </summary>
internal sealed class TargetTraceFileNames(TargetTraceFileReferences references, int capacity)
{
    private readonly BoundedTraceMap<NameKey, string> _names = new(capacity is > 0 and <= 9750
        ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity)));

    public int Count => _names.Count;
    public long Evictions => _names.Evictions;

    public void RememberFileKey(ulong fileKey, string? name)
    {
        if (!references.Contains(fileKey)) return;
        Remember(new NameKey(NameKind.FileKey, fileKey), name);
    }

    public void ObserveCreate(ulong fileObject, string? name, bool belongsToTargetTree)
    {
        if (fileObject == 0) return;
        var key = new NameKey(NameKind.FileObject, fileObject);
        // An unrelated create can reuse an object address. Invalidate the old
        // name without retaining the unrelated name or borrowing its ownership.
        _names.Remove(key);
        if (belongsToTargetTree) Remember(key, name);
    }

    public string? Resolve(ulong fileKey, ulong fileObject)
    {
        // A nonzero key excluded by the reference cap must remain unmapped;
        // an object fallback must not conceal the excluded reference. A zero
        // FileKey can still use a name from an observed target create.
        if (fileKey != 0 && !references.Contains(fileKey)) return null;
        if (fileKey != 0 && _names.TryGet(new NameKey(NameKind.FileKey, fileKey), out var name)) return name;
        return fileObject != 0 && _names.TryGet(new NameKey(NameKind.FileObject, fileObject), out var objectName) ? objectName : null;
    }

    public void RemoveFileKey(ulong fileKey) => _names.Remove(new NameKey(NameKind.FileKey, fileKey));
    public void RemoveFileObject(ulong fileObject) => _names.Remove(new NameKey(NameKind.FileObject, fileObject));

    private void Remember(NameKey key, string? name)
    {
        // An observed but unusable replacement must not leave an older name.
        _names.Remove(key);
        if (!string.IsNullOrWhiteSpace(name) && name.Length <= 2048) _names.Set(key, name);
    }

    private enum NameKind { FileKey, FileObject }
    private readonly record struct NameKey(NameKind Kind, ulong Value);
}

/// <summary>Identical bounded ownership fallback for both file-operation passes.</summary>
internal sealed class TraceThreadOwners(int capacity)
{
    private readonly BoundedTraceMap<int, int> _owners = new(capacity is > 0 and <= 32768
        ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity)));

    public long Evictions => _owners.Evictions;

    public void Start(int threadId, int processId)
    {
        if (threadId <= 0) return;
        // Invalid replacement metadata must not reuse a previous thread owner.
        _owners.Remove(threadId);
        if (processId > 0) _owners.Set(threadId, processId);
    }

    public void Stop(int threadId) => _owners.Remove(threadId);

    public int Owner(int processId, int threadId) => processId > 0
        ? processId : _owners.TryGet(threadId, out var owner) ? owner : -1;
}
