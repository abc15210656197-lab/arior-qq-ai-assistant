using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record ManagedStorageCategory(string Id, string Name, long Bytes, long Files, bool CanClean, bool Complete);
public sealed record ManagedStorageFile(string Id, long Bytes, DateTimeOffset WrittenUtc, DateTimeOffset CreatedUtc);

/// <summary>Disjoint file-size inventory. It does not infer physical savings from SQLite payload deletion.</summary>
public sealed class ManagedStorageInventory(VerifiedRuntimeLayout runtime)
{
    public const int MaximumEntriesPerCategory = 20_000;
    public static readonly TimeSpan MaximumScanTime = TimeSpan.FromSeconds(15);
    public long AvailableBytes => new DriveInfo(Path.GetPathRoot(runtime.Root)!).AvailableFreeSpace;
    public IReadOnlyList<ManagedStorageCategory> ReadCategories(CancellationToken token = default)
    {
        var roots = new (string Id, string Name, string Relative, bool Clean)[]
        {
            ("database", "消息与问答数据库（含日志）", @"Data\Database", true),
            ("originals", "已保留原件副本（图片/文件）", @"Data\Attachments", true),
            ("harness", "引擎续接缓存", @"Data\State\HarnessCheckpoints", true),
            ("state", "设置与运行状态", @"Data\State", false),
            ("logs", "运行日志", "Logs", true),
            ("app", "程序文件", "App", false),
            ("tools", "工具与第三方组件", "ThirdParty", false),
            ("toolchain", "开发工具", "Toolchain", false),
            ("build", "构建文件", "Build", false),
            ("backups", "备份", "Backups", false),
            ("temp", "临时文件（仅统计）", "Temp", false)
        };
        var result = new List<ManagedStorageCategory>();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        foreach (var root in roots)
        {
            token.ThrowIfCancellationRequested();
            var path = runtime.Layout.ResolveUnderRoot(root.Relative);
            var bytes = 0L; var count = 0L; var complete = true;
            var visited = 0;
            var pending = new Stack<string>(); pending.Push(path);
            while (pending.TryPop(out var directory))
            {
                token.ThrowIfCancellationRequested();
                if (visited >= MaximumEntriesPerCategory || stopwatch.Elapsed >= MaximumScanTime) { complete = false; break; }
                if (root.Id == "state" && directory.Equals(runtime.Layout.ResolveUnderRoot(@"Data\State\HarnessCheckpoints"), StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    Check(directory);
                    if (!Directory.Exists(directory)) continue;
                    foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                    {
                        if (++visited > MaximumEntriesPerCategory || stopwatch.Elapsed >= MaximumScanTime) { complete = false; pending.Clear(); break; }
                        token.ThrowIfCancellationRequested(); Check(entry);
                        if (Directory.Exists(entry)) pending.Push(entry);
                        else { bytes = checked(bytes + new FileInfo(entry).Length); count++; }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StoragePreflightException)
                { complete = false; }
            }
            result.Add(new(root.Id, root.Name, bytes, count, root.Clean, complete));
        }
        return result.AsReadOnly();
    }

    public IReadOnlyList<ManagedStorageFile> ReadOldLogs(DateTimeOffset cutoffUtc)
    {
        lock (LocalDiagnosticLog.LogMutationLock)
        {
            var result = new List<ManagedStorageFile>();
            // Slot zero may be the active writer. No unrecognized log or outside file is eligible.
            for (var index = 1; index < LocalDiagnosticLog.MaximumFiles; index++)
            {
                var id = $"diag-{index:D2}.ndjson";
                var file = ReadLog(id);
                if (file is not null && file.WrittenUtc < cutoffUtc) result.Add(file);
            }
            return result.AsReadOnly();
        }
    }
    public void ValidateLog(ManagedStorageFile expected)
    {
        lock (LocalDiagnosticLog.LogMutationLock)
            if (ReadLog(expected.Id) != expected) throw new ArchiveStoragePlanException("日志文件自预览后已改变，请重新预览。");
    }
    public long DeleteUnchangedLog(ManagedStorageFile expected, CancellationToken token)
    {
        lock (LocalDiagnosticLog.LogMutationLock)
        {
            ValidateLog(expected); token.ThrowIfCancellationRequested();
            var path = LogPath(expected.Id); Check(path); File.Delete(path); return expected.Bytes;
        }
    }
    public IReadOnlyList<string> ReadCheckpointIds(CancellationToken token = default)
    {
        var directory = runtime.Layout.ResolveUnderRoot(@"Data\State\HarnessCheckpoints");
        Check(directory); if (!Directory.Exists(directory)) return [];
        var result = new List<string>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.qenc", SearchOption.TopDirectoryOnly))
        {
            token.ThrowIfCancellationRequested(); Check(path);
            var id = Path.GetFileNameWithoutExtension(path);
            if (id.Length == 64 && id.All(char.IsAsciiHexDigit)) result.Add(id.ToUpperInvariant());
        }
        return result.AsReadOnly();
    }
    private ManagedStorageFile? ReadLog(string id)
    {
        var path = LogPath(id); Check(path); if (!File.Exists(path)) return null;
        var info = new FileInfo(path);
        return new(id, info.Length, new DateTimeOffset(info.LastWriteTimeUtc), new DateTimeOffset(info.CreationTimeUtc));
    }
    private string LogPath(string id)
    {
        if (!Enumerable.Range(1, LocalDiagnosticLog.MaximumFiles - 1).Any(index => id == $"diag-{index:D2}.ndjson"))
            throw new ArgumentException("Only inactive generated diagnostic slots are eligible.");
        return runtime.Layout.ResolveUnderRoot(Path.Combine("Logs", "Diagnostics", id));
    }
    private void Check(string path)
    {
        ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, path);
        if (!WindowsAcl.Inspect(runtime.Root).IsAcceptable) throw new UnauthorizedAccessException("Managed root permissions changed.");
        for (var current = path; !current.Equals(runtime.Root, StringComparison.OrdinalIgnoreCase); current = Path.GetDirectoryName(current)!)
            if (Path.Exists(current) && !WindowsAcl.InspectManagedChild(current).IsAcceptable)
                throw new UnauthorizedAccessException("Managed child permissions changed.");
    }
}
