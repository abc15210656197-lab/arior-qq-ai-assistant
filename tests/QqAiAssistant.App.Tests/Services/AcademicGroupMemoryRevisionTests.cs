using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicGroupMemoryRevisionTests
{
    private const string Group = "20002";
    private const string Other = "20003";
    private static readonly DateTimeOffset Now = new(2026, 11, 13, 0, 0, 0, TimeSpan.Zero);
    private static HashSet<string> Visible(params string[] groups) => groups.ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void User_body_is_independent_and_stale_editor_cannot_overwrite_a_new_revision()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        SeedSummary(store, "模型旧背景");
        var original = fixture.Archive!.ReadGroupBackgroundDocument("10001", Group, "summary");
        var first = store.SaveGroupMemoryRevision(Group, "# 我确认的背景\n保留换行与末尾空格  ", null, Visible(Group), Now);
        Assert.Equal(first, store.SaveGroupMemoryRevision(Group, first.Text, first.Version, Visible(Group), Now.AddMinutes(1)));
        var second = store.SaveGroupMemoryRevision(Group, "用户修正后的正文", first.Version, Visible(Group), Now.AddMinutes(2));
        Assert.NotEqual(first.Version, second.Version);
        Assert.Throws<InvalidOperationException>(() => store.SaveGroupMemoryRevision(Group, "过时编辑器", first.Version,
            Visible(Group), Now.AddMinutes(3)));
        Assert.Throws<InvalidOperationException>(() => store.SaveGroupMemoryRevision(Group, "错误的首次保存", null,
            Visible(Group), Now.AddMinutes(3)));
        Assert.Equal(original, fixture.Archive.ReadGroupBackgroundDocument("10001", Group, "summary"));
        store = fixture.Open();
        Assert.Equal(second, Assert.Single(store.ReadGroupMemoryRevisions(Visible(Group))).Value);
        Assert.Equal("模型旧背景", Assert.Single(store.ReadGroupBackgrounds(Visible(Group))).Summary);
    }

    [Fact]
    public void Hidden_or_foreign_account_access_never_changes_user_body_and_prompts_follow_scope_intersection()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var first = store.SaveGroupMemoryRevision(Group, "当前授权群正文", null, Visible(Group), Now);
        store.SaveGroupMemoryRevision(Other, "隐藏群敏感正文", null, Visible(Other), Now);
        Assert.Throws<InvalidOperationException>(() => store.SaveGroupMemoryRevision(Group, "隐藏后写入", first.Version,
            Visible(Other), Now.AddMinutes(1)));
        Assert.Throws<InvalidOperationException>(() => fixture.Archive!.ReadGroupBackgroundDocument("99999", Group, "user-memory"));
        Assert.Throws<InvalidOperationException>(() => fixture.Archive!.WriteGroupBackgroundDocuments("99999", Group,
            "user-memory", null, new Dictionary<string, string> { ["user-memory"] = "{}" }));
        Assert.Empty(store.ReadGroupMemoryRevisions(Visible()));
        var prompt = store.BuildGroupBackgroundPrompt(Visible(Group), Visible(Group, Other), includeGenerated: false);
        Assert.Contains(first.Text, prompt);
        Assert.DoesNotContain("隐藏群敏感正文", prompt);
        Assert.Equal(first, store.ReadGroupMemoryRevisions(Visible(Group))[Group]);
    }

    [Fact]
    public void Activity_answers_stay_in_the_question_history_and_survive_regeneration_with_their_source()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        SeedSummary(store, "初次AI总结");
        var revision = store.SaveGroupMemoryRevision(Group, "已确认的群记忆正文", null, Visible(Group), Now);
        var source = fixture.Seed("请已报名的同学填写资料。");
        store.SaveClarificationProposals([new("my_relation", "self", "本人关系", "你是否已报名？",
            "决定是否需要填表。", source, "请已报名的同学填写资料。")], Visible(Group), Now);
        var question = Assert.Single(store.ReadClarifications(Visible(Group)));
        Assert.Empty(store.ReadGroupMemoryEntries(Visible(Group)));
        store.AnswerClarification(question.Id, "我已经报名。", Visible(Group), Now.AddMinutes(1));
        var entry = Assert.Single(store.ReadGroupMemoryEntries(Visible(Group)));
        Assert.Equal(question.Id, entry.QuestionId);
        Assert.Equal(question.Question + "\n我已经报名。", entry.Text);
        store.AnswerClarification(question.Id, "更正：只关注活动，尚未报名。", Visible(Group), Now.AddMinutes(2));
        var updated = Assert.Single(store.ReadGroupMemoryEntries(Visible(Group)));
        Assert.Equal(entry.Id, updated.Id);
        Assert.Equal("更正：只关注活动，尚未报名。", updated.Answer);
        Assert.Empty(store.ReadGroupMemoryEntries(Visible(Other)));
        var prompt = store.BuildGroupBackgroundPrompt(Visible(Group), Visible(Group));
        Assert.DoesNotContain(updated.Answer, prompt);

        store.ResetGeneratedMemoriesForFreshRead();
        store = fixture.Open();
        Assert.Empty(store.ReadGroupBackgrounds(Visible(Group)));
        Assert.Equal(revision, store.ReadGroupMemoryRevisions(Visible(Group))[Group]);
        Assert.Equal(updated, Assert.Single(store.ReadGroupMemoryEntries(Visible(Group))));
        var retained = Assert.Single(store.ReadClarifications(Visible(Group)));
        Assert.Equal(question.Source, retained.Source);
        Assert.Equal(question.Quote, retained.Quote);
        Assert.Equal(question.Question, retained.Question);
    }

    [Fact]
    public void User_revision_replaces_generated_text_and_receives_prompt_budget_first()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        SeedSummary(store, "过时模型结论" + new string('旧', 9000));
        var text = "用户确认的优先正文" + new string('新', 3000);
        store.SaveGroupMemoryRevision(Group, text, null, Visible(Group), Now);
        const int budget = 12 * 1024;
        var prompt = store.BuildGroupBackgroundPrompt(Visible(Group), Visible(Group), maximumBytes: budget);
        Assert.NotNull(prompt);
        Assert.Contains(text, prompt);
        Assert.Contains("user_group_memory_revision", prompt);
        Assert.DoesNotContain("过时模型结论", prompt);
        Assert.True(Encoding.UTF8.GetByteCount(prompt) <= budget);
        Assert.Contains(text, store.BuildGroupBackgroundPrompt(Visible(Group), Visible(Group), includeGenerated: false));
    }

    [Fact]
    public void Old_revision_with_known_answer_associations_stays_visible_until_its_author_edits_it()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = fixture.Seed("报名后参加培训。");
        store.SaveClarificationProposals([new("participation", "training", "培训", "你报名参加培训了吗？",
            "决定是否需要参加培训。", source, "报名后参加培训。")], Visible(Group), Now);
        var question = Assert.Single(store.ReadClarifications(Visible(Group)));
        store.AnswerClarification(question.Id, "我已报名参加培训。 [1]", Visible(Group), Now.AddMinutes(1));
        var entry = Assert.Single(store.ReadGroupMemoryEntries(Visible(Group)));
        Assert.Equal("我已报名参加培训。", entry.Answer);
        Assert.Equal("培训", entry.SubjectLabel);
        var versions = new Dictionary<string, DateTimeOffset> { [entry.Id] = entry.UpdatedAtUtc };
        var revision = new AcademicGroupMemoryRevision(Group, "我后来取消了培训报名。", Guid.NewGuid().ToString("N"), Now.AddMinutes(2))
            { IncludedAnswers = versions };
        fixture.Archive!.WriteGroupBackgroundDocuments("10001", Group, "user-memory", null, new Dictionary<string, string>
            { ["user-memory"] = System.Text.Json.JsonSerializer.Serialize(revision) });
        store = fixture.Open();
        var persisted = store.ReadGroupMemoryRevisions(Visible(Group))[Group];
        Assert.Equal(revision.Version, persisted.Version);
        Assert.Equal(entry.UpdatedAtUtc, persisted.IncludedAnswers![entry.Id]);
        Assert.Equal(entry.Answer, Assert.Single(store.ReadClarifications(Visible(Group))).Answer);
        Assert.Equal(revision.Text, persisted.Text);
        Assert.DoesNotContain(revision.Text, store.BuildGroupBackgroundPrompt(Visible(Group), Visible(Group)) ?? "");
        var unchanged = store.SaveGroupMemoryRevision(Group, revision.Text, revision.Version, Visible(Group), Now.AddMinutes(3));
        Assert.NotNull(unchanged.IncludedAnswers);
        var clean = store.SaveGroupMemoryRevision(Group, "这个群发布各期培训的通知。", revision.Version, Visible(Group), Now.AddMinutes(4));
        Assert.Null(clean.IncludedAnswers);
        Assert.Contains(clean.Text, store.BuildGroupBackgroundPrompt(Visible(Group), Visible(Group)));
    }

    [Fact]
    public void A_group_draft_cannot_attach_a_new_or_changed_activity_answer()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = fixture.Seed("报名后参加培训。");
        store.SaveClarificationProposals([
            new("participation", "training", "培训", "你已报名培训？", "决定培训参与", source, "报名后参加培训。"),
            new("preference", "timing", "培训时间", "你更方便周末参加培训？", "决定适合的场次", source, "报名后参加培训。")
        ], Visible(Group), Now);
        var questions = store.ReadClarifications(Visible(Group));
        var first = questions.Single(question => question.SubjectKey == "training");
        var second = questions.Single(question => question.SubjectKey == "timing");
        store.AnswerClarification(first.Id, "我已报名培训。", Visible(Group), Now.AddMinutes(1));
        var old = Assert.Single(store.ReadGroupMemoryEntries(Visible(Group)));
        var captured = new Dictionary<string, DateTimeOffset> { [old.Id] = old.UpdatedAtUtc };
        Assert.Throws<InvalidOperationException>(() =>
            store.SaveGroupMemoryRevision(Group, old.Answer, null, Visible(Group), Now.AddMinutes(2), captured));
        store.AnswerClarification(first.Id, "我已经退出培训。", Visible(Group), Now.AddMinutes(1));
        var updated = Assert.Single(store.ReadGroupMemoryEntries(Visible(Group)));
        Assert.True(updated.UpdatedAtUtc > old.UpdatedAtUtc);
        Assert.Throws<InvalidOperationException>(() =>
            store.SaveGroupMemoryRevision(Group, "过时草稿", null, Visible(Group), Now.AddMinutes(3), captured));

        captured[updated.Id] = updated.UpdatedAtUtc;
        store.AnswerClarification(second.Id, "我更方便在周末参加培训。", Visible(Group), Now.AddMinutes(4));
        Assert.Throws<InvalidOperationException>(() =>
            store.SaveGroupMemoryRevision(Group, updated.Answer, null, Visible(Group), Now.AddMinutes(5), captured));
        Assert.Empty(store.ReadGroupMemoryRevisions(Visible(Group)));
        Assert.Equal(2, store.ReadGroupMemoryEntries(Visible(Group)).Count);
    }

    [Fact]
    public void Identifiable_migrated_copy_of_a_mixed_body_is_hidden_until_a_clean_version_is_migrated()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var groups = Visible(Group);
        var body = store.SaveGroupMemoryRevision(Group, "这次答应负责报到。", null, groups, Now);
        Assert.True(store.CompleteKnowledgeMigration(Assert.Single(store.ReadKnowledgeMigrationInputs(groups)), [], Now));
        var archive = fixture.Archive!;
        var old = archive.ReadGroupBackgroundDocument("10001", Group, "user-memory");
        var mixed = body with
        {
            IncludedAnswers = new Dictionary<string, DateTimeOffset> { ["answer:clarification_" + new string('a', 64)] = Now }
        };
        archive.WriteGroupBackgroundDocuments("10001", Group, "user-memory", old, new Dictionary<string, string>
            { ["user-memory"] = System.Text.Json.JsonSerializer.Serialize(mixed) });
        store = fixture.Open();
        var historical = Assert.Single(store.ReadKnowledgeCards(groups));
        Assert.Equal(body.Text, historical.Text);
        Assert.False(historical.IsInUse);
        Assert.DoesNotContain(body.Text, store.BuildGroupBackgroundPrompt(groups, groups) ?? "");
        var clean = store.SaveGroupMemoryRevision(Group, "这里发布报到通知。", mixed.Version, groups, Now.AddMinutes(1));
        Assert.DoesNotContain(body.Text, store.BuildGroupBackgroundPrompt(groups, groups) ?? "");
        Assert.True(store.CompleteKnowledgeMigration(Assert.Single(store.ReadKnowledgeMigrationInputs(groups)), [], Now.AddMinutes(2)));
        Assert.Contains(clean.Text, store.BuildGroupBackgroundPrompt(groups, groups));
    }

    [Fact]
    public void Empty_body_is_an_explicit_override_instead_of_restoring_the_old_model_summary()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        SeedSummary(store, "不应重新出现的AI正文");
        var first = store.SaveGroupMemoryRevision(Group, "原用户正文", null, Visible(Group), Now);
        store.SaveGroupMemoryRevision(Group, "", first.Version, Visible(Group), Now.AddMinutes(1));
        store = fixture.Open();
        Assert.Equal("", store.ReadGroupMemoryRevisions(Visible(Group))[Group].Text);
        Assert.DoesNotContain("不应重新出现的AI正文", store.BuildGroupBackgroundPrompt(Visible(Group), Visible(Group)));
    }

    [Fact]
    public void Body_limit_is_utf8_and_invalid_text_does_not_create_a_revision()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var exact = new string('字', AcademicWorkflowStore.MaximumGroupMemoryUtf8Bytes / 3)
            + new string('x', AcademicWorkflowStore.MaximumGroupMemoryUtf8Bytes % 3);
        Assert.Equal(AcademicWorkflowStore.MaximumGroupMemoryUtf8Bytes, Encoding.UTF8.GetByteCount(exact));
        Assert.Throws<ArgumentException>(() => store.SaveGroupMemoryRevision(Group, exact + "x", null, Visible(Group), Now));
        Assert.Throws<ArgumentException>(() => store.SaveGroupMemoryRevision(Group, "bad\0text", null, Visible(Group), Now));
        Assert.Throws<EncoderFallbackException>(() => store.SaveGroupMemoryRevision(Group, "\ud800", null, Visible(Group), Now));
        Assert.Empty(store.ReadGroupMemoryRevisions(Visible(Group)));
        var saved = store.SaveGroupMemoryRevision(Group, exact, null, Visible(Group), Now);
        Assert.Equal(exact, saved.Text);
    }

    private static void SeedSummary(AcademicWorkflowStore store, string text)
    {
        var progress = new AcademicGroupBackgroundProgress(Guid.NewGuid().ToString("N"), 1, 1, 0, true);
        store.SaveGroupBackgroundProgress(Group, null, progress,
            new(Group, "合成测试群", text, [], [new("original-evidence", "原文引用不改动", Now)], 1, 1, Now, Now, Now, true));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "group-memory-revision-" + Guid.NewGuid().ToString("N") + ".db");
        internal EncryptedMessageArchive? Archive;
        internal AcademicWorkflowStore Open()
        {
            Archive?.Dispose();
            Archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            Archive.BindAccount("10001");
            return new(Archive, "10001");
        }
        internal AcademicSource Seed(string text)
        {
            var message = new CanonicalMessage(MessageIdentity.CreateStableNative(Group, "answer-original"), Group,
                "合成测试群", "30003", "合成发信人", Now, Now, Now, [new(0, MessageElementKind.Text, text)],
                new("10001", ConversationKind.Group, Group));
            using var connection = new EncryptedSqliteConnection(_path, _key);
            connection.Execute("INSERT INTO messages VALUES(?,?,?,?,?,?,?)", message.MessageId, Group, message.SenderId,
                Now.UtcTicks, StoredMessageCodec.Encode(message), text, "synthetic-group-memory-hash");
            return new(message.MessageId, Group, message.GroupDisplayName, Now);
        }
        public void Dispose()
        {
            Archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
