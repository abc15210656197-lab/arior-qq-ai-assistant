namespace QqAiAssistant.Core.Storage;

/// <summary>
/// Capability produced only after a real Windows volume, ACL, reparse-point,
/// write-through, and atomic-rename preflight succeeds.
/// </summary>
public sealed class VerifiedRuntimeLayout
{
    private readonly IStorageCapacityProbe _capacityProbe;

    internal VerifiedRuntimeLayout(
        FixedRuntimeLayout layout,
        IStorageCapacityProbe capacityProbe,
        string dataVolumeId,
        DateTimeOffset verifiedAtUtc,
        long availableFreeBytes)
    {
        Layout = layout ?? throw new ArgumentNullException(nameof(layout));
        _capacityProbe = capacityProbe ?? throw new ArgumentNullException(nameof(capacityProbe));
        ArgumentException.ThrowIfNullOrWhiteSpace(dataVolumeId);
        WriteGate = new StorageWriteGate(_capacityProbe);
        DataVolumeId = dataVolumeId;
        VerifiedAtUtc = verifiedAtUtc;
        AvailableFreeBytesAtVerification = availableFreeBytes;
        VerificationId = Guid.NewGuid();
    }

    internal FixedRuntimeLayout Layout { get; }

    public Guid VerificationId { get; }

    /// <summary>
    /// Stable MSFT_Volume identity captured by the successful preflight. Every
    /// later managed write must still resolve D: to this same identity.
    /// </summary>
    public string DataVolumeId { get; }

    public DateTimeOffset VerifiedAtUtc { get; }

    public long AvailableFreeBytesAtVerification { get; }

    internal StorageWriteGate WriteGate { get; }

    /// <summary>
    /// Creates an isolated write gate backed by the same verified capacity probe so best-effort telemetry or temporary
    /// materialization failures never latch the primary archive write gate read-only.
    /// </summary>
    internal StorageWriteGate CreateIsolatedWriteGate() => new(_capacityProbe);

    public string Root => Layout.Root;

    internal string AppCurrent => Layout.AppCurrent;

    internal string AppStaging => Layout.AppStaging;

    internal string Database => Layout.Database;

    internal string Attachments => Layout.Attachments;

    internal string State => Layout.State;

    internal string ManagedBackups => Layout.ManagedBackups;

    internal string ExportBackups => Layout.ExportBackups;

    internal string Logs => Layout.Logs;

    internal string Temp => Layout.Temp;

    internal string ThirdParty => Layout.ThirdParty;
}
