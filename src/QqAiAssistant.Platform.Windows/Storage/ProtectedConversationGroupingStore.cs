using System.Security.Cryptography;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.Platform.Windows.Storage;

/// <summary>Account-bound directory metadata at a fixed D-drive location, protected for the current Windows user.</summary>
public sealed class ProtectedConversationGroupingStore
{
    private const string Root = @"D:\QQ-AI-Assistant";
    private const string State = Root + @"\Data\State";
    private const int MaximumPlaintext = 2 * 1024 * 1024;
    private const int MaximumProfileInboxBytes = 64 * 1024;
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

    public byte[]? ReadTimetableInbox(string accountDigest) =>
        ReadInbox(accountDigest, "academic-timetable-inbox-", MaximumPlaintext);

    public byte[]? ReadAcademicProfileInbox(string accountDigest) =>
        ReadInbox(accountDigest, "academic-profile-inbox-", MaximumProfileInboxBytes);

    private static byte[]? ReadInbox(string accountDigest, string prefix, int maximumBytes)
    {
        lock (Sync)
        {
            var path = GetPath(accountDigest, prefix);
            Check(State);
            return Path.Exists(path) ? ReadPlaintext(path, maximumBytes) : null;
        }
    }

    public void AcknowledgeTimetableInbox(string accountDigest, byte[] importedPayload) =>
        AcknowledgeInbox(accountDigest, importedPayload, "academic-timetable-inbox-", MaximumPlaintext);

    public void AcknowledgeAcademicProfileInbox(string accountDigest, byte[] importedPayload) =>
        AcknowledgeInbox(accountDigest, importedPayload, "academic-profile-inbox-", MaximumProfileInboxBytes);

    private static void AcknowledgeInbox(string accountDigest, byte[] importedPayload, string prefix, int maximumBytes)
    {
        ArgumentNullException.ThrowIfNull(importedPayload);
        lock (Sync)
        {
            var path = GetPath(accountDigest, prefix);
            Check(State);
            if (!Path.Exists(path)) return;
            var current = ReadPlaintext(path, maximumBytes);
            try
            {
                if (CryptographicOperations.FixedTimeEquals(current, importedPayload)) File.Delete(path);
            }
            finally { CryptographicOperations.ZeroMemory(current); }
        }
    }

    public void Write(string accountDigest, byte[] plaintext) =>
        WriteProtected(accountDigest, plaintext, "conversation-grouping-", MaximumPlaintext);

    public void WriteAcademicProfileInbox(string accountDigest, byte[] plaintext) =>
        WriteProtected(accountDigest, plaintext, "academic-profile-inbox-", MaximumProfileInboxBytes);

    private static void WriteProtected(string accountDigest, byte[] plaintext, string prefix, int maximumBytes)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        if (plaintext.Length < 1 || plaintext.Length > maximumBytes) throw new InvalidDataException();
        lock (Sync)
        {
            var path = GetPath(accountDigest, prefix);
            Check(State);
            if (Path.Exists(path)) Check(path);
            var pending = Path.Combine(State, "." + prefix + Guid.NewGuid().ToString("N") + ".tmp");
            var encrypted = WindowsProtectedSecret.Protect(plaintext);
            var pendingCreated = false;
            try
            {
                if (encrypted.Length < 32 || encrypted.Length > maximumBytes + 16 * 1024) throw new InvalidDataException();
                using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                { pendingCreated = true; stream.Write(encrypted); stream.Flush(true); }
                Check(pending);
                if (Path.Exists(path)) { Check(path); File.Replace(pending, path, null); }
                else File.Move(pending, path);
                pendingCreated = false;
                Check(path);
                var readback = ReadPlaintext(path, maximumBytes);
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

    private static byte[] ReadPlaintext(string path, int maximumBytes = MaximumPlaintext)
    {
        Check(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length < 32 || stream.Length > maximumBytes + 16 * 1024) throw new InvalidDataException();
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        try
        {
            var plaintext = WindowsProtectedSecret.Unprotect(bytes);
            if (plaintext.Length > 0 && plaintext.Length <= maximumBytes) return plaintext;
            CryptographicOperations.ZeroMemory(plaintext);
            throw new InvalidDataException();
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string GetPath(string digest, string prefix = "conversation-grouping-")
    {
        if (digest is not { Length: 64 } || !digest.All(character => char.IsAsciiHexDigit(character) && !char.IsAsciiLetterLower(character))) throw new InvalidDataException();
        return Path.Combine(State, prefix + digest + ".dpapi");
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
