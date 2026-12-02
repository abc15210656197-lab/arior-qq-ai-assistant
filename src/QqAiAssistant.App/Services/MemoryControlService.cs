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
        Func<ArchiveRequestedInterval, CancellationToken, CancellationToken, Task<GroupBackfillControlResult>> retryGroupBackfill,
        Func<IReadOnlyCollection<string>, IReadOnlyList<QqAiAssistant.Platform.Windows.Storage.ArchiveTimelineReceipt>>? listBackfillIssues = null,
        string? pipeName = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatcher = dispatcher;
        _router = new(source, version, retryGroupBackfill, _lifetime.Token, listBackfillIssues);
        _pipeName = pipeName ?? AriorControlProtocol.PipeNameForCurrentUser();
        AriorControlProtocol.ValidatePipeName(_pipeName);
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

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        JsonObject result;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var stopReading = CancellationTokenSource.CreateLinkedTokenSource(token);
        var disconnect = Task.CompletedTask;
        try
        {
            try
            {
                var request = await AriorControlProtocol.ReadLineAsync(pipe,
                    AriorControlProtocol.MaximumRequestBytes, token).ConfigureAwait(false);
                if (request is null) return;
                if (request.TryGetPropertyValue(AriorControlProtocol.DeadlineField, out var deadline))
                {
                    request.Remove(AriorControlProtocol.DeadlineField);
                    if (deadline is not JsonValue value || !value.TryGetValue<long>(out var ticks) ||
                        ticks < 0 || ticks > DateTimeOffset.MaxValue.UtcTicks)
                        throw new InvalidDataException("Invalid request deadline.");
                    var remaining = TimeSpan.FromTicks(ticks - DateTimeOffset.UtcNow.UtcTicks);
                    if (remaining <= TimeSpan.Zero) operation.Cancel();
                    else if (remaining <= TimeSpan.FromSeconds(10)) operation.CancelAfter(remaining);
                }
                disconnect = ObserveDisconnectAsync(pipe, operation, stopReading.Token);
                var active = operation.Token;
                result = await _dispatcher.InvokeAsync(() => _router.HandleAsync(request, active), DispatcherPriority.Background, active)
                    .Task.Unwrap().WaitAsync(active).ConfigureAwait(false);
                active.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                result = AriorControlProtocol.Error("arior_timeout", "Arior control did not respond in time. Check status before retrying an action.");
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException)
            {
                result = AriorControlProtocol.Error("invalid_request", "Arior control requires one bounded JSON request with known arguments.");
            }
            // A caller normally closes immediately after a successful reply. A failed write still cancels admission.
            stopReading.Cancel();
            await disconnect.ConfigureAwait(false);
            await AriorControlProtocol.WriteLineAsync(pipe, result, AriorControlProtocol.MaximumResponseBytes, token).ConfigureAwait(false);
        }
        catch (IOException)
        {
            operation.Cancel();
            throw;
        }
        catch (InvalidOperationException) when (!pipe.IsConnected)
        {
            operation.Cancel();
        }
        finally
        {
            stopReading.Cancel();
            await disconnect.ConfigureAwait(false);
        }
    }

    // A caller sends one frame and then only reads. EOF, a broken pipe or a second frame ends its request.
    private static async Task ObserveDisconnectAsync(NamedPipeServerStream pipe, CancellationTokenSource operation, CancellationToken stop)
    {
        try { await pipe.ReadAsync(new byte[1], stop).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
        catch (InvalidOperationException) when (!pipe.IsConnected) { }
        if (!stop.IsCancellationRequested) operation.Cancel();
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
