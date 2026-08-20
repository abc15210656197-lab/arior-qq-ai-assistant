namespace QqAiAssistant.Core.Storage;

/// <summary>
/// The only source of application-controlled runtime paths.
/// Constructing this object does not touch the file system.
/// </summary>
public sealed class FixedRuntimeLayout
{
    public const string ProductionRoot = @"D:\QQ-AI-Assistant";

    private static readonly StringComparison PathComparison =
        StringComparison.OrdinalIgnoreCase;

    private FixedRuntimeLayout(string rootPath, bool requireProductionRoot)
    {
        Root = NormalizeRoot(rootPath);

        if (requireProductionRoot &&
            !Root.Equals(NormalizeRoot(ProductionRoot), PathComparison))
        {
            throw new ArgumentException(
                $"Production storage is fixed at {ProductionRoot}.",
                nameof(rootPath));
        }

        AppCurrent = ResolveUnderRoot(@"App\current");
        AppStaging = ResolveUnderRoot(@"App\staging");
        Database = ResolveUnderRoot(@"Data\Database");
        Attachments = ResolveUnderRoot(@"Data\Attachments");
        State = ResolveUnderRoot(@"Data\State");
        ManagedBackups = ResolveUnderRoot(@"Backups\Managed");
        ExportBackups = ResolveUnderRoot(@"Backups\Exports");
        Logs = ResolveUnderRoot("Logs");
        Temp = ResolveUnderRoot("Temp");
        ThirdParty = ResolveUnderRoot("ThirdParty");
        Toolchain = ResolveUnderRoot("Toolchain");
        Build = ResolveUnderRoot("Build");
    }

    public string Root { get; }

    public string AppCurrent { get; }

    public string AppStaging { get; }

    public string Database { get; }

    public string Attachments { get; }

    public string State { get; }

    public string ManagedBackups { get; }

    public string ExportBackups { get; }

    public string Logs { get; }

    public string Temp { get; }

    public string ThirdParty { get; }

    public string Toolchain { get; }

    public string Build { get; }

    internal static FixedRuntimeLayout CreateProduction() =>
        new(ProductionRoot, requireProductionRoot: true);

    internal static FixedRuntimeLayout CreateForTests(string rootPath) =>
        new(rootPath, requireProductionRoot: false);

    /// <summary>
    /// Resolves a relative managed path and rejects traversal or root escape.
    /// This method performs lexical validation; reparse-point checks belong to
    /// the Windows storage preflight before any managed path is opened.
    /// </summary>
    public string ResolveUnderRoot(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        if (Path.IsPathFullyQualified(relativePath) ||
            Path.IsPathRooted(relativePath))
        {
            throw new ArgumentException(
                "Only paths relative to the managed root are accepted.",
                nameof(relativePath));
        }

        var segments = relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length == 0 ||
            segments.Any(segment =>
                segment is "." or ".." || segment.Contains(':')))
        {
            throw new ArgumentException(
                "The managed path contains an unsafe segment.",
                nameof(relativePath));
        }

        var candidate = Path.GetFullPath(Path.Combine(Root, relativePath));
        var rootPrefix = Root + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(rootPrefix, PathComparison))
        {
            throw new ArgumentException(
                "The managed path escapes the fixed runtime root.",
                nameof(relativePath));
        }

        return Path.TrimEndingDirectorySeparator(candidate);
    }

    private static string NormalizeRoot(string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);

        if (!Path.IsPathFullyQualified(rootPath))
        {
            throw new ArgumentException(
                "The runtime root must be an absolute path.",
                nameof(rootPath));
        }

        var normalized = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(rootPath));
        var volumeRoot = Path.TrimEndingDirectorySeparator(
            Path.GetPathRoot(normalized) ?? string.Empty);

        if (normalized.Equals(volumeRoot, PathComparison))
        {
            throw new ArgumentException(
                "A drive root cannot be used as the application root.",
                nameof(rootPath));
        }

        return normalized;
    }
}
