using QqAiAssistant.Core.Storage;

namespace QqAiAssistant.Platform.Windows.Storage;

public static class ManagedPathGuard
{
    public static void ValidateExistingPathChain(
        FixedRuntimeLayout layout,
        string candidatePath)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentException.ThrowIfNullOrWhiteSpace(candidatePath);

        var candidate = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(candidatePath));
        var rootPrefix = layout.Root + Path.DirectorySeparatorChar;
        if (!candidate.Equals(layout.Root, StringComparison.OrdinalIgnoreCase) &&
            !candidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new StoragePreflightException(
                $"Managed path escapes the fixed runtime root: {candidate}");
        }

        if (!Directory.Exists(layout.Root))
        {
            throw new StoragePreflightException(
                "The fixed runtime root must already exist before managed paths are used.");
        }

        CheckExistingPath(layout.Root);
        if (candidate.Equals(layout.Root, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var relative = Path.GetRelativePath(layout.Root, candidate);
        var current = layout.Root;
        foreach (var segment in relative.Split(
                     Path.DirectorySeparatorChar,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            CheckExistingPath(current);
        }
    }

    public static void CreateDirectory(
        FixedRuntimeLayout layout,
        string directoryPath)
    {
        ValidateExistingPathChain(layout, directoryPath);
        Directory.CreateDirectory(directoryPath);
        ValidateExistingPathChain(layout, directoryPath);
    }

    private static void CheckExistingPath(string path)
    {
        if (!Path.Exists(path))
        {
            return;
        }

        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new StoragePreflightException(
                $"Managed path contains a reparse point: {path}");
        }
    }
}
