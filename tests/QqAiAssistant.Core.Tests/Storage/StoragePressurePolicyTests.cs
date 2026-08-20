using QqAiAssistant.Core.Storage;

namespace QqAiAssistant.Core.Tests.Storage;

public sealed class StoragePressurePolicyTests
{
    [Theory]
    [InlineData(15, true)]
    [InlineData(16, true)]
    [InlineData(14, false)]
    public void InstallationCapacity_UsesFifteenGiBBoundary(
        long availableGiB,
        bool expected)
    {
        var actual = StoragePressurePolicy.HasInstallationCapacity(
            availableGiB * StoragePressurePolicy.OneGiB);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(6, 1, StorageOperatingMode.Normal)]
    [InlineData(5, 0, StorageOperatingMode.Normal)]
    [InlineData(5, 1, StorageOperatingMode.PauseOptionalWrites)]
    [InlineData(2, 0, StorageOperatingMode.PauseOptionalWrites)]
    [InlineData(2, 1, StorageOperatingMode.ReadOnly)]
    [InlineData(1, 0, StorageOperatingMode.ReadOnly)]
    public void Evaluate_AppliesRemainingSpacePolicy(
        long availableGiB,
        long plannedWriteGiB,
        StorageOperatingMode expectedMode)
    {
        var decision = StoragePressurePolicy.Evaluate(
            availableGiB * StoragePressurePolicy.OneGiB,
            plannedWriteGiB * StoragePressurePolicy.OneGiB);

        Assert.Equal(expectedMode, decision.Mode);
    }

    [Fact]
    public void Evaluate_ReadOnlyModeDisablesEveryWriteClass()
    {
        var decision = StoragePressurePolicy.Evaluate(
            StoragePressurePolicy.OneGiB);

        Assert.False(decision.MayWriteDatabase);
        Assert.False(decision.MayDownloadAttachments);
        Assert.False(decision.MayRunHistoryBackfill);
    }

    [Fact]
    public void Evaluate_RejectsNegativeInputs()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            StoragePressurePolicy.Evaluate(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            StoragePressurePolicy.Evaluate(1, -1));
    }
}
