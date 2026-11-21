using System.Diagnostics;
using System.Windows.Threading;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services;

/// <summary>
/// Records UI-thread stalls as closed diagnostic events: one dispatcher operation that ran for at least
/// <see cref="ThresholdMilliseconds"/> without a nested frame inside it.
/// Each <see cref="DiagnosticOperation.UiStall"/> record carries only numbers: ElapsedMilliseconds = wall time of the
/// operation, Pages = its <see cref="DispatcherPriority"/> value, and Count = context bits:
/// <list type="bullet">
/// <item><description>1 (<see cref="SettingsVisible"/>): settings were visible on the primary window when the operation started;</description></item>
/// <item><description>2 (<see cref="SettingsRecentlyClosed"/>): settings closed within 3 s before the operation started, or while it ran;</description></item>
/// <item><description>4 (<see cref="HistoryBackfill"/>): history backfill was starting or reading on the primary view model;</description></item>
/// <item><description>8 (<see cref="AiQuestion"/>): an AI question was running.</description></item>
/// </list>
/// No names, method names, strings or content are recorded. At most one record per 2 s.
/// Input handled directly in a window procedure is not a dispatcher operation and is not measured.
/// </summary>
internal sealed class UiStallMonitor
{
    internal const int SettingsVisible = 1;
    internal const int SettingsRecentlyClosed = 2;
    internal const int HistoryBackfill = 4;
    internal const int AiQuestion = 8;
    internal const long ThresholdMilliseconds = 700;
    internal const long RecentlyClosedMilliseconds = 3000;
    internal const long RecordIntervalMilliseconds = 2000;
    internal const int MaximumDepth = 32;
    private static readonly double MillisecondsPerTick = 1000.0 / Stopwatch.Frequency;
    private static UiStallMonitor? _current;

    private readonly Func<int> _context;
    private readonly Func<long> _clock;
    private readonly Action<long, int, DispatcherPriority> _sink;
    private readonly Frame[] _frames = new Frame[MaximumDepth];
    private int _depth;
    private bool _hasRecorded;
    private long _lastRecorded;
    private bool _hasClosedSettings;
    private long _settingsClosed;
    private Dispatcher? _dispatcher;
    private bool _stopped;

    private struct Frame
    {
        internal object? Operation;
        internal long Started;
        internal DispatcherPriority Priority;
        internal int Context;
        internal bool Nested;
    }

    /// <param name="context">Bits 1, 4 and 8, read on the UI thread when an operation starts. Must not throw or block.</param>
    /// <param name="clock">Monotonic milliseconds.</param>
    /// <param name="sink">Receives the duration, the context bits and the priority of one stall.</param>
    internal UiStallMonitor(Func<int> context, Func<long> clock, Action<long, int, DispatcherPriority> sink)
    {
        _context = context;
        _clock = clock;
        _sink = sink;
    }

    /// <summary>Starts recording stalls of <paramref name="dispatcher"/>'s operations. Never throws.</summary>
    internal static UiStallMonitor? Start(Dispatcher dispatcher, Func<int> context)
    {
        try
        {
            var monitor = new UiStallMonitor(context, Now, RecordStall);
            monitor.Attach(dispatcher);
            _current = monitor;
            return monitor;
        }
        catch { return null; }
    }

    /// <summary>Marks the moment the settings rail closed on the primary window (context bit 2).</summary>
    internal static void NoteSettingsClosed() => _current?.MarkSettingsClosed();

    internal void MarkSettingsClosed()
    {
        try
        {
            _settingsClosed = _clock();
            _hasClosedSettings = true;
        }
        catch { /* Diagnostics never disturb the caller. */ }
    }

    /// <summary>Detaches from the dispatcher. Safe to call more than once.</summary>
    internal void Stop()
    {
        _stopped = true;
        if (ReferenceEquals(_current, this)) _current = null;
        if (Interlocked.Exchange(ref _dispatcher, null) is not { } dispatcher) return;
        try
        {
            var hooks = dispatcher.Hooks;
            hooks.OperationStarted -= OnOperationStarted;
            hooks.OperationCompleted -= OnOperationCompleted;
            hooks.OperationAborted -= OnOperationAborted;
        }
        catch { /* Shutdown continues without the monitor. */ }
    }

    private void Attach(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        var hooks = dispatcher.Hooks;
        hooks.OperationStarted += OnOperationStarted;
        hooks.OperationCompleted += OnOperationCompleted;
        hooks.OperationAborted += OnOperationAborted;
    }

    private void OnOperationStarted(object? sender, DispatcherHookEventArgs args)
    {
        try { if (args.Dispatcher.CheckAccess()) OperationStarted(args.Operation, args.Operation.Priority); }
        catch { /* A hook must never throw into the dispatcher. */ }
    }

    private void OnOperationCompleted(object? sender, DispatcherHookEventArgs args)
    {
        try { if (args.Dispatcher.CheckAccess()) OperationFinished(args.Operation); }
        catch { /* A hook must never throw into the dispatcher. */ }
    }

    // Raised by DispatcherOperation.Abort on the aborting thread, normally for an operation that never started.
    private void OnOperationAborted(object? sender, DispatcherHookEventArgs args)
    {
        try { if (args.Dispatcher.CheckAccess()) OperationFinished(args.Operation, measure: false); }
        catch { /* A hook must never throw into the dispatcher. */ }
    }

    internal void OperationStarted(object? operation, DispatcherPriority priority)
    {
        if (_stopped) return;
        // Whatever is still running now hosts a nested frame (a modal loop, a synchronous Invoke): its wall time
        // includes other work and is not a stall of its own.
        for (var i = 0; i < _depth; i++) _frames[i].Nested = true;
        if (_depth == MaximumDepth) return;
        int context;
        try { context = _context() & (SettingsVisible | HistoryBackfill | AiQuestion); }
        catch { context = 0; }
        _frames[_depth++] = new Frame
        {
            Operation = operation, Started = _clock(), Priority = priority, Context = context, Nested = false
        };
    }

    internal void OperationFinished(object? operation, bool measure = true)
    {
        if (_stopped || operation is null) return;
        var index = _depth - 1;
        while (index >= 0 && !ReferenceEquals(_frames[index].Operation, operation)) index--;
        // Not tracked: started before the monitor, beyond the depth cap, or an abort of a pending operation.
        if (index < 0) return;
        var frame = _frames[index];
        // Frames above it lost their completion (an exception unwound them); they cannot be measured.
        for (var i = index; i < _depth; i++) _frames[i] = default;
        _depth = index;
        if (!measure || frame.Nested) return;
        var now = _clock();
        var elapsed = now - frame.Started;
        if (elapsed < ThresholdMilliseconds) return;
        if (_hasRecorded && now - _lastRecorded < RecordIntervalMilliseconds) return;
        _hasRecorded = true;
        _lastRecorded = now;
        var context = frame.Context;
        if (_hasClosedSettings && _settingsClosed >= frame.Started - RecentlyClosedMilliseconds) context |= SettingsRecentlyClosed;
        try { _sink(elapsed, context, frame.Priority); }
        catch { /* Optional diagnostics never disturb the UI thread. */ }
    }

    private static long Now() => (long)(Stopwatch.GetTimestamp() * MillisecondsPerTick);

    private static void RecordStall(long milliseconds, int context, DispatcherPriority priority) =>
        DiagnosticEvents.Record(DiagnosticOperation.UiStall, DiagnosticOutcome.Succeeded, DiagnosticFailure.None,
            milliseconds: milliseconds, count: context, pages: (long)priority);
}
