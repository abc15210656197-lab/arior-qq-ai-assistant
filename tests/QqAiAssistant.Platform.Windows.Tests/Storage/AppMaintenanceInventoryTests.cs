using System.Security.AccessControl;
using System.Security.Principal;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

/// <summary>Synthetic release and scratch directories under a fresh test root only; no installed program is touched.</summary>
[Collection(ManagedRuntimeTreeInspectionCollection.Name)]
public sealed class AppMaintenanceInventoryTests
{
    private static readonly DateTimeOffset Base = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void KeepsTheRunningNewestAndPreviousReleaseAndIgnoresAnythingTheInstallerDidNotMake()
    {
        using var root = new SyntheticRoot();
        var releases = Enumerable.Range(0, 5).Select(day => root.Release(Base.AddDays(day), 1000 + day)).ToArray();
        root.Directory(@"App\current", "QqAiAssistant.App.dll", 10);
        root.Directory(@"App\release-20261120-000000-" + new string('a', 32), "QqAiAssistant.App.dll", 10); // no marker
        root.Directory(@"App\release-2026-bad", AppMaintenanceInventory.ReleaseMarker, 1);
        var inventory = root.Inventory(running: releases[2]);

        var entries = inventory.ReadReleases();

        Assert.Equal(Enumerable.Reverse(releases), entries.Select(item => item.Name));
        Assert.Equal([AppReleaseRole.Newest, AppReleaseRole.Fallback, AppReleaseRole.Running, AppReleaseRole.Removable, AppReleaseRole.Removable],
            entries.Select(item => item.Role));
        Assert.Equal(1001 + AppMaintenanceInventory.ReleaseMarker.Length, entries.Single(item => item.Name == releases[1]).Bytes);
    }

    [Fact]
    public void DeletesOnlyConfirmedRemovableReleasesAndNeverTheKeptOnesOrOtherDirectories()
    {
        using var root = new SyntheticRoot();
        var releases = Enumerable.Range(0, 4).Select(day => root.Release(Base.AddDays(day), 2000)).ToArray();
        root.Directory(@"App\current", "QqAiAssistant.App.dll", 10);
        var inventory = root.Inventory(running: releases[3]);

        var result = inventory.DeleteReleases([releases[0], releases[3], releases[2], "current", @"..\Data"]);

        Assert.Equal(1, result.Removed);
        Assert.False(Directory.Exists(root.Path(@"App\" + releases[0])));
        Assert.True(Directory.Exists(root.Path(@"App\" + releases[1])));
        Assert.True(Directory.Exists(root.Path(@"App\" + releases[2])));
        Assert.True(Directory.Exists(root.Path(@"App\" + releases[3])));
        Assert.True(Directory.Exists(root.Path(@"App\current")));
        Assert.Equal(2000 + AppMaintenanceInventory.ReleaseMarker.Length, result.RemovedBytes);
        Assert.DoesNotContain(Directory.EnumerateDirectories(root.Path("App")), path => System.IO.Path.GetFileName(path).StartsWith(".removing-", StringComparison.Ordinal));
    }

    [Fact]
    public void DeletesOnlyTheChosenOldVersionsAndLeavesTheOtherRemovableOnesWithTheirInstallTimes()
    {
        using var root = new SyntheticRoot();
        var releases = Enumerable.Range(0, 5).Select(day => root.Release(Base.AddDays(day).AddHours(day), 700)).ToArray();
        var inventory = root.Inventory(running: null);
        Assert.Equal([Base.AddDays(2).AddHours(2), Base.AddDays(1).AddHours(1), Base],
            inventory.ReadReleases().Where(item => item.CanRemove).Select(item => item.InstalledUtc));

        var result = inventory.DeleteReleases([releases[1]]);

        Assert.Equal(1, result.Removed);
        Assert.False(Directory.Exists(root.Path(@"App\" + releases[1])));
        foreach (var kept in new[] { releases[0], releases[2], releases[3], releases[4] })
            Assert.True(Directory.Exists(root.Path(@"App\" + kept)));
        Assert.Equal([releases[2], releases[0]], inventory.ReadReleases().Where(item => item.CanRemove).Select(item => item.Name));
    }

    [Fact]
    public void AReleaseWithAnOpenFileIsSkippedWholeRatherThanHalfDeleted()
    {
        using var root = new SyntheticRoot();
        var releases = Enumerable.Range(0, 3).Select(day => root.Release(Base.AddDays(day), 500)).ToArray();
        var inventory = root.Inventory(running: null);
        var held = root.Path(@"App\" + releases[0] + @"\QqAiAssistant.App.dll");

        MaintenanceCleanupResult result;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read)) result = inventory.DeleteReleases([releases[0]]);

        Assert.Equal(0, result.Removed);
        Assert.Equal(1, result.SkippedInUse);
        Assert.True(File.Exists(held));
        Assert.True(File.Exists(root.Path(@"App\" + releases[0] + @"\" + AppMaintenanceInventory.ReleaseMarker)));
    }

    [Fact]
    public void TemporaryCleanupTouchesOnlyTheProgramsOwnOldScratchFiles()
    {
        using var root = new SyntheticRoot();
        var old = DateTime.UtcNow.AddHours(-3);
        root.Directory(@"Temp\Harness\" + new string('1', 32) + @"\work", "state.json", 300, old);
        root.Directory(@"Temp\Harness\" + new string('2', 32) + @"\work", "state.json", 400); // just created
        root.Directory(@"Temp\OpenedAttachments", "copy.pdf", 200, old);
        root.Directory(@"Temp\SomeoneElse", "notes.log", 50, old);
        var inventory = root.Inventory(running: null);

        Assert.Equal(500, inventory.ReadTemporaryFiles().Bytes);
        var result = inventory.DeleteTemporaryFiles();

        Assert.Equal(2, result.Removed);
        Assert.Equal(500, result.RemovedBytes);
        Assert.False(Directory.Exists(root.Path(@"Temp\Harness\" + new string('1', 32))));
        Assert.True(Directory.Exists(root.Path(@"Temp\Harness\" + new string('2', 32))));
        Assert.False(File.Exists(root.Path(@"Temp\OpenedAttachments\copy.pdf")));
        Assert.True(File.Exists(root.Path(@"Temp\SomeoneElse\notes.log")));
    }

    private sealed class SyntheticRoot : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\app-maintenance-tests";
        private readonly string _root = System.IO.Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        private readonly VerifiedRuntimeLayout _runtime;

        public SyntheticRoot()
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _root);
            System.IO.Directory.CreateDirectory(_root);
            new DirectoryInfo(_root).SetAccessControl(CreateCanonicalAcl());
            _runtime = new VerifiedRuntimeLayout(FixedRuntimeLayout.CreateForTests(_root), new Capacity(),
                "synthetic-maintenance-volume", DateTimeOffset.UtcNow, 32L << 30);
        }

        public string Path(string relative) => System.IO.Path.Combine(_root, relative);

        public AppMaintenanceInventory Inventory(string? running) =>
            new(_runtime, running is null ? null : Path(@"App\" + running) + System.IO.Path.DirectorySeparatorChar);

        public string Release(DateTimeOffset installed, int payloadBytes)
        {
            var name = $"release-{installed.UtcDateTime:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
            Directory(@"App\" + name, "QqAiAssistant.App.dll", payloadBytes);
            File.WriteAllText(Path(@"App\" + name + @"\" + AppMaintenanceInventory.ReleaseMarker), AppMaintenanceInventory.ReleaseMarker);
            return name;
        }

        public void Directory(string relative, string file, int bytes, DateTime? writtenUtc = null)
        {
            var directory = Path(relative);
            System.IO.Directory.CreateDirectory(directory);
            File.WriteAllBytes(System.IO.Path.Combine(directory, file), new byte[bytes]);
            if (writtenUtc is not { } stamp) return;
            File.SetLastWriteTimeUtc(System.IO.Path.Combine(directory, file), stamp);
            for (var current = directory; current.Length > _root.Length; current = System.IO.Path.GetDirectoryName(current)!)
                System.IO.Directory.SetLastWriteTimeUtc(current, stamp);
        }

        public void Dispose()
        {
            var resolved = System.IO.Path.GetFullPath(_root);
            if (!string.Equals(System.IO.Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(System.IO.Path.GetFileName(resolved), "N", out _)) throw new InvalidOperationException("Unsafe synthetic cleanup path.");
            foreach (var entry in System.IO.Directory.EnumerateFileSystemEntries(resolved, "*", SearchOption.AllDirectories))
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Synthetic cleanup rejected a link.");
            System.IO.Directory.Delete(resolved, recursive: true);
        }

        private static DirectorySecurity CreateCanonicalAcl()
        {
            using var identity = WindowsIdentity.GetCurrent();
            var current = identity.User ?? throw new InvalidOperationException();
            var acl = new DirectorySecurity();
            acl.SetOwner(current); acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var principal in new[] { current, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                acl.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            return acl;
        }
    }

    private sealed class Capacity : IStorageCapacityProbe
    { public StorageCapacitySnapshot Capture() => new(true, 32L << 30, DateTimeOffset.UtcNow); }
}
