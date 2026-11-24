using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicScheduleRepairMigrationTests
{
    private const string Account = "10001";
    private const string Group = "10002";
    private static readonly DateTimeOffset Sent = new(2026, 11, 8, 4, 0, 0, TimeSpan.Zero);
    private static readonly AcademicSource Source = new("synthetic-night", Group, "合成通知群", Sent);
    private const string Text = "夜间观测时间：11月13日23:30-00:30。";

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void PreviouslyCheckedStoreRecoversRejectedClockWithoutChangingUserPlacement(bool held, bool? followsSource)
    {
        using var fixture = new Fixture();
        var store = fixture.Store;
        var original = new AcademicCandidate("参观展馆", AcademicItemKind.Event, "开展参观活动",
            Date: new DateOnly(2026, 11, 13), DateRole: AcademicDateRole.Start)
            .RequireReview(AcademicCandidate.UngroundedTimeReviewReason);
        var notice = new AcademicNotice(Source, "定于11月13日下午15:45开展参观活动，地点后续通知。");
        Assert.True(store.Enqueue(Source));
        store.Apply(Assert.Single(store.GetDueJobs(Sent, 10)), [original], Sent);
        var id = Assert.Single(store.Snapshot(false).Items).Id;
        if (held) store.SetItemDisposition(id, AcademicItemDisposition.Held);
        var before = Assert.Single(store.Snapshot(false).Items);
        var unrelated = Source with { MessageId = "other-event", SentAtUtc = Sent.AddHours(1) };
        Assert.True(store.Enqueue(unrelated));
        store.Apply(Assert.Single(store.GetDueJobs(unrelated.SentAtUtc, 10)),
            [new("参加答疑", AcademicItemKind.Event, "答疑时间另行通知。", NeedsReview: true)], unrelated.SentAtUtc);

        var placement = followsSource is { } follows ? new AcademicCalendarPlacement(before.Value.Date!.Value,
            follows ? null : new TimeOnly(9, 30)) { PreserveSourceTiming = follows } : null;
        store = fixture.ReopenAfterVersion(id, placement, 10);
        var selected = Assert.Single(store.GetScheduleRepairItems([Group])!);
        Assert.Equal(before.Id, selected.Id);
        var recovered = AcademicNoticeExtractor.RecoverGroundedSchedule(selected.Value, notice);
        Assert.True(store.ApplyScheduleRepairs([Group], [(selected, recovered)]));
        var reopened = fixture.Reopen();
        var after = reopened.Snapshot(false).Items.Single(item => item.Id == before.Id);
        Assert.Equal(before.Value.Date, after.Value.Date);
        Assert.Equal(new TimeOnly(15, 45), after.Value.Time);
        Assert.Null(after.Value.EndTime);
        Assert.Null(after.Value.Location);
        Assert.NotEqual(AcademicCandidate.UngroundedTimeReviewReason, after.Value.ReviewReason);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.GetDisposition(), after.GetDisposition());
        if (followsSource is { } usesOriginal)
            Assert.Equal(usesOriginal ? new TimeOnly(15, 45) : placement!.Time, after.GetCalendarItem()!.Value.Time);
        else if (held) Assert.Equal(new TimeOnly(15, 45), after.GetCalendarItem()!.Value.Time);
        else Assert.Null(after.GetCalendarItem());
        Assert.Null(reopened.GetScheduleRepairItems([Group]));
    }

    [Theory]
    [InlineData(AcademicItemKind.Event)]
    [InlineData(AcademicItemKind.Task)]
    public void OlderAutomaticClockWithoutEndIsRetainedForReviewInsteadOfExpiringAtItsStart(AcademicItemKind kind)
    {
        using var fixture = new Fixture();
        var store = fixture.Store;
        var old = Add(store, kind);
        Assert.Equal(AcademicItemStatus.Active, old.Status);
        var selected = Assert.Single(store.GetScheduleRepairItems([Group])!);
        Assert.Equal(old.Id, selected.Id);
        Assert.Equal(old.Value, selected.Value);
        Assert.Equal(old.Sources, selected.Sources);

        var repaired = AcademicNoticeExtractor.RecoverGroundedSchedule(selected.Value, new(Source, Text));
        Assert.True(store.ApplyScheduleRepairs([Group], [(selected, repaired)]));
        var current = Assert.Single(store.Snapshot(false).Items);
        Assert.Equal(AcademicItemStatus.Review, current.Status);
        Assert.True(current.Value.NeedsReview);
        Assert.Null(current.Value.Date);
        Assert.Null(current.Value.Time);
        Assert.Null(current.Value.EndTime);
        Assert.Equal(Text, current.Value.Evidence);
        Assert.Null(store.GetScheduleRepairItems([Group]));
    }

    [Fact]
    public void SourceDeadlineRepairsAPreviouslyRestoredLegacyItemWithoutSchedulingOtherHeldItems()
    {
        using var fixture = new Fixture();
        var store = fixture.Store;
        const string deadline = "请于【11.22（周日）24:00前】填写【竞赛报名表】。";
        var original = new AcademicCandidate("提交竞赛报名", AcademicItemKind.Task, deadline,
            NeedsReview: true, DateRole: AcademicDateRole.Deadline);
        Assert.True(store.Enqueue(Source));
        store.Apply(Assert.Single(store.GetDueJobs(Sent, 10)), [original], Sent);
        var legacy = Assert.Single(store.Snapshot(false).Items);
        store.Dismiss(legacy.Id);
        // Reproduce the old restoration, which lost the placement, followed by the user choosing to hold it.
        store.RestoreReadItem(legacy.Id);
        store.SetItemDisposition(legacy.Id, AcademicItemDisposition.Held);

        var ordinarySource = Source with { MessageId = "ordinary-held", SentAtUtc = Sent.AddMinutes(1) };
        Assert.True(store.Enqueue(ordinarySource));
        store.Apply(Assert.Single(store.GetDueJobs(ordinarySource.SentAtUtc, 10)),
            [original with { Title = "填写参观回执", Evidence = "请填写参观回执。" }], ordinarySource.SentAtUtc);
        var ordinary = Assert.Single(store.Snapshot(false).Items, item => item.Id != legacy.Id);
        store.SetItemDisposition(ordinary.Id, AcademicItemDisposition.Held);

        var selected = Assert.Single(store.GetScheduleRepairItems([Group])!);
        Assert.Equal(legacy.Id, selected.Id);
        var recovered = AcademicNoticeExtractor.RecoverGroundedSchedule(selected.Value, new(Source, deadline));
        Assert.True(store.ApplyScheduleRepairs([Group], [(selected, recovered)]));
        var saved = Assert.Single(store.Snapshot(false).Items, item => item.Id == legacy.Id);
        var calendar = Assert.IsType<AcademicItem>(saved.GetCalendarItem());
        Assert.Equal(new DateOnly(2026, 11, 22), calendar.Value.Date);
        Assert.Equal(AcademicClockTime.EndOfDay, calendar.Value.Time);
        Assert.Equal(AcademicDateRole.Deadline, calendar.Value.DateRole);
        Assert.Equal(deadline, calendar.Value.Evidence);
        Assert.Single(store.ReadFeedback());
        Assert.Null(Assert.Single(store.Snapshot(false).Items, item => item.Id == ordinary.Id).GetCalendarItem());
        Assert.Null(store.GetScheduleRepairItems([Group]));
    }

    [Fact]
    public void RestatedStartRepairsThePendingSupplementAndPreservesEarlierUserFiling()
    {
        using var fixture = new Fixture();
        var store = fixture.Store;
        var original = new AcademicCandidate("档案导览", AcademicItemKind.Event, "档案导览定于11月11日16:10开始。",
            Date: new DateOnly(2026, 11, 11), Time: new TimeOnly(16, 10), EndTime: new TimeOnly(17, 0));
        Assert.True(store.Enqueue(Source));
        store.Apply(Assert.Single(store.GetDueJobs(Sent, 1)), [original], Sent);
        var prior = Assert.Single(store.Snapshot(false).Items);
        store.SetItemDisposition(prior.Id, AcademicItemDisposition.Read);
        var supplement = Source with { MessageId = "later-venue", SentAtUtc = Sent.AddDays(2) };
        const string quote = "本周三下午16:10的档案导览在馆2-305进行。";
        var legacy = new AcademicCandidate("档案导览", AcademicItemKind.Event, quote, Location: "馆2-305",
            Change: AcademicChange.Update) { TargetItemId = prior.Id, LocationEvidence = new(supplement, "在馆2-305进行") };
        Assert.True(store.Enqueue(supplement));
        var job = Assert.Single(store.GetDueJobs(supplement.SentAtUtc, 1));
        store.ApplyBatch([(job, [legacy.RequireReview(AcademicNoticeExtractor.UngroundedUpdateReviewReason)])],
            supplement.SentAtUtc, new Dictionary<string, IReadOnlyList<AcademicItem>> { [supplement.MessageId] = [prior] });

        var pending = store.Snapshot(false).Items.Single(item => item.Id != prior.Id);
        Assert.Equal(prior.Id, pending.TargetItemId);
        store = fixture.ReopenAfterVersion(pending.Id, null, 12);
        var selected = Assert.Single(store.GetScheduleRepairItems([Group])!);
        var message = new AcademicNotice(supplement, quote);
        Assert.Equal(selected.Value, AcademicNoticeExtractor.RecoverGroundedSchedule(selected.Value, message,
            original with { Time = new TimeOnly(17, 10) }));
        var repaired = AcademicNoticeExtractor.RecoverGroundedSchedule(selected.Value, message, original);
        Assert.True(store.ApplyScheduleRepairs([Group], [(selected, repaired)]));
        var after = fixture.Reopen();
        var cards = after.Snapshot(false).Items;
        Assert.Equal(2, cards.Count);
        Assert.Equal(AcademicItemDisposition.Read, cards.Single(i => i.Id == prior.Id).GetDisposition());
        var visible = cards.Single(i => i.Id == pending.Id);
        Assert.Equal(original.Date, visible.Value.Date);
        Assert.Equal(original.Time, visible.Value.Time);
        Assert.Equal(supplement, visible.Value.ScheduleEvidence?.Source);
        Assert.Equal("馆2-305", visible.Value.Location);
        Assert.Equal(AcademicItemDisposition.Pending, visible.GetDisposition());
        Assert.Null(after.GetScheduleRepairItems([Group]));
    }

    [Fact]
    public void RecordedUserAdoptionIsNotRewrittenByScheduleMigration()
    {
        using var fixture = new Fixture();
        var store = fixture.Store;
        var pending = Add(store, AcademicItemKind.Event, review: true);
        store.Approve(pending.Id);
        var adopted = Assert.Single(store.Snapshot(false).Items);
        Assert.Equal(AcademicItemStatus.Active, adopted.Status);
        var repaired = AcademicNoticeExtractor.RecoverGroundedSchedule(adopted.Value, new(Source, Text));

        Assert.False(store.ApplyScheduleRepairs([Group], [(adopted, repaired)]));
        var retained = Assert.Single(store.Snapshot(false).Items);
        Assert.Equal(adopted.Id, retained.Id);
        Assert.Equal(adopted.Value, retained.Value);
        Assert.Equal(adopted.Status, retained.Status);
        Assert.Equal(adopted.Sources, retained.Sources);
    }

    [Fact]
    public void AdoptingVerifiedCrossDayUpdateDoesNotRestoreTheOldSingleDaySchedule()
    {
        using var fixture = new Fixture();
        var store = fixture.Store;
        var original = Add(store, AcademicItemKind.Event);
        var notice = new AcademicNotice(Source with { MessageId = "range-update", SentAtUtc = Sent.AddMinutes(1) }, Text);
        var range = AcademicNoticeExtractor.RecoverGroundedSchedule(original.Value, notice) with
        {
            Change = AcademicChange.Update,
            ScheduleEvidence = new(notice.Source, Text)
        };
        Assert.NotNull(range.UnrepresentableRange);
        Assert.True(store.Enqueue(notice.Source));
        store.Apply(Assert.Single(store.GetDueJobs(notice.Source.SentAtUtc, 10)), [range], notice.Source.SentAtUtc);
        var pending = Assert.Single(store.Snapshot(false).Items, item => item.Status == AcademicItemStatus.Review);
        store.Approve(pending.Id);

        var current = Assert.Single(store.Snapshot(false).Items, item => item.Status == AcademicItemStatus.Active);
        Assert.Equal(original.Id, current.Id);
        Assert.Null(current.Value.Date);
        Assert.Null(current.Value.Time);
        Assert.Null(current.Value.EndTime);
        Assert.Null(current.Value.DateRole);
        Assert.Equal(range.UnrepresentableRange, current.Value.UnrepresentableRange);
    }

    [Fact]
    public void ManualAndCompletedSchedulesAreNotSelectedForMigration()
    {
        using var fixture = new Fixture();
        var store = fixture.Store;
        var task = Add(store, AcademicItemKind.Task);
        store.SetCompleted(task.Id, true);
        store.SaveManual(null, new("手动夜间安排", AcademicItemKind.Event, "手动安排",
            Date: new DateOnly(2026, 11, 13), Time: new TimeOnly(23, 30)));

        Assert.Empty(store.GetScheduleRepairItems([Group])!);
        Assert.Contains(store.Snapshot(false).Items, item => item.IsCompleted);
        Assert.Contains(store.Snapshot(false).Items, item => item.IsManual);
    }

    private static AcademicItem Add(AcademicWorkflowStore store, AcademicItemKind kind, bool review = false)
    {
        var value = new AcademicCandidate("夜间观测", kind, Text,
            Date: new DateOnly(2026, 11, 13), Time: new TimeOnly(23, 30),
            DateRole: kind == AcademicItemKind.Task ? AcademicDateRole.Deadline : AcademicDateRole.Start);
        if (review) value = value.RequireReview("请核对时间。");
        Assert.True(store.Enqueue(Source));
        store.Apply(Assert.Single(store.GetDueJobs(Sent, 10)), [value], Sent);
        return Assert.Single(store.Snapshot(false).Items);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp",
            "schedule-migration-test-" + Guid.NewGuid().ToString("N") + ".db");
        private readonly EncryptedMessageArchive _archive;
        internal AcademicWorkflowStore Store { get; }
        internal AcademicWorkflowStore Reopen() => new(_archive, Account);
        internal AcademicWorkflowStore ReopenAfterVersion(string itemId, AcademicCalendarPlacement? placement, int version)
        {
            var (payload, _) = _archive.ReadAcademicWorkflowState(Account);
            var state = JsonNode.Parse(payload!)!.AsObject();
            state["ScheduleRepairVersion"] = version;
            state["ScheduleRepairGroups"] = new JsonArray(Group);
            if (placement is not null)
                state["Items"]!.AsArray().Single(item => (string?)item!["Id"] == itemId)!["CalendarPlacement"] = JsonSerializer.SerializeToNode(placement);
            _archive.WriteAcademicWorkflowState(Account, payload, state.ToJsonString(), [], []);
            return Reopen();
        }
        internal Fixture()
        {
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount(Account);
            Store = new(_archive, Account);
            Store.Enable([Group], Sent);
        }
        public void Dispose()
        {
            _archive.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
