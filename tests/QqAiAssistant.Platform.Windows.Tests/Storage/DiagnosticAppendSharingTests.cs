using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

/// <summary>No runtime or files: simulate only the diagnostic open-time failure.</summary>
public sealed class DiagnosticAppendSharingTests
{
    [Theory]
    [InlineData(unchecked((int)0x80070020))]
    [InlineData(unchecked((int)0x80070021))]
    public void TemporaryOpenSharingFailureDoesNotPermanentlyDisableLaterDiagnosticBatches(int hresult)
    {
        var gate = new StorageWriteGate(new AvailableCapacity());
        var file = gate.Execute(StorageWriteKind.HistoryBackfill, 16,
            () => LocalDiagnosticLog.TryOpenAppend(() => throw new IOException("Synthetic open failure", hresult)));
        Assert.Null(file);
        Assert.True(gate.Execute(StorageWriteKind.HistoryBackfill, 16, () => true));
    }

    [Theory]
    [InlineData(unchecked((int)0x80070005))]
    [InlineData(unchecked((int)0x80070070))]
    [InlineData(unchecked((int)0x80070002))]
    [InlineData(32)]
    public void OtherIoFailuresStillLatchTheExistingStoragePolicy(int hresult)
    {
        var gate = new StorageWriteGate(new AvailableCapacity());
        Assert.Throws<IOException>(() => gate.Execute(StorageWriteKind.HistoryBackfill, 16,
            () => LocalDiagnosticLog.TryOpenAppend(() => throw new IOException("Synthetic other failure", hresult))));
        Assert.Throws<StorageWriteDeniedException>(() => gate.Execute(StorageWriteKind.HistoryBackfill, 16, () => true));
    }

    private sealed class AvailableCapacity : IStorageCapacityProbe
    {
        public StorageCapacitySnapshot Capture() => new(true, 64L * 1024 * 1024 * 1024, DateTimeOffset.UtcNow);
    }
}
