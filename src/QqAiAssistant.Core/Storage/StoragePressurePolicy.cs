namespace QqAiAssistant.Core.Storage;

public enum StorageOperatingMode
{
    Normal,
    PauseOptionalWrites,
    ReadOnly
}

public sealed record StoragePressureDecision(
    StorageOperatingMode Mode,
    long AvailableBytes,
    long PlannedWriteBytes,
    long RemainingBytes)
{
    public bool MayWriteDatabase => Mode is not StorageOperatingMode.ReadOnly;

    public bool MayDownloadAttachments => Mode is StorageOperatingMode.Normal;

    public bool MayRunHistoryBackfill => Mode is StorageOperatingMode.Normal;
}

public static class StoragePressurePolicy
{
    public const long OneGiB = 1024L * 1024L * 1024L;
    public const long InstallationMinimumBytes = 15L * OneGiB;
    public const long OptionalWriteFloorBytes = 5L * OneGiB;
    public const long ReadOnlyFloorBytes = 2L * OneGiB;

    public static bool HasInstallationCapacity(long availableBytes) =>
        availableBytes >= InstallationMinimumBytes;

    public static StoragePressureDecision Evaluate(
        long availableBytes,
        long plannedWriteBytes = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(availableBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(plannedWriteBytes);

        var remainingBytes = plannedWriteBytes >= availableBytes
            ? 0
            : availableBytes - plannedWriteBytes;

        var mode = remainingBytes < ReadOnlyFloorBytes
            ? StorageOperatingMode.ReadOnly
            : remainingBytes < OptionalWriteFloorBytes
                ? StorageOperatingMode.PauseOptionalWrites
                : StorageOperatingMode.Normal;

        return new StoragePressureDecision(
            mode,
            availableBytes,
            plannedWriteBytes,
            remainingBytes);
    }
}
