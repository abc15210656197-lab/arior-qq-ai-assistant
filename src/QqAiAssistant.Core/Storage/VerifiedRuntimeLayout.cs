namespace QqAiAssistant.Core.Storage;

/// <summary>
/// Capability produced only after a real Windows volume, ACL, reparse-point,
/// write-through, and atomic-rename preflight succeeds.
/// </summary>
public sealed class VerifiedRuntimeLayout
{
    internal VerifiedRuntimeLayout(
        FixedRuntimeLayout layout,
        IStorageCapacityProbe capacityProbe,
        DateTimeOffset verifiedAtUtc,
        long availableFreeBytes)
    {
        Layout = layout ?? throw new ArgumentNullException(nameof(layout));
        WriteGate = new StorageWriteGate(capacityProbe);
        VerifiedAtUtc = verifiedAtUtc;
        AvailableFreeBytesAtVerification = availableFreeBytes;
        VerificationId = Guid.NewGuid();
    }

    internal FixedRuntimeLayout Layout { get; }

    public Guid VerificationId { get; }

    public DateTimeOffset VerifiedAtUtc { get; }

    public long AvailableFreeBytesAtVerification { get; }

    public StorageWriteGate WriteGate { get; }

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
