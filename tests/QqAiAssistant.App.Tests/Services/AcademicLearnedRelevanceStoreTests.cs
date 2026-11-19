using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicLearnedRelevanceStoreTests
{
    private const string Group = "10002";
    private const string Other = "10003";
    private static readonly DateTimeOffset Now = new(2026, 11, 13, 1, 0, 0, TimeSpan.Zero);
    private static readonly HashSet<string> VisibleGroups = new(StringComparer.Ordinal) { Group, Other };

    [Fact]
    public void Relevance_rule_requires_explicit_marks_on_two_distinct_messages_in_one_group()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, Other], Now);
        var first = AddNotice(store, "first", Group);
        store.MarkItemUnrelated(first.Id);
        var only = Assert.IsType<AcademicLearningBatch>(store.GetLearningBatch());
        Assert.True(Assert.Single(only.Records).MarkedUnrelated);
        Assert.Throws<ArgumentException>(() => store.TryApplyLearning(only, [Rule(only)], Now));

        var irrelevant = AddNotice(store, "other", Other);
        store.MarkItemUnrelated(irrelevant.Id);
        var differentGroups = Assert.IsType<AcademicLearningBatch>(store.GetLearningBatch());
        Assert.Throws<ArgumentException>(() => store.TryApplyLearning(differentGroups, [Rule(differentGroups)], Now));

        var ignored = AddNotice(store, "ignored", Group);
        store.Dismiss(ignored.Id, "本次没空");
        var oneMark = Assert.IsType<AcademicLearningBatch>(store.GetLearningBatch(new HashSet<string> { Group }));
        Assert.True(Assert.Single(oneMark.Records).MarkedUnrelated);
        Assert.Throws<ArgumentException>(() => store.TryApplyLearning(oneMark, [Rule(oneMark)], Now));
    }

    [Fact]
    public void Relevance_rule_rejects_two_branch_cards_from_the_same_original_message()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, Other], Now);
        var commonSource = Source("shared-notice", Group);
        store.Enqueue(commonSource);
        store.Apply(Assert.Single(store.GetDueJobs(Now, 1)),
            [new("讲座一", AcademicItemKind.Task, "第一场讲座可选报名"),
             new("讲座二", AcademicItemKind.Task, "第二场讲座可选报名")], Now);
        var first = store.Snapshot().Items.First();
        store.MarkItemUnrelated(first.Id);
        var feedback = Assert.Single(store.GetLearningBatch()!.Records);
        // The secondary source differs but does not turn another branch of the same notice into independent support.
        fixture.AppendFeedback(feedback with
        {
            Id = "duplicate-source-feedback",
            FeedbackItemId = store.Snapshot().Items.Last().Id,
            RecordedAtUtc = feedback.RecordedAtUtc.AddSeconds(1),
            Sources = [commonSource, Source("corroboration", Group)]
        });
        store = fixture.Open();
        var shared = Assert.IsType<AcademicLearningBatch>(store.GetLearningBatch());
        Assert.Equal(2, shared.Records.Count);
        Assert.Throws<ArgumentException>(() => store.TryApplyLearning(shared, [Rule(shared)], Now));
    }

    [Fact]
    public void Deleting_an_unrelated_item_does_not_add_feedback_or_reappear_after_reprocessing()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Now);
        var source = Source("original", Group);
        var deleted = new AcademicCandidate("可选展览", AcademicItemKind.Task, "可自愿报名参观城市艺术展", Date: new(2026, 11, 15), NeedsReview: true);
        var otherOccurrence = deleted with { Date = new(2026, 11, 16), Evidence = "可自愿报名参观次日场城市艺术展" };
        store.Enqueue(source);
        store.Apply(Assert.Single(store.GetDueJobs(Now, 1)), [deleted, otherOccurrence], Now);
        var item = store.Snapshot().Items.Single(item => item.Value.Date == deleted.Date);
        store.MarkItemUnrelated(item.Id);
        var feedback = Assert.Single(store.ReadFeedback());
        var recordId = Assert.Single(store.GetLearningBatch()!.Records).Id;

        store.DeleteUnrelatedItem(item.Id);
        store = fixture.Open();
        store.Enqueue(Source("reposted", Group));
        store.Apply(Assert.Single(store.GetDueJobs(Now, 1)), [deleted, otherOccurrence], Now);

        var remaining = Assert.Single(store.Snapshot().Items).Value;
        Assert.Equal(otherOccurrence.Date, remaining.Date);
        Assert.Equal(otherOccurrence.Evidence, remaining.Evidence);
        var remainingFeedback = Assert.Single(store.ReadFeedback());
        Assert.Equal(feedback.ItemId, remainingFeedback.ItemId);
        Assert.Equal(feedback.AtUtc, remainingFeedback.AtUtc);
        Assert.Equal(recordId, Assert.Single(store.GetLearningBatch()!.Records).Id);
    }

    [Fact]
    public void Reprocessed_existing_item_cannot_gain_a_learned_relevance_rule_but_a_new_item_can()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Now);
        var existing = AddNotice(store, "earlier", Group);
        var repeat = Source("repeat", Group);
        var newSource = Source("new-notice", Group);
        var existingHint = new AcademicLearnedRelevance("routing", Group, repeat.MessageId,
            existing.Value.Evidence, "已学得的可选活动类型");
        var newCandidate = new AcademicCandidate("可选讲座", AcademicItemKind.Task, "可自愿报名参加讲座")
        {
            LearnedRelevance = new("routing", Group, newSource.MessageId, "可自愿报名参加讲座", "已学得的可选活动类型")
        };

        store.Enqueue(repeat);
        store.Apply(Assert.Single(store.GetDueJobs(Now, 1)), [existing.Value with { LearnedRelevance = existingHint }], Now);
        store.Enqueue(newSource);
        store.Apply(Assert.Single(store.GetDueJobs(Now, 1)), [newCandidate], Now);

        Assert.Null(store.Snapshot().Items.Single(item => item.Id == existing.Id).Value.LearnedRelevance);
        Assert.Equal(newCandidate.LearnedRelevance, store.Snapshot().Items.Single(item => item.Value.Title == newCandidate.Title).Value.LearnedRelevance);
    }

    [Theory]
    [InlineData("return")]
    [InlineData("reset")]
    [InlineData("disable")]
    public void Active_rule_stays_in_its_group_and_can_be_revoked(string correction)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group, Other], Now);
        store.SaveLearningAutoApply(false);
        var first = AddNotice(store, "first", Group);
        var second = AddNotice(store, "second", Group);
        store.MarkItemUnrelated(first.Id);
        store.MarkItemUnrelated(second.Id);
        var batch = Assert.IsType<AcademicLearningBatch>(store.GetLearningBatch());
        var rule = Rule(batch);
        Assert.True(store.TryApplyLearning(batch, [rule], Now));
        store = fixture.Open();

        Assert.Equal(rule.Id, Assert.Single(store.ReadLearningSnapshot(VisibleGroups).PendingProposals).Id);
        Assert.Empty(store.ReadActiveRelevanceRules(VisibleGroups));
        Assert.DoesNotContain(rule.Id, store.BuildDynamicMemoryPrompt(VisibleGroups, [new(Source("new", Group), "讲座报名")]) ?? "");
        Assert.True(store.ResolveLearningProposal(rule.Id, approve: true, VisibleGroups));
        store = fixture.Open();
        Assert.Equal(rule.Id, Assert.Single(store.ReadActiveRelevanceRules(VisibleGroups)).Key);
        Assert.Empty(store.ReadActiveRelevanceRules(new HashSet<string> { Other }));
        Assert.Contains(rule.Id, store.BuildDynamicMemoryPrompt(VisibleGroups, [new(Source("new", Group), "讲座报名")]));
        Assert.DoesNotContain(rule.Id, store.BuildDynamicMemoryPrompt(VisibleGroups, [new(Source("other", Other), "讲座报名")]) ?? "");

        if (correction == "return") store.KeepProfileItem(first.Id, isLearned: true);
        else if (correction == "reset") store.ClearLearnedMemory();
        else store.SaveLearningSettings(store.ReadLearningSnapshot().Settings with { UseLearnedMemory = false });

        store = fixture.Open();
        Assert.Empty(store.ReadActiveRelevanceRules(VisibleGroups));
        Assert.DoesNotContain(rule.Id, store.BuildDynamicMemoryPrompt(VisibleGroups, [new(Source("new", Group), "讲座报名")]) ?? "");
        if (correction == "return")
        {
            Assert.Null(store.GetLearningBatch());
            var corrected = store.ReadFeedback()[0];
            Assert.Equal(first.Id, corrected.ItemId);
            Assert.Equal(AcademicFeedbackAction.Accepted, corrected.Action);
            Assert.False(corrected.MarkedUnrelated);
        }
    }

    private static AcademicItem AddNotice(AcademicWorkflowStore store, string id, string group)
    {
        store.Enqueue(Source(id, group));
        store.Apply(Assert.Single(store.GetDueJobs(Now, 1)),
            [new("开放活动-" + id, AcademicItemKind.Task, "自愿报名活动-" + id, NeedsReview: true)], Now);
        return store.Snapshot().Items.Single(item => item.Sources.Any(source => source.MessageId == id));
    }

    private static AcademicSource Source(string id, string group) => new(id, group, "合成测试群", Now);

    private static AcademicLearnedMemory Rule(AcademicLearningBatch batch) =>
        new(Guid.NewGuid().ToString("N"), "对外宣传", "转发的外校公开展宣传可放入与我无关。", "relevance_rule",
            batch.Records.Select(record => new AcademicLearningCitation(record.Id, "用户操作")).ToArray(),
            batch.Records.SelectMany(record => record.Sources).Select(source => source.GroupId).Distinct().ToArray(), Now);

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "academic-relevance-" + Guid.NewGuid().ToString("N") + ".db");
        private EncryptedMessageArchive? _archive;

        internal AcademicWorkflowStore Open()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return new(_archive, "10001");
        }

        internal void AppendFeedback(AcademicLearningRecord record)
        {
            var state = JsonNode.Parse(_archive!.ReadAcademicWorkflowState("10001").State!)!.AsObject();
            state["Learning"]!["Records"]!.AsArray().Add(JsonSerializer.SerializeToNode(record));
            using var connection = new EncryptedSqliteConnection(_path, _key);
            connection.Execute("UPDATE app_state SET payload=? WHERE name=?", state.ToJsonString(), "academic-workflow/v1:10001");
        }

        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
