using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

public sealed class WindowsStorageProbeIntegrationTests
{
    [Fact]
    public void Run_VerifiesTheApprovedDVolumeWithoutFallback()
    {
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
}
