using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicGroupRecentContextTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
    private const string Official = "10002";
    private const string Community = "10003";
    private static HashSet<string> Groups(params string[] groups) => groups.ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void Existing_summary_records_show_model_titles_by_message_time_and_never_promote_context_or_raw_text()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Official, Community], Now.AddDays(-5));
        var older = Source("old-notice", Official, Now.AddDays(-2));
        var newest = Source("new-notice", Official, Now.AddHours(-1));
        Record(store, new(newest, "最近课程通知原文", Context: [new(older, "过去的讨论不能当作新进展")]), "模型概括的新安排", Now);
        Record(store, new(older, "旧通知原文不是背景摘要"), "模型概括的旧安排", Now.AddHours(1));
        Record(store, new(Source("hidden", Community, Now), "隐藏群原文"), "隐藏群模型概括", Now);
        fixture.MakeRecordsLegacy(); // The version already running did not store per-candidate quote fields.
        store = fixture.Open();

        var context = Assert.Single(store.ReadGroupRecentContexts(Groups(Official)));
        Assert.Empty(context.Overview);
        Assert.Equal(new[] { "模型概括的新安排", "模型概括的旧安排" }, context.RecentUpdates.Select(update => update.Text));
        Assert.Equal(newest.SentAtUtc, context.RecentUpdates[0].Source.SentAtUtc);
        Assert.Equal(older.SentAtUtc, context.RecentUpdates[1].Source.SentAtUtc);
        Assert.All(context.RecentUpdates, update => Assert.Empty(update.Quote));
        Assert.DoesNotContain(context.RecentUpdates, update => update.Text.Contains("原文", StringComparison.Ordinal));
        Assert.DoesNotContain(context.RecentUpdates, update => update.Source.GroupId == Community);
        Assert.Empty(store.ReadGroupRecentContexts(Groups("10004")));
    }

    [Fact]
    public void Repeated_community_summaries_refresh_activity_without_creating_rule_learning_work()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Official], Now.AddDays(-5));
        store.SetCommunityScope([Community], Now);
        store.SaveGroupBackgroundNote(Community, "用户确认：尚未报名。");
        var state = store.Snapshot();
        var source = Source("same-notice", Community, Now.AddHours(-1));
        var notice = new AcademicNotice(source, "周末公开活动可自由参加。");
        IReadOnlyList<(AcademicSource Source, IReadOnlyList<AcademicCandidate> Candidates)> first =
            [(source, [new("旧的模型概括", AcademicItemKind.Event, notice.Text)])];
        Assert.True(store.TryRecordCommunityLearning(state.CommunityAuthorizationVersion, state.CommunityThroughUtc!.Value,
            Now, first, [notice], Now));
        var original = Assert.Single(fixture.ReadRecords());
        Assert.Null(store.GetLearningBatch());
        IReadOnlyList<(AcademicSource Source, IReadOnlyList<AcademicCandidate> Candidates)> revised =
            [(source, [new("周末公开活动，自由选择参加", AcademicItemKind.Event, notice.Text)])];
        Assert.True(store.TryRecordCommunityLearning(state.CommunityAuthorizationVersion, state.CommunityThroughUtc!.Value,
            Now, revised, [notice], Now.AddMinutes(1)));

        var updated = Assert.Single(fixture.ReadRecords());
        Assert.Equal(original.Id, updated.Id);
        Assert.Contains("周末公开活动，自由选择参加", updated.Text);
        Assert.DoesNotContain("旧的模型概括", updated.Text);
        Assert.Equal(Now.AddMinutes(1), updated.RecordedAtUtc);
        Assert.Equal(0, store.ReadLearningSnapshot().Pending);
        Assert.Null(store.GetLearningBatch());
        Assert.True(store.TryRecordCommunityLearning(state.CommunityAuthorizationVersion, state.CommunityThroughUtc!.Value,
            Now, revised, [notice], Now.AddMinutes(3)));
        Assert.Equal(0, store.ReadLearningSnapshot().Pending);
        store = fixture.Open();
        var context = Assert.Single(store.ReadGroupRecentContexts(Groups(Community)));
        Assert.Equal(source.SentAtUtc, Assert.Single(context.RecentUpdates).Source.SentAtUtc);
        Assert.Equal(Now.AddMinutes(3), context.UpdatedAtUtc);
        Assert.Equal("用户确认：尚未报名。", store.ReadGroupBackgroundNotes(Groups(Community))[Community]);
        Assert.Contains("周末公开活动，自由选择参加", store.BuildGroupBackgroundPrompt(Groups(Community), Groups(Community)));
        store.SaveLearningSettings(store.ReadLearningSnapshot().Settings with { UseLearnedMemory = false });
        Assert.Contains("周末公开活动，自由选择参加", store.BuildGroupBackgroundPrompt(Groups(Community), Groups(Community)));
    }

    [Fact]
    public void Pure_background_keeps_original_records_but_does_not_generate_review_rules_or_fabricate_an_overview()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Official], Now.AddDays(-5));
        store.SetCommunityScope([Community], Now);
        var state = store.Snapshot();
        var source = Source("background-only", Community, Now.AddHours(-1));
        var notice = new AcademicNotice(source, "社团活动对未报名同学也开放。原文不应直接伪装成模型群况。");
        Assert.True(store.TryRecordCommunityLearning(state.CommunityAuthorizationVersion, state.CommunityThroughUtc!.Value,
            Now, [(source, [])], [notice], Now));
        var before = Assert.Single(store.ReadGroupRecentContexts(Groups(Community)));
        Assert.Empty(before.Overview);
        Assert.Empty(before.RecentUpdates);
        var record = Assert.Single(fixture.ReadRecords());
        Assert.Equal(notice.Text, record.EvidenceText);
        Assert.Null(store.GetLearningBatch());
        var after = Assert.Single(fixture.Open().ReadGroupRecentContexts(Groups(Community)));
        Assert.Empty(after.Overview);
        Assert.DoesNotContain("原文不应直接", after.Overview);
    }

    [Fact]
    public void Legacy_summary_based_overview_is_kept_but_feedback_conclusions_and_review_rules_are_not_group_background()
    {
        using var fixture = new Fixture();
        var store = fixture.Open(); store.Enable([Official], Now.AddDays(-5));
        Record(store, new(Source("fact", Official, Now.AddHours(-1)), "课程每周讨论实验进度。"), "讨论实验进度", Now);
        var summary = Assert.Single(fixture.ReadRecords());
        fixture.AddLegacyBackground(summary);
        store = fixture.Open();
        var recent = Assert.Single(store.ReadGroupRecentContexts(Groups(Official)));
        Assert.Equal("课程群用于讨论实验进度。", recent.Overview);
        Assert.DoesNotContain("用户不喜欢", recent.Overview);
        Assert.DoesNotContain("确认分流", recent.Overview);
        var prompt = store.BuildGroupBackgroundPrompt(Groups(Official), Groups(Official));
        Assert.Contains("课程群用于讨论实验进度", prompt);
        Assert.DoesNotContain("用户不喜欢", prompt);
        Assert.DoesNotContain("确认分流", prompt);
    }

    [Fact]
    public void Long_notice_updates_use_matching_candidate_quote_instead_of_an_unrelated_first_chunk()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Official], Now.AddDays(-5));
        var source = Source("long-source", Official, Now.AddHours(-1));
        var text = new string('前', 6500) + "请于周五提交实验报告。";
        var candidate = new AcademicCandidate("周五提交实验报告", AcademicItemKind.Task, "请于周五提交实验报告。");
        Assert.True(store.Enqueue(source));
        store.ApplyBatch([(Assert.Single(store.GetDueJobs(Now, 1)), [candidate])], Now,
            learningNotices: [new(source, text)]);
        var update = Assert.Single(Assert.Single(store.ReadGroupRecentContexts(Groups(Official))).RecentUpdates);
        Assert.Equal(candidate.Evidence, update.Quote);
        Assert.DoesNotContain("前", update.Quote);
    }

    [Fact]
    public void Recheck_without_item_changes_refreshes_recent_activity_independently_of_rule_learning_settings()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Official], Now.AddDays(-5));
        var source = Source("recheck-source", Official, Now.AddHours(-1));
        var notice = new AcademicNotice(source, "提交本周实验报告。");
        var candidate = new AcademicCandidate("提交实验报告", AcademicItemKind.Task, notice.Text)
            { DisplayTitle = "提交实验报告" };
        Assert.True(store.Enqueue(source));
        store.ApplyBatch([(Assert.Single(store.GetDueJobs(Now, 1)), [candidate])], Now); // Older item has no learning record.
        var item = Assert.Single(store.Snapshot().Items);
        var batch = store.GetItemRecheckBatch(item.Id, Groups(Official), Now)!;
        var outcome = store.ApplyItemRecheckBatch(batch, [(Assert.Single(batch.Targets), item.Value)], Groups(Official), Now,
            [notice], new Dictionary<string, IReadOnlyList<AcademicCandidate>> { [source.MessageId] = [item.Value] });
        Assert.Equal(0, outcome!.Updated);
        Assert.Single(fixture.ReadRecords());
        Assert.Single(Assert.Single(store.ReadGroupRecentContexts(Groups(Official))).RecentUpdates);
        store.SaveLearningSettings(store.ReadLearningSnapshot().Settings with { LearnFromSummaries = false });
        var previous = Assert.Single(fixture.ReadRecords());
        store.ApplyItemRecheckBatch(batch, [(Assert.Single(batch.Targets), item.Value)], Groups(Official), Now.AddMinutes(1),
            [notice], new Dictionary<string, IReadOnlyList<AcademicCandidate>> { [source.MessageId] = [item.Value] });
        var unchanged = Assert.Single(fixture.ReadRecords());
        Assert.Equal(previous.Text, unchanged.Text);
        Assert.Equal(Now.AddMinutes(1), unchanged.RecordedAtUtc);
        Assert.Null(store.GetLearningBatch());
    }

    [Fact]
    public void Resummary_refreshes_previous_summary_record_and_recent_view_without_an_extra_archive_read()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Official], Now.AddDays(-5));
        var source = Source("resummary-source", Official, Now.AddHours(-1));
        var notice = new AcademicNotice(source, "本周五需完成线上填表。");
        Record(store, notice, "旧的标题", Now);
        var version = store.Snapshot().AuthorizationVersion;
        store.StartResummary(version, force: true);
        var target = Assert.Single(store.GetResummaryBatch(Groups(Official), version, 1).Targets);
        store.ApplyResummaryBatch([(target, new("周五前完成线上填表", AcademicItemKind.Task, notice.Text))],
            version, learningNotices: [notice]);
        var latest = Assert.Single(fixture.ReadRecords());
        Assert.Contains("周五前完成线上填表", latest.Text);
        Assert.DoesNotContain("旧的标题", latest.Text);
        Assert.Equal("周五前完成线上填表", Assert.Single(Assert.Single(store.ReadGroupRecentContexts(Groups(Official))).RecentUpdates).Text);
    }

    private static AcademicSource Source(string id, string group, DateTimeOffset at) => new(id, group, "合成测试群", at);

    private static void Record(AcademicWorkflowStore store, AcademicNotice notice, string title, DateTimeOffset now)
    {
        Assert.True(store.Enqueue(notice.Source));
        store.ApplyBatch([(Assert.Single(store.GetDueJobs(now, 1)), [new(title, AcademicItemKind.Task, notice.Text)])], now,
            learningNotices: [notice]);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "recent-context-" + Guid.NewGuid().ToString("N") + ".db");
        private EncryptedMessageArchive? _archive;
        internal AcademicWorkflowStore Open()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return new(_archive, "10001");
        }
        internal void MakeRecordsLegacy()
        {
            var state = JsonNode.Parse(_archive!.ReadAcademicWorkflowState("10001").State!)!;
            foreach (var record in state["Learning"]!["Records"]!.AsArray())
            {
                const string marker = "\n本次模型总结（派生内容，不可当作事实证据）：\n";
                var text = record!["Text"]!.GetValue<string>();
                var start = text.LastIndexOf(marker, StringComparison.Ordinal) + marker.Length;
                var summaries = JsonNode.Parse(text[start..])!.AsArray();
                foreach (var item in summaries) item!.AsObject().Remove("quote");
                record!["Text"] = text[..start] + summaries.ToJsonString();
            }
            using var connection = new EncryptedSqliteConnection(_path, _key);
            connection.Execute("UPDATE app_state SET payload=? WHERE name=?", state.ToJsonString(), "academic-workflow/v1:10001");
        }
        internal AcademicLearningRecord[] ReadRecords() => JsonNode.Parse(_archive!.ReadAcademicWorkflowState("10001").State!)!["Learning"]!["Records"]!
            .Deserialize<AcademicLearningRecord[]>()!;
        internal void AddLegacyBackground(AcademicLearningRecord summary)
        {
            var state = JsonNode.Parse(_archive!.ReadAcademicWorkflowState("10001").State!)!;
            var learning = state["Learning"]!;
            var feedback = new AcademicLearningRecord("legacy-feedback", "feedback", Now, summary.Sources, "用户操作：忽略")
                { FeedbackItemId = "old-item" };
            learning["Records"]!.AsArray().Add(JsonSerializer.SerializeToNode(feedback));
            AcademicLearnedMemory[] memories =
            [
                new("summary-background", "课程用途", "课程群用于讨论实验进度。", "context", [new(summary.Id, "讨论实验进度")], [Official], Now),
                new("feedback-background", "旧个人偏好", "用户不喜欢这个群。", "context", [new(feedback.Id, "用户操作")], [Official], Now.AddMinutes(1)),
                new("routing-rule", "分流", "确认分流不能成为背景。", "review_rule", [new(feedback.Id, "用户操作")], [Official], Now.AddMinutes(2))
            ];
            learning["Memories"] = JsonSerializer.SerializeToNode(memories);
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
