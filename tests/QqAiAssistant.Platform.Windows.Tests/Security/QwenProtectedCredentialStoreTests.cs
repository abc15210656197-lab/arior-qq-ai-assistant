using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Platform.Windows.Tests.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Security;

/// <summary>GUID-isolated synthetic keys only; never opens the user's configured key path.</summary>
[Collection(ManagedRuntimeTreeInspectionCollection.Name)]
public sealed class QwenProtectedCredentialStoreTests
{
    private const string SyntheticKey = "sk-synthetic-test-only-not-a-real-key";

    [Fact]
    public void ConnectionRevisionDistinguishesServiceOrFileReplacementWithoutOpeningTheCredential()
    {
        using var fixture = new SyntheticStore();
        var first = new Uri("https://one.example.test/v1");
        Assert.Null(fixture.Store.ReadConnectionRevision(first));
        File.WriteAllBytes(fixture.KeyPath, [0, 1, 2]);
        var stamp = fixture.Store.ReadConnectionRevision(first);
        Assert.NotNull(stamp);
        Assert.Equal(stamp, fixture.Store.ReadConnectionRevision(new Uri(first + "/")));
        Assert.NotEqual(stamp, fixture.Store.ReadConnectionRevision(new Uri("https://two.example.test/v1")));
        File.SetLastWriteTimeUtc(fixture.KeyPath, File.GetLastWriteTimeUtc(fixture.KeyPath).AddSeconds(-30));
        Assert.NotEqual(stamp, fixture.Store.ReadConnectionRevision(first));
    }

    [Fact]
    public void SyntheticRoundtripUsesProtectedCiphertextAndAtomicReplacement()
    {
        using var fixture = new SyntheticStore();
        fixture.Store.SaveApiKey(SyntheticKey);
        Assert.True(fixture.Store.IsConfigured);
        Assert.Equal(SyntheticKey, fixture.Store.ReadApiKey());
        var ciphertext = File.ReadAllBytes(fixture.KeyPath);
        Assert.InRange(ciphertext.Length, 32, 4096);
        Assert.DoesNotContain(SyntheticKey, Encoding.ASCII.GetString(ciphertext), StringComparison.Ordinal);
        const string replacement = "sk-synthetic-replacement-not-a-real-key";
        fixture.Store.SaveApiKey(replacement);
        Assert.Equal(replacement, fixture.Store.ReadApiKey());
        Assert.Equal(QwenProtectedCredentialStore.CredentialFileName,
            Path.GetFileName(Assert.Single(Directory.GetFiles(fixture.StatePath))));
        Assert.True(WindowsAcl.InspectManagedChild(fixture.KeyPath).IsAcceptable);
    }

    [Fact]
    public void MissingConfigurationReturnsNullWithoutCreatingCredentialFiles()
    {
        using var fixture = new SyntheticStore();
        Assert.False(fixture.Store.IsConfigured);
        Assert.Null(fixture.Store.ReadApiKey());
        Assert.Empty(Directory.GetFiles(fixture.StatePath));
    }

    [Fact]
    public void TokenPlanAndWorkspaceKeysAreStoredAndValidatedSeparately()
    {
        const string tokenPlanKey = "sk-sp-synthetic-token-plan-only-key";
        using var fixture = new SyntheticStore();
        fixture.Store.SaveApiKey(SyntheticKey);
        fixture.TokenPlanStore.SaveApiKey(tokenPlanKey);

        Assert.Throws<QwenCredentialException>(() => fixture.Store.SaveApiKey(tokenPlanKey));
        Assert.Throws<QwenCredentialException>(() => fixture.TokenPlanStore.SaveApiKey(SyntheticKey));
        Assert.Equal(SyntheticKey, fixture.Store.ReadApiKey());
        Assert.Equal(tokenPlanKey, fixture.TokenPlanStore.ReadApiKey());
        Assert.True(File.Exists(Path.Combine(fixture.StatePath, QwenProtectedCredentialStore.TokenPlanCredentialFileName)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("sk-space inside-is-not-permitted")]
    [InlineData("sk-newline-not-accepted\r\nInjected: header")]
    [InlineData("sk-non-ascii-凭据-is-not-accepted")]
    public void InvalidSyntheticKeysAreNeverWritten(string? invalid)
    {
        using var fixture = new SyntheticStore();
        Assert.False(QwenProtectedCredentialStore.IsValidApiKey(invalid));
        var error = Assert.Throws<QwenCredentialException>(() => fixture.Store.SaveApiKey(invalid!));
        Assert.Equal("invalid_key", error.Code);
        Assert.Null(error.InnerException);
        Assert.Empty(Directory.GetFiles(fixture.StatePath));
    }

    [Fact]
    public void OversizeKeyIsRejectedWithoutWriting()
    {
        using var fixture = new SyntheticStore();
        Assert.Throws<QwenCredentialException>(() => fixture.Store.SaveApiKey(new string('x', 513)));
        Assert.Empty(Directory.GetFiles(fixture.StatePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CorruptOrInvalidDecodedSyntheticSecretsFailClosedWithoutLeaking(bool validDpapi)
    {
        using var fixture = new SyntheticStore();
        var bytes = validDpapi ? WindowsProtectedSecret.Protect(Encoding.ASCII.GetBytes("short")) : new byte[100];
        File.WriteAllBytes(fixture.KeyPath, bytes);
        var error = Assert.Throws<QwenCredentialException>(() => fixture.Store.ReadApiKey());
        Assert.Equal("credential_unavailable", error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(fixture.KeyPath, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("short", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void LiveFileAclIsRecheckedAfterAValidSave()
    {
        using var fixture = new SyntheticStore();
        fixture.Store.SaveApiKey(SyntheticKey);
        var file = new FileInfo(fixture.KeyPath);
        var original = file.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner)
            .GetSecurityDescriptorBinaryForm();
        try
        {
            var altered = file.GetAccessControl();
            altered.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
            file.SetAccessControl(altered);
            Assert.Throws<QwenCredentialException>(() => fixture.Store.ReadApiKey());
            Assert.Throws<QwenCredentialException>(() => { _ = fixture.Store.IsConfigured; });
            Assert.Throws<QwenCredentialException>(() => fixture.Store.SaveApiKey(SyntheticKey));
        }
        finally
        {
            // A GetAccessControl snapshot is not dirty: applying that unchanged
            // object may write no sections at all. Import into a fresh descriptor
            // to explicitly restore the original DACL/owner, including inherited
            // ACE flags rather than retaining converted explicit duplicates.
            var restore = new FileSecurity();
            restore.SetSecurityDescriptorBinaryForm(original,
                AccessControlSections.Access | AccessControlSections.Owner);
            file.SetAccessControl(restore);
        }
        Assert.True(WindowsAcl.InspectManagedChild(fixture.KeyPath).IsAcceptable);
        Assert.Equal(SyntheticKey, fixture.Store.ReadApiKey());
    }

    [Fact]
    public void CapacityGateDeniesSaveWithoutCredentialOrTemporaryFiles()
    {
        using var fixture = new SyntheticStore(availableBytes: 1);
        var error = Assert.Throws<QwenCredentialException>(() => fixture.Store.SaveApiKey(SyntheticKey));
        Assert.Equal("save_failed", error.Code);
        Assert.Empty(Directory.GetFiles(fixture.StatePath));
        Assert.Null(error.InnerException);
    }

    private sealed class SyntheticStore : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\qwen-credential-tests";
        private readonly string _root = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        internal SyntheticStore(long availableBytes = 32L * 1024 * 1024 * 1024)
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _root);
            Directory.CreateDirectory(_root);
            new DirectoryInfo(_root).SetAccessControl(CreateCanonicalAcl());
            var layout = FixedRuntimeLayout.CreateForTests(_root);
            Directory.CreateDirectory(layout.State);
            var runtime = new VerifiedRuntimeLayout(layout, new Capacity(availableBytes),
                "synthetic-qwen-credential-volume", DateTimeOffset.UtcNow, availableBytes);
            Store = new QwenProtectedCredentialStore(runtime);
            TokenPlanStore = new QwenProtectedCredentialStore(runtime, tokenPlan: true);
            StatePath = layout.State;
            KeyPath = Path.Combine(layout.State, QwenProtectedCredentialStore.CredentialFileName);
        }
        internal QwenProtectedCredentialStore Store { get; }
        internal QwenProtectedCredentialStore TokenPlanStore { get; }
        internal string StatePath { get; }
        internal string KeyPath { get; }
        public void Dispose()
        {
            var resolved = Path.GetFullPath(_root);
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(Path.GetFileName(resolved), "N", out _))
                throw new InvalidOperationException("Synthetic credential directory escaped its exact GUID parent.");
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            foreach (var entry in Directory.EnumerateFileSystemEntries(resolved, "*", SearchOption.AllDirectories))
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Synthetic credential cleanup rejected a reparse point.");
            Directory.Delete(resolved, recursive: true);
        }
        private static DirectorySecurity CreateCanonicalAcl()
        {
            using var identity = WindowsIdentity.GetCurrent();
            var currentUser = identity.User ?? throw new InvalidOperationException();
            var security = new DirectorySecurity();
            security.SetOwner(currentUser);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var principal in new[] { currentUser,
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                security.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
            return security;
        }
    }
    private sealed class Capacity(long availableBytes) : IStorageCapacityProbe
    {
        public StorageCapacitySnapshot Capture() => new(true, availableBytes, DateTimeOffset.UtcNow);
    }
}
