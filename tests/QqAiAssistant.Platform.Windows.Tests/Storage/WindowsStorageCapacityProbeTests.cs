using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

public sealed class WindowsStorageCapacityProbeTests
{
    [Fact]
    public void Evaluate_RejectsAReplacementVolumeIdentity()
    {
        var snapshot = TrustedSnapshot() with { UniqueId = "volume-b" };

        var result = WindowsStorageCapacityProbe.Evaluate("volume-a", snapshot);

        Assert.False(result.IsAvailable);
        Assert.Equal(0, result.AvailableBytes);
    }

    [Fact]
    public void Evaluate_AcceptsOnlyTheVerifiedHealthyVolumeAndRoot()
    {
        var result = WindowsStorageCapacityProbe.Evaluate(
            "volume-a",
            TrustedSnapshot());

        Assert.True(result.IsAvailable);
        Assert.Equal(10 * 1024L * 1024L, result.AvailableBytes);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public void Evaluate_RejectsAnUntrustedRuntimeRoot(
        bool rootExists,
        bool rootIsReparsePoint,
        bool rootAclIsRestricted)
    {
        var snapshot = TrustedSnapshot() with
        {
            RuntimeRootExists = rootExists,
            RuntimeRootIsReparsePoint = rootIsReparsePoint,
            RuntimeRootAclIsRestricted = rootAclIsRestricted
        };

        Assert.False(
            WindowsStorageCapacityProbe.Evaluate("volume-a", snapshot).IsAvailable);
    }

    private static WindowsRuntimeVolumeSnapshot TrustedSnapshot() =>
        new(
            IsReady: true,
            DriveType.Fixed,
            FileSystem: "NTFS",
            HealthStatus: 0,
            AvailableBytes: 10 * 1024L * 1024L,
            UniqueId: "volume-a",
            RuntimeRootExists: true,
            RuntimeRootIsReparsePoint: false,
            RuntimeRootAclIsRestricted: true);
}
