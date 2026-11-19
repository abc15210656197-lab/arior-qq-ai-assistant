using System.Globalization;
using System.Text.RegularExpressions;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.Platform.Windows.Storage;

/// <summary>Why an installed release is kept or may be removed.</summary>
public enum AppReleaseRole { Removable, Running, Newest, Fallback }

public sealed record AppReleaseEntry(string Name, DateTimeOffset InstalledUtc, long Bytes, bool IsComplete, AppReleaseRole Role)
{
    public bool CanRemove => Role == AppReleaseRole.Removable;
}

public sealed record MaintenanceCleanupResult(int Removed, long RemovedBytes, int SkippedInUse, int Failed);

public sealed record TemporaryFilesSummary(long Bytes, long Entries, bool IsComplete);

/// <summary>
/// Old installed program versions and the program's own scratch files. Only installer-made
/// <c>App\release-*</c> directories and three code-defined areas under <c>Temp</c> are ever touched.
/// </summary>
public sealed class AppMaintenanceInventory
{
    private readonly FixedRuntimeLayout _layout;
    private readonly string? _runningDirectory;

    public AppMaintenanceInventory(VerifiedRuntimeLayout runtime, string? runningDirectory)
        : this((runtime ?? throw new ArgumentNullException(nameof(runtime))).Layout, runningDirectory) { }

    private AppMaintenanceInventory(FixedRuntimeLayout layout, string? runningDirectory)
    { _layout = layout; _runningDirectory = runningDirectory; }

    /// <summary>
    /// For a startup that stopped below the 5 GiB requirement: verifies the fixed root and its permissions read-only
    /// (no capacity requirement, no probe write) so old versions and scratch files can still be removed.
    /// It grants no archive or write capability beyond these two kinds of deletion.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.19041")]
    public static AppMaintenanceInventory OpenForLowSpace(string runningDirectory)
    {
        WindowsStorageProbe.ValidateReadOnlyManagedPath(runningDirectory);
        return new(FixedRuntimeLayout.CreateProduction(), runningDirectory);
    }

    /// <summary>Free space on the volume of the fixed root.</summary>
    public long AvailableBytes => new DriveInfo(Path.GetPathRoot(_layout.Root)!).AvailableFreeSpace;

    public const string ReleaseMarker = ".qq-ai-live.json";
    public static readonly TimeSpan MinimumTemporaryAge = TimeSpan.FromMinutes(10);
    private const string RemovingPrefix = ".removing-";
    private const int MaximumEntries = 50_000;
    private static readonly Regex ReleaseName = new(@"\Arelease-([0-9]{8})-([0-9]{6})-[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    // Scratch areas the program itself creates (engine profiles, opened-attachment copies, academic replays).
    // Anything else under Temp may belong to someone else and is left alone.
    private static readonly string[] TemporaryAreas = ["Harness", "OpenedAttachments", "AcademicReplay"];
    private static readonly EnumerationOptions Walk = new()
    { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };

    private string AppRoot => _layout.ResolveUnderRoot("App");

    /// <summary>Installed releases, newest first. The running, newest and the one before the newest are kept.</summary>
    public IReadOnlyList<AppReleaseEntry> ReadReleases(CancellationToken token = default) =>
        CaptureReleases(token).Select(item =>
        {
            var (bytes, _, complete) = Measure(Path.Combine(AppRoot, item.Name), token);
            return new AppReleaseEntry(item.Name, item.InstalledUtc, bytes, complete, item.Role);
        }).ToArray();

    /// <summary>
    /// Removes the confirmed releases that are still removable. Each is first renamed aside, which Windows refuses
    /// while a program inside it is running, so a release in use is skipped whole rather than half-deleted.
    /// </summary>
    public MaintenanceCleanupResult DeleteReleases(IReadOnlyCollection<string> confirmedNames, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(confirmedNames);
        var removable = CaptureReleases(token).Where(item => item.Role == AppReleaseRole.Removable)
            .Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        int removed = 0, inUse = 0, failed = 0; long bytes = 0;
        // Leftovers of an interrupted earlier removal are finished first.
        foreach (var leftover in Directory.Exists(AppRoot) ? Directory.EnumerateDirectories(AppRoot, RemovingPrefix + "release-*") : [])
        {
            token.ThrowIfCancellationRequested();
            if (!ReleaseName.IsMatch(Path.GetFileName(leftover)[RemovingPrefix.Length..])) continue;
            var size = Measure(leftover, token).Bytes;
            if (TryDeleteTree(leftover)) { bytes += size; } else failed++;
        }
        foreach (var name in confirmedNames.Distinct(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (!removable.Contains(name)) continue;
            var source = Path.Combine(AppRoot, name);
            var size = Measure(source, token).Bytes;
            switch (MoveAsideAndDelete(source, Path.Combine(AppRoot, RemovingPrefix + name)))
            {
                case Outcome.Removed: removed++; bytes += size; break;
                case Outcome.InUse: inUse++; break;
                default: failed++; break;
            }
        }
        return new(removed, bytes, inUse, failed);
    }

    /// <summary>Size of the program's own scratch files that are old enough to remove.</summary>
    public TemporaryFilesSummary ReadTemporaryFiles(CancellationToken token = default)
    {
        long bytes = 0, entries = 0; var complete = true;
        foreach (var entry in TemporaryEntries(token))
        {
            var (size, files, done) = entry.IsDirectory ? Measure(entry.Path, token) : (new FileInfo(entry.Path).Length, 1L, true);
            bytes += size; entries += files; complete &= done;
        }
        return new(bytes, entries, complete);
    }

    /// <summary>Removes old scratch files; anything still open is skipped.</summary>
    public MaintenanceCleanupResult DeleteTemporaryFiles(CancellationToken token = default)
    {
        int removed = 0, inUse = 0, failed = 0; long bytes = 0;
        foreach (var entry in TemporaryEntries(token).ToArray())
        {
            token.ThrowIfCancellationRequested();
            if (!entry.IsDirectory)
            {
                var size = new FileInfo(entry.Path).Length;
                try { ClearReadOnly(entry.Path); File.Delete(entry.Path); removed++; bytes += size; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { inUse++; }
                continue;
            }
            var measured = Measure(entry.Path, token).Bytes;
            var aside = Path.Combine(Path.GetDirectoryName(entry.Path)!, RemovingPrefix + Path.GetFileName(entry.Path));
            switch (MoveAsideAndDelete(entry.Path, aside))
            {
                case Outcome.Removed: removed++; bytes += measured; break;
                case Outcome.InUse: inUse++; break;
                default: failed++; break;
            }
        }
        return new(removed, bytes, inUse, failed);
    }

    private IReadOnlyList<(string Name, DateTimeOffset InstalledUtc, AppReleaseRole Role)> CaptureReleases(CancellationToken token)
    {
        var root = AppRoot;
        Check(root);
        if (!Directory.Exists(root)) return [];
        var found = new List<(string Name, DateTimeOffset InstalledUtc)>();
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(directory);
            var match = ReleaseName.Match(name);
            if (!match.Success || !DateTime.TryParseExact(match.Groups[1].Value + match.Groups[2].Value, "yyyyMMddHHmmss",
                    CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var installed)) continue;
            // Only directories the installer made: a real directory carrying its marker file.
            var marker = Path.Combine(directory, ReleaseMarker);
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 || !File.Exists(marker) ||
                (File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0) continue;
            Check(directory);
            found.Add((name, new DateTimeOffset(installed, TimeSpan.Zero)));
        }
        var ordered = found.OrderByDescending(item => item.InstalledUtc).ThenByDescending(item => item.Name, StringComparer.Ordinal).ToArray();
        var running = RunningReleaseName(root);
        return ordered.Select((item, index) => (item.Name, item.InstalledUtc,
            string.Equals(item.Name, running, StringComparison.OrdinalIgnoreCase) ? AppReleaseRole.Running :
            index == 0 ? AppReleaseRole.Newest : index == 1 ? AppReleaseRole.Fallback : AppReleaseRole.Removable)).ToArray();
    }

    private string? RunningReleaseName(string root)
    {
        if (string.IsNullOrWhiteSpace(_runningDirectory)) return null;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_runningDirectory));
        return string.Equals(Path.GetDirectoryName(full), root, StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(full) : null;
    }

    private IEnumerable<(string Path, bool IsDirectory)> TemporaryEntries(CancellationToken token)
    {
        var threshold = DateTime.UtcNow - MinimumTemporaryAge;
        foreach (var area in TemporaryAreas)
        {
            var directory = Path.Combine(_layout.Temp, area);
            Check(directory);
            if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                var written = isDirectory ? Directory.GetLastWriteTimeUtc(entry) : File.GetLastWriteTimeUtc(entry);
                // A just-created engine profile or copy may be in use before anything holds it open.
                if (written > threshold && !Path.GetFileName(entry).StartsWith(RemovingPrefix, StringComparison.Ordinal)) continue;
                yield return (entry, isDirectory);
            }
        }
    }

    private enum Outcome { Removed, InUse, Failed }

    private Outcome MoveAsideAndDelete(string source, string aside)
    {
        Check(source);
        if (!Path.GetFileName(source).StartsWith(RemovingPrefix, StringComparison.Ordinal))
        {
            if (Directory.Exists(aside) && !TryDeleteTree(aside)) return Outcome.Failed;
            try { Directory.Move(source, aside); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Outcome.InUse; }
        }
        else aside = source;
        return TryDeleteTree(aside) ? Outcome.Removed : Outcome.Failed;
    }

    private bool TryDeleteTree(string directory)
    {
        try
        {
            Check(directory);
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return false;
            foreach (var file in Directory.EnumerateFiles(directory, "*", Walk)) ClearReadOnly(file);
            // Directory.Delete removes links inside the tree without following them.
            Directory.Delete(directory, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void ClearReadOnly(string file)
    {
        var attributes = File.GetAttributes(file);
        if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
    }

    private static (long Bytes, long Files, bool Complete) Measure(string directory, CancellationToken token)
    {
        long bytes = 0, files = 0;
        if (!Directory.Exists(directory)) return (0, 0, true);
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*", Walk))
        {
            token.ThrowIfCancellationRequested();
            if (++files > MaximumEntries) return (bytes, files - 1, false);
            bytes += file.Length;
        }
        return (bytes, files, true);
    }

    private void Check(string path)
    {
        ManagedPathGuard.ValidateExistingPathChain(_layout, path);
        if (!WindowsAcl.Inspect(_layout.Root).IsAcceptable) throw new UnauthorizedAccessException("Managed root permissions changed.");
        for (var current = path; !current.Equals(_layout.Root, StringComparison.OrdinalIgnoreCase); current = Path.GetDirectoryName(current)!)
            if (Path.Exists(current) && !WindowsAcl.InspectManagedChild(current).IsAcceptable)
                throw new UnauthorizedAccessException("Managed child permissions changed.");
    }
}
