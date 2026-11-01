using QqAiAssistant.App.Services;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

public sealed class ArchiveRangeReadinessPlannerTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");

    [Fact]
    public void NoReceiptRequiresTheWholeWindowEvenWhenLocalMessagesMightExist()
    {
        var gaps = ArchiveRangeReadinessPlanner.MissingIntervals(new(["10001"], Start, Start.AddDays(1)), []);
        Assert.Equal(new ArchiveRequestedInterval("10001", Start, Start.AddDays(1)), Assert.Single(gaps));
    }

    [Fact]
    public void AdjacentOverlappingAndOutOfRangeReceiptsMergeWithoutInventingAGap()
    {
        var scope = new QueryScope(["10001"], Start, Start.AddHours(8));
        ArchiveRequestedInterval[] receipts = [new("10001", Start.AddHours(-1), Start.AddHours(2)),
            new("10001", Start.AddHours(1), Start.AddHours(4)), new("10001", Start.AddHours(4), Start.AddHours(9)),
            new("10001", Start.AddHours(10), Start.AddHours(11))];
        Assert.Empty(ArchiveRangeReadinessPlanner.MissingIntervals(scope, receipts));
    }

    [Fact]
    public void NewEndpointOnlyRequiresTheUnsynchronizedTail()
    {
        var gaps = ArchiveRangeReadinessPlanner.MissingIntervals(new(["10001"], Start, Start.AddHours(8)),
            [new("10001", Start, Start.AddHours(7))]);
        Assert.Equal(new ArchiveRequestedInterval("10001", Start.AddHours(7), Start.AddHours(8)), Assert.Single(gaps));
    }

    [Fact]
    public void MiddleGapAndLeftGapAreRetainedAndOtherConversationsDoNotFillThem()
    {
        var gaps = ArchiveRangeReadinessPlanner.MissingIntervals(new(["10001"], Start, Start.AddHours(8)),
            [new("10001", Start.AddHours(1), Start.AddHours(3)), new("10001", Start.AddHours(4), Start.AddHours(8)),
             new("10002", Start, Start.AddHours(8))]);
        Assert.Equal(new[] { new ArchiveRequestedInterval("10001", Start, Start.AddHours(1)),
            new ArchiveRequestedInterval("10001", Start.AddHours(3), Start.AddHours(4)) }, gaps);
    }

    [Fact]
    public void EmptyConversationCanBeCurrentByReceiptWithoutAnyMessageTimestamp()
    {
        Assert.Empty(ArchiveRangeReadinessPlanner.MissingIntervals(new(["10001"], Start, Start.AddHours(1)),
            [new("10001", Start, Start.AddHours(1))]));
    }
}
