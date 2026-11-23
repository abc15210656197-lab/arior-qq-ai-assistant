using System.Security.Cryptography;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Only synthetic account state in a uniquely named temporary encrypted archive.</summary>
public sealed class AcademicArchiveReconciliationTests
{
    private const string Account = "10001";
    private const string Group = "10002";
    private const string OtherGroup = "10003";
    private static readonly DateTimeOffset Start = new(2026, 11, 8, 4, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ReconciliationResumesPartialCursorAndDoesNotRestartAfterCompletion()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        var version = store.Snapshot(false).AuthorizationVersion;
        var now = Start.AddHours(1);
        store.StartArchiveRefresh(version, now);
        var first = Read(store, version, Group, OtherGroup);
        Assert.True(store.ApplyArchiveRefreshPage(first, [Source("first", Start.AddMinutes(1))], false, now));
        var continued = Read(store, version, Group, OtherGroup);

        // Installing the reconciliation migration while a manual scan is running must
        // preserve that exact scan, including its exclusive end and already-read row.
        store.EnsureArchiveReconciliation(version, now.AddMinutes(10));
        Assert.Equal(continued, Read(store, version, Group, OtherGroup));
        store = fixture.Open();
        store.EnsureArchiveReconciliation(version, now.AddMinutes(20));
        Assert.Equal(continued, Read(store, version, Group, OtherGroup));
        Assert.Equal("first", Assert.Single(store.GetDueJobs(now, 10)).Source.MessageId);

        Assert.True(store.ApplyArchiveRefreshPage(continued,
            [Source("second", Start.AddMinutes(2), OtherGroup)], true, now));
        store = fixture.Open();
        store.EnsureArchiveReconciliation(version, now.AddDays(1));
        Assert.Null(store.ReadArchiveRefresh(version, Set(Group, OtherGroup)));
        Assert.Equal(new[] { "first", "second" }, store.GetDueJobs(now, 10).Select(job => job.Source.MessageId));
    }

    [Fact]
    public void IncompleteAvailableGroupsCannotConsumeRecoveryCursorAfterRestart()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        var version = store.Snapshot(false).AuthorizationVersion;
        store.EnsureArchiveReconciliation(version, Start.AddHours(1));
        var original = Read(store, version, Group, OtherGroup);

        store = fixture.Open();
        Assert.Null(store.ReadArchiveRefresh(version, Set()));
        Assert.Null(store.ReadArchiveRefresh(version, Set(Group)));
        Assert.Null(store.ReadArchiveRefresh(version, Set(OtherGroup)));
        Assert.Equal(original, Read(store, version, Group, OtherGroup));
        Assert.Equal(0, store.Snapshot(false).Pending);
    }

    [Fact]
    public void ExplicitlyIgnoredGroupDoesNotBlockVisibleBacklogAndUnhideScansIt()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        var version = store.Snapshot(false).AuthorizationVersion;
        var now = Start.AddHours(1);
        var visible = Set(Group);
        var ignored = Set(OtherGroup);
        store.EnsureArchiveReconciliation(version, now);
        Assert.Null(store.ReadArchiveRefresh(version, visible));

        var latest = Source("unread-visible", Start.AddMinutes(10));
        store.EnsureArchiveReconciliation(version, now, ignored);
        var scan = Assert.IsType<AcademicArchiveRefresh>(store.ReadArchiveRefresh(version, visible, ignored));
        Assert.True(store.ApplyArchiveRefreshPage(scan, [latest], complete: true, now));
        Assert.Equal(latest.MessageId, Assert.Single(store.GetDueJobs(now, 10)).Source.MessageId);

        store = fixture.Open();
        store.EnsureArchiveReconciliation(version, now.AddMinutes(1), ignored);
        Assert.Null(store.ReadArchiveRefresh(version, visible, ignored));

        store.EnsureArchiveReconciliation(version, now.AddMinutes(2));
        Assert.Null(store.ReadArchiveRefresh(version, visible));
        var resumed = Read(store, version, Group, OtherGroup);
        var formerlyHidden = Source("unread-formerly-hidden", Start.AddMinutes(12), OtherGroup);
        Assert.True(store.ApplyArchiveRefreshPage(resumed, [latest, formerlyHidden], complete: true, now.AddMinutes(2)));
        Assert.Equal(new[] { latest.MessageId, formerlyHidden.MessageId },
            store.GetDueJobs(now.AddMinutes(2), 10).Select(job => job.Source.MessageId));
    }

    [Fact]
    public void OlderCompletedMigrationGetsOneRepairScanWithoutReplayingHandledMessages()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var handled = Source("already-handled", Start);
        Apply(store, handled, []);
        var version = store.Snapshot(false).AuthorizationVersion;
        var now = Start.AddHours(1);
        store.EnsureArchiveReconciliation(version, now);
        Assert.True(store.ApplyArchiveRefreshPage(Read(store, version, Group), [handled], true, now));
        var (payload, _) = fixture.Archive.ReadAcademicWorkflowState(Account);
        var old = JsonNode.Parse(payload!)!.AsObject();
        old["ArchiveReconciliation"]!["Version"] = 1;
        fixture.Archive.WriteAcademicWorkflowState(Account, payload, old.ToJsonString(), [], []);

        store = fixture.Open();
        store.EnsureArchiveReconciliation(version, now.AddHours(1));
        var repair = Read(store, version, Group);
        Assert.Equal(now.AddHours(1), repair.ThroughUtc);
        Assert.True(store.ApplyArchiveRefreshPage(repair, [handled], true, now.AddHours(1)));
        Assert.Equal(0, store.Snapshot(false).Pending);
        store = fixture.Open();
        store.EnsureArchiveReconciliation(version, now.AddHours(2));
        Assert.Null(store.ReadArchiveRefresh(version, Set(Group)));
    }

    [Fact]
    public void OlderPartialMigrationRewindsPastMissingGroupButKeepsAlreadyQueuedJobs()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, OtherGroup], Start);
        var version = store.Snapshot(false).AuthorizationVersion;
        var now = Start.AddHours(1);
        var alreadyQueued = Source("already-queued", Start.AddMinutes(10));
        store.EnsureArchiveReconciliation(version, now);
        Assert.True(store.ApplyArchiveRefreshPage(Read(store, version, Group, OtherGroup), [alreadyQueued], false, now));
        Assert.Equal(alreadyQueued.SentAtUtc, Read(store, version, Group, OtherGroup).AfterSentAtUtc);
        var (payload, _) = fixture.Archive.ReadAcademicWorkflowState(Account);
        var old = JsonNode.Parse(payload!)!.AsObject();
        old["ArchiveReconciliation"]!["Version"] = 1;
        fixture.Archive.WriteAcademicWorkflowState(Account, payload, old.ToJsonString(), [], []);

        store = fixture.Open();
        store.EnsureArchiveReconciliation(version, now.AddHours(1));
        var repaired = Read(store, version, Group, OtherGroup);
        Assert.Null(repaired.AfterSentAtUtc);
        Assert.Null(repaired.AfterMessageId);
        var missed = Source("missed-earlier-group", Start.AddMinutes(1), OtherGroup);
        Assert.True(store.ApplyArchiveRefreshPage(repaired, [missed, alreadyQueued], true, now.AddHours(1)));
        Assert.Equal(new[] { missed.MessageId, alreadyQueued.MessageId },
            store.GetDueJobs(now.AddHours(1), 10).Select(job => job.Source.MessageId));
        store = fixture.Open();
        store.EnsureArchiveReconciliation(version, now.AddHours(2));
        Assert.Null(store.ReadArchiveRefresh(version, Set(Group, OtherGroup)));
    }

    [Fact]
    public void RevocationAndRecipientChangeRejectCapturedPagesAndRequireCurrentAuthorization()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var version = store.Snapshot(false).AuthorizationVersion;
        store.EnsureArchiveReconciliation(version, Start.AddHours(1));
        var captured = Read(store, version, Group);

        store.Disable();
        store.EnsureArchiveReconciliation(version, Start.AddHours(2));
        Assert.Null(store.ReadArchiveRefresh(version, Set(Group)));
        Assert.False(store.ApplyArchiveRefreshPage(captured, [Source("revoked", Start)], true, Start.AddHours(2)));
        Assert.Equal(0, store.Snapshot(false).Pending);

        store.Enable([Group], Start.AddHours(2));
        var renewed = store.Snapshot(false).AuthorizationVersion;
        store.EnsureArchiveReconciliation(renewed, Start.AddHours(3));
        var current = Read(store, renewed, Group);
        Assert.NotEqual(version, current.AuthorizationVersion);
        Assert.False(store.ApplyArchiveRefreshPage(captured, [Source("old-version", Start)], true, Start.AddHours(3)));

        var (payload, _) = fixture.Archive.ReadAcademicWorkflowState(Account);
        var legacy = JsonNode.Parse(payload!)!.AsObject();
        legacy["Recipient"] = "different-recipient";
        fixture.Archive.WriteAcademicWorkflowState(Account, payload, legacy.ToJsonString(), [], []);
        store = fixture.Open();
        Assert.True(store.Snapshot(false).RequiresProviderAuthorization);
        store.EnsureArchiveReconciliation(renewed, Start.AddHours(4));
        Assert.Null(store.ReadArchiveRefresh(renewed, Set(Group)));
        Assert.False(store.ApplyArchiveRefreshPage(current, [Source("wrong-recipient", Start)], true, Start.AddHours(4)));
        Assert.Equal(0, store.Snapshot(false).Pending);

        store.Enable([Group], Start.AddHours(4));
        renewed = store.Snapshot(false).AuthorizationVersion;
        store.EnsureArchiveReconciliation(renewed, Start.AddHours(5));
        Assert.Equal(renewed, Read(store, renewed, Group).AuthorizationVersion);
    }

    [Fact]
    public void RecoverySkipsPendingProcessedAndPreviouslyRepresentedOfficialSources()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var empty = Source("handled-empty", Start);
        Apply(store, empty, []);
        var done = Source("done", Start.AddMinutes(1));
        Apply(store, done, [Task("已完成的报告")]);
        var doneItem = Assert.Single(store.Snapshot(false).Items);
        store.SetCompleted(doneItem.Id, true);
        var ignored = Source("ignored", Start.AddMinutes(2));
        Apply(store, ignored, [Task("已忽略的报名") with { NeedsReview = true }]);
        var ignoredItem = Assert.Single(store.Snapshot(false).Items, item => item.Status == AcademicItemStatus.Review);
        store.Dismiss(ignoredItem.Id);
        var represented = Source("represented", Start.AddMinutes(3));
        Apply(store, represented, [Task("仍保留的事项")]);

        // The processed ledger is bounded. Item citations still prevent replaying
        // messages whose official processing and explicit decisions are retained.
        var (payload, _) = fixture.Archive.ReadAcademicWorkflowState(Account);
        fixture.Archive.WriteAcademicWorkflowState(Account, payload, payload!, [],
            [done.MessageId, ignored.MessageId, represented.MessageId]);
        store = fixture.Open();
        var pending = Source("pending", Start.AddMinutes(4));
        Assert.True(store.Enqueue(pending));
        var correction = Source("new-correction", Start.AddMinutes(5));
        var version = store.Snapshot(false).AuthorizationVersion;
        var now = Start.AddHours(1);
        store.EnsureArchiveReconciliation(version, now);
        Assert.True(store.ApplyArchiveRefreshPage(Read(store, version, Group),
            [empty, done, ignored, represented, pending, correction], true, now));

        store = fixture.Open();
        Assert.Equal(new[] { "pending", "new-correction" }, store.GetDueJobs(now, 10).Select(job => job.Source.MessageId));
        Assert.True(Assert.Single(store.Snapshot(false).Items, item => item.Id == doneItem.Id).IsCompleted);
        Assert.Equal(AcademicItemStatus.Dismissed,
            Assert.Single(store.Snapshot(false).Items, item => item.Id == ignoredItem.Id).Status);
    }

    [Fact]
    public void ManualRefreshRevisitsRecentSourcesWithoutItemsAndPreservesDecisions()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var old = Source("old-empty", Start);
        var empty = Source("recent-empty", Start.AddDays(2));
        var ignored = Source("recent-ignored", Start.AddDays(2).AddMinutes(1));
        Apply(store, old, []);
        Apply(store, empty, []);
        Apply(store, ignored, [Task("用户已忽略的申请") with { NeedsReview = true }]);
        var item = Assert.Single(store.Snapshot(false).Items);
        store.Dismiss(item.Id);
        var version = store.Snapshot(false).AuthorizationVersion;
        var now = Start.AddDays(4);

        store.StartArchiveRefresh(version, now);
        var firstPage = Read(store, version, Group);
        Assert.True(store.ApplyArchiveRefreshPage(firstPage, [old, empty], false, now));
        store = fixture.Open();
        var nextPage = Read(store, version, Group);
        Assert.Equal(empty.MessageId, nextPage.AfterMessageId);
        Assert.True(store.ApplyArchiveRefreshPage(nextPage, [ignored], true, now));
        var job = Assert.Single(store.GetDueJobs(now, 10));
        Assert.Equal(empty, job.Source);
        store.Apply(job, [Task("找到此前漏掉的任务")], now);

        store = fixture.Open();
        Assert.Empty(store.GetDueJobs(now, 10));
        Assert.Equal(AcademicItemStatus.Dismissed,
            Assert.Single(store.Snapshot(false).Items, candidate => candidate.Id == item.Id).Status);
        Assert.Contains(store.Snapshot(false).Items, candidate => candidate.Sources.Contains(empty));
    }

    [Fact]
    public void CommunityReviewDoesNotHideUnprocessedOfficialNoticeAfterGroupPromotion()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        store.SetCommunityScope([OtherGroup], Start);
        var review = Source("community-review", Start.AddMinutes(1), OtherGroup);
        var ignored = Source("community-ignored", Start.AddMinutes(2), OtherGroup);
        var completed = Source("community-completed", Start.AddMinutes(3), OtherGroup);
        var accepted = Source("community-accepted", Start.AddMinutes(4), OtherGroup);
        var shown = Source("community-shown", Start.AddMinutes(5), OtherGroup);
        var before = store.Snapshot(false);
        Assert.True(store.TryApplyCommunityBatch(before.CommunityAuthorizationVersion, before.CommunityThroughUtc!.Value,
            Start.AddHours(1), [(review, [Task("社区待核实").RequireReview("时间不明")]), (ignored, [Task("用户忽略")]),
                (completed, [Task("用户完成")]), (accepted, [Task("用户采用").RequireReview("时间不明")]),
                (shown, [Task("其他群线索")])]));
        var ignoredItem = Assert.Single(store.Snapshot(false).Items, item => item.Sources.Any(source => source.MessageId == ignored.MessageId));
        store.Dismiss(ignoredItem.Id);
        var completedItem = Assert.Single(store.Snapshot(false).Items, item => item.Sources.Any(source => source.MessageId == completed.MessageId));
        store.SetCompleted(completedItem.Id, true);
        var acceptedItem = Assert.Single(store.Snapshot(false).Items, item => item.Sources.Any(source => source.MessageId == accepted.MessageId));
        store.Approve(acceptedItem.Id);
        Assert.True(Assert.Single(store.Snapshot(false).Items, item => item.Id == acceptedItem.Id).IsAdopted);

        store.Enable([Group, OtherGroup], Start.AddHours(2));
        var version = store.Snapshot(false).AuthorizationVersion;
        store.EnsureArchiveReconciliation(version, Start.AddHours(3));
        Assert.True(store.ApplyArchiveRefreshPage(Read(store, version, Group, OtherGroup),
            [review, ignored, completed, accepted, shown], true, Start.AddHours(3)));

        store = fixture.Open();
        // A lead in review and a lead only shown from the other group are both unprocessed official
        // notices once the group is authorized; the user's own decisions are not reprocessed.
        Assert.Equal(new[] { review.MessageId, shown.MessageId }.Order(StringComparer.Ordinal),
            store.GetDueJobs(Start.AddHours(3), 10).Select(job => job.Source.MessageId).Order(StringComparer.Ordinal));
        Assert.Equal(AcademicItemStatus.Dismissed, Assert.Single(store.Snapshot(false).Items, item => item.Id == ignoredItem.Id).Status);
        Assert.True(Assert.Single(store.Snapshot(false).Items, item => item.Id == completedItem.Id).IsCompleted);
        Assert.Equal(AcademicItemStatus.Active, Assert.Single(store.Snapshot(false).Items, item => item.Id == acceptedItem.Id).Status);
    }

    [Fact]
    public void InvalidAndReplayedPagesCannotPartiallyAdvanceCursorOrQueue()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var version = store.Snapshot(false).AuthorizationVersion;
        var now = Start.AddHours(1);
        store.EnsureArchiveReconciliation(version, now);
        var first = Read(store, version, Group);
        var valid = Source("valid", Start.AddMinutes(1));
        Assert.Throws<ArgumentException>(() => store.ApplyArchiveRefreshPage(first,
            [valid, Source("unauthorized", Start.AddMinutes(2), OtherGroup)], true, now));
        Assert.Throws<ArgumentException>(() => store.ApplyArchiveRefreshPage(first,
            [valid, Source("right-edge", now)], true, now));
        Assert.Equal(first, Read(store, version, Group));
        Assert.Equal(0, store.Snapshot(false).Pending);

        Assert.True(store.ApplyArchiveRefreshPage(first, [valid], false, now));
        var next = Read(store, version, Group);
        Assert.False(store.ApplyArchiveRefreshPage(first, [valid], false, now));
        Assert.Throws<ArgumentException>(() => store.ApplyArchiveRefreshPage(next, [valid], true, now));
        Assert.Equal(next, Read(store, version, Group));
        Assert.Equal(valid.MessageId, Assert.Single(store.GetDueJobs(now, 10)).Source.MessageId);
    }

    [Fact]
    public void ReplayedReceiptsPreservePreviewBoundaryAndDoNotDuplicatePendingOrProcessedJobs()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var preview = Source("before-enable", Start.AddDays(-1));
        var live = Source("after-enable", Start.AddMinutes(1));
        Assert.Equal(2, store.EnqueueBatch([preview, live], respectPreviewBoundary: true));

        // This is the crash boundary between queue commit and receipt acknowledgement.
        store = fixture.Open();
        Assert.Equal(0, store.EnqueueBatch([preview, live], respectPreviewBoundary: true));
        var jobs = store.GetDueJobs(Start.AddHours(1), 10);
        Assert.False(jobs[0].IsPreview);
        Assert.True(jobs[1].IsPreview);
        store.ApplyBatch([(jobs[0], [Task("实时事项")]), (jobs[1], [Task("历史预览")])], Start.AddHours(1));

        store = fixture.Open();
        Assert.Equal(0, store.EnqueueBatch([preview, live], respectPreviewBoundary: true));
        Assert.Equal(0, store.Snapshot(false).Pending);
        Assert.Equal(AcademicItemStatus.Preview,
            Assert.Single(store.Snapshot(false).Items, item => item.Sources.Any(source => source.MessageId == preview.MessageId)).Status);
    }

    [Fact]
    public void HistoryEligibilityUsesRecentAndAuthorizedTimeBoundaries()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Start);
        var now = Start.AddDays(3);
        Assert.True(store.CanReceiveHistoryMessage(Group, now.AddDays(-7), now));
        Assert.False(store.CanReceiveHistoryMessage(Group, now.AddDays(-7).AddTicks(-1), now));
        Assert.False(store.CanReceiveHistoryMessage(Group, Start.AddDays(-7).AddTicks(-1), Start));
        Assert.False(store.CanReceiveHistoryMessage(Group, now, now));
        Assert.False(store.CanReceiveHistoryMessage(OtherGroup, Start, now));
        store.Disable();
        Assert.False(store.CanReceiveHistoryMessage(Group, Start, now));
    }

    private static AcademicArchiveRefresh Read(AcademicWorkflowStore store, long version, params string[] groups) =>
        Assert.IsType<AcademicArchiveRefresh>(store.ReadArchiveRefresh(version, Set(groups)));

    private static HashSet<string> Set(params string[] groups) => new(groups, StringComparer.Ordinal);
    private static AcademicSource Source(string id, DateTimeOffset sent, string group = Group) => new(id, group, "合成学业群", sent);
    private static AcademicCandidate Task(string title) => new(title, AcademicItemKind.Task, "请" + title);

    private static void Apply(AcademicWorkflowStore store, AcademicSource source, IReadOnlyList<AcademicCandidate> candidates)
    {
        Assert.True(store.Enqueue(source));
        store.Apply(Assert.Single(store.GetDueJobs(source.SentAtUtc, 10)), candidates, source.SentAtUtc);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp",
            "academic-reconciliation-test-" + Guid.NewGuid().ToString("N") + ".db");
        private EncryptedMessageArchive? _archive;
        internal EncryptedMessageArchive Archive => _archive ?? throw new InvalidOperationException();

        internal AcademicWorkflowStore Open()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount(Account);
            return new(_archive, Account);
        }

        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
