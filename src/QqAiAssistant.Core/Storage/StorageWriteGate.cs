namespace QqAiAssistant.Core.Storage;

public enum StorageWriteKind
{
    Database,
    Attachment,
    HistoryBackfill
}

public sealed record StorageCapacitySnapshot(
    bool IsAvailable,
    long AvailableBytes,
    DateTimeOffset ObservedAtUtc);

public interface IStorageCapacityProbe
{
    StorageCapacitySnapshot Capture();
}

public sealed record StorageWriteAuthorization(
    bool IsAllowed,
    StorageOperatingMode Mode,
    long RemainingBytes,
    string Reason);

public sealed class StorageWriteDeniedException(
    StorageWriteAuthorization authorization) : IOException(authorization.Reason)
{
    public StorageWriteAuthorization Authorization { get; } = authorization;
}

/// <summary>
/// Rechecks space immediately before a managed write. Loss of the volume or
/// crossing the 2 GiB floor latches the process into read-only mode until a
/// new verified runtime is created after restart.
/// </summary>
/// <remarks>
/// This primitive is intentionally internal. Product code must obtain a
/// path-bound storage service from the Windows platform layer instead of
/// supplying an arbitrary callback and a self-reported byte estimate.
/// </remarks>
internal sealed class StorageWriteGate
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly IStorageCapacityProbe _capacityProbe;
    private bool _readOnlyLatched;

    internal StorageWriteGate(IStorageCapacityProbe capacityProbe)
    {
        _capacityProbe = capacityProbe ??
            throw new ArgumentNullException(nameof(capacityProbe));
    }

    internal StorageWriteAuthorization Authorize(
        StorageWriteKind kind,
        long plannedWriteBytes)
    {
        ValidateRequest(kind, plannedWriteBytes);

        _writeLock.Wait();
        try
        {
            return AuthorizeUnderLock(kind, plannedWriteBytes);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public T Execute<T>(
        StorageWriteKind kind,
        long plannedWriteBytes,
        Func<T> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        ValidateRequest(kind, plannedWriteBytes);
        RejectTaskLikeResult<T>();

        _writeLock.Wait();
        try
        {
            var authorization = AuthorizeUnderLock(kind, plannedWriteBytes);
            if (!authorization.IsAllowed)
            {
                throw new StorageWriteDeniedException(authorization);
            }

            try
            {
                return write();
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                _readOnlyLatched = true;
                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask<T> ExecuteAsync<T>(
        StorageWriteKind kind,
        long plannedWriteBytes,
        Func<CancellationToken, ValueTask<T>> write,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        ValidateRequest(kind, plannedWriteBytes);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var authorization = AuthorizeUnderLock(kind, plannedWriteBytes);
            if (!authorization.IsAllowed)
            {
                throw new StorageWriteDeniedException(authorization);
            }

            try
            {
                return await write(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                _readOnlyLatched = true;
                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static void ValidateRequest(
        StorageWriteKind kind,
        long plannedWriteBytes)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(plannedWriteBytes);
    }

    private static void RejectTaskLikeResult<T>()
    {
        var resultType = typeof(T);
        var isTask = typeof(Task).IsAssignableFrom(resultType);
        var isValueTask = resultType == typeof(ValueTask) ||
            resultType.IsGenericType &&
            resultType.GetGenericTypeDefinition() == typeof(ValueTask<>);
        if (isTask || isValueTask)
        {
            throw new ArgumentException(
                "Synchronous storage writes cannot return Task or ValueTask. " +
                "Use ExecuteAsync so the gate remains held until I/O completes.");
        }
    }

    private StorageWriteAuthorization AuthorizeUnderLock(
        StorageWriteKind kind,
        long plannedWriteBytes)
    {
        if (_readOnlyLatched)
        {
            return Denied(
                StorageOperatingMode.ReadOnly,
                remainingBytes: 0,
                "Storage is latched read-only until restart and re-verification.");
        }

        StorageCapacitySnapshot snapshot;
        try
        {
            snapshot = _capacityProbe.Capture();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            _readOnlyLatched = true;
            return Denied(
                StorageOperatingMode.ReadOnly,
                remainingBytes: 0,
                "The D drive capacity probe failed; storage is now read-only.");
        }

        if (!snapshot.IsAvailable || snapshot.AvailableBytes < 0)
        {
            _readOnlyLatched = true;
            return Denied(
                StorageOperatingMode.ReadOnly,
                remainingBytes: 0,
                "The D drive is unavailable; storage is now read-only.");
        }

        var pressure = StoragePressurePolicy.Evaluate(
            snapshot.AvailableBytes,
            plannedWriteBytes);
        if (pressure.Mode is StorageOperatingMode.ReadOnly)
        {
            _readOnlyLatched = true;
            return Denied(
                pressure.Mode,
                pressure.RemainingBytes,
                "The planned write would cross the 2 GiB read-only floor.");
        }

        if (pressure.Mode is StorageOperatingMode.PauseOptionalWrites &&
            kind is not StorageWriteKind.Database)
        {
            return Denied(
                pressure.Mode,
                pressure.RemainingBytes,
                "Optional attachment and history writes pause below 5 GiB.");
        }

        return new StorageWriteAuthorization(
            IsAllowed: true,
            pressure.Mode,
            pressure.RemainingBytes,
            "The write is within the current D-drive capacity policy.");
    }

    private static StorageWriteAuthorization Denied(
        StorageOperatingMode mode,
        long remainingBytes,
        string reason) =>
        new(
            IsAllowed: false,
            mode,
            remainingBytes,
            reason);
}
