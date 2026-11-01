using System.Diagnostics;

namespace QqAiAssistant.App.Services;

/// <summary>
/// Coalesces display-only snapshot requests. It never handles source messages,
/// ingestion, authorization, or history-completion evidence.
/// </summary>
public sealed class CatalogPublishCoalescer<T>
{
    private readonly Lock _sync = new();
    private readonly Func<T> _readSnapshot;
    private readonly Action<Action> _dispatch;
    private readonly Action<T> _publish;
    private readonly Action _reportError;
    private readonly CancellationToken _lifetime;
    private readonly Func<TimeSpan> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly TimeSpan _minimumInterval;
    private TaskCompletionSource<bool> _pulse = NewPulse();
    private Task _completion = Task.CompletedTask;
    private bool _started;
    private long _requestedVersion;
    private long _readVersion;
    private bool _hasRead;
    private TimeSpan _lastReadFinished;
    private bool _uiQueued;
    private bool _hasUiValue;
    private T? _uiValue;

    public CatalogPublishCoalescer(Func<T> readSnapshot, Action<Action> dispatch, Action<T> publish,
        Action reportError, CancellationToken lifetime, TimeSpan? minimumInterval = null,
        Func<TimeSpan>? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _readSnapshot = readSnapshot ?? throw new ArgumentNullException(nameof(readSnapshot));
        _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
        _publish = publish ?? throw new ArgumentNullException(nameof(publish));
        _reportError = reportError ?? throw new ArgumentNullException(nameof(reportError));
        _lifetime = lifetime;
        _minimumInterval = minimumInterval ?? TimeSpan.FromMilliseconds(500);
        if (_minimumInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(minimumInterval));
        var origin = Stopwatch.GetTimestamp();
        _clock = clock ?? (() => Stopwatch.GetElapsedTime(origin));
        _delay = delay ?? ((duration, token) => Task.Delay(duration, token));
    }

    public Task Completion { get { lock (_sync) return _completion; } }

    /// <summary>Force callers still share the same display-only throttle and single pump.</summary>
    public void Request()
    {
        TaskCompletionSource<bool> pulse;
        lock (_sync)
        {
            if (_lifetime.IsCancellationRequested) return;
            _requestedVersion++;
            pulse = _pulse;
            if (!_started)
            {
                _started = true;
                _completion = Task.Run(PumpAsync);
            }
        }
        pulse.TrySetResult(true);
    }

    private async Task PumpAsync()
    {
        while (true)
        {
            try
            {
                _lifetime.ThrowIfCancellationRequested();
                Task? pulse = null;
                TimeSpan wait = TimeSpan.Zero;
                lock (_sync)
                {
                    if (_readVersion == _requestedVersion)
                    {
                        if (_pulse.Task.IsCompleted) _pulse = NewPulse();
                        pulse = _pulse.Task;
                    }
                    else if (_hasRead)
                    {
                        // Measured from the end of the last read: a snapshot that takes
                        // longer than the interval must not run back to back.
                        wait = _minimumInterval - (_clock() - _lastReadFinished);
                        if (wait > _minimumInterval) wait = _minimumInterval;
                    }
                }
                if (pulse is not null)
                {
                    await pulse.WaitAsync(_lifetime).ConfigureAwait(false);
                    continue;
                }
                if (wait > TimeSpan.Zero)
                {
                    await _delay(wait, _lifetime).ConfigureAwait(false);
                    continue;
                }

                long version;
                lock (_sync)
                {
                    _lifetime.ThrowIfCancellationRequested();
                    version = _requestedVersion;
                    _hasRead = true;
                }
                try
                {
                    var snapshot = _readSnapshot();
                    _lifetime.ThrowIfCancellationRequested();
                    QueueLatest(snapshot);
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { throw; }
                catch (Exception) { ReportError(); Request(); }
                finally { lock (_sync) { _readVersion = version; _lastReadFinished = _clock(); } }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
            catch (Exception)
            {
                // Keep one observed pump, with bounded error recovery rather
                // than spawning a task for each new request or failed timer.
                ReportError();
                try { await Task.Delay(_minimumInterval, _lifetime).ConfigureAwait(false); }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
            }
        }
    }

    private void QueueLatest(T snapshot)
    {
        var dispatch = false;
        lock (_sync)
        {
            if (_lifetime.IsCancellationRequested) return;
            _uiValue = snapshot;
            _hasUiValue = true;
            if (!_uiQueued) { _uiQueued = true; dispatch = true; }
        }
        if (dispatch) DispatchLatest();
    }

    private void DispatchLatest()
    {
        try { _dispatch(DrainLatest); }
        catch (Exception)
        {
            lock (_sync) _uiQueued = false;
            ReportError();
            // Preserve the latest value and schedule a bounded later attempt.
            Request();
        }
    }

    private void DrainLatest()
    {
        T value;
        lock (_sync)
        {
            if (_lifetime.IsCancellationRequested || !_hasUiValue)
            { _uiQueued = false; _hasUiValue = false; _uiValue = default; return; }
            value = _uiValue!;
            _hasUiValue = false;
        }
        try
        {
            if (!_lifetime.IsCancellationRequested) _publish(value);
        }
        catch (Exception) { ReportError(); Request(); }
        finally
        {
            bool dispatch;
            lock (_sync)
            {
                dispatch = !_lifetime.IsCancellationRequested && _hasUiValue;
                if (!dispatch) { _uiQueued = false; _uiValue = default; }
            }
            if (dispatch) DispatchLatest();
        }
    }

    private void ReportError()
    {
        if (_lifetime.IsCancellationRequested) return;
        try { _reportError(); }
        catch (Exception) { /* Reporting failure cannot fault source collection or the pump. */ }
    }

    private static TaskCompletionSource<bool> NewPulse() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
