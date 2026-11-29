using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicSupplementBatchTests
{
    private static readonly DateTimeOffset Received = new(2026, 11, 29, 2, 0, 0, TimeSpan.Zero);
    private static readonly AcademicSource Original = Source("original", -10);
    private static readonly AcademicCandidate Value = new("数值分析练习", AcademicItemKind.Task, "这一节的练习请完成");

    [Fact]
    public void SameRunSameItemShowsOnePendingCardWithBothOriginalsAndNoIntermediateSnapshot()
    {
        var item = ReadItem(Supplement("one", "补充第一题的提示", 1), Supplement("two", "补充第二题的提示", 2));

        var row = Assert.IsType<AcademicDrawer.SupplementBatchRow>(Assert.Single(AcademicDrawer.MergePendingTimelineRows(
            [], [], supplementBatches: AcademicDrawer.PendingSupplementBatches([item]))));
        Assert.Equal("数值分析练习 · 本次补充", row.Title);
        Assert.Equal(new[] { "补充第一题的提示", "补充第二题的提示" }, row.Lines.Select(line => line.Text));
        Assert.Equal(new[] { "one", "two" }, row.Lines.Select(line => Assert.Single(line.Original.Excerpts).Source!.MessageId));
        Assert.Equal(AcademicItemDisposition.Read, item.GetDisposition());
        var history = new AcademicDrawer.AcademicDrawerRow(item, null);
        var supplements = history.UpdateTimeline.Where(entry => entry.Version.IsSupplement).ToArray();
        Assert.Equal(2, supplements.Length);
        Assert.All(supplements, entry =>
        {
            Assert.False(entry.ShowsSnapshot);
            Assert.False(entry.ShowsCurrentCardNote);
        });
    }

    [Fact]
    public void DifferentRunsOrScheduleChangesDoNotBecomeOnePlainSupplement()
    {
        var first = Supplement("one", "第一条说明", 1);
        var later = Supplement("two", "下一轮说明", 2) with { ChangedAtUtc = Received.AddHours(2) };
        Assert.Empty(AcademicDrawer.PendingSupplementBatches([ReadItem(first, later)]));

        var correction = Supplement("two", "改截止时间", 2) with { ResultValue = Value with { Date = new(2026, 12, 1) } };
        Assert.Empty(AcademicDrawer.PendingSupplementBatches([ReadItem(first, correction)]));
        var anotherItem = ReadItem(later with { ChangedAtUtc = first.ChangedAtUtc }) with { Id = "separate-item" };
        Assert.Empty(AcademicDrawer.PendingSupplementBatches([ReadItem(first), anotherItem]));
    }

    [Fact]
    public void LookingAtHistoryDoesNotHandleNewBatchesAndExplicitReadPersistsOnlyThatBatch()
    {
        const string account = "10001";
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"arior-supplements-{Guid.NewGuid():N}.db");
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(path, RandomNumberGenerator.GetBytes(32));
            archive.BindAccount(account);
            var earlier = Received.AddMinutes(15);
            var later = Received.AddMinutes(30);
            var item = ReadItem(Supplement("one", "第一轮第一条", 1), Supplement("two", "第一轮第二条", 2),
                Supplement("three", "第二轮第一条", 3) with { ChangedAtUtc = later },
                Supplement("four", "第二轮第二条", 4) with { ChangedAtUtc = later });
            var allowed = new HashSet<string>([Original.GroupId], StringComparer.Ordinal);
            var store = AcademicWorkflowStore.OpenReplay(archive, account, [item], [], allowed, null);

            AcademicItem ReadFrom(AcademicWorkflowStore current) => Assert.Single(current.Snapshot(false, allowed).Items);
            store.MarkUpdatesSeen(item.Id, later);
            Assert.Equal(2, AcademicDrawer.PendingSupplementBatches([ReadFrom(store)]).Length);
            Assert.Throws<InvalidOperationException>(() => store.AcknowledgeSupplementBatch(item.Id, later, new HashSet<string>()));
            store.AcknowledgeSupplementBatch(item.Id, later, allowed);

            var readback = ReadFrom(new AcademicWorkflowStore(archive, account));
            Assert.Equal(later, readback.UpdatesSeenAtUtc);
            Assert.Equal(AcademicItemDisposition.Read, readback.GetDisposition());
            Assert.Equal(AcademicItemDisposition.Held, readback.ReadReturnDisposition);
            Assert.Equal(earlier, Assert.Single(AcademicDrawer.PendingSupplementBatches([readback])).AppliedAtUtc);
            Assert.Equal(2, readback.PreviousValues!.Count(revision => revision.SupplementReviewed));
        }
        finally
        {
            foreach (var suffix in new[] { "", "-shm", "-wal" })
                if (File.Exists(path + suffix)) File.Delete(path + suffix);
        }
    }

    private static AcademicItem ReadItem(params AcademicRevision[] revisions) => new("exercise-item", Value,
        AcademicItemStatus.Active, [Original, .. revisions.Select(revision => revision.FollowUp!.Current.Source)],
        PreviousValues: revisions.Reverse().ToArray())
        { Disposition = AcademicItemDisposition.Read, ReadReturnDisposition = AcademicItemDisposition.Held };

    private static AcademicRevision Supplement(string id, string description, int minute) =>
        new(Value, Original, Received.AddMinutes(15))
        {
            ResultValue = Value,
            FollowUp = new(null, new(Source(id, minute), description), description, null),
            ChangeDescription = description
        };

    private static AcademicSource Source(string id, int minute) =>
        new(id, "30001", "合成课程群", Received.AddMinutes(minute));
}
