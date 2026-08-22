using QqAiAssistant.Core.Storage;

namespace QqAiAssistant.Core.Tests.Storage;

public sealed class StorageWriteGateTests
{
    [Fact]
    public void Authorize_AllowsDatabaseButPausesOptionalWritesBelowFiveGiB()
    {
        var probe = new SequenceProbe(Available(4), Available(4));
        var gate = new StorageWriteGate(probe);

        var database = gate.Authorize(StorageWriteKind.Database, 0);
        var attachment = gate.Authorize(StorageWriteKind.Attachment, 0);

        Assert.True(database.IsAllowed);
        Assert.False(attachment.IsAllowed);
        Assert.Equal(StorageOperatingMode.PauseOptionalWrites, attachment.Mode);
        Assert.Equal(2, probe.CaptureCount);
    }

    [Fact]
    public void Authorize_LatchesReadOnlyAfterDriveDisappears()
    {
        var probe = new SequenceProbe(
            Available(6),
            new StorageCapacitySnapshot(false, 0, DateTimeOffset.UtcNow),
            Available(20));
        var gate = new StorageWriteGate(probe);

        Assert.True(gate.Authorize(StorageWriteKind.Database, 0).IsAllowed);
        Assert.False(gate.Authorize(StorageWriteKind.Database, 0).IsAllowed);
        Assert.False(gate.Authorize(StorageWriteKind.Database, 0).IsAllowed);
        Assert.Equal(2, probe.CaptureCount);
    }

    [Fact]
    public void Authorize_LatchesReadOnlyWhenPlannedWriteCrossesTwoGiB()
    {
        var probe = new SequenceProbe(Available(3), Available(30));
        var gate = new StorageWriteGate(probe);

        var first = gate.Authorize(
            StorageWriteKind.Database,
            2 * StoragePressurePolicy.OneGiB);
        var second = gate.Authorize(StorageWriteKind.Database, 0);

        Assert.False(first.IsAllowed);
        Assert.Equal(StorageOperatingMode.ReadOnly, first.Mode);
        Assert.False(second.IsAllowed);
        Assert.Equal(1, probe.CaptureCount);
    }

    [Fact]
    public void Authorize_FailsClosedWhenProbeThrows()
    {
        var gate = new StorageWriteGate(new ThrowingProbe());

        var result = gate.Authorize(StorageWriteKind.Database, 0);

        Assert.False(result.IsAllowed);
        Assert.Equal(StorageOperatingMode.ReadOnly, result.Mode);
    }

    [Fact]
    public void Authorize_RejectsUnknownWriteKind()
    {
        var gate = new StorageWriteGate(new SequenceProbe(Available(10)));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            gate.Authorize((StorageWriteKind)999, 0));
    }

    [Fact]
    public void Execute_DoesNotInvokeWriterWhenCapacityDeniesIt()
    {
        var gate = new StorageWriteGate(new SequenceProbe(Available(1)));
        var writerCalled = false;

        Assert.Throws<StorageWriteDeniedException>(() =>
            gate.Execute(
                StorageWriteKind.Database,
                0,
                () => writerCalled = true));
        Assert.False(writerCalled);
    }

    [Fact]
    public void Execute_LatchesReadOnlyWhenTheWriteItselfLosesTheDrive()
    {
        var probe = new SequenceProbe(Available(10), Available(10));
        var gate = new StorageWriteGate(probe);

        Assert.Throws<IOException>(() =>
            gate.Execute<int>(
                StorageWriteKind.Database,
                1,
                () => throw new IOException("simulated mid-write drive loss")));
        Assert.False(gate.Authorize(StorageWriteKind.Database, 0).IsAllowed);
        Assert.Equal(1, probe.CaptureCount);
    }

    [Fact]
    public void Execute_RejectsTaskReturningWriterBeforeItRuns()
    {
        var gate = new StorageWriteGate(new SequenceProbe(Available(10)));
        var writerCalled = false;

        Assert.Throws<ArgumentException>(() =>
        {
            _ = gate.Execute(
                StorageWriteKind.Database,
                1,
                () =>
                {
                    writerCalled = true;
                    return Task.CompletedTask;
                });
        });

        Assert.False(writerCalled);
    }

    [Fact]
    public async Task ExecuteAsync_HoldsTheGateUntilAwaitedIoCompletes()
    {
        var probe = new ConstantProbe(Available(10));
        var gate = new StorageWriteGate(probe);
        var firstStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var first = gate.ExecuteAsync(
                StorageWriteKind.Database,
                1,
                async cancellationToken =>
                {
                    firstStarted.SetResult();
                    await releaseFirst.Task.WaitAsync(cancellationToken);
                    return 1;
                })
            .AsTask();
        await firstStarted.Task;

        var second = gate.ExecuteAsync(
                StorageWriteKind.Database,
                1,
                cancellationToken =>
                {
                    secondStarted.SetResult();
                    return ValueTask.FromResult(2);
                })
            .AsTask();

        await Task.Delay(50);
        Assert.False(secondStarted.Task.IsCompleted);
        Assert.Equal(1, probe.CaptureCount);

        releaseFirst.SetResult();
        Assert.Equal(1, await first);
        Assert.Equal(2, await second);
        Assert.Equal(2, probe.CaptureCount);
    }

    [Fact]
    public async Task ExecuteAsync_LatchesReadOnlyAfterAwaitedIoFailure()
    {
        var probe = new ConstantProbe(Available(10));
        var gate = new StorageWriteGate(probe);

        await Assert.ThrowsAsync<IOException>(async () =>
            await gate.ExecuteAsync<int>(
                StorageWriteKind.Database,
                1,
                async cancellationToken =>
                {
                    await Task.Yield();
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new IOException("simulated asynchronous drive loss");
                }));

        Assert.False(gate.Authorize(StorageWriteKind.Database, 0).IsAllowed);
        Assert.Equal(1, probe.CaptureCount);
    }

    [Fact]
    public async Task ExecuteAsync_CancelledWaitDoesNotLeakTheGate()
    {
        var gate = new StorageWriteGate(new ConstantProbe(Available(10)));
        var firstStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var first = gate.ExecuteAsync(
                StorageWriteKind.Database,
                1,
                async cancellationToken =>
                {
                    firstStarted.SetResult();
                    await releaseFirst.Task.WaitAsync(cancellationToken);
                    return 1;
                })
            .AsTask();
        await firstStarted.Task;

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await gate.ExecuteAsync(
                StorageWriteKind.Database,
                1,
                _ => ValueTask.FromResult(2),
                cancellation.Token));

        releaseFirst.SetResult();
        Assert.Equal(1, await first);
        Assert.Equal(
            3,
            gate.Execute(StorageWriteKind.Database, 1, () => 3));
    }

    private static StorageCapacitySnapshot Available(long giB) =>
        new(
            IsAvailable: true,
            AvailableBytes: giB * StoragePressurePolicy.OneGiB,
            ObservedAtUtc: DateTimeOffset.UtcNow);

    private sealed class SequenceProbe(
        params StorageCapacitySnapshot[] snapshots) : IStorageCapacityProbe
    {
        private readonly Queue<StorageCapacitySnapshot> _snapshots = new(snapshots);

        public int CaptureCount { get; private set; }

        public StorageCapacitySnapshot Capture()
        {
            CaptureCount++;
            return _snapshots.Dequeue();
        }
    }

    private sealed class ThrowingProbe : IStorageCapacityProbe
    {
        public StorageCapacitySnapshot Capture() =>
            throw new IOException("simulated drive loss");
    }

    private sealed class ConstantProbe(StorageCapacitySnapshot snapshot) :
        IStorageCapacityProbe
    {
        public int CaptureCount { get; private set; }

        public StorageCapacitySnapshot Capture()
        {
            CaptureCount++;
            return snapshot;
        }
    }
}
