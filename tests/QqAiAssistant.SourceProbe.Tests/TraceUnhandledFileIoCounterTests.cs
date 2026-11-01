using System.Reflection;
using QqAiAssistant.SourceProbe;
using Xunit;

namespace QqAiAssistant.SourceProbe.Tests;

public sealed class TraceUnhandledFileIoCounterTests
{
    private static readonly Guid Provider = Guid.Parse("00000001-0000-0000-0000-000000000000");
    private static readonly Guid Task = Guid.Parse("00000002-0000-0000-0000-000000000000");

    [Fact]
    public void RepeatedKindAggregatesAllAndTreeCountsWithoutGrowing()
    {
        var counter = new TraceUnhandledFileIoCounter();
        var kind = new TraceUnhandledFileIoKind(Provider, Task, 7, 9);
        counter.Observe(kind, false);
        counter.Observe(kind, true);
        counter.Observe(kind, true);

        var count = Assert.Single(counter.Snapshot());
        Assert.Equal(kind, count.Kind);
        Assert.Equal(3, count.AllEvents);
        Assert.Equal(2, count.TreeEvents);
        Assert.Equal(3, counter.AllEvents);
        Assert.Equal(2, counter.TreeEvents);
        Assert.Equal(1, counter.RetainedKinds);
        Assert.Equal(0, counter.OverflowAllEvents);
        Assert.Equal(0, counter.OverflowTreeEvents);
    }

    [Fact]
    public void ProviderTaskIdAndOpcodeEachDistinguishKinds()
    {
        var counter = new TraceUnhandledFileIoCounter();
        TraceUnhandledFileIoKind[] kinds =
        [
            new(Provider, Task, 7, 9),
            new(Task, Task, 7, 9),
            new(Provider, Provider, 7, 9),
            new(Provider, Task, 8, 9),
            new(Provider, Task, 7, 10),
        ];
        foreach (var kind in kinds) counter.Observe(kind, true);

        Assert.Equal(kinds.Length, counter.RetainedKinds);
        Assert.Equal(kinds.Length, counter.AllEvents);
        Assert.Equal(kinds.Length, counter.TreeEvents);
        Assert.All(counter.Snapshot(), count =>
        {
            Assert.Contains(count.Kind, kinds);
            Assert.Equal(1, count.AllEvents);
            Assert.Equal(1, count.TreeEvents);
        });
    }

    [Fact]
    public void FullCounterRetainsExistingKindsAndExplicitlyCountsOverflowEvents()
    {
        var counter = new TraceUnhandledFileIoCounter(2);
        var first = new TraceUnhandledFileIoKind(Provider, Task, 1, 1);
        var second = new TraceUnhandledFileIoKind(Provider, Task, 2, 1);
        var overflow = new TraceUnhandledFileIoKind(Provider, Task, 3, 1);
        counter.Observe(first, false);
        counter.Observe(second, true);
        counter.Observe(overflow, false);
        counter.Observe(overflow, true);
        counter.Observe(first, true);

        Assert.Equal(2, counter.RetainedKinds);
        Assert.Equal(5, counter.AllEvents);
        Assert.Equal(3, counter.TreeEvents);
        Assert.Equal(2, counter.OverflowAllEvents);
        Assert.Equal(1, counter.OverflowTreeEvents);
        var counts = counter.Snapshot();
        Assert.DoesNotContain(counts, count => count.Kind == overflow);
        Assert.Equal(2, Assert.Single(counts, count => count.Kind == first).AllEvents);
        Assert.Equal(1, Assert.Single(counts, count => count.Kind == first).TreeEvents);
        Assert.Equal(counter.AllEvents, counts.Sum(count => count.AllEvents) + counter.OverflowAllEvents);
        Assert.Equal(counter.TreeEvents, counts.Sum(count => count.TreeEvents) + counter.OverflowTreeEvents);
    }

    [Fact]
    public void ManyKindsRemainBoundedAndTreeCountsNeverExceedAllCounts()
    {
        var counter = new TraceUnhandledFileIoCounter();
        long expectedTree = 0;
        for (var index = 0; index < 10000; index++)
        {
            var inTree = index % 3 == 0;
            if (inTree) expectedTree++;
            counter.Observe(new TraceUnhandledFileIoKind(Provider, Task, (ushort)(index % 100), 0), inTree);
        }

        Assert.Equal(TraceUnhandledFileIoCounter.MaximumKinds, counter.RetainedKinds);
        Assert.Equal(10000, counter.AllEvents);
        Assert.Equal(expectedTree, counter.TreeEvents);
        Assert.Equal(3600, counter.OverflowAllEvents);
        Assert.InRange(counter.TreeEvents, 0, counter.AllEvents);
        Assert.InRange(counter.OverflowTreeEvents, 0, counter.OverflowAllEvents);
        var counts = counter.Snapshot();
        Assert.All(counts, count => Assert.InRange(count.TreeEvents, 0, count.AllEvents));
        Assert.Equal(counter.AllEvents, counts.Sum(count => count.AllEvents) + counter.OverflowAllEvents);
        Assert.Equal(counter.TreeEvents, counts.Sum(count => count.TreeEvents) + counter.OverflowTreeEvents);
    }

    [Fact]
    public void SnapshotIsAnImmutableCopyOfCounts()
    {
        var counter = new TraceUnhandledFileIoCounter();
        var kind = new TraceUnhandledFileIoKind(Provider, Task, 1, 1);
        counter.Observe(kind, false);
        var oldSnapshot = counter.Snapshot();
        counter.Observe(kind, true);

        Assert.Equal(1, Assert.Single(oldSnapshot).AllEvents);
        Assert.Equal(0, Assert.Single(oldSnapshot).TreeEvents);
        Assert.Equal(2, Assert.Single(counter.Snapshot()).AllEvents);
        Assert.Equal(1, Assert.Single(counter.Snapshot()).TreeEvents);
    }

    [Fact]
    public void ObservationInterfaceAcceptsOnlyFixedMetadataAndTreeMembership()
    {
        var observe = Assert.Single(typeof(TraceUnhandledFileIoCounter)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly),
            method => method.Name == nameof(TraceUnhandledFileIoCounter.Observe));
        Assert.Equal(typeof(void), observe.ReturnType);
        Assert.Equal(new[] { typeof(TraceUnhandledFileIoKind), typeof(bool) },
            observe.GetParameters().Select(parameter => parameter.ParameterType));

        var metadataProperties = typeof(TraceUnhandledFileIoKind)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(4, metadataProperties.Length);
        Assert.All(metadataProperties, property =>
            Assert.Contains(property.PropertyType, new[] { typeof(Guid), typeof(ushort), typeof(byte) }));
        Assert.DoesNotContain(typeof(TraceUnhandledFileIoCounter)
            .GetConstructors().SelectMany(constructor => constructor.GetParameters()),
            parameter => parameter.ParameterType != typeof(int));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(65)]
    public void CapacityCannotExceedHardLimitOrBeEmpty(int capacity)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TraceUnhandledFileIoCounter(capacity));
    }
}
