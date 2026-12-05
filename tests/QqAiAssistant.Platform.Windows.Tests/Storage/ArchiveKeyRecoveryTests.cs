using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

public sealed class ArchiveKeyRecoveryTests
{
    private const string Account = "10001";
    private const string Group = "20001";

    [Fact]
    public void ExportVerifyAndRestoreRoundTripWithRealSqlCipherDatabase()
    {
        using var dir = new TestDirectory();
        var archiveKey = RandomNumberGenerator.GetBytes(32);
        var modelUsageKey = RandomNumberGenerator.GetBytes(32);
        var otherKey = RandomNumberGenerator.GetBytes(32);
        const string passphrase = "Correct-Passphrase-9876!";

        try
        {
            File.WriteAllBytes(dir.ArchiveKeyPath, WindowsProtectedSecret.Protect(archiveKey));
            File.WriteAllBytes(dir.ModelUsageKeyPath, WindowsProtectedSecret.Protect(modelUsageKey));

            using (var archive = EncryptedMessageArchive.OpenForTests(dir.DatabasePath, archiveKey))
            {
                archive.BindAccount(Account);
                archive.Ingest([CreateEnvelope("msg-recovery-1", "换机恢复自检原文内容")]);
            }

            var summary = ArchiveKeyRecovery.ExportFromProtectedFiles(
                dir.ArchiveKeyPath, dir.ModelUsageKeyPath, dir.BackupPath, passphrase, iterations: 10_000);
            Assert.True(summary.IncludesModelUsageKey);
            Assert.Equal(dir.BackupPath, summary.DestinationPath);
            Assert.True(File.Exists(dir.BackupPath));

            var verification = ArchiveKeyRecovery.VerifyAgainstPaths(
                dir.BackupPath, dir.ArchiveKeyPath, dir.DatabasePath, passphrase);
            Assert.True(verification.MatchesCurrentArchiveKey);
            Assert.True(verification.MatchesDatabase);
            Assert.True(verification.IncludesModelUsageKey);
            Assert.Equal(summary.KeyFingerprint, verification.KeyFingerprint);

            // Intact key with same material returns AlreadyIntact without rewriting.
            var intactRestore = ArchiveKeyRecovery.RestoreToPaths(
                dir.BackupPath, dir.ArchiveKeyPath, dir.ModelUsageKeyPath, dir.DatabasePath, passphrase,
                overwriteUnreadableKey: false);
            Assert.True(intactRestore.AlreadyIntact);
            Assert.False(intactRestore.RestoredArchiveKey);

            // Different valid key refuses overwrite.
            File.WriteAllBytes(dir.ArchiveKeyPath, WindowsProtectedSecret.Protect(otherKey));
            Assert.Throws<CryptographicException>(() => ArchiveKeyRecovery.RestoreToPaths(
                dir.BackupPath, dir.ArchiveKeyPath, dir.ModelUsageKeyPath, dir.DatabasePath, passphrase,
                overwriteUnreadableKey: true));

            // Simulate OS reinstall / corrupted DPAPI blob unreadable under current Windows user.
            File.WriteAllBytes(dir.ArchiveKeyPath, RandomNumberGenerator.GetBytes(256));
            File.WriteAllBytes(dir.ModelUsageKeyPath, RandomNumberGenerator.GetBytes(256));
            Assert.Throws<CryptographicException>(() => ArchiveKeyRecovery.RestoreToPaths(
                dir.BackupPath, dir.ArchiveKeyPath, dir.ModelUsageKeyPath, dir.DatabasePath, passphrase,
                overwriteUnreadableKey: false));

            var restored = ArchiveKeyRecovery.RestoreToPaths(
                dir.BackupPath, dir.ArchiveKeyPath, dir.ModelUsageKeyPath, dir.DatabasePath, passphrase,
                overwriteUnreadableKey: true);
            Assert.True(restored.RestoredArchiveKey);
            Assert.False(restored.AlreadyIntact);
            Assert.True(restored.RestoredModelUsageKey);

            var recoveredArchiveKey = WindowsProtectedSecret.Unprotect(File.ReadAllBytes(dir.ArchiveKeyPath));
            var recoveredUsageKey = WindowsProtectedSecret.Unprotect(File.ReadAllBytes(dir.ModelUsageKeyPath));
            try
            {
                Assert.True(CryptographicOperations.FixedTimeEquals(archiveKey, recoveredArchiveKey));
                Assert.True(CryptographicOperations.FixedTimeEquals(modelUsageKey, recoveredUsageKey));

                using var reopened = EncryptedMessageArchive.OpenForTests(dir.DatabasePath, recoveredArchiveKey);
                var count = reopened.Count();
                Assert.Equal(1, count.Messages);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(recoveredArchiveKey);
                CryptographicOperations.ZeroMemory(recoveredUsageKey);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(archiveKey);
            CryptographicOperations.ZeroMemory(modelUsageKey);
            CryptographicOperations.ZeroMemory(otherKey);
        }
    }

    [Fact]
    public void WrongPassphraseTamperedCiphertextAndShortPassphraseFailClosed()
    {
        using var dir = new TestDirectory();
        var archiveKey = RandomNumberGenerator.GetBytes(32);
        const string passphrase = "Valid-Passphrase-123456";

        try
        {
            File.WriteAllBytes(dir.ArchiveKeyPath, WindowsProtectedSecret.Protect(archiveKey));
            Assert.Throws<ArgumentException>(() => ArchiveKeyRecovery.ExportFromProtectedFiles(
                dir.ArchiveKeyPath, null, dir.BackupPath, "too-short", iterations: 10_000));

            ArchiveKeyRecovery.ExportFromProtectedFiles(
                dir.ArchiveKeyPath, null, dir.BackupPath, passphrase, iterations: 10_000);

            Assert.Throws<CryptographicException>(() => ArchiveKeyRecovery.VerifyAgainstPaths(
                dir.BackupPath, dir.ArchiveKeyPath, null, "Wrong-Passphrase-123456"));

            var node = JsonNode.Parse(File.ReadAllText(dir.BackupPath))!.AsObject();
            var cipherBytes = Convert.FromBase64String(node["ciphertextBase64"]!.GetValue<string>());
            cipherBytes[0] ^= 0xFF;
            node["ciphertextBase64"] = Convert.ToBase64String(cipherBytes);
            var tamperedPath = Path.Combine(dir.Root, "tampered.qqai-key");
            File.WriteAllText(tamperedPath, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

            Assert.Throws<CryptographicException>(() => ArchiveKeyRecovery.VerifyAgainstPaths(
                tamperedPath, dir.ArchiveKeyPath, null, passphrase));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(archiveKey);
        }
    }

    private static SourceMessageEnvelope CreateEnvelope(string id, string text)
    {
        var now = new DateTimeOffset(2026, 8, 20, 10, 0, 0, TimeSpan.Zero);
        var conversation = new ConversationRef(Account, ConversationKind.Group, Group);
        var message = new CanonicalMessage(
            MessageIdentity.CreateStableNative(Group, id),
            Group,
            "合成恢复测试群",
            "10002",
            "测试同学",
            now,
            now,
            now,
            [new MessageElement(0, MessageElementKind.Text, text)],
            conversation);
        var observation = new MessageObservation(
            "obs-" + id,
            message.MessageId,
            MessageSourceType.NapCatRealtime,
            "batch-" + id,
            id,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id))),
            "synthetic/v1",
            "synthetic/1",
            new SourceTimestampMetadata(now.ToString("O", CultureInfo.InvariantCulture), SourceTimestampKind.Iso8601,
                SourceTimeZoneStatus.ExplicitOffset, originalUtcOffsetMinutes: 0, fractionalSecondDigits: 7),
            [],
            now);
        return new SourceMessageEnvelope(message, observation);
    }

    private sealed class TestDirectory : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\archive-key-recovery-tests";
        internal string Root { get; } = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        internal string ArchiveKeyPath => Path.Combine(Root, "archive-key.dpapi");
        internal string ModelUsageKeyPath => Path.Combine(Root, "model-usage-key.dpapi");
        internal string DatabasePath => Path.Combine(Root, "messages.db");
        internal string BackupPath => Path.Combine(Root, "backup.qqai-key");

        internal TestDirectory()
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), Root);
            Directory.CreateDirectory(Root);
        }

        public void Dispose()
        {
            var resolved = Path.GetFullPath(Root);
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Disposable recovery test path escaped parent.");
            }

            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }
}
