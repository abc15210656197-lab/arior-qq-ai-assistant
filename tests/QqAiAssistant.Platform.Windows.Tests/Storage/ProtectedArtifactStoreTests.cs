using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

/// <summary>Independent synthetic ciphertext files only. No live archive or user file is opened.</summary>
[Collection(ManagedRuntimeTreeInspectionCollection.Name)]
public sealed class ProtectedArtifactStoreTests
{
    private static readonly string First = new('A', 64);
    private static readonly string Second = new('B', 64);
    private const string Marker = "SYNTHETIC_ARTIFACT_SECRET_68404_NOT_USER_DATA";

    [Fact]
    public async Task FullReadVisualCopiesReopenInAnyOrderAndDisappearWhenTheQuestionEnds()
    {
        using var fixture = new SyntheticStore();
        var first = Payload(65537);
        var second = Payload(4097);
        Func<Stream> openFirst;
        using (var spool = fixture.CreateVisualSpool())
        {
            openFirst = await spool.AppendAsync(first, CancellationToken.None);
            var openSecond = await spool.AppendAsync(second, CancellationToken.None);
            await using (var secondRead = openSecond())
            {
                var bytes = new byte[second.Length];
                await secondRead.ReadExactlyAsync(bytes);
                Assert.Equal(second, bytes);
            }
            foreach (var _ in Enumerable.Range(0, 2))
            {
                await using var firstRead = openFirst();
                var bytes = new byte[first.Length];
                await firstRead.ReadExactlyAsync(bytes);
                Assert.Equal(first, bytes);
            }
        }

        Assert.Empty(Directory.GetFiles(fixture.Root, "*", SearchOption.AllDirectories));
        Assert.Throws<ObjectDisposedException>(() => openFirst());
    }

    [Theory]
    [InlineData(ProtectedArtifactArea.OriginalAttachments, 65535)]
    [InlineData(ProtectedArtifactArea.OriginalAttachments, 65536)]
    [InlineData(ProtectedArtifactArea.OriginalAttachments, 65537)]
    [InlineData(ProtectedArtifactArea.HarnessCheckpoints, 131393)]
    public async Task CiphertextRoundtripCrossesChunkBoundariesWithoutPlaintext(ProtectedArtifactArea area, int length)
    {
        using var fixture = new SyntheticStore(area);
        var original = Payload(length);
        await fixture.Store.WriteAsync(First, original);
        Assert.Equal(original, await fixture.Store.ReadAsync(First.ToLowerInvariant()));
        var ciphertext = File.ReadAllBytes(fixture.ArtifactPath(First));
        Assert.True(ciphertext.Length > original.Length);
        Assert.Equal(-1, ciphertext.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Marker)));
        Assert.Equal(ciphertext.LongLength, fixture.Store.StoredBytes(First));
        Assert.Equal(ciphertext.LongLength, fixture.Store.TotalStoredBytes());
        Assert.True(WindowsAcl.InspectManagedChild(fixture.ArtifactPath(First)).IsAcceptable);
        AssertOnlyCompletedFiles(fixture);
    }

    [Fact]
    public async Task LargeDownloadCanBeSoughtAndRetainedWithoutLeavingAPlaintextOrScratchCopy()
    {
        using var fixture = new SyntheticStore();
        var original = Payload(65537);
        const long length = 129L * 1024 * 1024 + 17;
        using var source = new RepeatingDownload(original, length);
        using (var snapshot = await fixture.Store.SnapshotAsync(source))
        {
            Assert.Equal(length, snapshot.Length);
            snapshot.Position = 65530;
            var crossing = new byte[16];
            await snapshot.ReadExactlyAsync(crossing);
            Assert.Equal(Enumerable.Range(0, crossing.Length).Select(i => original[(65530 + i) % original.Length]), crossing);
            snapshot.Position = 0;
            await fixture.Store.WriteOriginalAsync(First, snapshot, snapshot.Length, 200L * 1024 * 1024);
        }
        using var retained = fixture.Store.OpenOriginal(First);
        Assert.Equal(length, retained.Length);
        retained.Position = length - 1;
        Assert.Equal(original[(int)((length - 1) % original.Length)], retained.ReadByte());
        AssertOnlyCompletedFiles(fixture);
    }

    private sealed class RepeatingDownload(byte[] pattern, long length) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var left = (int)Math.Min(length - _read, count);
            var copied = 0;
            while (copied < left)
            {
                var index = (int)(_read % pattern.Length);
                var take = Math.Min(left - copied, pattern.Length - index);
                pattern.AsSpan(index, take).CopyTo(buffer.AsSpan(offset + copied, take));
                _read += take;
                copied += take;
            }
            return copied;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task AtomicReplacementAndDuplicateWriteKeepExactlyOneCompletedCopy()
    {
        using var fixture = new SyntheticStore();
        var original = Payload(70001); var replacement = Payload(150001);
        await fixture.Store.WriteAsync(First, original);
        var oldCiphertext = File.ReadAllBytes(fixture.ArtifactPath(First));
        await fixture.Store.WriteAsync(First, replacement);
        Assert.Equal(oldCiphertext, File.ReadAllBytes(fixture.ArtifactPath(First)));
        Assert.Equal(original, await fixture.Store.ReadAsync(First));
        await fixture.Store.WriteAsync(First, replacement, replace: true);
        Assert.Equal(replacement, await fixture.Store.ReadAsync(First));
        Assert.False(oldCiphertext.AsSpan().SequenceEqual(File.ReadAllBytes(fixture.ArtifactPath(First))));
        AssertOnlyCompletedFiles(fixture);
    }

    [Theory]
    [InlineData("tag", typeof(CryptographicException))]
    [InlineData("ciphertext", typeof(CryptographicException))]
    [InlineData("header", typeof(InvalidDataException))]
    [InlineData("truncate", typeof(EndOfStreamException))]
    [InlineData("append", typeof(InvalidDataException))]
    public async Task DamagedOrTruncatedFileCannotReturnDecodedContent(string corruption, Type expected)
    {
        using var fixture = new SyntheticStore();
        await fixture.Store.WriteAsync(First, Payload(70001));
        var path = fixture.ArtifactPath(First);
        var bytes = File.ReadAllBytes(path);
        switch (corruption)
        {
            case "tag": bytes[^1] ^= 1; break;
            case "ciphertext":
                var wrappedKeyLength = BitConverter.ToInt32(bytes, 8);
                bytes[8 + 4 + wrappedKeyLength + 8 + 4 + 12] ^= 1;
                break;
            case "header": bytes[0] ^= 1; break;
            case "truncate": bytes = bytes[..^17]; break;
            case "append": bytes = [..bytes, 0]; break;
        }
        File.WriteAllBytes(path, bytes);
        var error = await Record.ExceptionAsync(() => fixture.Store.ReadAsync(First));
        Assert.NotNull(error);
        Assert.True(expected.IsAssignableFrom(error.GetType()), $"Expected {expected.Name}; received {error.GetType().Name}.");
        Assert.DoesNotContain(Marker, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CopyingCiphertextToAnotherIdentityOrAreaFailsAuthentication()
    {
        using var fixture = new SyntheticStore();
        var original = Payload(70001);
        await fixture.Store.WriteAsync(First, original);
        File.Copy(fixture.ArtifactPath(First), fixture.ArtifactPath(Second));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => fixture.Store.ReadAsync(Second));
        var checkpoint = fixture.CreateStore(ProtectedArtifactArea.HarnessCheckpoints);
        await checkpoint.WriteAsync(First, Payload(64));
        File.Copy(fixture.ArtifactPath(First), fixture.ArtifactPath(First, ProtectedArtifactArea.HarnessCheckpoints), overwrite: true);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => checkpoint.ReadAsync(First));
        Assert.Equal(original, await fixture.Store.ReadAsync(First));
    }

    [Fact]
    public async Task QuotaFailureAndInsufficientReserveCannotReplaceTheExistingCopy()
    {
        using var fixture = new SyntheticStore();
        var original = Payload(70001);
        await fixture.Store.WriteAsync(First, original);
        var oldCiphertext = File.ReadAllBytes(fixture.ArtifactPath(First));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Store.WriteAsync(First, Payload(80000), replace: true, quotaBytes: 1));
        Assert.Equal(oldCiphertext, File.ReadAllBytes(fixture.ArtifactPath(First)));
        fixture.AvailableBytes = ProtectedArtifactStore.StartupReserveBytes + ProtectedArtifactStore.WorkingReserveBytes;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Store.WriteAsync(First, Payload(80000), replace: true));
        Assert.Equal(oldCiphertext, File.ReadAllBytes(fixture.ArtifactPath(First)));
        Assert.Equal(original, await fixture.Store.ReadAsync(First));
        AssertOnlyCompletedFiles(fixture);
    }

    [Fact]
    public async Task ReplacementQuotaCreditsTheOldCopyButPreservesAnotherIdentity()
    {
        using var fixture = new SyntheticStore();
        var original = Payload(2 * 1024 * 1024); var other = Payload(200);
        await fixture.Store.WriteAsync(First, original);
        await fixture.Store.WriteAsync(Second, other);
        var replacement = Payload(original.Length);
        await fixture.Store.WriteAsync(First, replacement, replace: true, quotaBytes: 3 * 1024 * 1024);
        Assert.Equal(replacement, await fixture.Store.ReadAsync(First));
        Assert.Equal(other, await fixture.Store.ReadAsync(Second));
        Assert.Equal(2, Directory.GetFiles(fixture.DirectoryPath, "*.qenc").Length);
        AssertOnlyCompletedFiles(fixture, 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitQuotaAccountsForAnExternallyAddedArtifact(bool addDuringWrite)
    {
        using var fixture = new SyntheticStore();
        await fixture.Store.WriteAsync(First, Payload(200001));
        var originalSize = fixture.Store.TotalStoredBytes();
        var third = new string('C', 64);
        if (addDuringWrite) fixture.OnAvailableRead = AddOtherArtifact;
        else AddOtherArtifact();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Store.WriteAsync(third, Payload(300001), quotaBytes: 600000));

        Assert.False(fixture.Store.Contains(third));
        Assert.Equal(originalSize * 2, fixture.Store.TotalStoredBytes());
        AssertOnlyCompletedFiles(fixture, 2);

        void AddOtherArtifact() => File.Copy(fixture.ArtifactPath(First), fixture.ArtifactPath(Second));
    }

    [Fact]
    public async Task CancellationBeforeReplacementLeavesThePreviousCiphertextUnchanged()
    {
        using var fixture = new SyntheticStore();
        var original = Payload(70001);
        await fixture.Store.WriteAsync(First, original);
        var oldCiphertext = File.ReadAllBytes(fixture.ArtifactPath(First));
        using var cancellation = new CancellationTokenSource();
        // Cancel after the replacement has checked size/quota, before it can acquire the write gate.
        fixture.OnAvailableRead = cancellation.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Store.WriteAsync(First, Payload(80000), replace: true, token: cancellation.Token));
        Assert.Equal(oldCiphertext, File.ReadAllBytes(fixture.ArtifactPath(First)));
        Assert.Equal(original, await fixture.Store.ReadAsync(First));
        AssertOnlyCompletedFiles(fixture);
    }

    [Fact]
    public async Task AFailedAtomicCommitRemovesPendingCiphertextAndPreservesThePreviousCopy()
    {
        using var fixture = new SyntheticStore();
        var original = Payload(70001);
        await fixture.Store.WriteAsync(First, original);
        var oldCiphertext = File.ReadAllBytes(fixture.ArtifactPath(First));
        // A synthetic reader that denies delete sharing prevents File.Replace without changing any ACL.
        using (var held = new FileStream(fixture.ArtifactPath(First), FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAnyAsync<IOException>(() => fixture.Store.WriteAsync(First, Payload(150001), replace: true));
        Assert.Equal(oldCiphertext, File.ReadAllBytes(fixture.ArtifactPath(First)));
        Assert.Equal(original, await fixture.Store.ReadAsync(First));
        AssertOnlyCompletedFiles(fixture);
    }

    [Fact]
    public async Task ParallelStoreInstancesOnlyReadACompleteOldOrNewCopy()
    {
        using var fixture = new SyntheticStore();
        var original = Payload(70001);
        await fixture.Store.WriteAsync(First, original);
        var secondView = fixture.CreateStore(ProtectedArtifactArea.OriginalAttachments);
        for (var round = 0; round < 12; round++)
        {
            var replacement = Payload(round % 2 == 0 ? 150001 : 70001);
            var readsBefore = Enumerable.Range(0, 4).Select(_ => secondView.ReadAsync(First)).ToArray();
            var write = fixture.Store.WriteAsync(First, replacement, replace: true);
            var overlappingReads = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                for (var read = 0; read < 4; read++)
                    CheckCompleteVersion(await secondView.ReadAsync(First));
            })).ToArray();
            await Task.WhenAll([write, .. readsBefore, .. overlappingReads]);
            foreach (var read in readsBefore) CheckCompleteVersion(await read);
            Assert.Equal(replacement, await secondView.ReadAsync(First));
            original = replacement;

            void CheckCompleteVersion(byte[] value) => Assert.True(
                value.AsSpan().SequenceEqual(original) || value.AsSpan().SequenceEqual(replacement),
                $"Round {round + 1} returned bytes from neither complete version.");
        }
        Assert.Equal(original, await secondView.ReadAsync(First));
        AssertOnlyCompletedFiles(fixture);
    }

    [Fact]
    public async Task ReadersCanOpenDuringAPendingWriteAndKeepTheVersionTheyOpened()
    {
        using var fixture = new SyntheticStore();
        var original = Payload(70001);
        var replacement = Payload(150001);
        await fixture.Store.WriteAsync(First, original);
        var secondView = fixture.CreateStore(ProtectedArtifactArea.OriginalAttachments);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowWrite = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(10);
        fixture.OnAvailableRead = () =>
        {
            writing.TrySetResult();
            if (!allowWrite.Wait(timeout)) throw new TimeoutException("The pending replacement was not released.");
        };
        var write = Task.Run(() => fixture.Store.WriteAsync(First, replacement, replace: true));
        Task<Stream>? opening = null;
        Stream? opened = null;
        try
        {
            await writing.Task.WaitAsync(timeout);
            Assert.Equal(original, await secondView.ReadAsync(First).WaitAsync(timeout));
            opening = Task.Run(() => secondView.OpenOriginal(First));
            opened = await opening.WaitAsync(timeout);
            Assert.False(write.IsCompleted);
        }
        finally
        {
            allowWrite.Set();
            try { await write; }
            catch { opened?.Dispose(); throw; }
            if (opened is null && opening is not null) (await opening).Dispose();
        }
        using var oldReader = Assert.IsAssignableFrom<Stream>(opened);
        var captured = new byte[original.Length];
        await oldReader.ReadExactlyAsync(captured);
        Assert.Equal(original, captured);
        Assert.Equal(replacement, await secondView.ReadAsync(First));
    }

    [Fact]
    public async Task SharedInventoryRecalibratesAfterExternalDeletionAndUpdatesBothDeletePaths()
    {
        using var fixture = new SyntheticStore();
        var secondView = fixture.CreateStore(ProtectedArtifactArea.OriginalAttachments);
        await fixture.Store.WriteAsync(First, Payload(70001));
        await secondView.WriteAsync(Second, Payload(97003));
        var initial = fixture.Store.ReadStoredFileLengths();
        Assert.Equal(initial.Values.Sum(), secondView.TotalStoredBytes());

        await fixture.Store.WriteAsync(First, Payload(130017), replace: true);
        var replacement = new FileInfo(fixture.ArtifactPath(First)).Length;
        Assert.Equal(replacement + initial[Second], secondView.TotalStoredBytes());
        File.Delete(fixture.ArtifactPath(Second));
        await Assert.ThrowsAsync<FileNotFoundException>(() => secondView.ReadAsync(Second));
        Assert.Equal(replacement, fixture.Store.TotalStoredBytes());

        await fixture.Store.WriteAsync(Second, Payload(4049));
        var expected = Assert.IsType<ProtectedArtifactMetadata>(secondView.ReadCleanupMetadata(Second));
        Assert.Equal(expected.Bytes, await secondView.DeleteUnchangedAsync(expected));
        Assert.Equal(replacement, fixture.Store.TotalStoredBytes());
        Assert.Equal(replacement, await fixture.Store.DeleteAsync(First));
        Assert.Equal(0L, secondView.TotalStoredBytes());
        Assert.Empty(secondView.ReadStoredFileLengths());
    }

    [Fact]
    public async Task FreshDirectoryInventoryStillChecksEveryLeafAcl()
    {
        using var fixture = new SyntheticStore();
        await fixture.Store.WriteAsync(First, Payload(70001));
        await fixture.Store.WriteAsync(Second, Payload(97003));
        Assert.Equal(2, fixture.Store.ReadStoredFileLengths().Count);
        var file = new FileInfo(fixture.ArtifactPath(Second));
        var before = file.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        var changed = file.GetAccessControl(AccessControlSections.Access);
        changed.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Read, AccessControlType.Allow));
        file.SetAccessControl(changed);
        try { Assert.Throws<UnauthorizedAccessException>(() => fixture.Store.ReadStoredFileLengths()); }
        finally { file.SetAccessControl(before); }
    }

    [Fact]
    public async Task DeletionOnlyRemovesTheExactValidatedIdentity()
    {
        using var fixture = new SyntheticStore();
        var original = Payload(70001); var other = Payload(97);
        await fixture.Store.WriteAsync(First, original); await fixture.Store.WriteAsync(Second, other);
        var expectedRemoved = fixture.Store.StoredBytes(First);
        foreach (var invalid in new[] { "../" + First, First[..63], First + "suffix", new string('*', 64) })
            await Assert.ThrowsAsync<ArgumentException>(() => fixture.Store.DeleteAsync(invalid));
        Assert.Equal(expectedRemoved, await fixture.Store.DeleteAsync(First.ToLowerInvariant()));
        Assert.False(fixture.Store.Contains(First));
        Assert.Equal(0, await fixture.Store.DeleteAsync(First));
        Assert.Equal(other, await fixture.Store.ReadAsync(Second));
        AssertOnlyCompletedFiles(fixture);
    }

    private static byte[] Payload(int length)
    {
        var bytes = RandomNumberGenerator.GetBytes(length);
        Encoding.UTF8.GetBytes(Marker).CopyTo(bytes, 0);
        return bytes;
    }
    private static void AssertOnlyCompletedFiles(SyntheticStore fixture, int count = 1)
    {
        var paths = Directory.GetFiles(fixture.Root, "*", SearchOption.AllDirectories);
        Assert.Equal(count, paths.Length);
        Assert.All(paths, path => Assert.Equal(".qenc", Path.GetExtension(path)));
    }

    private sealed class SyntheticStore : IDisposable
    {
        private const string Parent = @"D:\QQ-AI-Assistant\Temp\protected-artifact-tests";
        private readonly VerifiedRuntimeLayout _runtime;
        private readonly ProtectedArtifactArea _area;
        public string Root { get; } = Path.Combine(Parent, Guid.NewGuid().ToString("N"));
        public long AvailableBytes { get; set; } = 32L * 1024 * 1024 * 1024;
        public Action? OnAvailableRead { get; set; }
        public ProtectedArtifactStore Store { get; }
        public string DirectoryPath => Path.GetDirectoryName(ArtifactPath(First))!;
        public SyntheticStore(ProtectedArtifactArea area = ProtectedArtifactArea.OriginalAttachments)
        {
            _area = area;
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), Root);
            Directory.CreateDirectory(Root);
            new DirectoryInfo(Root).SetAccessControl(CreateCanonicalAcl());
            var layout = FixedRuntimeLayout.CreateForTests(Root);
            _runtime = new VerifiedRuntimeLayout(layout, new Capacity(() => AvailableBytes),
                "synthetic-artifact-volume", DateTimeOffset.UtcNow, AvailableBytes);
            Store = CreateStore(area);
        }
        public ProtectedArtifactStore CreateStore(ProtectedArtifactArea area) => new(_runtime, area, () =>
        {
            OnAvailableRead?.Invoke();
            return AvailableBytes;
        });
        public ProtectedReadMediaSpool CreateVisualSpool()
        {
            ManagedPathGuard.CreateDirectory(_runtime.Layout, _runtime.Temp);
            return new ProtectedReadMediaSpool(_runtime, () => AvailableBytes);
        }
        public string ArtifactPath(string id, ProtectedArtifactArea? area = null) => Path.Combine(
            (area ?? _area) == ProtectedArtifactArea.OriginalAttachments ? Path.Combine(_runtime.Layout.Attachments, "Originals") :
                Path.Combine(_runtime.Layout.State, "HarnessCheckpoints"), id.ToUpperInvariant() + ".qenc");
        public void Dispose()
        {
            var resolved = Path.GetFullPath(Root);
            if (!string.Equals(Path.GetDirectoryName(resolved), Parent, StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(Path.GetFileName(resolved), "N", out _)) throw new InvalidOperationException("Unsafe synthetic artifact cleanup path.");
            ManagedPathGuard.ValidateExistingPathChain(FixedRuntimeLayout.CreateProduction(), resolved);
            foreach (var entry in Directory.EnumerateFileSystemEntries(resolved, "*", SearchOption.AllDirectories))
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Synthetic artifact cleanup rejected a link.");
            Directory.Delete(resolved, recursive: true);
        }
        private static DirectorySecurity CreateCanonicalAcl()
        {
            using var identity = WindowsIdentity.GetCurrent();
            var current = identity.User ?? throw new InvalidOperationException();
            var acl = new DirectorySecurity();
            acl.SetOwner(current); acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var principal in new[] { current, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                acl.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            return acl;
        }
    }
    private sealed class Capacity(Func<long> availableBytes) : IStorageCapacityProbe
    { public StorageCapacitySnapshot Capture() => new(true, availableBytes(), DateTimeOffset.UtcNow); }
}
