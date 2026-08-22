using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

public sealed class VerifiedLayoutBoundaryTests
{
    [Fact]
    public void ProductionLayoutFactory_IsNotPublic()
    {
        var publicFactory = typeof(FixedRuntimeLayout).GetMethod(
            "CreateProduction",
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.Static);

        Assert.Null(publicFactory);
    }

    [Fact]
    public void ManagedFileSystem_RequiresVerifiedCapability()
    {
        var constructors = typeof(ManagedRuntimeFileSystem).GetConstructors();

        var constructor = Assert.Single(constructors);
        Assert.Equal(
            [typeof(VerifiedRuntimeLayout)],
            constructor.GetParameters().Select(parameter => parameter.ParameterType));
    }

    [Fact]
    public void VerifiedCapability_DoesNotExposeTheRawWriteGate()
    {
        var publicGate = typeof(VerifiedRuntimeLayout).GetProperty("WriteGate");
        var publicGateType = typeof(VerifiedRuntimeLayout).Assembly.GetType(
            "QqAiAssistant.Core.Storage.StorageWriteGate",
            throwOnError: true)!.IsPublic;

        Assert.Null(publicGate);
        Assert.False(publicGateType);
    }

    [Fact]
    public void ManagedFileSystem_DoesNotCreateDirectoriesWhenGateDeniesWrite()
    {
        var testRoot = Path.Combine(
            FixedRuntimeLayout.ProductionRoot,
            "Temp",
            $"managed-runtime-boundary-{Guid.NewGuid():N}");
        Directory.CreateDirectory(testRoot);
        try
        {
            var layout = FixedRuntimeLayout.CreateForTests(testRoot);
            var verified = new VerifiedRuntimeLayout(
                layout,
                new UnavailableProbe(),
                "fixture-volume",
                DateTimeOffset.UtcNow,
                availableFreeBytes: 0);
            var fileSystem = new ManagedRuntimeFileSystem(verified);

            Assert.Throws<StorageWriteDeniedException>(
                fileSystem.CreateApplicationDirectories);
            Assert.False(Directory.Exists(layout.Database));
            Assert.False(Directory.Exists(layout.Attachments));
        }
        finally
        {
            // This exact GUID-scoped test directory is created above and is
            // empty when the fail-closed assertion succeeds.
            if (Directory.Exists(testRoot))
            {
                Directory.Delete(testRoot, recursive: false);
            }
        }
    }

    private sealed class UnavailableProbe : IStorageCapacityProbe
    {
        public StorageCapacitySnapshot Capture() =>
            new(false, 0, DateTimeOffset.UtcNow);
    }
}
