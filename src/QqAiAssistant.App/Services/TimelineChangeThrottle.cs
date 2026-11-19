namespace QqAiAssistant.App.Services;

/// <summary>
/// Spaces coverage-timeline change hints. A hint carries no data: listeners re-read
/// the archive, so a hint raised later always covers every earlier request. At most
/// one hint is queued on the dispatcher, urgent requests (a run or check starting or
/// ending) are spaced by a short interval and progress requests (pages, catalog
/// counts, startup window results) by a longer one. Every request is followed by a
/// raise: a request inside its interval gets one trailing raise.
/// </summary>
internal sealed class TimelineChangeThrottle
{
    internal static readonly TimeSpan DefaultUrgentInterval = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan DefaultProgressInterval = TimeSpan.FromSeconds(2);
    private readonly Lock _sync = new();
    private readonly Action<Action> _dispatch;
    private readonly Action _raise;
    private readonly CancellationToken _lifetime;
    private readonly TimeSpan _urgentInterval;
    private readonly TimeSpan _progressInterval;
    private readonly Func<TimeSpan> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private long _requestedVersion;
    private long _raisedVersion;
    private bool _queued;
    private TimeSpan? _lastRaised;
    private TimeSpan? _timerDue;
    private long _timerGeneration;

    internal TimelineChangeThrottle(Action<Action> dispatch, Action raise, CancellationToken lifetime,
        TimeSpan? urgentInterval = null, TimeSpan? progressInterval = null,
        Func<TimeSpan>? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
        _raise = raise ?? throw new ArgumentNullException(nameof(raise));
        _lifetime = lifetime;
        _urgentInterval = urgentInterval ?? DefaultUrgentInterval;
        _progressInterval = progressInterval ?? DefaultProgressInterval;
        if (_urgentInterval <= TimeSpan.Zero || _progressInterval < _urgentInterval)
            throw new ArgumentOutOfRangeException(nameof(progressInterval));
        var origin = System.Diagnostics.Stopwatch.GetTimestamp();
        _clock = clock ?? (() => System.Diagnostics.Stopwatch.GetElapsedTime(origin));
        _delay = delay ?? ((duration, token) => Task.Delay(duration, token));
    }

    internal void Request(bool urgent)
    {
        var post = false;
        TimeSpan? wait = null;
        long generation = 0;
        lock (_sync)
        {
            if (_lifetime.IsCancellationRequested) return;
            _requestedVersion++;
            // The queued raise runs after this request, so it already covers it.
            if (_queued) return;
            var now = _clock();
            var due = _lastRaised is { } last ? last + (urgent ? _urgentInterval : _progressInterval) : now;
            if (due <= now) { _queued = true; post = true; }
            else if (_timerDue is not { } pending || due < pending)
            {
                // An earlier pending timer already covers a later deadline.
                _timerDue = due;
                generation = ++_timerGeneration;
                wait = due - now;
            }
        }
        if (post) Post();
        else if (wait is { } delay) _ = FireAsync(delay, generation);
    }

    private async Task FireAsync(TimeSpan wait, long generation)
    {
        try { await _delay(wait, _lifetime).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        lock (_sync)
        {
            // A replaced timer leaves the work to the earlier one that replaced it.
            if (_lifetime.IsCancellationRequested || generation != _timerGeneration) return;
            _timerDue = null;
            if (_queued || _requestedVersion == _raisedVersion) return;
            _queued = true;
        }
        Post();
    }

    private void Post()
    {
        try { _dispatch(Run); }
        catch (Exception) { lock (_sync) _queued = false; }
    }

    private void Run()
    {
        lock (_sync)
        {
            _queued = false;
            if (_lifetime.IsCancellationRequested) return;
            _raisedVersion = _requestedVersion;
            _lastRaised = _clock();
            // This raise covers every earlier request; a pending timer would only cut the next spacing short.
            _timerDue = null;
            _timerGeneration++;
        }
        _raise();
    }
}
