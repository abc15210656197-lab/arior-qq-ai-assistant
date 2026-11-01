using QqAiAssistant.SourceProbe;
using Xunit;

namespace QqAiAssistant.SourceProbe.Tests;

public sealed class TargetTraceFileNamesTests
{
    [Fact]
    public void UnrelatedGlobalNamesDoNotOccupyTargetPathCache()
    {
        var references = new TargetTraceFileReferences(2);
        references.Add(10);
        var names = new TargetTraceFileNames(references, 2);
        names.RememberFileKey(10, @"D:\target.bin");
        for (ulong key = 100; key < 10000; key++) names.RememberFileKey(key, @"D:\unrelated.bin");
        Assert.Equal(1, names.Count);
        Assert.Equal(0, names.Evictions);
        Assert.Equal(@"D:\target.bin", names.Resolve(10, 0));
    }

    [Fact]
    public void EqualNumericFileKeyAndObjectStaySeparateThroughCleanup()
    {
        var references = new TargetTraceFileReferences(2);
        references.Add(10);
        references.Add(20);
        var names = new TargetTraceFileNames(references, 4);
        names.RememberFileKey(10, @"D:\key.bin");
        names.ObserveCreate(10, @"D:\object.bin", true);
        Assert.Equal(2, names.Count);
        Assert.Equal(@"D:\key.bin", names.Resolve(10, 10));
        Assert.Equal(@"D:\object.bin", names.Resolve(20, 10));
        names.RemoveFileObject(10);
        Assert.Equal(@"D:\key.bin", names.Resolve(10, 10));
        Assert.Null(names.Resolve(20, 10));
        names.ObserveCreate(10, @"D:\new-object.bin", true);
        names.RemoveFileKey(10);
        Assert.Equal(@"D:\new-object.bin", names.Resolve(20, 10));
    }

    [Fact]
    public void ReferenceCapDoesNotEvictKeysOrCountDuplicatesAndZero()
    {
        var references = new TargetTraceFileReferences(2);
        Assert.False(references.Add(0));
        Assert.True(references.Add(1));
        Assert.True(references.Add(2));
        Assert.True(references.Add(1));
        Assert.False(references.Add(3));
        Assert.False(references.Add(3));
        Assert.Equal(2, references.Count);
        Assert.Equal(2, references.LimitEvents);
        Assert.True(references.Contains(1));
        Assert.False(references.Contains(3));
    }

    [Fact]
    public void ExcludedNonzeroReferenceCannotBorrowObjectFallbackButZeroCan()
    {
        var references = new TargetTraceFileReferences(1);
        references.Add(1);
        references.Add(2);
        var names = new TargetTraceFileNames(references, 2);
        names.RememberFileKey(2, @"D:\excluded.bin");
        names.ObserveCreate(10, @"D:\observed-create.bin", true);
        Assert.Null(names.Resolve(2, 10));
        Assert.Equal(@"D:\observed-create.bin", names.Resolve(0, 10));
        Assert.Equal(@"D:\observed-create.bin", names.Resolve(1, 10));
    }

    [Fact]
    public void FileDeleteAndObjectReuseNeverReuseRemovedNames()
    {
        var references = new TargetTraceFileReferences(1);
        references.Add(1);
        var names = new TargetTraceFileNames(references, 2);
        names.RememberFileKey(1, @"D:\old-key.bin");
        names.RemoveFileKey(1);
        Assert.Null(names.Resolve(1, 0));
        names.ObserveCreate(10, @"D:\old-object.bin", true);
        names.RemoveFileObject(10);
        Assert.Null(names.Resolve(1, 10));
        names.ObserveCreate(10, @"D:\target.bin", true);
        names.ObserveCreate(10, @"D:\unrelated-reuse.bin", false);
        Assert.Null(names.Resolve(1, 10));
        Assert.Equal(0, names.Count);
    }

    [Fact]
    public void UnusableReplacementNamesInvalidatePriorTargetNames()
    {
        var references = new TargetTraceFileReferences(1);
        references.Add(1);
        var names = new TargetTraceFileNames(references, 2);
        names.RememberFileKey(1, @"D:\old.bin");
        names.RememberFileKey(1, new string('x', 2049));
        Assert.Null(names.Resolve(1, 0));
        names.ObserveCreate(10, @"D:\old-object.bin", true);
        names.ObserveCreate(10, null, true);
        Assert.Null(names.Resolve(1, 10));
    }

    [Fact]
    public void TargetNamesRemainBoundedEvenWithTargetCreateObjects()
    {
        var references = new TargetTraceFileReferences(1);
        references.Add(1);
        var names = new TargetTraceFileNames(references, 2);
        names.RememberFileKey(1, @"D:\key.bin");
        names.ObserveCreate(10, @"D:\first.bin", true);
        names.ObserveCreate(11, @"D:\second.bin", true);
        Assert.Equal(2, names.Count);
        Assert.Equal(1, names.Evictions);
        Assert.Null(names.Resolve(1, 0));
    }

    [Fact]
    public void ThreadStopReuseAndInvalidReplacementDoNotBorrowOldOwner()
    {
        var owners = new TraceThreadOwners(2);
        owners.Start(10, 100);
        Assert.Equal(100, owners.Owner(-1, 10));
        Assert.Equal(200, owners.Owner(200, 10));
        owners.Stop(10);
        Assert.Equal(-1, owners.Owner(-1, 10));
        owners.Start(10, 300);
        Assert.Equal(300, owners.Owner(0, 10));
        owners.Start(10, -1);
        Assert.Equal(-1, owners.Owner(0, 10));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(9751)]
    public void NumericReferenceAndPathCapacityCannotExceedApprovedLimit(int capacity)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TargetTraceFileReferences(capacity));
        var references = new TargetTraceFileReferences(1);
        Assert.Throws<ArgumentOutOfRangeException>(() => new TargetTraceFileNames(references, capacity));
    }
}
