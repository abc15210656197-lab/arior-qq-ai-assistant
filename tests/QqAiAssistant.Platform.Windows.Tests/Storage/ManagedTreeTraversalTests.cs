using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.SecurityPolicy;

namespace QqAiAssistant.Platform.Windows.Tests.Storage;

public sealed class ManagedTreeTraversalTests
{
    private const string Root = @"D:\SyntheticManagedRoot";

    [Fact]
    public void EveryEntryGetsLiveAttributesAndAclButOnlyDirectoriesGetAncestorValidation()
    {
        var tree = new SyntheticTree();
        var nested = tree.AddDirectory(Root, "nested");
        var deep = tree.AddDirectory(nested, "deep");
        tree.AddFile(Root, "one.bin");
        tree.AddFile(Root, "hidden.bin", FileAttributes.Hidden | FileAttributes.System);
        tree.AddFile(nested, "two.bin");
        tree.AddFile(deep, "three.bin");

        tree.Inspect();

        Assert.Equal(3, tree.ValidatedDirectories.Count);
        Assert.Equal(3, tree.EnumeratedDirectories.Count);
        Assert.Equal(tree.Attributes.Count + 2, tree.AttributeReads.Count);
        Assert.Equal(tree.Attributes.Count + 2, tree.AclReads.Count);
        Assert.All(tree.Attributes.Keys, path =>
        {
            var directory = (tree.Attributes[path] & FileAttributes.Directory) != 0;
            Assert.Equal(directory ? 2 : 1, tree.AttributeReads.Count(item => item == path));
            var reads = tree.AclReads.Where(item => item.Path == path).ToArray();
            Assert.Equal(directory ? 2 : 1, reads.Length);
            Assert.All(reads, read => Assert.Equal(directory, read.IsDirectory));
        });
        Assert.All(tree.EnumeratedDirectories, directory =>
            Assert.Equal(1, tree.ValidatedDirectories.Count(item => item == directory)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReparseEntryIsRejectedBeforeAclOrFollowingItsTarget(bool directory)
    {
        var tree = new SyntheticTree();
        var path = directory ? tree.AddDirectory(Root, "link") : tree.AddFile(Root, "link");
        tree.Attributes[path] |= FileAttributes.ReparsePoint;

        Assert.Throws<StoragePreflightException>(tree.Inspect);

        Assert.DoesNotContain(tree.AclReads, item => item.Path == path);
        Assert.Equal([Root], tree.EnumeratedDirectories);
    }

    [Fact]
    public void QueuedDirectoryIsRevalidatedImmediatelyBeforeItsEnumeration()
    {
        var tree = new SyntheticTree();
        var directory = tree.AddDirectory(Root, "changed-after-queueing");
        tree.ValidateOverride = path =>
        {
            if (path == directory) throw new StoragePreflightException("Changed to a junction.");
        };

        Assert.Throws<StoragePreflightException>(tree.Inspect);

        Assert.Contains(directory, tree.ValidatedDirectories);
        Assert.Equal([Root], tree.EnumeratedDirectories);
    }

    [Fact]
    public void UnapprovedAclStopsTraversalWithoutEnumeratingRejectedDirectory()
    {
        var tree = new SyntheticTree();
        var directory = tree.AddDirectory(Root, "unapproved");
        tree.AclOverride = (path, _) => path != directory;

        Assert.Throws<StoragePreflightException>(tree.Inspect);

        Assert.Equal([Root], tree.EnumeratedDirectories);
    }

    [Fact]
    public void AttributeReadFailureIsNotSkippedOrConvertedIntoAnAcceptableFile()
    {
        var tree = new SyntheticTree();
        var file = tree.AddFile(Root, "unavailable.bin");
        tree.AttributeOverride = _ => throw new IOException("The file disappeared.");

        Assert.Throws<IOException>(tree.Inspect);

        Assert.DoesNotContain(tree.AclReads, item => item.Path == file);
    }

    [Fact]
    public void AclReadExceptionIsNotConvertedIntoAnAcceptableEntry()
    {
        var tree = new SyntheticTree();
        tree.AddFile(Root, "unavailable-acl.bin");
        tree.AclOverride = (_, _) => throw new UnauthorizedAccessException("ACL read denied.");

        Assert.Throws<UnauthorizedAccessException>(tree.Inspect);
    }

    [Fact]
    public void EnumerationFailureAfterAChildIsNotSkipped()
    {
        var tree = new SyntheticTree();
        var file = tree.AddFile(Root, "first.bin");
        tree.EnumerationOverride = _ => YieldThenFail(file);

        Assert.Throws<IOException>(tree.Inspect);

        Assert.Single(tree.AclReads);
    }

    [Fact]
    public void CancellationBeforeInspectionDoesNotReadOrEnumerateAnything()
    {
        var tree = new SyntheticTree();
        tree.AddFile(Root, "not-read.bin");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Throws<OperationCanceledException>(() => tree.Inspect(cancellation.Token));

        Assert.Empty(tree.ValidatedDirectories);
        Assert.Empty(tree.EnumeratedDirectories);
        Assert.Empty(tree.AttributeReads);
        Assert.Empty(tree.AclReads);
    }

    [Fact]
    public void CancellationDuringTraversalStopsBeforeTheNextEntry()
    {
        var tree = new SyntheticTree();
        tree.AddFile(Root, "first.bin");
        var second = tree.AddFile(Root, "second.bin");
        using var cancellation = new CancellationTokenSource();
        tree.AclOverride = (_, _) => { cancellation.Cancel(); return true; };

        Assert.Throws<OperationCanceledException>(() => tree.Inspect(cancellation.Token));

        Assert.Single(tree.AclReads);
        Assert.DoesNotContain(second, tree.AttributeReads);
    }

    [Fact]
    public void EveryNewInspectionReadsAttributesAndAclsAgain()
    {
        var tree = new SyntheticTree();
        var file = tree.AddFile(Root, "changed.bin");
        tree.Inspect();
        tree.AclOverride = (_, _) => false;

        Assert.Throws<StoragePreflightException>(tree.Inspect);

        Assert.Equal(2, tree.AttributeReads.Count(item => item == file));
        Assert.Equal(2, tree.AclReads.Count(item => item.Path == file));
        Assert.Equal(2, tree.ValidatedDirectories.Count);
    }

    [Theory]
    [InlineData(@"D:\SyntheticManagedRootSibling\outside.bin")]
    [InlineData(@"D:\SyntheticManagedRoot\not-enumerated-parent\descendant.bin")]
    public void EnumerationCannotInjectASiblingOrDescendantFromOutsideTheCurrentDirectory(string injectedPath)
    {
        var tree = new SyntheticTree();
        tree.EnumerationOverride = _ => [injectedPath];

        Assert.Throws<StoragePreflightException>(tree.Inspect);

        Assert.Empty(tree.AttributeReads);
        Assert.Empty(tree.AclReads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiveCacheMayLoseAnEntryDuringAttributeOrAclReadButStillInspectsTheNextEntry(bool duringAcl)
    {
        var tree = new SyntheticTree(ManagedChildAclInspector.SplashProfile);
        var missing = tree.AddFile(tree.RootPath, "removed.tmp");
        var surviving = tree.AddFile(tree.RootPath, "surviving.bin");
        if (duringAcl) tree.AclOverride = (path, _) => path == missing ? throw new FileNotFoundException() : true;
        else tree.AttributeOverride = path => path == missing ? throw new FileNotFoundException() : tree.Attributes[path];

        tree.InspectLiveCache();

        Assert.Equal(1, tree.BoundaryValidationCount);
        Assert.Contains(tree.AclReads, read => read.Path == surviving);
    }

    [Fact]
    public void LiveCacheMayLoseAQueuedDirectoryWithoutEnumeratingIt()
    {
        var tree = new SyntheticTree(ManagedChildAclInspector.SplashProfile);
        var missing = tree.AddDirectory(tree.RootPath, "removed");
        tree.ValidateOverride = path => { if (path == missing) throw new DirectoryNotFoundException(); };

        tree.InspectLiveCache();

        Assert.Equal(1, tree.BoundaryValidationCount);
        Assert.DoesNotContain(missing, tree.EnumeratedDirectories);
    }

    [Fact]
    public void LiveCacheMayLoseADirectoryDuringLazyMoveNextAndContinuesOtherQueuedDirectories()
    {
        var tree = new SyntheticTree(ManagedChildAclInspector.SplashProfile);
        var survivingDirectory = tree.AddDirectory(tree.RootPath, "surviving");
        var surviving = tree.AddFile(survivingDirectory, "still-checked.bin");
        var missing = tree.AddDirectory(tree.RootPath, "removed-during-enumeration");
        var first = tree.AddFile(missing, "first.bin");
        tree.EnumerationOverride = path => path == missing ? YieldThenFail(first, new DirectoryNotFoundException()) : tree.Children(path);

        tree.InspectLiveCache();

        Assert.Equal(1, tree.BoundaryValidationCount);
        Assert.Contains(tree.AclReads, read => read.Path == first);
        Assert.Contains(tree.AclReads, read => read.Path == surviving);
    }

    [Fact]
    public void StableCacheScanDoesNotIgnoreEvenAnOrdinaryMissingDescendant()
    {
        var tree = new SyntheticTree(ManagedChildAclInspector.SplashProfile);
        tree.AddFile(tree.RootPath, "removed.tmp");
        tree.AttributeOverride = _ => throw new FileNotFoundException();

        Assert.Throws<FileNotFoundException>(tree.Inspect);
        Assert.Equal(0, tree.BoundaryValidationCount);
    }

    [Theory]
    [InlineData(@"D:\QQ-AI-Assistant")]
    [InlineData(@"D:\QQ-AI-Assistant\Temp")]
    [InlineData(ManagedChildAclInspector.SplashProfile)]
    [InlineData(@"D:\QQ-AI-Assistant\Data")]
    [InlineData(@"D:\QQ-AI-Assistant\Temp\WebView2SplashOther")]
    public void LiveToleranceNeverAllowsMissingBoundaryAncestorsOrOtherData(string root)
    {
        var tree = new SyntheticTree(root);
        tree.EnumerationOverride = _ => throw new DirectoryNotFoundException();

        Assert.Throws<DirectoryNotFoundException>(tree.InspectLiveCache);
        Assert.Equal(0, tree.BoundaryValidationCount);
    }

    [Fact]
    public void MissingDescendantCannotHideTheBoundaryDisappearingAtTheSameTime()
    {
        var tree = new SyntheticTree(ManagedChildAclInspector.SplashProfile);
        tree.AddFile(tree.RootPath, "removed.tmp");
        tree.AttributeOverride = _ => throw new FileNotFoundException();
        tree.BoundaryValidationOverride = () =>
        {
            if (tree.BoundaryValidationCount == 1) throw new DirectoryNotFoundException("The fixed profile disappeared.");
        };

        Assert.Throws<DirectoryNotFoundException>(tree.InspectLiveCache);
        Assert.Equal(1, tree.BoundaryValidationCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiveCacheDoesNotIgnoreAclDenialsOrGeneralIoFailures(bool accessDenied)
    {
        var tree = new SyntheticTree(ManagedChildAclInspector.SplashProfile);
        tree.AddFile(tree.RootPath, "still-exists.bin");
        tree.AclOverride = (_, _) => throw (accessDenied ? (Exception)new UnauthorizedAccessException() :
            new IOException("Generic IO with a missing-file HRESULT must not be accepted.", unchecked((int)0x80070002)));

        if (accessDenied) Assert.Throws<UnauthorizedAccessException>(tree.InspectLiveCache);
        else Assert.Throws<IOException>(tree.InspectLiveCache);
        Assert.Equal(0, tree.BoundaryValidationCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QueuedDirectoryGetsFreshAttributesAndOwnerAclEvenInLiveCache(bool changeAttributes)
    {
        var tree = new SyntheticTree(ManagedChildAclInspector.SplashProfile);
        var changed = tree.AddDirectory(tree.RootPath, "changed-after-queue");
        var reads = 0;
        if (changeAttributes) tree.AttributeOverride = path => path == changed && ++reads == 2 ?
            FileAttributes.Directory | FileAttributes.ReparsePoint : tree.Attributes[path];
        else tree.AclOverride = (path, _) => path != changed || ++reads == 1;

        Assert.Throws<StoragePreflightException>(tree.InspectLiveCache);
        Assert.DoesNotContain(changed, tree.EnumeratedDirectories);
        Assert.Equal(0, tree.BoundaryValidationCount);
        Assert.Equal(2, reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StrictAncestorReparseOrMissingFailureIsNeverReclassifiedAsAQueuedCacheDisappearance(bool reparse)
    {
        var tree = new SyntheticTree(ManagedChildAclInspector.SplashProfile);
        var queued = tree.AddDirectory(tree.RootPath, "queued-descendant");
        tree.ValidateOverride = path =>
        {
            if (path == queued) throw new StoragePreflightException(reparse ?
                "The fixed Temp ancestor became a reparse point." : "Required fixed profile ancestor disappeared.");
        };

        Assert.Throws<StoragePreflightException>(tree.InspectLiveCache);

        Assert.DoesNotContain(queued, tree.EnumeratedDirectories);
        Assert.Equal(0, tree.BoundaryValidationCount);
    }

    private static IEnumerable<string> YieldThenFail(string first)
    {
        yield return first;
        throw new IOException("Enumeration failed.");
    }

    private static IEnumerable<string> YieldThenFail(string first, Exception exception)
    {
        yield return first;
        throw exception;
    }

    private sealed class SyntheticTree
    {
        private readonly Dictionary<string, List<string>> _children = new(StringComparer.Ordinal);
        public SyntheticTree(string root = Root) { RootPath = root; _children.Add(root, []); }
        public string RootPath { get; }

        public Dictionary<string, FileAttributes> Attributes { get; } = new(StringComparer.Ordinal);
        public List<string> ValidatedDirectories { get; } = [];
        public List<string> EnumeratedDirectories { get; } = [];
        public List<string> AttributeReads { get; } = [];
        public List<(string Path, bool IsDirectory)> AclReads { get; } = [];
        public Action<string>? ValidateOverride { get; set; }
        public Func<string, IEnumerable<string>>? EnumerationOverride { get; set; }
        public Func<string, FileAttributes>? AttributeOverride { get; set; }
        public Func<string, bool, bool>? AclOverride { get; set; }
        public Action? BoundaryValidationOverride { get; set; }
        public int BoundaryValidationCount { get; private set; }
        public IEnumerable<string> Children(string path) => _children[path];

        public string AddDirectory(string parent, string name)
        {
            var path = AddFile(parent, name, FileAttributes.Directory);
            _children.Add(path, []);
            return path;
        }

        public string AddFile(string parent, string name, FileAttributes attributes = FileAttributes.Normal)
        {
            var path = Path.Combine(parent, name);
            _children[parent].Add(path);
            Attributes.Add(path, attributes);
            return path;
        }

        public void Inspect() => Inspect(CancellationToken.None);
        public void InspectLiveCache() => Inspect(CancellationToken.None, allowTransient: true);

        public void Inspect(CancellationToken cancellationToken, bool allowTransient = false) => WindowsStorageProbe.InspectManagedTree(RootPath,
            directory => { ValidatedDirectories.Add(directory); ValidateOverride?.Invoke(directory); },
            directory =>
            {
                EnumeratedDirectories.Add(directory);
                return EnumerationOverride?.Invoke(directory) ?? _children[directory];
            },
            path => { AttributeReads.Add(path); return AttributeOverride?.Invoke(path) ?? Attributes[path]; },
            (path, isDirectory) =>
            {
                AclReads.Add((path, isDirectory));
                return AclOverride?.Invoke(path, isDirectory) ?? true;
            }, cancellationToken, allowTransient,
            () => { BoundaryValidationCount++; BoundaryValidationOverride?.Invoke(); });
    }
}
