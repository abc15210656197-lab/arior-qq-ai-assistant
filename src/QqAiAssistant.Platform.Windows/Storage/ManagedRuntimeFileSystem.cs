using QqAiAssistant.Core.Storage;

namespace QqAiAssistant.Platform.Windows.Storage;

/// <summary>
/// The only production directory initializer. It cannot be constructed from
/// an unverified lexical layout.
/// </summary>
public sealed class ManagedRuntimeFileSystem(VerifiedRuntimeLayout runtime)
{
    private const long DirectoryMetadataBudgetBytes = 64 * 1024;

    private readonly VerifiedRuntimeLayout _runtime = runtime ??
        throw new ArgumentNullException(nameof(runtime));

    public void CreateApplicationDirectories()
    {
        _runtime.WriteGate.Execute(
            StorageWriteKind.Database,
            checked(DirectoryMetadataBudgetBytes * GetApplicationPaths().Count()),
            () =>
            {
                foreach (var path in GetApplicationPaths())
                {
                    // The path chain is checked inside the same gated callback
                    // that performs the write. This is a fail-closed boundary
                    // against drive loss and accidental path redirection; it is
                    // not advertised as protection from a malicious process
                    // already running as this Windows user.
                    ManagedPathGuard.CreateDirectory(_runtime.Layout, path);
                }

                return true;
            });
    }

    /// <summary>Creates an empty, bounded child profile for one owned private engine.</summary>
    public string CreateHarnessProfile(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("Invalid engine profile identity.");
        var profile = Path.Combine(_runtime.Temp, "Harness", id);
        return _runtime.WriteGate.Execute(StorageWriteKind.Attachment, DirectoryMetadataBudgetBytes * 10, () =>
        {
            ManagedPathGuard.CreateDirectory(_runtime.Layout, profile);
            foreach (var name in new[] { "work", "temp", "config", "data", "cache", "state", "home" })
                ManagedPathGuard.CreateDirectory(_runtime.Layout, Path.Combine(profile, name));
            return profile;
        });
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
