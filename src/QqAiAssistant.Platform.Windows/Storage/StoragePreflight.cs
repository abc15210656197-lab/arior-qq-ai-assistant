using QqAiAssistant.Core.Storage;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record StorageVolumeFacts(
    bool Exists,
    DriveType DriveType,
    bool IsReady,
    string FileSystem,
    bool IsHealthy,
    long AvailableFreeBytes);

public sealed record StorageRootFacts(
    string FullPath,
    bool Exists,
    bool IsReparsePoint,
    bool AclIsRestricted,
    bool WriteProbeSucceeded,
    bool AtomicMoveProbeSucceeded);

public sealed record StoragePreflightReport(
    string RootPath,
    long AvailableFreeBytes,
    DateTimeOffset VerifiedAtUtc);

public sealed class StoragePreflightException(string message) : Exception(message);

/// <summary>
/// Pure fail-closed validation. The production fact collector is kept separate
/// so no logging, database, or application directory can be initialized first.
/// </summary>
public static class StoragePreflight
{
    public static StoragePreflightReport Validate(
        FixedRuntimeLayout layout,
        StorageVolumeFacts volume,
        StorageRootFacts root,
        DateTimeOffset? verifiedAtUtc = null) =>
        ValidateCore(
            layout,
            volume,
            root,
            requireWriteProbe: true,
            verifiedAtUtc: verifiedAtUtc);

    /// <summary>
    /// A user-chosen limited entry below the 5 GiB requirement, so storage can be cleaned from inside the program.
    /// Everything else is checked as usual; at least the read-only floor must remain, and the live write gate keeps
    /// optional writes paused until space returns.
    /// </summary>
    public static StoragePreflightReport ValidateForLimitedEntry(
        FixedRuntimeLayout layout,
        StorageVolumeFacts volume,
        StorageRootFacts root,
        DateTimeOffset? verifiedAtUtc = null) =>
        ValidateCore(
            layout,
            volume,
            root,
            requireWriteProbe: true,
            verifiedAtUtc: verifiedAtUtc,
            minimumFreeBytes: StoragePressurePolicy.ReadOnlyFloorBytes);

    public static StoragePreflightReport ValidateReadOnly(
        FixedRuntimeLayout layout,
        StorageVolumeFacts volume,
        StorageRootFacts root,
        DateTimeOffset? verifiedAtUtc = null) =>
        ValidateCore(
            layout,
            volume,
            root,
            requireWriteProbe: false,
            verifiedAtUtc: verifiedAtUtc);

    private static StoragePreflightReport ValidateCore(
        FixedRuntimeLayout layout,
        StorageVolumeFacts volume,
        StorageRootFacts root,
        bool requireWriteProbe,
        DateTimeOffset? verifiedAtUtc,
        long minimumFreeBytes = StoragePressurePolicy.InstallationMinimumBytes)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(volume);
        ArgumentNullException.ThrowIfNull(root);

        if (!volume.Exists)
        {
            throw new StoragePreflightException("D drive is missing.");
        }

        if (volume.DriveType is not DriveType.Fixed)
        {
            throw new StoragePreflightException("D drive must be a fixed local volume.");
        }

        if (!volume.IsReady)
        {
            throw new StoragePreflightException("D drive is not ready.");
        }

        if (!volume.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
        {
            throw new StoragePreflightException("D drive must use NTFS.");
        }

        if (!volume.IsHealthy)
        {
            throw new StoragePreflightException("D drive health is not OK.");
        }

        if (requireWriteProbe && volume.AvailableFreeBytes < minimumFreeBytes)
        {
            throw new StoragePreflightException(minimumFreeBytes >= StoragePressurePolicy.InstallationMinimumBytes
                ? "D drive has less than 5 GiB free." : "D drive has less than 2 GiB free.");
        }

        var actualRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.FullPath));
        if (!actualRoot.Equals(layout.Root, StringComparison.OrdinalIgnoreCase))
        {
            throw new StoragePreflightException("The verified root does not match the fixed runtime root.");
        }

        if (!root.Exists)
        {
            throw new StoragePreflightException("The fixed runtime root does not exist.");
        }

        if (root.IsReparsePoint)
        {
            throw new StoragePreflightException("The fixed runtime root must not be a reparse point.");
        }

        if (!root.AclIsRestricted)
        {
            throw new StoragePreflightException("The fixed runtime root ACL is not restricted.");
        }

        if (requireWriteProbe &&
            (!root.WriteProbeSucceeded || !root.AtomicMoveProbeSucceeded))
        {
            throw new StoragePreflightException("The fixed runtime root failed its write-through probe.");
        }

        return new StoragePreflightReport(
            layout.Root,
            volume.AvailableFreeBytes,
            verifiedAtUtc ?? DateTimeOffset.UtcNow);
    }
}
