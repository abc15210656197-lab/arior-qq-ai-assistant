using QqAiAssistant.Core.Storage;

namespace QqAiAssistant.Platform.Windows.Storage;

/// <summary>
/// The only production directory initializer. It cannot be constructed from
/// an unverified lexical layout.
/// </summary>
public sealed class ManagedRuntimeFileSystem(VerifiedRuntimeLayout runtime)
{
    private readonly VerifiedRuntimeLayout _runtime = runtime ??
        throw new ArgumentNullException(nameof(runtime));

    public void CreateApplicationDirectories()
    {
        foreach (var path in GetApplicationPaths())
        {
            ManagedPathGuard.CreateDirectory(_runtime.Layout, path);
        }
    }

    private IEnumerable<string> GetApplicationPaths()
    {
        yield return _runtime.AppCurrent;
        yield return _runtime.AppStaging;
        yield return _runtime.Database;
        yield return _runtime.Attachments;
        yield return _runtime.State;
        yield return _runtime.ManagedBackups;
        yield return _runtime.ExportBackups;
        yield return _runtime.Logs;
        yield return _runtime.Temp;
        yield return _runtime.ThirdParty;
    }
}
