using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Knowledge cards: storage, conflict rules, migration of the old group memory and their use in prompts (synthetic data).</summary>
public sealed class AcademicKnowledgeCardsTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 21, 10, 0, 0, TimeSpan.Zero);
    private const string Group = "30001";
    private const string Other = "30002";

    [Theory]
    [InlineData("老地方 = 仙二201", false)]
    [InlineData("每周三习题课在仙二201", false)]
    [InlineData("周三的习题课由张同学点名", false)]
    [InlineData("作业 11月25日 截止", true)]
    [InlineData("明天交到教学立方", true)]
    [InlineData("下周三改到仙二203", true)]
    [InlineData("11.25 前提交", true)]
    public void A_card_naming_a_specific_date_is_told_apart_from_a_standing_pattern(string text, bool specific) =>
        Assert.Equal(specific, AcademicNoticeExtractor.MentionsSpecificDate(text));

    [Fact]
    public void The_users_cards_round_trip_and_stay_within_the_visible_groups()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        var groups = Visible(Group);
        var place = store.SaveUserKnowledgeCard(null, AcademicKnowledgeKind.Place, "老地方 = 仙二201", "老地方", Group, groups, BaseTime);
        var wording = store.SaveUserKnowledgeCard(null, AcademicKnowledgeKind.Wording, "DDL 指截止时间", "DDL", null, groups, BaseTime);
        Assert.Throws<InvalidOperationException>(() =>
            store.SaveUserKnowledgeCard(null, AcademicKnowledgeKind.Place, "图书馆", null, Other, groups, BaseTime));

        store = fixture.Reopen();
        var saved = store.ReadKnowledgeCards(groups);
        Assert.Equal(2, saved.Count);
        Assert.Contains(saved, card => card.Id == wording.Id && card.GroupId is null && card.Status == AcademicKnowledgeStatus.UserWritten);
        Assert.Single(store.ReadKnowledgeCards(Visible(Other)));
        store.SaveUserKnowledgeCard(place.Id, AcademicKnowledgeKind.Place, "老地方 = 仙二203", "老地方", Group, groups, BaseTime.AddHours(1));
        Assert.Equal("老地方 = 仙二203", Assert.Single(store.ReadKnowledgeCards(groups), card => card.Id == place.Id).Text);
        store.DeleteKnowledgeCard(place.Id);
        Assert.Equal(wording.Id, Assert.Single(fixture.Reopen().ReadKnowledgeCards(groups)).Id);
    }

    [Fact]
    public void Taking_a_group_through_keeps_the_users_note_and_never_overwrites_the_users_card()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        var groups = Visible(Group);
        store.SaveGroupBackgroundNote(Group, "这个群的作业以学委发的为准");
        var users = store.SaveUserKnowledgeCard(null, AcademicKnowledgeKind.Place, "老地方 = 仙二201", "老地方", Group, groups, BaseTime);
        var input = Assert.Single(store.ReadKnowledgeMigrationInputs(groups));

        Assert.True(store.CompleteKnowledgeMigration(input,
            [Model("老地方 = 仙二203", "老地方", Group), Model("张同学是助教", "张同学", Group), Model("张同学是助教", "张同学", Group)],
            BaseTime));

        store = fixture.Reopen();
        Assert.Empty(store.ReadKnowledgeMigrationInputs(groups));
        var cards = store.ReadKnowledgeCards(groups);
        Assert.Contains(cards, card => card.Origin == AcademicKnowledgeOrigin.Migration &&
            card.Status == AcademicKnowledgeStatus.UserWritten && card.Text == "这个群的作业以学委发的为准");
        Assert.Equal("老地方 = 仙二201", Assert.Single(cards, card => card.Id == users.Id).Text);
        Assert.Equal(users.Id, Assert.Single(cards, card => card.Status == AcademicKnowledgeStatus.Pending).ConflictsWithId);
        Assert.Single(cards, card => card.Text == "张同学是助教" && card.Status == AcademicKnowledgeStatus.ModelProposed);
    }

    [Fact]
    public void A_newer_reading_replaces_a_model_card_or_waits_for_the_user_when_each_rule_is_confirmed()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        var groups = Visible(Group);
        store.SaveGroupBackgroundNote(Group, "说明一");
        Assert.True(store.CompleteKnowledgeMigration(Assert.Single(store.ReadKnowledgeMigrationInputs(groups)),
            [Model("张同学是助教", "张同学", Group)], BaseTime));

        store.SaveGroupBackgroundNote(Group, "说明二");
        Assert.True(store.CompleteKnowledgeMigration(Assert.Single(store.ReadKnowledgeMigrationInputs(groups)),
            [Model("张同学是课代表", "张同学", Group)], BaseTime.AddDays(1)));
        var replaced = Assert.Single(store.ReadKnowledgeCards(groups, includeReplaced: true),
            card => card.Status == AcademicKnowledgeStatus.Replaced);
        Assert.Equal("张同学是助教", replaced.Text);
        var current = Assert.Single(store.ReadKnowledgeCards(groups), card => card.Key == "张同学");
        Assert.Equal(current.Id, replaced.ReplacedById);

        store.SaveLearningAutoApply(false);
        store.SaveGroupBackgroundNote(Group, "说明三");
        Assert.True(store.CompleteKnowledgeMigration(Assert.Single(store.ReadKnowledgeMigrationInputs(groups)),
            [Model("张同学是学委", "张同学", Group)], BaseTime.AddDays(2)));
        var pending = Assert.Single(store.ReadKnowledgeCards(groups), card => card.Status == AcademicKnowledgeStatus.Pending);
        Assert.Equal(AcademicKnowledgeStatus.ModelProposed, store.ReadKnowledgeCards(groups).Single(card => card.Id == current.Id).Status);

        store.ConfirmKnowledgeCard(pending.Id, BaseTime.AddDays(3));
        var cards = fixture.Reopen().ReadKnowledgeCards(groups, includeReplaced: true);
        Assert.Equal(AcademicKnowledgeStatus.UserConfirmed, cards.Single(card => card.Id == pending.Id).Status);
        Assert.Equal(AcademicKnowledgeStatus.Replaced, cards.Single(card => card.Id == current.Id).Status);
    }

    [Fact]
    public void A_group_taken_through_is_described_by_its_cards_with_its_own_key_over_the_every_group_card()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        var groups = Visible(Group);
        store.SaveGroupBackgroundNote(Group, "作业以学委发的为准");
        Assert.True(store.CompleteKnowledgeMigration(Assert.Single(store.ReadKnowledgeMigrationInputs(groups)),
        [
            Model("老地方 = 仙二201", "老地方", Group, BaseTime.AddDays(-30)),
            Model("老地方 = 图书馆", "老地方", null),
            Model("DDL 指截止时间", "DDL", null),
            Model("张同学是助教", "张同学", Group, BaseTime)
        ], BaseTime));

        var prompt = store.BuildGroupBackgroundPrompt(groups, groups, matchText: "今晚老地方见")!;

        Assert.Contains("knowledge_card", prompt, StringComparison.Ordinal);
        Assert.Contains("仙二201", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("图书馆", prompt, StringComparison.Ordinal);
        Assert.Contains("DDL 指截止时间", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("\"user_group_note\"", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("recent_group_context", prompt, StringComparison.Ordinal);
        // The user's card first, then the card whose key is in the message, then the most recently seen.
        Assert.True(prompt.IndexOf("学委", StringComparison.Ordinal) < prompt.IndexOf("仙二201", StringComparison.Ordinal));
        Assert.True(prompt.IndexOf("仙二201", StringComparison.Ordinal) < prompt.IndexOf("张同学是助教", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_old_memory_becomes_cards_checked_by_the_program_first_and_the_ai_review_second(bool reviewWithAi)
    {
        var background = new AcademicGroupBackground(Group, "线代群", "群记忆正文", [],
        [
            new AcademicGroupBackgroundCitation("m1", "今晚七点老地方集合，就是仙二201", BaseTime.AddDays(-3)),
            new AcademicGroupBackgroundCitation("m2", "作业交给张同学", BaseTime.AddDays(-2))
        ], 10, 10, null, null, BaseTime, true);
        var client = new ScriptedClient(
            """
            [{"kind":"place","scope":"group","key":"老地方","text":"老地方 = 仙二201","citation":"c1"},
             {"kind":"person","scope":"group","key":"李老师","text":"李老师负责收作业","citation":"c2"},
             {"kind":"convention","scope":"global","key":null,"text":"作业 11月25日 截止","citation":"c2"},
             {"kind":"person","scope":"group","key":null,"text":"张同学负责收作业","citation":"c9"}]
            """,
            """[{"id":"k1","consistent":true},{"id":"k2","consistent":false}]""");

        var cards = await AcademicKnowledgeMigrator.ReadAsync(client, "gpt-6.1-terra", "high", background, reviewWithAi,
            BaseTime, CancellationToken.None);

        Assert.Equal(reviewWithAi ? 2 : 1, client.Requests.Count);
        var place = Assert.Single(cards, card => card.Key == "老地方");
        Assert.Equal(Group, place.GroupId);
        Assert.Equal(AcademicKnowledgeOrigin.Migration, place.Origin);
        Assert.Equal("m1", Assert.Single(place.Citations).MessageId);
        Assert.Equal(BaseTime.AddDays(-3), place.LastSeenUtc);
        Assert.Equal(reviewWithAi, cards.Any(card => card.Key == "李老师"));
        Assert.DoesNotContain(cards, card => card.Text.Contains("11月25日", StringComparison.Ordinal));
        Assert.All(cards, card => Assert.True(card.IsValid));
    }

    private static HashSet<string> Visible(params string[] groups) => new(groups, StringComparer.Ordinal);

    private static AcademicKnowledgeCard Model(string text, string? key, string? group, DateTimeOffset? seen = null) =>
        new(Guid.NewGuid().ToString("N"), AcademicKnowledgeKind.Place, text, group, AcademicKnowledgeOrigin.Migration,
            AcademicKnowledgeStatus.ModelProposed, BaseTime, seen ?? BaseTime)
        { Key = key, SourceGroupId = group is null ? Group : null };

    private sealed class ScriptedClient(params string[] replies) : ILocalAiClient
    {
        public List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6.1-terra")]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new AiCompletion(replies[Requests.Count - 1], AiCompletionStatus.Completed, "stop"));
        }
    }

    private sealed class TestArchive : IDisposable
    {
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"arior-knowledge-{Guid.NewGuid():N}.db");
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private EncryptedMessageArchive? _archive;

        internal AcademicWorkflowStore Open()
        {
            _archive ??= EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return new AcademicWorkflowStore(_archive, "10001");
        }

        internal AcademicWorkflowStore Reopen()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return new AcademicWorkflowStore(_archive, "10001");
        }

        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                if (File.Exists(_path + suffix)) File.Delete(_path + suffix);
        }
    }
}
