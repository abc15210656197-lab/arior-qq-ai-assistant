using System.Runtime.Versioning;
using System.Management;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.Platform.Windows.Storage;

internal sealed record WindowsRuntimeVolumeSnapshot(
    bool IsReady,
    DriveType DriveType,
    string FileSystem,
    ushort HealthStatus,
    long AvailableBytes,
    string UniqueId,
    bool RuntimeRootExists,
    bool RuntimeRootIsReparsePoint,
    bool RuntimeRootAclIsRestricted);

[SupportedOSPlatform("windows10.0.19041")]
internal sealed class WindowsStorageCapacityProbe(
    string runtimeRoot,
    string expectedVolumeId) :
    IStorageCapacityProbe
{
    private readonly string _runtimeRoot = Path.GetFullPath(runtimeRoot);
    private readonly string _driveRoot = Path.GetPathRoot(Path.GetFullPath(runtimeRoot)) ??
        throw new ArgumentException("Runtime root has no drive.", nameof(runtimeRoot));
    private readonly string _expectedVolumeId =
        !string.IsNullOrWhiteSpace(expectedVolumeId)
            ? expectedVolumeId
            : throw new ArgumentException(
                "Expected volume identity is required.",
                nameof(expectedVolumeId));

    public StorageCapacitySnapshot Capture()
    {
        try
        {
            var drive = new DriveInfo(_driveRoot);
            var driveLetter = _driveRoot[0].ToString().ToUpperInvariant();
            var current = ReadCurrentVolume(driveLetter);
            var rootExists = Directory.Exists(_runtimeRoot);
            var rootAttributes = rootExists
                ? File.GetAttributes(_runtimeRoot)
                : default;
            var snapshot = new WindowsRuntimeVolumeSnapshot(
                drive.IsReady,
                drive.DriveType,
                current.FileSystem,
                current.HealthStatus,
                checked((long)current.SizeRemaining),
                current.UniqueId,
                rootExists,
                (rootAttributes & FileAttributes.ReparsePoint) != 0,
                rootExists && WindowsAcl.Inspect(_runtimeRoot).IsAcceptable);
            return Evaluate(_expectedVolumeId, snapshot);
        }
        catch (Exception)
        {
            return Unavailable();
        }
    }

    internal static StorageCapacitySnapshot Evaluate(
        string expectedVolumeId,
        WindowsRuntimeVolumeSnapshot snapshot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedVolumeId);
        ArgumentNullException.ThrowIfNull(snapshot);

        var trusted = snapshot.IsReady &&
            snapshot.DriveType is DriveType.Fixed &&
            snapshot.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) &&
            snapshot.HealthStatus == 0 &&
            snapshot.AvailableBytes >= 0 &&
            snapshot.UniqueId.Equals(
                expectedVolumeId,
                StringComparison.OrdinalIgnoreCase) &&
            snapshot.RuntimeRootExists &&
            !snapshot.RuntimeRootIsReparsePoint &&
            snapshot.RuntimeRootAclIsRestricted;
        return trusted
            ? new StorageCapacitySnapshot(
                IsAvailable: true,
                snapshot.AvailableBytes,
                DateTimeOffset.UtcNow)
            : Unavailable();
    }

    private static CurrentVolumeRecord ReadCurrentVolume(string driveLetter)
    {
        var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
        scope.Connect();
        var query = new ObjectQuery(
            "SELECT DriveType, FileSystem, SizeRemaining, HealthStatus, UniqueId " +
            $"FROM MSFT_Volume WHERE DriveLetter = '{driveLetter}'");
        using var searcher = new ManagementObjectSearcher(scope, query);
        using var results = searcher.Get();
        var records = new List<CurrentVolumeRecord>();
        foreach (ManagementObject volume in results)
        {
            using (volume)
            {
                if (volume["DriveType"] is not uint driveType ||
                    volume["FileSystem"] is not string fileSystem ||
                    string.IsNullOrWhiteSpace(fileSystem) ||
                    volume["SizeRemaining"] is not ulong sizeRemaining ||
                    volume["HealthStatus"] is not ushort healthStatus ||
                    volume["UniqueId"] is not string uniqueId ||
                    string.IsNullOrWhiteSpace(uniqueId))
                {
                    throw new InvalidOperationException(
                        "The current D-drive identity is missing or invalid.");
                }

                records.Add(new CurrentVolumeRecord(
                    driveType,
                    fileSystem,
                    sizeRemaining,
                    healthStatus,
                    uniqueId));
            }
        }

        return records.Count == 1
            ? records[0]
            : throw new InvalidOperationException(
                $"Expected one current D-drive record, found {records.Count}.");
    }

    private static StorageCapacitySnapshot Unavailable() =>
        new(
            IsAvailable: false,
            AvailableBytes: 0,
            ObservedAtUtc: DateTimeOffset.UtcNow);

    private sealed record CurrentVolumeRecord(
        uint DriveType,
        string FileSystem,
        ulong SizeRemaining,
        ushort HealthStatus,
        string UniqueId);
}
