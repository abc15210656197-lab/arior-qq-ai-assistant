using System.Runtime.Versioning;
using QqAiAssistant.Core.Storage;

namespace QqAiAssistant.Platform.Windows.Storage;

[SupportedOSPlatform("windows10.0.19041")]
internal sealed class WindowsStorageCapacityProbe(string runtimeRoot) :
    IStorageCapacityProbe
{
    private readonly string _driveRoot =
        Path.GetPathRoot(Path.GetFullPath(runtimeRoot)) ??
        throw new ArgumentException("Runtime root has no drive.", nameof(runtimeRoot));

    public StorageCapacitySnapshot Capture()
    {
        try
        {
            var drive = new DriveInfo(_driveRoot);
            if (!drive.IsReady || drive.DriveType is not DriveType.Fixed)
            {
                return Unavailable();
            }

            return new StorageCapacitySnapshot(
                IsAvailable: true,
                AvailableBytes: drive.AvailableFreeSpace,
                ObservedAtUtc: DateTimeOffset.UtcNow);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return Unavailable();
        }
    }

    private static StorageCapacitySnapshot Unavailable() =>
        new(
            IsAvailable: false,
            AvailableBytes: 0,
            ObservedAtUtc: DateTimeOffset.UtcNow);
}
