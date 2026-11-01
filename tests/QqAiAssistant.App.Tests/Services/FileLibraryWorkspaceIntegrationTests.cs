using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Writer;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Real parser, SQLCipher and DPAPI/AES files; every file belongs to a new synthetic test root.</summary>
public sealed class FileLibraryWorkspaceIntegrationTests
{
    private const string Text = "SYNTHETIC_FILE_LIBRARY_ONLY_6e6caa\n中文资料😀";

    [Fact]
    public async Task AScannedPdfWithoutOcrTextRetainsItsEncryptedOriginalAndOnlyAnUnreadVisualStatus()
    {
        using var fixture = new Fixture(new LocalAttachmentParser(new NoTextOcr()));
        var builder = new PdfDocumentBuilder(); builder.AddPage(PageSize.A4);
        var original = builder.Build();
        var source = fixture.Input("synthetic-scan.pdf", original);
        var info = await fixture.Workspace.ImportLocalAsync(source);
        Assert.True(info.IsStatusOnly && info.HasUnreadVisuals);
        Assert.Equal(0, info.TextCharacters);
        Assert.Equal(1, info.UnitCount);
        Assert.Contains("视觉内容待读取", info.Notice, StringComparison.Ordinal);
        var status = fixture.Workspace.ReadUnit(info.Id, 1);
        Assert.True(status.IsStatusOnly && status.HasUnreadVisuals);
        Assert.False(status.IsOcr);
        Assert.Empty(status.Text);
        var evidence = Assert.Single(fixture.Workspace.ReadEvidence([info.Id]));
        Assert.Contains("不是文件原文", evidence.Text, StringComparison.Ordinal);
        Assert.Contains("尚待读取", evidence.Text, StringComparison.Ordinal);
        var item = Assert.Single((await fixture.Library.ReadSnapshotAsync()).Files);
        Assert.True(item.HasOriginal && item.HasUnreadVisuals);
        Assert.False(item.HasParsedText);
        Assert.True(item.OriginalBytes > 0 && item.ParsedTextBytes > 0);
        var retained = await fixture.Library.ReadOriginalAsync(info.Id, default);
        try { Assert.Equal(original, retained); }
        finally { CryptographicOperations.ZeroMemory(retained); }
        Assert.Equal(original, File.ReadAllBytes(source));
        fixture.CloseArchive();
        Assert.DoesNotContain("视觉内容状态", Encoding.UTF8.GetString(File.ReadAllBytes(fixture.Database)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("pdf")]
    [InlineData("docx")]
    [InlineData("pptx")]
    [InlineData("xlsx")]
    public async Task OnlySuccessfulVisualDocumentParsesMayCreateAnEmptyStatusUnit(string format)
    {
        using var fixture = new Fixture(new FixedParser(new(format,
            [new(1, "Synthetic visual location", string.Empty, HasUnreadVisuals: true)], [], HasUnreadVisuals: true)));
        var info = await fixture.Workspace.ImportLocalAsync(fixture.Input("synthetic." + format, "synthetic fixture"));
        Assert.True(info.IsStatusOnly);
        Assert.Empty(fixture.Workspace.ReadUnit(info.Id, 1).Text);
        Assert.True(Assert.Single((await fixture.Library.ReadSnapshotAsync()).Files).HasOriginal);
    }

    [Theory]
    [InlineData("txt", true, true)]
    [InlineData("pdf", false, true)]
    [InlineData("pdf", true, false)]
    public async Task AnEmptyParseWithoutTheExactVisualDocumentEvidenceIsNotSaved(string format, bool overallVisuals, bool unitVisuals)
    {
        using var fixture = new Fixture(new FixedParser(new(format,
            [new(1, "Synthetic location", string.Empty, HasUnreadVisuals: unitVisuals)], [], HasUnreadVisuals: overallVisuals)));
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => fixture.Workspace.ImportLocalAsync(
            fixture.Input("synthetic." + format, "synthetic fixture")));
        Assert.Equal("no_text", error.Code);
        Assert.Empty((await fixture.Library.ReadSnapshotAsync()).Files);
        Assert.Equal(0, fixture.Originals.TotalStoredBytes());
    }

    [Fact]
    public async Task AVisualOnlyOfficePackageWithoutTextRowsCanRetainItsExplicitStatus()
    {
        // Some successfully parsed Office packages contain only drawing relationships,
        // so the parser reports visuals without producing any paragraph/cell unit.
        using var fixture = new Fixture(new FixedParser(new("xlsx", [], ["Unreviewed drawing relationship"], HasUnreadVisuals: true)));
        var info = await fixture.Workspace.ImportLocalAsync(fixture.Input("synthetic-drawing.xlsx", "synthetic fixture"));
        Assert.True(info.IsStatusOnly && info.HasUnreadVisuals);
        Assert.Equal(0, info.TextCharacters);
        Assert.Empty(fixture.Workspace.ReadUnit(info.Id, 1).Text);
        Assert.True(Assert.Single((await fixture.Library.ReadSnapshotAsync()).Files).HasOriginal);
    }

    [Theory]
    [InlineData("broken.pdf", "attachment_invalid_format")]
    [InlineData("unsupported.bin", "attachment_unsupported")]
    public async Task AFailedOrUnknownParseStillDoesNotBecomeARetainedVisualDocument(string name, string code)
    {
        using var fixture = new Fixture(new LocalAttachmentParser(new NoTextOcr()));
        var source = fixture.Input(name, "synthetic invalid format");
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => fixture.Workspace.ImportLocalAsync(source));
        Assert.Equal(code, error.Code);
        Assert.Empty((await fixture.Library.ReadSnapshotAsync()).Files);
        Assert.Equal(0, fixture.Originals.TotalStoredBytes());
        Assert.Equal("synthetic invalid format", File.ReadAllText(source));
    }

    [Fact]
    public async Task ClearReparseAndDeletePreserveTheUserSourceAndReportLogicalVersusPhysicalSpace()
    {
        using var fixture = new Fixture();
        var source = fixture.Input("synthetic.txt", Text);
        var info = await fixture.Workspace.ImportLocalAsync(source);
        var before = await fixture.Library.ReadSnapshotAsync();
        Assert.True(Assert.Single(before.Files).HasOriginal);
        Assert.True(before.OriginalFileBytes > 0);
        Assert.True(before.ParsedTextBytes > 0);
        Assert.Equal(Text, Assert.Single(fixture.Workspace.ReadEvidence([info.Id])).Text);
        var result = await fixture.Library.ClearParsedCacheAsync(info.Id);
        Assert.True(result.ReusableDatabaseBytes > 0);
        var cleared = await fixture.Library.ReadSnapshotAsync();
        Assert.False(Assert.Single(cleared.Files).HasParsedText);
        Assert.Equal(before.OriginalFileBytes, cleared.OriginalFileBytes);
        var restored = await fixture.Library.PrepareForQuestionAsync(info.Id);
        Assert.Equal(info.Id, restored.Id);
        Assert.Equal(Text, Assert.Single(fixture.Workspace.ReadEvidence([info.Id])).Text);
        var deleted = await fixture.Library.DeleteManagedCopyAsync(info.Id);
        Assert.True(deleted.RemovedFileBytes > 0);
        Assert.Empty((await fixture.Library.ReadSnapshotAsync()).Files);
        Assert.Equal(Text, File.ReadAllText(source));
        Assert.Equal(0, fixture.Originals.TotalStoredBytes());
        fixture.CloseArchive();
        Assert.DoesNotContain("SYNTHETIC_FILE_LIBRARY_ONLY", Encoding.UTF8.GetString(File.ReadAllBytes(fixture.Database)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SharedEncryptedOriginalSurvivesUntilItsLastManagedReferenceIsRemoved()
    {
        using var fixture = new Fixture();
        var first = await fixture.Workspace.ImportLocalAsync(fixture.Input("one.txt", Text));
        var second = await fixture.Workspace.ImportLocalAsync(fixture.Input("two.txt", Text));
        Assert.NotEqual(first.Id, second.Id);
        var snapshot = await fixture.Library.ReadSnapshotAsync();
        Assert.Equal(2, snapshot.Files.Count);
        Assert.Equal(snapshot.Files[0].OriginalBytes, snapshot.OriginalFileBytes);
        Assert.Equal(0, (await fixture.Library.DeleteManagedCopyAsync(first.Id)).RemovedFileBytes);
        Assert.True(fixture.Originals.TotalStoredBytes() > 0);
        Assert.Equal(Text, Assert.Single(fixture.Workspace.ReadEvidence([second.Id])).Text);
        Assert.True((await fixture.Library.DeleteManagedCopyAsync(second.Id)).RemovedFileBytes > 0);
        Assert.Equal(0, fixture.Originals.TotalStoredBytes());
    }

    [Fact]
    public async Task ExplicitZeroCacheQuotaStopsAnImportWithoutDeletingOrPartiallySavingTheSource()
    {
        using var fixture = new Fixture();
        await fixture.Library.SetCacheQuotaAsync(0);
        var source = fixture.Input("quota.txt", Text);
        var error = await Assert.ThrowsAsync<AttachmentReadException>(() => fixture.Workspace.ImportLocalAsync(source));
        Assert.Equal("storage_quota", error.Code);
        Assert.Empty((await fixture.Library.ReadSnapshotAsync()).Files);
        Assert.Equal(0, fixture.Originals.TotalStoredBytes());
        Assert.Equal(Text, File.ReadAllText(source));
    }

    private sealed class Fixture : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\file-library-workspace-tests";
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _root = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        private readonly EncryptedMessageArchive _archive;
        internal string Database => Path.Combine(_root, "synthetic.db");
        internal ProtectedArtifactStore Originals { get; }
        internal AttachmentWorkspace Workspace { get; }
        internal FileLibraryService Library { get; }
        internal Fixture(ILocalAttachmentParser? parser = null)
        {
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), _root);
            Directory.CreateDirectory(_root);
            using var identity = WindowsIdentity.GetCurrent();
            var owner = identity.User ?? throw new InvalidOperationException();
            var acl = new DirectorySecurity();
            acl.SetOwner(owner); acl.SetAccessRuleProtection(true, false);
            foreach (var principal in new[] { owner, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                acl.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(_root).SetAccessControl(acl);
            var runtime = new VerifiedRuntimeLayout(FixedRuntimeLayout.CreateForTests(_root), new Capacity(),
                "synthetic-file-library-volume", DateTimeOffset.UtcNow, 32L << 30);
            _archive = EncryptedMessageArchive.OpenForTests(Database, _key);
            _archive.BindAccount("10001");
            Originals = new(runtime, ProtectedArtifactArea.OriginalAttachments, () => 32L << 30);
            Workspace = new(_archive, new ActiveQueryScopeManager(), parser ?? new LocalAttachmentParser(), Originals);
            Library = new(_archive, Workspace, Originals,
                new ProtectedArtifactStore(runtime, ProtectedArtifactArea.HarnessCheckpoints, () => 32L << 30));
        }
        internal string Input(string name, string text)
        {
            var path = Path.Combine(_root, name); File.WriteAllText(path, text, new UTF8Encoding(false)); return path;
        }
        internal string Input(string name, byte[] bytes)
        {
            var path = Path.Combine(_root, name); File.WriteAllBytes(path, bytes); return path;
        }
        internal void CloseArchive() => _archive.Dispose();
        public void Dispose()
        {
            _archive.Dispose(); CryptographicOperations.ZeroMemory(_key);
            var resolved = Path.GetFullPath(_root);
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(Path.GetFileName(resolved), "N", out _)) throw new InvalidOperationException("Invalid synthetic cleanup path.");
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            foreach (var path in Directory.EnumerateFileSystemEntries(resolved, "*", SearchOption.AllDirectories))
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Synthetic cleanup refuses links.");
            Directory.Delete(resolved, true);
        }
    }
    private sealed class Capacity : IStorageCapacityProbe
    { public StorageCapacitySnapshot Capture() => new(true, 32L << 30, DateTimeOffset.UtcNow); }
    private sealed class NoTextOcr : IAttachmentOcr
    {
        public Task<string?> ReadImageTextAsync(byte[] image, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<AttachmentOcrPage>> ReadPdfTextAsync(byte[] pdf, IReadOnlyList<int> pages,
            CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AttachmentOcrPage>>([]);
    }
    private sealed class FixedParser(AttachmentParseResult result) : ILocalAttachmentParser
    {
        public Task<AttachmentParseResult> ParseAsync(Stream content, string displayName, CancellationToken cancellationToken = default) => Task.FromResult(result);
    }
}
