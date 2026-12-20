using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.Platform.Windows.Storage;

public sealed record ArchiveKeyBackupSummary(string DestinationPath, string KeyFingerprint, bool IncludesModelUsageKey,
    DateTimeOffset CreatedUtc);

public sealed record ArchiveKeyVerificationResult(bool MatchesCurrentArchiveKey, bool MatchesDatabase,
    bool IncludesModelUsageKey, string KeyFingerprint, DateTimeOffset CreatedUtc);

public sealed record ArchiveKeyRestoreResult(bool RestoredArchiveKey, bool AlreadyIntact, bool RestoredModelUsageKey,
    string KeyFingerprint, DateTimeOffset CreatedUtc);

/// <summary>
/// Exports, verifies, and restores the machine/user-bound DPAPI archive master key using an explicit user passphrase
/// (PBKDF2-SHA256 + AES-256-GCM) so archives remain recoverable across OS reinstalls or hardware migrations.
/// </summary>
public static class ArchiveKeyRecovery
{
    public const int MinimumPassphraseLength = 12;
    public const int DefaultKdfIterations = 600_000;
    public const string FormatId = "qqai-archive-key-recovery-v1";

    private const int KeyBytes = 32;
    private const int SaltBytes = 16;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int BundleHeaderBytes = 2;
    private const byte BundleVersion = 1;
    private const byte FlagIncludesModelUsageKey = 0x01;
    private const int MinimumReadKdfIterations = 10_000;
    private const int MaximumReadKdfIterations = 5_000_000;
    private const int MaximumBackupFileBytes = 64 * 1024;
    private static readonly byte[] AssociatedData = Encoding.UTF8.GetBytes(FormatId);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static bool HasExistingDatabase(VerifiedRuntimeLayout runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return File.Exists(Path.Combine(runtime.Database, "messages.db"));
    }

    public static ArchiveKeyBackupSummary ExportRecoveryFile(VerifiedRuntimeLayout runtime, string destinationPath,
        ReadOnlySpan<char> passphrase)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var fullDestination = RequireNormalizedFilePath(destinationPath, nameof(destinationPath));
        ValidatePassphrase(passphrase);

        var archiveKeyPath = Path.Combine(runtime.State, "archive-key.dpapi");
        var modelUsageKeyPath = Path.Combine(runtime.State, "model-usage-key.dpapi");
        ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, archiveKeyPath);
        ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, modelUsageKeyPath);

        return ExportFromProtectedFiles(archiveKeyPath, modelUsageKeyPath, fullDestination, passphrase, DefaultKdfIterations);
    }

    public static ArchiveKeyVerificationResult VerifyRecoveryFile(VerifiedRuntimeLayout runtime, string backupPath,
        ReadOnlySpan<char> passphrase)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var fullBackupPath = RequireNormalizedFilePath(backupPath, nameof(backupPath));
        ValidatePassphrase(passphrase);

        var archiveKeyPath = Path.Combine(runtime.State, "archive-key.dpapi");
        var databasePath = Path.Combine(runtime.Database, "messages.db");
        ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, archiveKeyPath);
        ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, databasePath);

        return VerifyAgainstPaths(fullBackupPath, archiveKeyPath, databasePath, passphrase);
    }

    public static ArchiveKeyRestoreResult RestoreRecoveryFile(VerifiedRuntimeLayout runtime, string backupPath,
        ReadOnlySpan<char> passphrase, bool overwriteUnreadableKey = false)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var fullBackupPath = RequireNormalizedFilePath(backupPath, nameof(backupPath));
        ValidatePassphrase(passphrase);

        new ManagedRuntimeFileSystem(runtime).CreateApplicationDirectories();
        var archiveKeyPath = Path.Combine(runtime.State, "archive-key.dpapi");
        var modelUsageKeyPath = Path.Combine(runtime.State, "model-usage-key.dpapi");
        var databasePath = Path.Combine(runtime.Database, "messages.db");
        var modelUsageDatabasePath = Path.Combine(runtime.Database, "model-usage.db");
        ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, archiveKeyPath);
        ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, modelUsageKeyPath);
        ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, databasePath);
        ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, modelUsageDatabasePath);
        ValidateManagedPathAcl(archiveKeyPath);
        ValidateManagedPathAcl(modelUsageKeyPath);
        ValidateManagedPathAcl(databasePath);
        ValidateManagedPathAcl(modelUsageDatabasePath);

        return RestoreToPaths(fullBackupPath, archiveKeyPath, modelUsageKeyPath, databasePath, passphrase,
            overwriteUnreadableKey, modelUsageDatabasePath);
    }

    internal static ArchiveKeyBackupSummary ExportFromProtectedFiles(string archiveKeyPath, string? modelUsageKeyPath,
        string destinationPath, ReadOnlySpan<char> passphrase, int iterations)
    {
        ValidatePassphrase(passphrase);
        var fullDestination = RequireNormalizedFilePath(destinationPath, nameof(destinationPath));

        byte[]? archiveKey = null;
        byte[]? modelUsageKey = null;
        try
        {
            archiveKey = ReadProtectedKeyFile(archiveKeyPath, "未找到本机归档密钥文件，请先连接或打开一次归档后重试。");
            if (!string.IsNullOrWhiteSpace(modelUsageKeyPath) && File.Exists(modelUsageKeyPath))
            {
                try
                {
                    modelUsageKey = ReadProtectedKeyFile(modelUsageKeyPath, "模型用量密钥无效。");
                }
                catch (CryptographicException)
                {
                    modelUsageKey = null;
                }
            }

            var createdUtc = DateTimeOffset.UtcNow;
            var jsonBytes = ProtectBundleToUtf8Json(archiveKey, modelUsageKey, passphrase, iterations, createdUtc,
                out var fingerprint);
            AtomicWriteBytes(fullDestination, jsonBytes);

            // Immediately read back and verify the exported file can be decrypted and matches the active key.
            var readBackJson = ReadBoundedBackupBytes(fullDestination);
            using var verified = UnprotectBundleFromUtf8Json(readBackJson, passphrase);
            if (!CryptographicOperations.FixedTimeEquals(verified.ArchiveKey, archiveKey) ||
                !string.Equals(verified.KeyFingerprint, fingerprint, StringComparison.Ordinal))
            {
                throw new CryptographicException("导出的密钥恢复文件回读校验失败。");
            }

            return new ArchiveKeyBackupSummary(fullDestination, fingerprint, modelUsageKey is not null, createdUtc);
        }
        finally
        {
            ZeroBuffer(archiveKey);
            ZeroBuffer(modelUsageKey);
        }
    }

    internal static ArchiveKeyVerificationResult VerifyAgainstPaths(string backupPath, string? archiveKeyPath,
        string? databasePath, ReadOnlySpan<char> passphrase)
    {
        ValidatePassphrase(passphrase);
        var jsonBytes = ReadBoundedBackupBytes(RequireNormalizedFilePath(backupPath, nameof(backupPath)));
        using var decrypted = UnprotectBundleFromUtf8Json(jsonBytes, passphrase);

        var matchesCurrentKey = false;
        if (!string.IsNullOrWhiteSpace(archiveKeyPath) && File.Exists(archiveKeyPath))
        {
            byte[]? currentKey = null;
            try
            {
                currentKey = ReadProtectedKeyFile(archiveKeyPath, "当前本机归档密钥文件无效。");
                matchesCurrentKey = CryptographicOperations.FixedTimeEquals(currentKey, decrypted.ArchiveKey);
            }
            catch (CryptographicException)
            {
                matchesCurrentKey = false;
            }
            finally
            {
                ZeroBuffer(currentKey);
            }
        }

        var matchesDatabase = false;
        if (!string.IsNullOrWhiteSpace(databasePath) && File.Exists(databasePath))
        {
            matchesDatabase = CanOpenSqlCipherDatabase(databasePath, decrypted.ArchiveKey);
        }

        return new ArchiveKeyVerificationResult(matchesCurrentKey, matchesDatabase,
            decrypted.ModelUsageKey is not null, decrypted.KeyFingerprint, decrypted.CreatedUtc);
    }

    internal static ArchiveKeyRestoreResult RestoreToPaths(string backupPath, string archiveKeyPath,
        string? modelUsageKeyPath, string? databasePath, ReadOnlySpan<char> passphrase, bool overwriteUnreadableKey,
        string? modelUsageDatabasePath = null)
    {
        ValidatePassphrase(passphrase);
        var jsonBytes = ReadBoundedBackupBytes(RequireNormalizedFilePath(backupPath, nameof(backupPath)));
        using var decrypted = UnprotectBundleFromUtf8Json(jsonBytes, passphrase);

        if (!string.IsNullOrWhiteSpace(databasePath) && File.Exists(databasePath) &&
            !CanOpenSqlCipherDatabase(databasePath, decrypted.ArchiveKey))
        {
            throw new CryptographicException("恢复文件中的密钥无法解锁当前本机归档数据库，未改动现有密钥。");
        }

        var restoredArchiveKey = false;
        var alreadyIntact = false;
        if (File.Exists(archiveKeyPath))
        {
            byte[]? existingKey = null;
            var existingReadable = false;
            try
            {
                existingKey = ReadProtectedKeyFile(archiveKeyPath, "现有归档密钥文件格式无效。");
                existingReadable = true;
                if (CryptographicOperations.FixedTimeEquals(existingKey, decrypted.ArchiveKey))
                {
                    alreadyIntact = true;
                }
                else
                {
                    throw new CryptographicException("当前已存在一把可正常解锁的归档密钥，且与恢复文件不匹配，已取消覆盖。");
                }
            }
            catch (CryptographicException) when (!existingReadable)
            {
                if (!overwriteUnreadableKey)
                {
                    throw new CryptographicException("现有密钥文件无法被当前 Windows 账户解锁；请确认覆盖后重试。");
                }

                BackupUnreadableKeyFile(archiveKeyPath);
                WriteDpapiKeyFile(archiveKeyPath, decrypted.ArchiveKey);
                restoredArchiveKey = true;
            }
            finally
            {
                ZeroBuffer(existingKey);
            }
        }
        else
        {
            WriteDpapiKeyFile(archiveKeyPath, decrypted.ArchiveKey);
            restoredArchiveKey = true;
        }

        var restoredModelUsageKey = false;
        if (decrypted.ModelUsageKey is { } modelUsageKey && !string.IsNullOrWhiteSpace(modelUsageKeyPath))
        {
            restoredModelUsageKey = TryRestoreAuxiliaryDpapiKey(modelUsageKeyPath, modelUsageKey, modelUsageDatabasePath,
                overwriteUnreadableKey);
        }

        return new ArchiveKeyRestoreResult(restoredArchiveKey, alreadyIntact, restoredModelUsageKey,
            decrypted.KeyFingerprint, decrypted.CreatedUtc);
    }

    internal static byte[] ProtectBundleToUtf8Json(ReadOnlySpan<byte> archiveKey, ReadOnlySpan<byte> modelUsageKey,
        ReadOnlySpan<char> passphrase, int iterations, DateTimeOffset createdUtc, out string fingerprint)
    {
        if (archiveKey.Length != KeyBytes) throw new ArgumentException("Archive key must be 32 bytes.", nameof(archiveKey));
        var hasModelUsageKey = modelUsageKey.Length > 0;
        if (hasModelUsageKey && modelUsageKey.Length != KeyBytes)
            throw new ArgumentException("Model usage key must be 32 bytes.", nameof(modelUsageKey));
        if (iterations is < MinimumReadKdfIterations or > MaximumReadKdfIterations)
            throw new ArgumentOutOfRangeException(nameof(iterations));
        ValidatePassphrase(passphrase);

        fingerprint = ComputeFingerprintHex(archiveKey);
        var plaintextLength = BundleHeaderBytes + KeyBytes + (hasModelUsageKey ? KeyBytes : 0);
        var plaintext = new byte[plaintextLength];
        var ciphertext = new byte[plaintextLength];
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var tag = new byte[TagBytes];
        byte[]? passphraseBytes = null;
        byte[]? kek = null;
        try
        {
            plaintext[0] = BundleVersion;
            plaintext[1] = hasModelUsageKey ? FlagIncludesModelUsageKey : (byte)0;
            archiveKey.CopyTo(plaintext.AsSpan(BundleHeaderBytes, KeyBytes));
            if (hasModelUsageKey)
            {
                modelUsageKey.CopyTo(plaintext.AsSpan(BundleHeaderBytes + KeyBytes, KeyBytes));
            }

            passphraseBytes = EncodePassphraseUtf8(passphrase);
            kek = Rfc2898DeriveBytes.Pbkdf2(passphraseBytes, salt, iterations, HashAlgorithmName.SHA256, KeyBytes);
            using var aes = new AesGcm(kek, TagBytes);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, AssociatedData);

            var envelope = new RecoveryEnvelope(
                FormatId,
                1,
                "PBKDF2-SHA256",
                iterations,
                "AES-256-GCM",
                createdUtc.ToUniversalTime(),
                fingerprint,
                hasModelUsageKey,
                Convert.ToBase64String(salt),
                Convert.ToBase64String(nonce),
                Convert.ToBase64String(ciphertext),
                Convert.ToBase64String(tag));
            return JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
        }
        finally
        {
            ZeroBuffer(plaintext);
            ZeroBuffer(passphraseBytes);
            ZeroBuffer(kek);
        }
    }

    internal static DecryptedKeyBundle UnprotectBundleFromUtf8Json(ReadOnlySpan<byte> utf8Json, ReadOnlySpan<char> passphrase)
    {
        ValidatePassphrase(passphrase);
        RecoveryEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<RecoveryEnvelope>(utf8Json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new CryptographicException("密钥恢复文件格式无效，无法解析。", ex);
        }

        if (envelope is null ||
            !string.Equals(envelope.Format, FormatId, StringComparison.Ordinal) ||
            envelope.Version != 1 ||
            !string.Equals(envelope.Kdf, "PBKDF2-SHA256", StringComparison.Ordinal) ||
            !string.Equals(envelope.Cipher, "AES-256-GCM", StringComparison.Ordinal) ||
            envelope.Iterations is < MinimumReadKdfIterations or > MaximumReadKdfIterations)
        {
            throw new CryptographicException("不支持的密钥恢复文件格式或版本。");
        }

        byte[] salt, nonce, ciphertext, tag;
        try
        {
            salt = Convert.FromBase64String(envelope.SaltBase64 ?? string.Empty);
            nonce = Convert.FromBase64String(envelope.NonceBase64 ?? string.Empty);
            ciphertext = Convert.FromBase64String(envelope.CiphertextBase64 ?? string.Empty);
            tag = Convert.FromBase64String(envelope.TagBase64 ?? string.Empty);
        }
        catch (FormatException ex)
        {
            throw new CryptographicException("密钥恢复文件中的数据损坏。", ex);
        }

        if (salt.Length != SaltBytes || nonce.Length != NonceBytes || tag.Length != TagBytes ||
            (ciphertext.Length != BundleHeaderBytes + KeyBytes && ciphertext.Length != BundleHeaderBytes + KeyBytes * 2))
        {
            throw new CryptographicException("密钥恢复文件的密文结构无效。");
        }

        var plaintext = new byte[ciphertext.Length];
        byte[]? passphraseBytes = null;
        byte[]? kek = null;
        byte[]? archiveKey = null;
        byte[]? modelUsageKey = null;
        try
        {
            passphraseBytes = EncodePassphraseUtf8(passphrase);
            kek = Rfc2898DeriveBytes.Pbkdf2(passphraseBytes, salt, envelope.Iterations, HashAlgorithmName.SHA256, KeyBytes);
            using var aes = new AesGcm(kek, TagBytes);
            try
            {
                aes.Decrypt(nonce, ciphertext, tag, plaintext, AssociatedData);
            }
            catch (AuthenticationTagMismatchException ex)
            {
                throw new CryptographicException("恢复口令不正确，或恢复文件已被修改。", ex);
            }

            if (plaintext[0] != BundleVersion)
            {
                throw new CryptographicException("不支持的密钥载荷版本。");
            }

            var includesModelUsageKey = (plaintext[1] & FlagIncludesModelUsageKey) != 0;
            var expectedLength = BundleHeaderBytes + KeyBytes + (includesModelUsageKey ? KeyBytes : 0);
            if (plaintext.Length != expectedLength)
            {
                throw new CryptographicException("密钥载荷长度校验失败。");
            }

            archiveKey = new byte[KeyBytes];
            plaintext.AsSpan(BundleHeaderBytes, KeyBytes).CopyTo(archiveKey);
            var actualFingerprint = ComputeFingerprintHex(archiveKey);
            if (!string.Equals(actualFingerprint, envelope.KeyFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                throw new CryptographicException("密钥指纹校验失败。");
            }

            if (includesModelUsageKey)
            {
                modelUsageKey = new byte[KeyBytes];
                plaintext.AsSpan(BundleHeaderBytes + KeyBytes, KeyBytes).CopyTo(modelUsageKey);
            }

            var result = new DecryptedKeyBundle(archiveKey, modelUsageKey, actualFingerprint, envelope.CreatedUtc);
            archiveKey = null;
            modelUsageKey = null;
            return result;
        }
        finally
        {
            ZeroBuffer(plaintext);
            ZeroBuffer(passphraseBytes);
            ZeroBuffer(kek);
            ZeroBuffer(archiveKey);
            ZeroBuffer(modelUsageKey);
        }
    }

    private static bool TryRestoreAuxiliaryDpapiKey(string keyPath, byte[] keyBytes, string? databasePath,
        bool overwriteUnreadableKey)
    {
        if (File.Exists(keyPath))
        {
            byte[]? existing = null;
            var readable = false;
            try
            {
                existing = ReadProtectedKeyFile(keyPath, "Existing auxiliary key invalid.");
                readable = true;
                if (CryptographicOperations.FixedTimeEquals(existing, keyBytes))
                    return false;
                if (overwriteUnreadableKey &&
                    !string.IsNullOrWhiteSpace(databasePath) &&
                    File.Exists(databasePath) &&
                    !CanOpenSqlCipherDatabase(databasePath, existing) &&
                    CanOpenSqlCipherDatabase(databasePath, keyBytes))
                {
                    BackupUnreadableKeyFile(keyPath);
                    WriteDpapiKeyFile(keyPath, keyBytes);
                    return true;
                }
                return false;
            }
            catch (CryptographicException) when (!readable && overwriteUnreadableKey)
            {
                BackupUnreadableKeyFile(keyPath);
                WriteDpapiKeyFile(keyPath, keyBytes);
                return true;
            }
            catch (CryptographicException)
            {
                return false;
            }
            finally
            {
                ZeroBuffer(existing);
            }
        }

        WriteDpapiKeyFile(keyPath, keyBytes);
        return true;
    }

    private static void ValidateManagedPathAcl(string path)
    {
        if (Path.Exists(path) && !WindowsAcl.InspectManagedChild(path).IsAcceptable)
            throw new UnauthorizedAccessException($"受管密钥或归档文件权限异常：{Path.GetFileName(path)}");
    }

    private static bool CanOpenSqlCipherDatabase(string databasePath, byte[] key)
    {
        try
        {
            using var connection = new EncryptedSqliteConnection(databasePath, key, readOnly: true);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static byte[] ReadProtectedKeyFile(string path, string missingOrInvalidMessage)
    {
        if (!File.Exists(path))
        {
            throw new CryptographicException(missingOrInvalidMessage);
        }

        var protectedBytes = File.ReadAllBytes(path);
        if (protectedBytes.Length is < 32 or > 4096)
        {
            throw new CryptographicException(missingOrInvalidMessage);
        }

        byte[]? unprotected = null;
        try
        {
            unprotected = WindowsProtectedSecret.Unprotect(protectedBytes);
            if (unprotected.Length != KeyBytes)
            {
                throw new CryptographicException(missingOrInvalidMessage);
            }

            var result = unprotected;
            unprotected = null;
            return result;
        }
        finally
        {
            ZeroBuffer(protectedBytes);
            ZeroBuffer(unprotected);
        }
    }

    private static void WriteDpapiKeyFile(string keyPath, byte[] plaintextKey)
    {
        var protectedKey = WindowsProtectedSecret.Protect(plaintextKey);
        try
        {
            AtomicWriteBytes(keyPath, protectedKey);
        }
        finally
        {
            ZeroBuffer(protectedKey);
        }
    }

    private static void BackupUnreadableKeyFile(string keyPath)
    {
        try
        {
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss");
            var backupPath = $"{keyPath}.unreadable.{stamp}.bak";
            if (!File.Exists(backupPath))
            {
                File.Copy(keyPath, backupPath, overwrite: false);
            }
        }
        catch (IOException)
        {
            // Best-effort preservation of the previous unreadable DPAPI blob before replacement.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void AtomicWriteBytes(string targetPath, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                       FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }

            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch
            {
            }

            throw;
        }
    }

    private static byte[] ReadBoundedBackupBytes(string path)
    {
        if (!File.Exists(path))
        {
            throw new CryptographicException("未找到指定的密钥恢复文件。");
        }

        var info = new FileInfo(path);
        if (info.Length is 0 or > MaximumBackupFileBytes)
        {
            throw new CryptographicException("密钥恢复文件大小异常，已拒绝读取。");
        }

        return File.ReadAllBytes(path);
    }

    private static string RequireNormalizedFilePath(string path, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path, paramName);
        if (!Path.IsPathFullyQualified(path))
        {
            throw new ArgumentException("文件路径必须是完整的绝对路径。", paramName);
        }

        return Path.GetFullPath(path);
    }

    private static void ValidatePassphrase(ReadOnlySpan<char> passphrase)
    {
        if (passphrase.IsEmpty || passphrase.Length < MinimumPassphraseLength)
        {
            throw new ArgumentException($"恢复口令长度至少需要 {MinimumPassphraseLength} 个字符。", nameof(passphrase));
        }
    }

    private static byte[] EncodePassphraseUtf8(ReadOnlySpan<char> passphrase)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(passphrase)];
        Encoding.UTF8.GetBytes(passphrase, bytes);
        return bytes;
    }

    private static string ComputeFingerprintHex(ReadOnlySpan<byte> key)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(key, digest);
        return Convert.ToHexStringLower(digest[..16]);
    }

    private static void ZeroBuffer(byte[]? buffer)
    {
        if (buffer is not null)
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    internal sealed class DecryptedKeyBundle(byte[] archiveKey, byte[]? modelUsageKey, string keyFingerprint,
        DateTimeOffset createdUtc) : IDisposable
    {
        internal byte[] ArchiveKey { get; } = archiveKey;
        internal byte[]? ModelUsageKey { get; } = modelUsageKey;
        internal string KeyFingerprint { get; } = keyFingerprint;
        internal DateTimeOffset CreatedUtc { get; } = createdUtc;

        public void Dispose()
        {
            ZeroBuffer(ArchiveKey);
            ZeroBuffer(ModelUsageKey);
        }
    }

    private sealed record RecoveryEnvelope(
        [property: JsonPropertyName("format")] string Format,
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("kdf")] string Kdf,
        [property: JsonPropertyName("iterations")] int Iterations,
        [property: JsonPropertyName("cipher")] string Cipher,
        [property: JsonPropertyName("createdUtc")] DateTimeOffset CreatedUtc,
        [property: JsonPropertyName("keyFingerprint")] string KeyFingerprint,
        [property: JsonPropertyName("includesModelUsageKey")] bool IncludesModelUsageKey,
        [property: JsonPropertyName("saltBase64")] string SaltBase64,
        [property: JsonPropertyName("nonceBase64")] string NonceBase64,
        [property: JsonPropertyName("ciphertextBase64")] string CiphertextBase64,
        [property: JsonPropertyName("tagBase64")] string TagBase64);
}
