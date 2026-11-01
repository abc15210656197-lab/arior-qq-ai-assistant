using System.Security.Cryptography;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.Platform.Windows.Storage;

/// <summary>Account-bound directory metadata at a fixed D-drive location, protected for the current Windows user.</summary>
public sealed class ProtectedConversationGroupingStore
{
    private const string Root = @"D:\QQ-AI-Assistant";
    private const string State = Root + @"\Data\State";
    private const int MaximumPlaintext = 2 * 1024 * 1024;
    private const int MaximumCiphertext = MaximumPlaintext + 16 * 1024;
    private static readonly Lock Sync = new();

    public byte[]? Read(string accountDigest)
    {
        lock (Sync)
        {
            var path = GetPath(accountDigest);
            Check(State);
            if (!Path.Exists(path)) return null;
            Check(path);
            return ReadPlaintext(path);
        }
    }

    public void Write(string accountDigest, byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        if (plaintext.Length is < 1 or > MaximumPlaintext) throw new InvalidDataException();
        lock (Sync)
        {
            var path = GetPath(accountDigest);
            Check(State);
            if (Path.Exists(path)) Check(path);
            var pending = Path.Combine(State, ".conversation-grouping-" + Guid.NewGuid().ToString("N") + ".tmp");
            var encrypted = WindowsProtectedSecret.Protect(plaintext);
            var pendingCreated = false;
            try
            {
                if (encrypted.Length is < 32 or > MaximumCiphertext) throw new InvalidDataException();
                using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                { pendingCreated = true; stream.Write(encrypted); stream.Flush(true); }
                Check(pending);
                if (Path.Exists(path)) { Check(path); File.Replace(pending, path, null); }
                else File.Move(pending, path);
                pendingCreated = false;
                Check(path);
                var readback = ReadPlaintext(path);
                try { if (!CryptographicOperations.FixedTimeEquals(plaintext, readback)) throw new IOException("Grouping preference readback failed."); }
                finally { CryptographicOperations.ZeroMemory(readback); }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(encrypted);
                if (pendingCreated)
                {
                    try { Check(pending); File.Delete(pending); }
                    catch { /* Preserve an unexpected file instead of broad cleanup. */ }
                }
            }
        }
    }

    private static byte[] ReadPlaintext(string path)
    {
        Check(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 32 or > MaximumCiphertext) throw new InvalidDataException();
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        try
        {
            var plaintext = WindowsProtectedSecret.Unprotect(bytes);
            if (plaintext.Length is > 0 and <= MaximumPlaintext) return plaintext;
            CryptographicOperations.ZeroMemory(plaintext);
            throw new InvalidDataException();
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string GetPath(string digest)
    {
        if (digest is not { Length: 64 } || !digest.All(character => char.IsAsciiHexDigit(character) && !char.IsAsciiLetterLower(character))) throw new InvalidDataException();
        return Path.Combine(State, "conversation-grouping-" + digest + ".dpapi");
    }

    private static void Check(string path)
    {
        var full = Path.GetFullPath(path);
        if ((full != State && !full.StartsWith(State + "\\", StringComparison.OrdinalIgnoreCase)) ||
            !WindowsAcl.Inspect(Root).IsAcceptable || (File.GetAttributes(Root) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
        var current = Root;
        foreach (var part in Path.GetRelativePath(Root, full).Split('\\'))
        {
            current = Path.Combine(current, part);
            if (!Path.Exists(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 || !WindowsAcl.InspectManagedChild(current).IsAcceptable) throw new InvalidDataException();
        }
    }
}
