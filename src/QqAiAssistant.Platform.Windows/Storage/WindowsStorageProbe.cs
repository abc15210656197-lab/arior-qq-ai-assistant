using System.Management;
using System.Runtime.Versioning;
using System.Text;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.SecurityPolicy;

namespace QqAiAssistant.Platform.Windows.Storage;

[SupportedOSPlatform("windows10.0.19041")]
public static class WindowsStorageProbe
{
    private const ushort HealthyVolumeStatus = 0;

    public static VerifiedRuntimeLayout Run() =>
        Run(FixedRuntimeLayout.CreateProduction());

    /// <summary>
    /// Strict, read-only check of the fixed splash cache and its trust boundary.
    /// Use before starting WebView2 and again after its browser process exits.
    /// Only a genuinely absent profile is allowed; an existing tree has no
    /// transient-missing exemption in this check.
    /// </summary>
    public static void ValidateSplashCache(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var layout = FixedRuntimeLayout.CreateProduction();
        var aclContext = WindowsAcl.CaptureInspectionContext();
        ValidateDirectoryChain(layout, layout.Temp, aclContext, inspectAllAncestorAcls: true);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(ManagedChildAclInspector.SplashProfile); }
        catch (Exception exception) when (ManagedSplashCachePolicy.IsMissingPath(exception))
        {
            // Do not mistake a missing/inaccessible ancestor for an absent
            // optional profile. Both ancestors must still be present and safe.
            ValidateDirectoryChain(layout, layout.Temp, aclContext, inspectAllAncestorAcls: true);
            return;
        }
        RequireDirectory(ManagedChildAclInspector.SplashProfile, attributes);
        var options = CreateEnumerationOptions();
        InspectManagedTree(ManagedChildAclInspector.SplashProfile,
            directory => ValidateDirectoryChain(layout, directory, aclContext,
                inspectAllAncestorAcls: directory.Equals(ManagedChildAclInspector.SplashProfile, StringComparison.OrdinalIgnoreCase)),
            directory => Directory.EnumerateFileSystemEntries(directory, "*", options),
            File.GetAttributes,
            (path, isDirectory) => WindowsAcl.InspectManagedChild(path, isDirectory, aclContext).IsAcceptable,
            cancellationToken);
    }

    /// <summary>
    /// The desktop startup preflight: validates the application path before any
    /// probe write and inspects the complete managed tree once. The returned
    /// write capability is passed directly to the archive composition; it is
    /// neither persisted nor reused by another startup operation.
    /// </summary>
    public static VerifiedRuntimeLayout RunForManagedApplication(
        string applicationDirectory, CancellationToken cancellationToken = default, bool limitedEntry = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);
        cancellationToken.ThrowIfCancellationRequested();
        var layout = FixedRuntimeLayout.CreateProduction();
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            throw new PlatformNotSupportedException("Windows 10 version 2004 or newer is required.");

        var aclContext = WindowsAcl.CaptureInspectionContext();
        var volume = ReadVolumeFacts(layout);
        var readOnlyRoot = ProbeRootReadOnly(layout, aclContext);
        _ = StoragePreflight.ValidateReadOnly(layout, volume.Facts, readOnlyRoot);
        ManagedPathGuard.ValidateExistingPathChain(layout, applicationDirectory);
        if (!Directory.Exists(applicationDirectory))
            throw new StoragePreflightException("The managed application directory does not exist.");

        ValidateManagedTree(layout, aclContext, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var root = ProbeRoot(layout, aclContext);
        var report = limitedEntry
            ? StoragePreflight.ValidateForLimitedEntry(layout, volume.Facts, root)
            : StoragePreflight.Validate(layout, volume.Facts, root);
        cancellationToken.ThrowIfCancellationRequested();
        return new VerifiedRuntimeLayout(layout,
            new WindowsStorageCapacityProbe(layout.Root, volume.DataVolumeId),
            volume.DataVolumeId, report.VerifiedAtUtc, report.AvailableFreeBytes);
    }

    /// <summary>
    /// Verifies a managed application directory and the fixed D-drive trust
    /// boundary without creating, moving, or deleting a probe file.
    /// </summary>
    public static StoragePreflightReport ValidateReadOnlyManagedPath(
        string candidatePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidatePath);
        var layout = FixedRuntimeLayout.CreateProduction();

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            throw new PlatformNotSupportedException(
                "Windows 10 version 2004 or newer is required.");
        }

        var aclContext = WindowsAcl.CaptureInspectionContext();
        var volume = ReadVolumeFacts(layout);
        var root = ProbeRootReadOnly(layout, aclContext);
        var report = StoragePreflight.ValidateReadOnly(
            layout,
            volume.Facts,
            root);

        ManagedPathGuard.ValidateExistingPathChain(layout, candidatePath);
        if (!Directory.Exists(candidatePath))
        {
            throw new StoragePreflightException(
                "The managed application directory does not exist.");
        }

        ValidateManagedTree(layout, aclContext);
        return report;
    }

    internal static VerifiedRuntimeLayout Run(FixedRuntimeLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            throw new PlatformNotSupportedException(
                "Windows 10 version 2004 or newer is required.");
        }

        var aclContext = WindowsAcl.CaptureInspectionContext();
        var volume = ReadVolumeFacts(layout);
        var root = ProbeRoot(layout, aclContext);
        var report = StoragePreflight.Validate(layout, volume.Facts, root);

        ValidateManagedTree(layout, aclContext);

        return new VerifiedRuntimeLayout(
            layout,
            new WindowsStorageCapacityProbe(layout.Root, volume.DataVolumeId),
            volume.DataVolumeId,
            report.VerifiedAtUtc,
            report.AvailableFreeBytes);
    }

    private static void ValidateManagedTree(FixedRuntimeLayout layout, WindowsAclInspectionContext aclContext,
        CancellationToken cancellationToken = default)
    {
        var options = CreateEnumerationOptions();
        InspectManagedTree(layout.Root,
            directory => ValidateDirectoryChain(layout, directory, aclContext),
            directory => Directory.EnumerateFileSystemEntries(directory, "*", options),
            File.GetAttributes,
            (path, isDirectory) => WindowsAcl.InspectManagedChild(path, isDirectory, aclContext).IsAcceptable,
            cancellationToken, allowTransientSplashMissing: true,
            validateTransientBoundary: () => ValidateDirectoryChain(layout, ManagedChildAclInspector.SplashProfile,
                aclContext, inspectAllAncestorAcls: true));
    }

    private static System.IO.EnumerationOptions CreateEnumerationOptions() => new()
    {
        RecurseSubdirectories = false, IgnoreInaccessible = false,
        AttributesToSkip = 0, ReturnSpecialDirectories = false
    };

    private static void RequireDirectory(string path, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new StoragePreflightException($"Managed path contains a reparse point: {path}");
        if ((attributes & FileAttributes.Directory) == 0)
            throw new StoragePreflightException($"Managed path is not a directory: {path}");
    }

    private static void ValidateDirectoryChain(FixedRuntimeLayout layout, string directory,
        WindowsAclInspectionContext aclContext, bool inspectAllAncestorAcls = false)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!fullPath.Equals(layout.Root, StringComparison.OrdinalIgnoreCase) &&
            !fullPath.StartsWith(layout.Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new StoragePreflightException("The inspected directory escaped the managed root.");
        var current = layout.Root;
        InspectDirectory(current, isRoot: true);
        foreach (var segment in Path.GetRelativePath(layout.Root, fullPath).Split(Path.DirectorySeparatorChar))
        {
            if (segment == ".") continue;
            current = Path.Combine(current, segment);
            InspectDirectory(current, isRoot: false);
        }

        void InspectDirectory(string path, bool isRoot)
        {
            try
            {
                RequireDirectory(path, File.GetAttributes(path));
                // Every entry and queued leaf gets a fresh owner/DACL in the
                // shared walker. Ancestors need fresh attributes/reparse checks,
                // not repeated ACL reads for every deep sibling directory.
                // The root is ACL-checked at scan start; transient skips and
                // the stable cache boundary explicitly request the full chain.
                if (!inspectAllAncestorAcls && !(isRoot && fullPath.Equals(layout.Root, StringComparison.OrdinalIgnoreCase)))
                    return;
                var acceptable = isRoot ? WindowsAcl.Inspect(path, aclContext).IsAcceptable :
                    WindowsAcl.InspectManagedChild(path, true, aclContext).IsAcceptable;
                if (!acceptable)
                    throw new StoragePreflightException($"Managed path has an untrusted owner or ACL: {path}");
            }
            catch (Exception exception) when (ManagedSplashCachePolicy.IsMissingPath(exception) &&
                !ManagedSplashCachePolicy.IsTransientMissingDescendant(path, exception))
            {
                // Preserve the failing ancestor's identity. A caller scanning
                // a cache descendant must never forgive a vanished boundary
                // merely because it reappears before the boundary recheck.
                throw new StoragePreflightException($"Required managed directory disappeared: {path}");
            }
        }
    }

    /// <summary>
    /// Every entry is inspected, including hidden/system entries. Ancestors are
    /// revalidated immediately before enumerating each directory, rather than
    /// repeating every ancestor filesystem lookup for every sibling file.
    /// The delegates make traversal coverage/fail-closed behavior testable with
    /// an in-memory tree; production supplies live path, attribute and ACL reads.
    /// </summary>
    internal static void InspectManagedTree(string root,
        Action<string> validateDirectory,
        Func<string, IEnumerable<string>> enumerateChildren,
        Func<string, FileAttributes> readAttributes,
        Func<string, bool, bool> aclIsAcceptable,
        CancellationToken cancellationToken = default, bool allowTransientSplashMissing = false,
        Action? validateTransientBoundary = null)
    {
        var violation = ManagedTreeTraversal.FindFirstViolation(root, validateDirectory, enumerateChildren,
            readAttributes, aclIsAcceptable, allowTransientSplashMissing, validateTransientBoundary, cancellationToken);
        if (violation is not null) throw new StoragePreflightException(violation);
    }

    private static VolumeFactsWithIdentity ReadVolumeFacts(FixedRuntimeLayout layout)
    {
        var driveRoot = Path.GetPathRoot(layout.Root) ??
            throw new StoragePreflightException("The runtime root has no drive.");
        var driveLetter = driveRoot[0].ToString().ToUpperInvariant();
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ??
            throw new StoragePreflightException("The Windows system drive is unavailable.");
        var systemDriveLetter = systemRoot[0].ToString().ToUpperInvariant();
        var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
        scope.Connect();

        var dataVolume = ReadSingleVolume(scope, driveLetter);
        var systemVolume = ReadSingleVolume(scope, systemDriveLetter);
        if (dataVolume.UniqueId.Equals(
                systemVolume.UniqueId,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new StoragePreflightException(
                "D drive resolves to the same physical volume as the Windows system drive.");
        }

        var drive = new DriveInfo(driveRoot);
        return new VolumeFactsWithIdentity(
            new StorageVolumeFacts(
                Exists: true,
                DriveType: (DriveType)dataVolume.DriveType,
                IsReady: drive.IsReady,
                FileSystem: dataVolume.FileSystem,
                IsHealthy: dataVolume.HealthStatus == HealthyVolumeStatus,
                AvailableFreeBytes: checked((long)dataVolume.SizeRemaining)),
            dataVolume.UniqueId);
    }

    private static VolumeRecord ReadSingleVolume(
        ManagementScope scope,
        string driveLetter)
    {
        var query = new ObjectQuery(
            "SELECT DriveLetter, DriveType, FileSystem, SizeRemaining, HealthStatus, UniqueId " +
            $"FROM MSFT_Volume WHERE DriveLetter = '{driveLetter}'");
        using var searcher = new ManagementObjectSearcher(scope, query);
        using var results = searcher.Get();
        var records = new List<VolumeRecord>();
        foreach (ManagementObject volume in results)
        {
            using (volume)
            {
                if (volume["DriveType"] is not uint driveType ||
                    volume["SizeRemaining"] is not ulong sizeRemaining ||
                    volume["HealthStatus"] is not ushort healthStatus ||
                    volume["FileSystem"] is not string fileSystem ||
                    string.IsNullOrWhiteSpace(fileSystem) ||
                    volume["UniqueId"] is not string uniqueId ||
                    string.IsNullOrWhiteSpace(uniqueId))
                {
                    throw new StoragePreflightException(
                        $"Storage health facts for {driveLetter}: are missing or invalid.");
                }

                records.Add(new VolumeRecord(
                    driveType,
                    fileSystem,
                    sizeRemaining,
                    healthStatus,
                    uniqueId));
            }
        }

        if (records.Count != 1)
        {
            throw new StoragePreflightException(
                $"Expected one storage volume for {driveLetter}:, found {records.Count}.");
        }

        return records[0];
    }

    private static StorageRootFacts ProbeRoot(FixedRuntimeLayout layout, WindowsAclInspectionContext aclContext)
    {
        if (!Directory.Exists(layout.Root))
        {
            return new StorageRootFacts(
                layout.Root,
                Exists: false,
                IsReparsePoint: false,
                AclIsRestricted: false,
                WriteProbeSucceeded: false,
                AtomicMoveProbeSucceeded: false);
        }

        ManagedPathGuard.ValidateExistingPathChain(layout, layout.Root);
        var attributes = File.GetAttributes(layout.Root);
        var acl = WindowsAcl.Inspect(layout.Root, aclContext);
        var identifier = Guid.NewGuid().ToString("N");
        var pending = layout.ResolveUnderRoot($".startup-probe-{identifier}.tmp");
        var committed = layout.ResolveUnderRoot($".startup-probe-{identifier}.ready");
        var wrote = false;
        var moved = false;

        try
        {
            var bytes = Encoding.UTF8.GetBytes("qq-ai-assistant-storage-probe");
            using (var stream = new FileStream(
                       pending,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            wrote = true;
            File.Move(pending, committed);
            moved = File.Exists(committed);
        }
        finally
        {
            DeleteProbeFile(layout, pending);
            DeleteProbeFile(layout, committed);
        }

        return new StorageRootFacts(
            layout.Root,
            Exists: true,
            IsReparsePoint: (attributes & FileAttributes.ReparsePoint) != 0,
            AclIsRestricted: acl.IsAcceptable,
            WriteProbeSucceeded: wrote,
            AtomicMoveProbeSucceeded: moved);
    }

    private static StorageRootFacts ProbeRootReadOnly(FixedRuntimeLayout layout, WindowsAclInspectionContext aclContext)
    {
        if (!Directory.Exists(layout.Root))
        {
            return new StorageRootFacts(
                layout.Root,
                Exists: false,
                IsReparsePoint: false,
                AclIsRestricted: false,
                WriteProbeSucceeded: false,
                AtomicMoveProbeSucceeded: false);
        }

        ManagedPathGuard.ValidateExistingPathChain(layout, layout.Root);
        var attributes = File.GetAttributes(layout.Root);
        var acl = WindowsAcl.Inspect(layout.Root, aclContext);
        return new StorageRootFacts(
            layout.Root,
            Exists: true,
            IsReparsePoint: (attributes & FileAttributes.ReparsePoint) != 0,
            AclIsRestricted: acl.IsAcceptable,
            WriteProbeSucceeded: false,
            AtomicMoveProbeSucceeded: false);
    }

    private static void DeleteProbeFile(
        FixedRuntimeLayout layout,
        string probePath)
    {
        if (!File.Exists(probePath))
        {
            return;
        }

        ManagedPathGuard.ValidateExistingPathChain(layout, probePath);
        File.Delete(probePath);
    }

    private sealed record VolumeRecord(
        uint DriveType,
        string FileSystem,
        ulong SizeRemaining,
        ushort HealthStatus,
        string UniqueId);

    private sealed record VolumeFactsWithIdentity(
        StorageVolumeFacts Facts,
        string DataVolumeId);
}
