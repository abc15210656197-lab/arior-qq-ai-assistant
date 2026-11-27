using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicReviewCleanupTests
{
    private const string Group = "10002";
    private const string HiddenGroup = "10003";
    private static readonly DateTimeOffset Cutoff = new DateTimeOffset(2026, 11, 11, 0, 0, 0,
        TimeSpan.FromHours(8)).ToUniversalTime();
    private static readonly HashSet<string> VisibleGroups = [Group];

    [Fact]
    public void Only_notices_strictly_before_yesterday_Beijing_midnight_are_dismissed_and_saved()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Cutoff.AddDays(-3));
        Process(store, "old", Cutoff.AddTicks(-1));
        Process(store, "midnight", Cutoff);
        Process(store, "today", Cutoff.AddDays(1).AddHours(12));
        var before = store.Snapshot(includeTimetableItems: false).Items.ToDictionary(item => item.Value.Title);

        Assert.Equal(1, store.DismissReviewsBefore(Cutoff, VisibleGroups));
        Assert.Equal(0, store.DismissReviewsBefore(Cutoff, VisibleGroups));

        store = fixture.Open();
        var after = store.Snapshot(includeTimetableItems: false).Items.ToDictionary(item => item.Value.Title);
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(AcademicItemStatus.Dismissed, after["old"].Status);
        Assert.Equal(AcademicItemStatus.Review, after["midnight"].Status);
        Assert.Equal(AcademicItemStatus.Review, after["today"].Status);
        Assert.Equal(before["old"].Value, after["old"].Value);
        Assert.Equal(before["old"].Sources, after["old"].Sources);
        Assert.Equal(0, store.DismissReviewsBefore(Cutoff, VisibleGroups));

        var feedback = Assert.Single(store.ReadFeedback());
        Assert.Equal(after["old"].Id, feedback.ItemId);
        Assert.Equal(AcademicFeedbackAction.Ignored, feedback.Action);
        Assert.Null(feedback.After);
        Assert.Contains("仅忽略本次事项", feedback.Reason);
        Assert.Equal(Cutoff.AddTicks(-1), Assert.Single(feedback.Origins).SentAtUtc);
        var prompt = store.BuildFeedbackPrompt(new QueryScope([Group], Cutoff.AddDays(-1), Cutoff), "old");
        Assert.NotNull(prompt);
        using var record = System.Text.Json.JsonDocument.Parse(prompt.Split('\n').Last());
        Assert.Equal(feedback.Before.Title, record.RootElement.GetProperty("item").GetProperty("title").GetString());
        Assert.Equal(feedback.Reason, record.RootElement.GetProperty("user_reason").GetString());
        var learning = store.ReadLearningSnapshot();
        Assert.Empty(learning.Memories);
        Assert.False(feedback.WasPendingReview);
        Assert.Empty(learning.RecentRecords);
        Assert.Equal(0, learning.Pending);
    }

    [Fact]
    public void Cleanup_preserves_user_work_hidden_groups_newer_corroboration_and_missing_dates()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, HiddenGroup], Cutoff.AddDays(-3));
        var old = Cutoff.AddHours(-1);
        var course = new AcademicCourseOccurrence("合成课程", new(2026, 11, 12), new(8, 0), new(9, 50));
        store.ReplaceTimetable("term", "测试学期", "https://ehall.nju.edu.cn/", [course], old);
        AcademicItem[] preserved =
        [
            Item("active", old) with { Status = AcademicItemStatus.Active },
            Item("completed", old) with { IsCompleted = true },
            Item("manual", old) with { IsManual = true },
            Item("timetable", old) with { Timetable = new("term", "测试学期", "https://ehall.nju.edu.cn/", old, course) },
            Item("hidden", old, HiddenGroup),
            Item("mixed", old) with { Sources = [Source("first", old), Source("new-confirmation", Cutoff)] },
            Item("no-source", old) with { Sources = [] },
            Item("unknown-time", old) with { Sources = [Source("unknown", default)] },
            Item("preview", old) with { Status = AcademicItemStatus.Preview },
            Item("cancelled", old) with { Status = AcademicItemStatus.Cancelled }
        ];
        // Seed synthetic saved rows to exercise defensive cases such as a completed/manual
        // row whose status is still Review. No live archive or user data is involved.
        fixture.ReplaceItems(preserved);
        store = fixture.Open();
        var before = JsonSerializer.Serialize(store.Snapshot(includeTimetableItems: false).Items);
        var timetableBefore = JsonSerializer.Serialize(store.Snapshot().Timetables);

        Assert.Equal(0, store.DismissReviewsBefore(Cutoff, VisibleGroups));
        Assert.Equal(0, store.DismissReviewsBefore(Cutoff, new HashSet<string>()));
        Assert.Empty(store.ReadFeedback());
        store = fixture.Open();
        Assert.Equal(before, JsonSerializer.Serialize(store.Snapshot(includeTimetableItems: false).Items));
        Assert.Equal(timetableBefore, JsonSerializer.Serialize(store.Snapshot().Timetables));
        Assert.Single(store.Snapshot().Timetables!);
    }

    [Fact]
    public void A_visible_pending_item_with_only_old_sources_is_ignored_without_removing_its_evidence()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, HiddenGroup], Cutoff.AddDays(-3));
        var item = Item("merged-old", Cutoff.AddDays(-1)) with
        {
            Sources = [Source("official", Cutoff.AddDays(-1)), Source("forward", Cutoff.AddHours(-1), HiddenGroup)]
        };
        fixture.ReplaceItems([item]);
        store = fixture.Open();

        Assert.Equal(1, store.DismissReviewsBefore(Cutoff, VisibleGroups));
        var saved = Assert.Single(fixture.Open().Snapshot(includeTimetableItems: false).Items);
        Assert.Equal(AcademicItemStatus.Dismissed, saved.Status);
        Assert.Equal(item.Sources, saved.Sources);
        Assert.Equal(item.Value.Evidence, saved.Value.Evidence);
    }

    [Fact]
    public void Items_in_the_unrelated_folder_are_excluded_from_cleanup_of_the_visible_review_queue()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Cutoff.AddDays(-3));
        Process(store, "unrelated", Cutoff.AddHours(-2));
        Process(store, "ordinary-old", Cutoff.AddHours(-1));
        var before = store.Snapshot(includeTimetableItems: false).Items;
        var excludedId = Assert.Single(before, item => item.Value.Title == "unrelated").Id;
        var ordinaryId = Assert.Single(before, item => item.Value.Title == "ordinary-old").Id;
        var excluded = new HashSet<string>(StringComparer.Ordinal) { excludedId };

        Assert.Equal(1, store.DismissReviewsBefore(Cutoff, VisibleGroups, excluded));
        store = fixture.Open();
        var after = store.Snapshot(includeTimetableItems: false).Items;
        Assert.Equal(AcademicItemStatus.Review, Assert.Single(after, item => item.Id == excludedId).Status);
        Assert.Equal(AcademicItemStatus.Dismissed, Assert.Single(after, item => item.Id == ordinaryId).Status);
        Assert.Equal(ordinaryId, Assert.Single(store.ReadFeedback()).ItemId);
        Assert.Equal(0, store.DismissReviewsBefore(Cutoff, VisibleGroups, excluded));
    }

    private static void Process(AcademicWorkflowStore store, string id, DateTimeOffset sent)
    {
        Assert.True(store.Enqueue(Source(id, sent)));
        store.Apply(Assert.Single(store.GetDueJobs(sent, 2)),
            [new(id, AcademicItemKind.Task, "关于" + id + "的合成通知", NeedsReview: true)], sent);
    }

    private static AcademicItem Item(string id, DateTimeOffset sent, string group = Group) => new(id,
        new(id, AcademicItemKind.Task, "合成通知原文", NeedsReview: true), AcademicItemStatus.Review,
        [Source(id, sent, group)]);

    private static AcademicSource Source(string id, DateTimeOffset sent, string group = Group) =>
        new(id, group, "合成测试群", sent);

    private sealed class Fixture : IDisposable
    {
        private const string Account = "10001";
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "academic-review-cleanup-" + Guid.NewGuid().ToString("N") + ".db");
        private EncryptedMessageArchive? _archive;

        internal AcademicWorkflowStore Open()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount(Account);
            return new(_archive, Account);
        }

        internal void ReplaceItems(AcademicItem[] items)
        {
            var (payload, _) = _archive!.ReadAcademicWorkflowState(Account);
            var state = JsonNode.Parse(payload!)!.AsObject();
            state["Items"] = JsonSerializer.SerializeToNode(items);
            _archive.WriteAcademicWorkflowState(Account, payload, state.ToJsonString(), [], []);
        }

        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
