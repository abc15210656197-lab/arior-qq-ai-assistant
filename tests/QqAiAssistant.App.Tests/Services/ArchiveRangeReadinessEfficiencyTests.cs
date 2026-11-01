using System.Collections;
using System.Reflection;
using QqAiAssistant.App.Services;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

public sealed class ArchiveRangeReadinessEfficiencyTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-21T00:00:00Z");

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(17)]
    [InlineData(100)]
    public void ShuffledOverlappingReceiptsMatchTheOldAlgorithmWithOneLinearFilter(int seed)
    {
        var random = new Random(seed);
        var keys = Enumerable.Range(0, 80).Select(index => "g" + index).ToArray();
        var scope = new QueryScope(keys, Start, Start.AddDays(1));
        var receipts = Enumerable.Range(0, 12_000).Select(_ =>
        {
            var begin = Start.AddMinutes(random.Next(-600, 2000));
            return new ArchiveRequestedInterval("g" + random.Next(100), begin, begin.AddMinutes(random.Next(-60, 200)));
        }).OrderBy(_ => random.Next()).ToArray();
        long checks = 0, visits = 0;
        var actual = Optimized(scope, receipts, (a, b) => { checks = a; visits = b; });
        var expected = Old(scope, receipts, out var oldChecks);
        Assert.Equal(expected, actual);
        Assert.Equal((long)receipts.Length, checks);
        Assert.True(visits <= receipts.Length);
        Assert.True(oldChecks > checks * 20);
    }

    [Fact]
    public void CaseSensitiveKeysTiesDuplicatesInvalidIntervalsAndBoundariesAreUnchanged()
    {
        var scope = new QueryScope(["G", "g", "empty"], Start, Start.AddHours(10));
        var receipts = new[]
        {
            new ArchiveRequestedInterval("g", Start.AddHours(2), Start.AddHours(4)),
            new ArchiveRequestedInterval("G", Start.AddHours(-1), Start.AddHours(2)),
            new ArchiveRequestedInterval("g", Start.AddHours(2), Start.AddHours(3)),
            new ArchiveRequestedInterval("g", Start.AddHours(4), Start.AddHours(8)),
            new ArchiveRequestedInterval("g", Start.AddHours(2), Start.AddHours(4)),
            new ArchiveRequestedInterval("g", Start.AddHours(6), Start.AddHours(5)),
            new ArchiveRequestedInterval("G", Start.AddHours(10), Start.AddHours(12)),
            new ArchiveRequestedInterval("outside", Start, Start.AddDays(10))
        };
        Assert.Equal(Old(scope, receipts, out _), ArchiveRangeReadinessPlanner.MissingIntervals(scope, receipts));
    }

    [Fact]
    public void ReceiptInputIsStillEnumeratedExactlyOnce()
    {
        var receipts = new SingleUse([new("g", Start.AddHours(2), Start.AddHours(3))]);
        var scope = new QueryScope(["g", "other"], Start, Start.AddDays(1));
        var actual = ArchiveRangeReadinessPlanner.MissingIntervals(scope, receipts);
        Assert.Equal(1, receipts.Enumerations);
        Assert.Equal(3, actual.Count);
    }

    private static IReadOnlyList<ArchiveRequestedInterval> Optimized(QueryScope scope,
        IEnumerable<ArchiveRequestedInterval> receipts, Action<long, long> observer) =>
        (IReadOnlyList<ArchiveRequestedInterval>)typeof(ArchiveRangeReadinessPlanner)
            .GetMethod("MissingIntervalsCore", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [scope, receipts, observer])!;

    private static IReadOnlyList<ArchiveRequestedInterval> Old(QueryScope scope,
        IEnumerable<ArchiveRequestedInterval> input, out long checks)
    {
        var receipts = input.Where(item => item.EndUtc > item.StartUtc).ToArray();
        long count = 0;
        var missing = new List<ArchiveRequestedInterval>();
        foreach (var key in scope.GroupIds.Order(StringComparer.Ordinal))
        {
            var next = scope.StartUtcInclusive;
            foreach (var receipt in receipts.Where(item =>
                     { count++; return item.ScopeKey == key && item.EndUtc > scope.StartUtcInclusive && item.StartUtc < scope.EndUtcExclusive; })
                     .OrderBy(item => item.StartUtc))
            {
                var start = receipt.StartUtc < scope.StartUtcInclusive ? scope.StartUtcInclusive : receipt.StartUtc;
                var end = receipt.EndUtc > scope.EndUtcExclusive ? scope.EndUtcExclusive : receipt.EndUtc;
                if (start > next) missing.Add(new(key, next, start));
                if (end > next) next = end;
            }
            if (next < scope.EndUtcExclusive) missing.Add(new(key, next, scope.EndUtcExclusive));
        }
        checks = count;
        return missing;
    }
    private sealed class SingleUse(IReadOnlyList<ArchiveRequestedInterval> values) : IEnumerable<ArchiveRequestedInterval>
    {
        internal int Enumerations { get; private set; }
        public IEnumerator<ArchiveRequestedInterval> GetEnumerator()
        { if (++Enumerations != 1) throw new InvalidOperationException("Synthetic input must not be rescanned."); return values.GetEnumerator(); }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
