using System.IO;
using System.Text.Json;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.App.Services;

public sealed record RememberedQqAccountRecord(string AccountId, bool Enabled, DateTimeOffset VerifiedAtUtc);

/// <summary>Stores only an account identifier observed after both authenticated readiness checks.
/// QQ owns and validates its login credentials; this file contains no password, token or session material.</summary>
public static class RememberedQqAccount
{
    private const string Root = @"D:\QQ-AI-Assistant";
    private const string State = Root + @"\Data\State";
    private const string AccountPath = State + @"\remembered-qq-login.json";
    private const string Schema = "qq-ai-remembered-login/v1";
    private const string Verification = "get_login_info+get_status";

    public static bool IsValidAccountId(string? accountId) =>
        accountId is { Length: > 0 and <= 20 } && accountId[0] != '0' && accountId.All(char.IsAsciiDigit);

    /// <summary>The pinned launcher accepts exactly -q plus one numeric account argument.
    /// An absent record produces no argument and therefore uses QQ's regular QR flow.</summary>
    public static string BuildQuickLoginArguments(string? accountId)
    {
        if (accountId is null) return string.Empty;
        if (!IsValidAccountId(accountId)) throw new InvalidDataException("Invalid remembered account identifier.");
        return " -q " + accountId;
    }

    public static RememberedQqAccountRecord? Load()
    {
        try { return ReadValidated(); }
        catch (Exception) { return null; }
    }

    // Called only after get_login_info supplied a valid ID and get_status confirmed online + good.
    // Preserve an existing disabled preference rather than silently re-enabling it on a later login.
    public static bool TrySaveVerified(string accountId)
    {
        if (!IsValidAccountId(accountId)) return false;
        string? pending = null;
        try
        {
            CheckPath(State);
            var existing = File.Exists(AccountPath) ? ReadValidated() : null;
            var record = new RememberedQqAccountRecord(accountId, existing?.Enabled ?? true, DateTimeOffset.UtcNow);
            var bytes = Serialize(record);
            pending = Path.Combine(State, ".remembered-qq-login-" + Guid.NewGuid().ToString("N") + ".tmp");
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            CheckPath(pending);
            if (existing is not null)
            {
                CheckPath(AccountPath);
                File.Replace(pending, AccountPath, destinationBackupFileName: null);
            }
            else File.Move(pending, AccountPath);
            pending = null;
            CheckPath(AccountPath);
            return ReadValidated() == record;
        }
        catch (Exception) { return false; }
        finally
        {
            if (pending is not null)
            {
                try { if (File.Exists(pending)) { CheckPath(pending); File.Delete(pending); } }
                catch (Exception) { /* Retain an unexpected file instead of broad cleanup. */ }
            }
        }
    }

    public static RememberedQqAccountRecord Parse(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 1 or > 4096) throw new InvalidDataException();
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
        var value = document.RootElement;
        if (value.ValueKind != JsonValueKind.Object ||
            value.EnumerateObject().Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != value.EnumerateObject().Count() ||
            value.GetProperty("schema").GetString() != Schema ||
            value.GetProperty("verification").GetString() != Verification ||
            value.GetProperty("enabled").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !value.GetProperty("verifiedAtUtc").TryGetDateTimeOffset(out var at)) throw new InvalidDataException();
        var accountId = value.GetProperty("accountId").GetString();
        if (!IsValidAccountId(accountId)) throw new InvalidDataException();
        return new RememberedQqAccountRecord(accountId!, value.GetProperty("enabled").GetBoolean(), at);
    }

    public static byte[] Serialize(RememberedQqAccountRecord record)
    {
        if (!IsValidAccountId(record.AccountId)) throw new InvalidDataException();
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = Schema,
            accountId = record.AccountId,
            enabled = record.Enabled,
            verifiedAtUtc = record.VerifiedAtUtc.ToUniversalTime(),
            verification = Verification
        });
    }

    private static RememberedQqAccountRecord ReadValidated()
    {
        CheckPath(AccountPath);
        using var stream = new FileStream(AccountPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 or > 4096) throw new InvalidDataException();
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return Parse(bytes);
    }

    private static void CheckPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(Root + "\\", StringComparison.OrdinalIgnoreCase) ||
            (File.GetAttributes(Root) & FileAttributes.ReparsePoint) != 0 || !WindowsAcl.Inspect(Root).IsAcceptable)
            throw new InvalidDataException();
        var current = Root;
        foreach (var part in Path.GetRelativePath(Root, full).Split('\\'))
        {
            current = Path.Combine(current, part);
            if (!Path.Exists(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 ||
                !WindowsAcl.InspectManagedChild(current).IsAcceptable) throw new InvalidDataException();
        }
    }
}

/// <summary>A conservative display limit, not a claim about QQ's server-side QR expiration.</summary>
public static class NapCatLoginQrPolicy
{
    public static bool ShouldHide(DateTimeOffset firstDisplayedAt, DateTimeOffset now) =>
        now - firstDisplayedAt >= TimeSpan.FromMinutes(2);
}
