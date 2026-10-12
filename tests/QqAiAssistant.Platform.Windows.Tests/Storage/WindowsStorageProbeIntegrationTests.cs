using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

public sealed class WindowsStorageProbeIntegrationTests
{
    [Fact]
    public void Run_VerifiesTheApprovedDVolumeWithoutFallback()
    {
        var freeBytes = new DriveInfo("D").AvailableFreeSpace;
        if (freeBytes < StoragePressurePolicy.InstallationMinimumBytes)
        {
            var exception = Assert.Throws<StoragePreflightException>(() => WindowsStorageProbe.Run());
            Assert.Contains("15 GiB", exception.Message);
            return;
        }

        var verified = WindowsStorageProbe.Run();
        var fileSystem = new ManagedRuntimeFileSystem(verified);
        fileSystem.CreateApplicationDirectories();

        Assert.Equal(FixedRuntimeLayout.ProductionRoot, verified.Root);
        Assert.True(verified.AvailableFreeBytesAtVerification >=
                    StoragePressurePolicy.InstallationMinimumBytes);
        Assert.True(Directory.Exists(verified.Database));
        Assert.True(Directory.Exists(verified.Attachments));
        Assert.True(Directory.Exists(verified.Logs));
    }

    [Fact]
    public void ValidateReadOnlyManagedPath_AcceptsTheDDriveTestOutput()
    {
        var probePattern = ".startup-probe-*";
        var before = Directory.GetFiles(
            FixedRuntimeLayout.ProductionRoot,
            probePattern,
            SearchOption.TopDirectoryOnly);

        var report = WindowsStorageProbe.ValidateReadOnlyManagedPath(
            AppContext.BaseDirectory);

        var after = Directory.GetFiles(
            FixedRuntimeLayout.ProductionRoot,
            probePattern,
            SearchOption.TopDirectoryOnly);
        Assert.Equal(FixedRuntimeLayout.ProductionRoot, report.RootPath);
        Assert.Equal(before, after);
    }
}
