using QqAiAssistant.App.Services;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AnchorRecheckTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 12, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void StoredNoAnchorWindowsMergeIntoOneRecheckPerConversationAndIgnoreOtherOutcomes()
    {
        ArchiveTimelineReceipt Receipt(string key, double fromHours, double toHours, ArchiveTimelineReceiptState state = ArchiveTimelineReceiptState.Paused,
            ArchiveTimelineReason reason = ArchiveTimelineReason.SourceNoHistoryAnchor) =>
            new(key, Start.AddHours(fromHours), Start.AddHours(toHours), state, reason, Start.AddDays(7));

        var merged = LiveDesktopSession.MergeNoAnchorWindows(
        [
            Receipt("1001", 10, 20), Receipt("1001", 0, 5), Receipt("1001", 30, 40),
            Receipt("2002", 0, 8, reason: ArchiveTimelineReason.Incomplete),          // a deferral resumes on its own path
            Receipt("3003", 0, 8, state: ArchiveTimelineReceiptState.Failed),          // a real failure is not waiting for a message
            Receipt("4004", 5, 6)
        ]);

        Assert.Equal(["1001", "4004"], merged.Keys.Order());
        Assert.Equal((Start, Start.AddHours(40)), merged["1001"]);
        Assert.Equal((Start.AddHours(5), Start.AddHours(6)), merged["4004"]);
    }
}
