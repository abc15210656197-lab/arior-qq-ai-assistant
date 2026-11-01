using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

[Collection(ManagedRuntimeTreeInspectionCollection.Name)]
public sealed class WindowsStorageProbeIntegrationTests
{
    [Fact]
    public void Run_VerifiesTheApprovedDVolumeWithoutFallback()
    {
        var freeBytes = new DriveInfo("D").AvailableFreeSpace;
        if (freeBytes < StoragePressurePolicy.InstallationMinimumBytes)
        {
            var exception = Assert.Throws<StoragePreflightException>(() => WindowsStorageProbe.Run());
            Assert.Contains("5 GiB", exception.Message);
            return;
        }

        var verified = WindowsStorageProbe.RunForManagedApplication(AppContext.BaseDirectory);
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
    public void RunForManagedApplication_CancelledBeforeStartDoesNotCreateProbeFiles()
    {
        var before = Directory.GetFiles(FixedRuntimeLayout.ProductionRoot,
            ".startup-probe-*", SearchOption.TopDirectoryOnly);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() => WindowsStorageProbe.RunForManagedApplication(
            AppContext.BaseDirectory, cancellation.Token));

        var after = Directory.GetFiles(FixedRuntimeLayout.ProductionRoot,
            ".startup-probe-*", SearchOption.TopDirectoryOnly);
        Assert.Equal(before, after);
    }

    [Fact]
    public void RunForManagedApplication_RejectsApplicationOutsideManagedRootBeforeProbeWrite()
    {
        var before = Directory.GetFiles(FixedRuntimeLayout.ProductionRoot,
            ".startup-probe-*", SearchOption.TopDirectoryOnly);

        Assert.Throws<StoragePreflightException>(() => WindowsStorageProbe.RunForManagedApplication(
            Environment.SystemDirectory));

        var after = Directory.GetFiles(FixedRuntimeLayout.ProductionRoot,
            ".startup-probe-*", SearchOption.TopDirectoryOnly);
        Assert.Equal(before, after);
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
