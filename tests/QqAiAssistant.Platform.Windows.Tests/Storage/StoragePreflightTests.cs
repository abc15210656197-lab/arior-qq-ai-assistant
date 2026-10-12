using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

public sealed class StoragePreflightTests
{
    private static readonly FixedRuntimeLayout Layout =
        FixedRuntimeLayout.CreateForTests(@"D:\FixtureRoot");

    private static readonly StorageVolumeFacts ValidVolume = new(
        Exists: true,
        DriveType: DriveType.Fixed,
        IsReady: true,
        FileSystem: "NTFS",
        IsHealthy: true,
        AvailableFreeBytes: 20L * StoragePressurePolicy.OneGiB);

    private static readonly StorageRootFacts ValidRoot = new(
        FullPath: @"D:\FixtureRoot",
        Exists: true,
        IsReparsePoint: false,
        AclIsRestricted: true,
        WriteProbeSucceeded: true,
        AtomicMoveProbeSucceeded: true);

    [Fact]
    public void Validate_AcceptsFullyVerifiedFacts()
    {
        var verifiedAt = DateTimeOffset.Parse("2026-08-20T12:00:00Z");

        var report = StoragePreflight.Validate(
            Layout,
            ValidVolume,
            ValidRoot,
            verifiedAt);

        Assert.Equal(Layout.Root, report.RootPath);
        Assert.Equal(verifiedAt, report.VerifiedAtUtc);
    }

    [Fact]
    public void ValidateReadOnly_DoesNotRequireWriteProbeFacts()
    {
        var readOnlyRoot = ValidRoot with
        {
            WriteProbeSucceeded = false,
            AtomicMoveProbeSucceeded = false
        };

        var report = StoragePreflight.ValidateReadOnly(
            Layout,
            ValidVolume,
            readOnlyRoot);

        Assert.Equal(Layout.Root, report.RootPath);
    }

    [Theory]
    [MemberData(nameof(InvalidVolumes))]
    public void Validate_RejectsInvalidVolume(StorageVolumeFacts volume)
    {
        Assert.Throws<StoragePreflightException>(() =>
            StoragePreflight.Validate(Layout, volume, ValidRoot));
    }

    [Fact]
    public void ValidateReadOnly_CanOpenExistingDataBelowInstallationCapacity()
    {
        var lowCapacityVolume = ValidVolume with { AvailableFreeBytes = 2L * StoragePressurePolicy.OneGiB };

        var report = StoragePreflight.ValidateReadOnly(Layout, lowCapacityVolume, ValidRoot);

        Assert.Equal(lowCapacityVolume.AvailableFreeBytes, report.AvailableFreeBytes);
        Assert.Throws<StoragePreflightException>(() => StoragePreflight.Validate(Layout, lowCapacityVolume, ValidRoot));
    }

    [Theory]
    [MemberData(nameof(InvalidRoots))]
    public void Validate_RejectsInvalidRoot(StorageRootFacts root)
    {
        Assert.Throws<StoragePreflightException>(() =>
            StoragePreflight.Validate(Layout, ValidVolume, root));
    }

    public static TheoryData<StorageVolumeFacts> InvalidVolumes =>
        new()
        {
            ValidVolume with { Exists = false },
            ValidVolume with { DriveType = DriveType.Removable },
            ValidVolume with { IsReady = false },
            ValidVolume with { FileSystem = "exFAT" },
            ValidVolume with { IsHealthy = false },
            ValidVolume with
            {
                AvailableFreeBytes =
                    StoragePressurePolicy.InstallationMinimumBytes - 1
            }
        };

    public static TheoryData<StorageRootFacts> InvalidRoots =>
        new()
        {
            ValidRoot with { FullPath = @"D:\AnotherRoot" },
            ValidRoot with { Exists = false },
            ValidRoot with { IsReparsePoint = true },
            ValidRoot with { AclIsRestricted = false },
            ValidRoot with { WriteProbeSucceeded = false },
            ValidRoot with { AtomicMoveProbeSucceeded = false }
        };
}
