using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicDrawerVersionRowsTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 20, 1, 0, 0, TimeSpan.Zero);

    [Fact]
    public void VersionsKeepPublicationOrderAndOnlyTheSavedCurrentCardIsAnOrdinaryRow()
    {
        var original = Source("original", 0);
        var publishedLater = Source("earlier-change", 4);
        var appliedLast = Source("later-change", 2);
        var row = VersionedRow(original, publishedLater, appliedLast);
        var unrelated = new AcademicDrawer.AcademicDrawerRow(new AcademicItem("other", Value("其他事项"),
            AcademicItemStatus.Active, [Source("other", 3)]), null);

        var timeline = AcademicDrawer.InsertCardVersionRows([row, unrelated]);

        Assert.Collection(timeline,
            entry =>
            {
                var version = Assert.IsType<AcademicDrawer.AcademicCardVersionRow>(entry);
                Assert.Equal(publishedLater.SentAtUtc, version.Version.PublishedAt);
                Assert.Equal("第一次更新", version.Summary);
            },
            entry => Assert.Same(unrelated, entry),
            entry =>
            {
                Assert.Same(row, entry);
                Assert.Equal(appliedLast, row.LatestVersion?.Source);
            },
            entry =>
            {
                var version = Assert.IsType<AcademicDrawer.AcademicCardVersionRow>(entry);
                Assert.True(version.IsOriginal);
                Assert.Equal(original, version.Version.Source);
            });
        Assert.Same(row, Assert.Single(timeline.OfType<AcademicDrawer.AcademicDrawerRow>(),
            entry => entry.PersistedItemId == row.PersistedItemId));
    }

    [Fact]
    public void EqualPublicationTimesRetainOrderWithoutReusingAHistoryRowKey()
    {
        var row = VersionedRow(Source("original", 0), Source("change-a", 2), Source("change-b", 2));

        var first = AcademicDrawer.InsertCardVersionRows([row]);
        var refreshed = AcademicDrawer.InsertCardVersionRows([row]);

        Assert.Same(row, first[0]);
        var history = first.Skip(1).Cast<AcademicDrawer.AcademicCardVersionRow>().ToArray();
        Assert.Equal(2, history.Select(entry => entry.Key).Distinct().Count());
        Assert.Equal(history.Select(entry => entry.Key),
            refreshed.Skip(1).Cast<AcademicDrawer.AcademicCardVersionRow>().Select(entry => entry.Key));
    }

    private static AcademicDrawer.AcademicDrawerRow VersionedRow(AcademicSource original, AcademicSource first, AcademicSource last)
    {
        var originalValue = Value("活动首次通知");
        var firstValue = Value("活动第一次整理");
        var latestValue = Value("活动最后一次整理");
        var item = new AcademicItem("activity", latestValue, AcademicItemStatus.Active, [original, last, first],
            PreviousValues:
            [
                new AcademicRevision(firstValue, first, Start.AddDays(11))
                {
                    FollowUp = new(new(first, "上一次公告"), new(last, "当前公告"), "最后一次更新", null)
                },
                new AcademicRevision(originalValue, original, Start.AddDays(10))
                {
                    FollowUp = new(new(original, "原公告"), new(first, "第一次更新的公告"), "第一次更新", null)
                }
            ]);
        return new(item, null);
    }

    private static AcademicSource Source(string messageId, int days) => new(messageId, "group", "通知群", Start.AddDays(days));

    private static AcademicCandidate Value(string title) => new(title, AcademicItemKind.Task, title);
}
