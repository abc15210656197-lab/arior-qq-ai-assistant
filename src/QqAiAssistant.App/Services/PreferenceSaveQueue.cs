namespace QqAiAssistant.App.Services;

/// <summary>Serializes durable writes and coalesces pending updates for the same destination.</summary>
internal sealed class PreferenceSaveQueue<T>(Func<T, T, T> merge, Action<string, T> write)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PendingWrite> _pending = new(StringComparer.Ordinal);
    private KeyValuePair<string, PendingWrite>? _active;
    private Task? _worker;

    public Task Enqueue(string destination, T change)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(destination, out var pending))
                _pending.Add(destination, pending = new(change));
            else
                pending.Change = merge(pending.Change, change);

            _worker ??= Task.Run(WritePending);
            return pending.Completion.Task;
        }
    }

    public bool TryReadLatest(string destination, out T change)
    {
        lock (_gate)
        {
            if (_active is { } active && active.Key == destination)
            {
                change = _pending.TryGetValue(destination, out var next)
                    ? merge(active.Value.Change, next.Change) : active.Value.Change;
                return true;
            }
            if (_pending.TryGetValue(destination, out var pending))
            {
                change = pending.Change;
                return true;
            }
            change = default!;
            return false;
        }
    }

    public Task DrainAsync()
    {
        lock (_gate) return _worker ?? Task.CompletedTask;
    }

    private void WritePending()
    {
        while (true)
        {
            KeyValuePair<string, PendingWrite> batch;
            lock (_gate)
            {
                if (_pending.Count == 0)
                {
                    _worker = null;
                    return;
                }
                batch = _pending.First();
                _pending.Remove(batch.Key);
                _active = batch;
            }

            Exception? failure = null;
            try { write(batch.Key, batch.Value.Change); }
            catch (Exception error) { failure = error; }
            finally { lock (_gate) _active = null; }

            if (failure is null) batch.Value.Completion.SetResult();
            else batch.Value.Completion.SetException(failure);
        }
    }

    private sealed class PendingWrite(T change)
    {
        public T Change { get; set; } = change;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
