using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.Mcp;

namespace QqAiAssistant.App.Services;

/// <summary>A same-user, bounded control endpoint; it has no archive, filesystem or window commands.</summary>
internal sealed class MemoryControlService : IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dispatcher _dispatcher;
    private readonly MemoryControlRouter _router;
    private readonly string _pipeName;
    private readonly Task _listener;
    private readonly Lock _gate = new();
    private NamedPipeServerStream? _connection;
    private int _listening;
    private int _disposed;

    internal MemoryControlService(IAcademicDrawerSource source, Dispatcher dispatcher, string version,
        Func<ArchiveRequestedInterval, CancellationToken, Task<GroupBackfillControlResult>> retryGroupBackfill,
        Func<IReadOnlyCollection<string>, IReadOnlyList<QqAiAssistant.Platform.Windows.Storage.ArchiveTimelineReceipt>>? listBackfillIssues = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatcher = dispatcher;
        _router = new(source, version, retryGroupBackfill, _lifetime.Token, listBackfillIssues);
        _pipeName = AriorControlProtocol.PipeNameForCurrentUser();
        _listener = Task.Run(ListenAsync);
    }

    internal bool IsListening => Volatile.Read(ref _listening) != 0;
    internal string? FailureCode { get; private set; }

    private async Task ListenAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                using var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                    4096, 4096);
                lock (_gate)
                {
                    if (_lifetime.IsCancellationRequested) return;
                    _connection = pipe;
                }
                Volatile.Write(ref _listening, 1);
                try
                {
                    await pipe.WaitForConnectionAsync(_lifetime.Token).ConfigureAwait(false);
                    using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                    requestLifetime.CancelAfter(TimeSpan.FromSeconds(10));
                    await ServeAsync(pipe, requestLifetime.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (IOException) { /* A caller may disconnect without affecting the next request. */ }
                catch (ObjectDisposedException) when (_lifetime.IsCancellationRequested) { }
                finally
                {
                    lock (_gate) _connection = null;
                }
            }
        }
        catch (Exception) when (_lifetime.IsCancellationRequested) { }
        catch (Exception) { FailureCode = "control_unavailable"; }
        finally { Volatile.Write(ref _listening, 0); }
    }

    private async Task ServeAsync(Stream pipe, CancellationToken token)
    {
        JsonObject result;
        try
        {
            var request = await AriorControlProtocol.ReadLineAsync(pipe,
                AriorControlProtocol.MaximumRequestBytes, token).ConfigureAwait(false);
            if (request is null) return;
            // The router validates on the dispatcher, reads the current account/scope snapshot on the thread pool,
            // then builds the reply and invokes any action back on the dispatcher.
            // No request stores a snapshot that could later expose a previous account or hidden group.
            result = await _dispatcher.InvokeAsync(() => _router.HandleAsync(request), DispatcherPriority.Background, token)
                .Task.Unwrap().WaitAsync(token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException)
        {
            result = AriorControlProtocol.Error("invalid_request", "Arior control requires one bounded JSON request with known arguments.");
        }
        await AriorControlProtocol.WriteLineAsync(pipe, result,
            AriorControlProtocol.MaximumResponseBytes, token).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        lock (_gate) _connection?.Dispose();
        await _listener.ConfigureAwait(false);
        _lifetime.Dispose();
    }
}
