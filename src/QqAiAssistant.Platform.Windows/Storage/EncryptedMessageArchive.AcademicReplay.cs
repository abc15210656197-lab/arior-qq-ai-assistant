using System.Security.Cryptography;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed partial class EncryptedMessageArchive
{
    /// <summary>Opens an independently encrypted review database in a managed per-replay directory.</summary>
    public static EncryptedMessageArchive OpenAcademicReplay(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var layout = FixedRuntimeLayout.CreateProduction();
        var replayRoot = Path.Combine(layout.Temp, "AcademicReplay");
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!string.Equals(Path.GetDirectoryName(directory), replayRoot, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(Path.GetFileName(directory), "N", out _))
            throw new ArgumentException("The replay database requires a managed replay directory.", nameof(directory));

        ManagedPathGuard.CreateDirectory(layout, directory);
        var databasePath = Path.Combine(directory, "replay-review.sqlite");
        var keyPath = Path.Combine(directory, "replay-review-key.dpapi");
        ManagedPathGuard.ValidateExistingPathChain(layout, databasePath);
        ManagedPathGuard.ValidateExistingPathChain(layout, databasePath + "-wal");
        ManagedPathGuard.ValidateExistingPathChain(layout, databasePath + "-shm");
        ManagedPathGuard.ValidateExistingPathChain(layout, keyPath);
        byte[]? key = null;
        try
        {
            if (File.Exists(keyPath))
            {
                var protectedKey = File.ReadAllBytes(keyPath);
                if (protectedKey.Length is < 32 or > 4096) throw new CryptographicException("The replay key file is invalid.");
                key = WindowsProtectedSecret.Unprotect(protectedKey);
            }
            else
            {
                if (File.Exists(databasePath)) throw new CryptographicException("The replay database exists but its protected key is missing.");
                key = RandomNumberGenerator.GetBytes(32);
                var protectedKey = WindowsProtectedSecret.Protect(key);
                using var stream = new FileStream(keyPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
                stream.Write(protectedKey);
                stream.Flush(true);
            }
            return CreateArchive(databasePath, key, runtime: null);
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }
}
