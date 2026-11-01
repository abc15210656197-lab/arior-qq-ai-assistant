using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Security;

/// <summary>Loads only the fixed same-user protected gateway token, never arbitrary credential paths.</summary>
public static class LocalOneBotCredentials
{
    public static string ReadToken(VerifiedRuntimeLayout runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var path = Path.Combine(runtime.State, "onebot-token.dpapi");
        ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, path);
        if (!WindowsAcl.InspectManagedChild(path).IsAcceptable)
            throw new UnauthorizedAccessException("The local gateway credential has an untrusted ACL.");
        var info = new FileInfo(path);
        if (!info.Exists || info.Length is < 32 or > 4096)
            throw new CryptographicException("The local gateway credential is missing or invalid.");
        var encrypted = File.ReadAllBytes(path);
        var secret = WindowsProtectedSecret.Unprotect(encrypted);
        try
        {
            if (secret.Length != 64 || secret.Any(value => value is not (>= (byte)'0' and <= (byte)'9' or >= (byte)'A' and <= (byte)'F')))
                throw new CryptographicException("The local gateway credential format is invalid.");
            return Encoding.ASCII.GetString(secret);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }
}
