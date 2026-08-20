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
}
