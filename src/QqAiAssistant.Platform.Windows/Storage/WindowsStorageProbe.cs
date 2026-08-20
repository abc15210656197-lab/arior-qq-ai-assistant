using System.Management;
using System.Runtime.Versioning;
using System.Text;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.Platform.Windows.Storage;

[SupportedOSPlatform("windows10.0.19041")]
public static class WindowsStorageProbe
{
    private const ushort HealthyVolumeStatus = 0;

    public static VerifiedRuntimeLayout Run() =>
        Run(FixedRuntimeLayout.CreateProduction());

    internal static VerifiedRuntimeLayout Run(FixedRuntimeLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            throw new PlatformNotSupportedException(
                "Windows 10 version 2004 or newer is required.");
        }

        var volume = ReadVolumeFacts(layout);
        var root = ProbeRoot(layout);
        var report = StoragePreflight.Validate(layout, volume, root);

        foreach (var managedPath in GetManagedPaths(layout))
        {
            ManagedPathGuard.ValidateExistingPathChain(layout, managedPath);
        }

        return new VerifiedRuntimeLayout(
            layout,
            new WindowsStorageCapacityProbe(layout.Root),
            report.VerifiedAtUtc,
            report.AvailableFreeBytes);
    }

    private static IEnumerable<string> GetManagedPaths(FixedRuntimeLayout layout)
    {
        yield return layout.AppCurrent;
        yield return layout.AppStaging;
        yield return layout.Database;
        yield return layout.Attachments;
        yield return layout.State;
        yield return layout.ManagedBackups;
        yield return layout.ExportBackups;
        yield return layout.Logs;
        yield return layout.Temp;
        yield return layout.ThirdParty;
        yield return layout.Toolchain;
        yield return layout.Build;
    }

    private static StorageVolumeFacts ReadVolumeFacts(FixedRuntimeLayout layout)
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
        return new StorageVolumeFacts(
            Exists: true,
            DriveType: (DriveType)dataVolume.DriveType,
            IsReady: drive.IsReady,
            FileSystem: dataVolume.FileSystem,
            IsHealthy: dataVolume.HealthStatus == HealthyVolumeStatus,
            AvailableFreeBytes: checked((long)dataVolume.SizeRemaining));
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

    private static StorageRootFacts ProbeRoot(FixedRuntimeLayout layout)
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
        var acl = WindowsAcl.Inspect(layout.Root);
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
}
