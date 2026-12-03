using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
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

    [Fact]
    public async Task The_old_memory_becomes_cards_checked_by_the_program_first_and_the_ai_review_second()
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

        var cards = await AcademicKnowledgeMigrator.ReadAsync(client, "gpt-6.1-terra", "high", background,
            BaseTime, CancellationToken.None);

        Assert.Equal(2, client.Requests.Count);
        // The quotes travel in the question of a knowledge reading, never as chat evidence renamed for citation.
        Assert.All(client.Requests, request =>
        {
            Assert.True(request.IsKnowledgeReading);
            Assert.Empty(request.Evidence);
            var captured = AiRequestPolicy.ValidateAndCapture(request, _ => true, code => new LocalAiException(code, code));
            Assert.True(captured.IsKnowledgeReading);
            Assert.Equal(LocalAiRequestSizer.KnowledgeReadingInstructions, LocalAiRequestSizer.BuildMessages(captured)[0].content);
        });
        Assert.Contains("今晚七点老地方集合，就是仙二201", client.Requests[0].Question, StringComparison.Ordinal);
        Assert.Contains("\"id\":\"c1\"", client.Requests[0].Question, StringComparison.Ordinal);
        var place = Assert.Single(cards, card => card.Key == "老地方");
        Assert.Equal(Group, place.GroupId);
        Assert.Equal(AcademicKnowledgeOrigin.Migration, place.Origin);
        Assert.Equal("m1", Assert.Single(place.Citations).MessageId);
        Assert.Equal(BaseTime.AddDays(-3), place.LastSeenUtc);
        Assert.Contains(cards, card => card.Key == "李老师");
        Assert.DoesNotContain(cards, card => card.Text.Contains("11月25日", StringComparison.Ordinal));
        Assert.All(cards, card => Assert.True(card.IsValid));
    }

    private const string Original = "以后作业都交到老地方，就是仙二201，助教小王负责收。";

    [Fact]
    public void An_organizing_card_passes_the_program_only_when_its_quote_is_in_the_message_with_its_key_and_no_date()
    {
        using var answer = System.Text.Json.JsonDocument.Parse("""
            [
              {"kind":"place","scope":"global","key":"老地方","text":"老地方指仙二201","evidence":"老地方，就是仙二201"},
              {"kind":"person","scope":"group","key":"小王","text":"助教小王负责收作业","evidence":"以后作业都交到老地方"},
              {"kind":"convention","scope":"group","key":null,"text":"作业 11月25日 前交","evidence":"以后作业都交到老地方"},
              {"kind":"place","scope":"group","key":"老地方","text":"老地方指仙一101","evidence":"老地方就是仙一101"},
              {"kind":"event","scope":"group","key":null,"text":"周五开会","evidence":"以后作业都交到老地方"},
              {"kind":"wording","scope":"group","key":null,"text":"两行\n文字","evidence":"以后作业都交到老地方"},
              "不是对象"
            ]
            """);
        var notice = Notice("m-1", Group);

        var proposals = AcademicNoticeExtractor.ReadKnowledge(answer.RootElement, notice).ToArray();

        Assert.Equal(new[] { true, false, false, false }, proposals.Select(proposal => proposal.Accepted));
        Assert.True(proposals[0].Global);
        Assert.Equal("老地方，就是仙二201", proposals[0].Quote);
        // A quote the program could not find leaves the message itself as what the card would cite.
        Assert.Equal(Original, proposals[3].Quote);
        var card = proposals[0].ToCard(BaseTime);
        Assert.Null(card.GroupId);
        Assert.Equal(Group, card.SourceGroupId);
        Assert.Equal(AcademicKnowledgeOrigin.Organizing, card.Origin);
        Assert.Equal(notice.Source.SentAtUtc, card.LastSeenUtc);
        Assert.True(card.IsValid);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Organizing_keeps_the_cards_that_pass_and_those_the_ai_review_approves_when_the_rule_reviews_with_ai(
        bool reviewWithAi, bool community)
    {
        var client = new ScriptedClient(Row("m1",
                """{"kind":"place","scope":"group","key":"老地方","text":"老地方指仙二201","evidence":"老地方，就是仙二201"}""",
                """{"kind":"person","scope":"group","key":"小王","text":"助教小王负责收作业","evidence":"以后作业都交到老地方"}"""),
            """[{"id":"k1","consistent":true}]""");
        var extractor = new AcademicNoticeExtractor(client, null, reviewSchedules: true);
        var notice = Notice("m-1", Group, community);

        var result = community
            ? await extractor.ExtractCommunityAsync([notice], verifyWithAi: reviewWithAi)
            : await extractor.ExtractAsync([notice], verifyWithAi: reviewWithAi);

        Assert.Equal(2, client.Requests.Count);
        var cards = AcademicExtractionResult.ProposedKnowledge(result);
        Assert.Equal(2, cards.Count);
        Assert.Contains(cards, proposal => proposal.Key == "老地方");
        Assert.Contains(cards, proposal => proposal.Key == "小王");
        Assert.Contains("knowledge", client.Requests[0].Question, StringComparison.Ordinal);
        if (reviewWithAi)
        {
            Assert.StartsWith(AcademicKnowledgeReview.Instruction, client.Requests[1].Question, StringComparison.Ordinal);
            Assert.Contains("助教小王", client.Requests[1].Question, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task An_incomplete_knowledge_review_leaves_the_notice_retryable()
    {
        var client = new ScriptedClient(Row("m1",
                """{"kind":"place","scope":"group","key":"老地方","text":"老地方指仙二201","evidence":"老地方，就是仙二201"}""",
                """{"kind":"person","scope":"group","key":"小王","text":"助教小王负责收作业","evidence":"以后作业都交到老地方"}"""),
            "not json") { Incomplete = 2 };

        await Assert.ThrowsAsync<System.IO.InvalidDataException>(() =>
            new AcademicNoticeExtractor(client).ExtractAsync([Notice("m-1", Group)], verifyWithAi: true));
    }

    [Fact]
    public async Task A_message_caught_by_a_manual_reject_rule_leaves_no_cards()
    {
        var row = Row("m1", """{"kind":"place","scope":"group","key":"老地方","text":"老地方指仙二201","evidence":"老地方，就是仙二201"}""")
            .Replace("\"disposition\":\"background\"", "\"disposition\":\"background\",\"rejected_rule_id\":\"r1\"", StringComparison.Ordinal);

        var result = await new AcademicNoticeExtractor(new ScriptedClient(row)).ExtractAsync([Notice("m-1", Group)]);

        Assert.Empty(AcademicExtractionResult.ProposedKnowledge(result));
    }

    [Fact]
    public void Saved_organizing_cards_follow_the_switch_and_wait_one_reading_per_subject()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        var groups = Visible(Group);
        store.SaveLearningAutoApply(false);
        AcademicKnowledgeProposal Proposal(string messageId, string group, string text) =>
            new(Notice(messageId, group).Source, AcademicKnowledgeKind.Place, false, "老地方", text, "老地方", true);

        Assert.Equal(1, store.SaveProposedKnowledge([Proposal("m-1", Group, "老地方指仙二201"), Proposal("m-2", Other, "老地方指图书馆")],
            groups, BaseTime));
        Assert.Equal(1, store.SaveProposedKnowledge([Proposal("m-3", Group, "老地方指仙二203")], groups, BaseTime.AddHours(1)));

        var cards = fixture.Reopen().ReadKnowledgeCards(Visible(Group, Other), includeReplaced: true);
        Assert.Equal(2, cards.Count);
        var waiting = Assert.Single(cards, card => card.Status == AcademicKnowledgeStatus.Pending);
        Assert.Equal("老地方指仙二203", waiting.Text);
        Assert.Equal(waiting.Id, Assert.Single(cards, card => card.Status == AcademicKnowledgeStatus.Replaced).ReplacedById);
        Assert.Equal("m-3", Assert.Single(waiting.Citations).MessageId);
    }

    [Fact]
    public void Taking_a_group_through_again_keeps_the_users_edit_of_their_note_card_and_does_not_bring_back_a_deleted_one()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        var groups = Visible(Group);
        store.SaveGroupBackgroundNote(Group, "作业以学委发的为准");
        Assert.True(store.CompleteKnowledgeMigration(Assert.Single(store.ReadKnowledgeMigrationInputs(groups)), [], BaseTime));
        var note = Assert.Single(store.ReadKnowledgeCards(groups));
        store.SaveUserKnowledgeCard(note.Id, note.Kind, "作业以学委和助教发的为准", null, Group, groups, BaseTime.AddHours(1));

        // The user's memory text changes, so the group is taken through again with the note as it was.
        store.SaveGroupMemoryRevision(Group, "线代群", null, groups, BaseTime.AddHours(2));
        Assert.True(store.CompleteKnowledgeMigration(Assert.Single(store.ReadKnowledgeMigrationInputs(groups)), [], BaseTime.AddHours(2)));
        var cards = store.ReadKnowledgeCards(groups);
        Assert.Equal("作业以学委和助教发的为准", Assert.Single(cards, card => card.Id == note.Id).Text);
        Assert.Contains(cards, card => card.Text == "线代群");

        store.DeleteKnowledgeCard(note.Id);
        store.SaveGroupMemoryRevision(Group, "线代群 · 习题课在周三", store.ReadGroupMemoryRevisions(groups)[Group].Version, groups,
            BaseTime.AddHours(3));
        Assert.True(store.CompleteKnowledgeMigration(Assert.Single(store.ReadKnowledgeMigrationInputs(groups)), [], BaseTime.AddHours(3)));
        Assert.DoesNotContain(fixture.Reopen().ReadKnowledgeCards(groups), card => card.Id == note.Id);
    }

    [Fact]
    public void Answers_of_different_topics_stay_on_the_question_and_are_not_promoted_during_migration()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        var groups = Visible(Group);
        var source = fixture.Seed(Group, Original, BaseTime.AddDays(-1));
        store.SaveClarificationProposals(
        [
            new AcademicClarificationProposal("my_relation", "self", "本人", "你修读这门课吗？", "决定作业是否适用。", source, Original),
            new AcademicClarificationProposal("participation", "welcomeparty", "Welcome Party", "你报名了吗？", "决定是否到场。", source, Original)
        ], groups, BaseTime);
        var questions = store.ReadClarifications(groups);
        foreach (var question in questions)
            store.AnswerClarification(question.Id, question.Topic == "my_relation" ? "我修读这门课，在二班" : "已报名", groups, BaseTime);
        store.SaveGroupBackgroundNote(Group, "群内发布活动通知。");
        Assert.True(store.CompleteKnowledgeMigration(Assert.Single(store.ReadKnowledgeMigrationInputs(groups)), [], BaseTime));
        store = fixture.Reopen();
        Assert.Single(store.ReadKnowledgeCards(groups));
        var prompt = store.BuildGroupBackgroundPrompt(groups, groups)!;
        foreach (var answered in store.ReadClarifications(groups))
        {
            Assert.Equal(source, answered.Source);
            Assert.DoesNotContain(answered.Answer!, prompt, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Legacy_automatically_created_answer_card_remains_inspectable_but_is_omitted_from_general_memory()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        var groups = Visible(Group);
        var manual = store.SaveUserKnowledgeCard(null, AcademicKnowledgeKind.Convention, "通知由学委转发。", null, Group, groups, BaseTime);
        var legacy = new AcademicKnowledgeCard("answer-historical", AcademicKnowledgeKind.MyRelation, "我参加的是第三期。", Group,
            AcademicKnowledgeOrigin.Answer, AcademicKnowledgeStatus.UserConfirmed, BaseTime, BaseTime)
        {
            Citations = [new(Group, "original-third", "第三期名单", BaseTime)]
        };
        fixture.AddHistoricalCard(legacy);
        store = fixture.Reopen();
        var preserved = Assert.Single(store.ReadKnowledgeCards(groups), card => card.Id == legacy.Id);
        Assert.Equal(legacy.Citations[0], Assert.Single(preserved.Citations));
        Assert.False(preserved.IsInUse);
        var prompt = store.BuildGroupBackgroundPrompt(groups, groups)!;
        Assert.Contains(manual.Text, prompt);
        Assert.DoesNotContain(legacy.Text, prompt);
        var query = new QqAiAssistant.Search.Authorization.QueryScope([Group], BaseTime.AddDays(-1), BaseTime.AddDays(1));
        Assert.DoesNotContain(legacy.Text, store.BuildDynamicMemoryPrompt(query, "我参加的是哪期？") ?? "");
    }

    [Fact]
    public void Historical_correction_origin_cards_remain_valid_for_deserialization()
    {
        var card = new AcademicKnowledgeCard("corr-1", AcademicKnowledgeKind.Place, "老地方指仙二201", Group,
            AcademicKnowledgeOrigin.Correction, AcademicKnowledgeStatus.Pending, BaseTime, BaseTime)
        {
            Key = "老地方"
        };

        var roundTripped = System.Text.Json.JsonSerializer.Deserialize<AcademicKnowledgeCard>(
            System.Text.Json.JsonSerializer.Serialize(card));
        Assert.NotNull(roundTripped);
        Assert.True(roundTripped!.IsValid);
        Assert.Equal(AcademicKnowledgeOrigin.Correction, roundTripped.Origin);
    }

    [Fact]
    public void Chat_routing_parses_remember_route_and_rejects_unknown_or_invalid_fields()
    {
        var parsed = QqAiAssistant.App.Services.LocalAi.ChatQuestionRouting.Parse(new(
            """{"route":"remember","answer":null,"memory_fact":"每月底提交一次实验总结","memory_kind":"convention","memory_key":null,"memory_scope":"global"}""",
            AiCompletionStatus.Completed, "stop"));
        Assert.Equal(QqAiAssistant.App.Services.LocalAi.ChatQuestionRoute.Remember, parsed.Route);
        Assert.Equal("每月底提交一次实验总结", parsed.MemoryFact);
        Assert.Equal("convention", parsed.MemoryKind);
        Assert.Null(parsed.MemoryKey);
        Assert.Equal("global", parsed.MemoryScope);

        var bare = QqAiAssistant.App.Services.LocalAi.ChatQuestionRouting.Parse(new(
            """{"route":"remember","answer":null,"memory_fact":null,"memory_kind":null,"memory_key":null,"memory_scope":null}""",
            AiCompletionStatus.Completed, "stop"));
        Assert.Equal(QqAiAssistant.App.Services.LocalAi.ChatQuestionRoute.Remember, bare.Route);
        Assert.Null(bare.MemoryFact);

        var badKind = QqAiAssistant.App.Services.LocalAi.ChatQuestionRouting.Parse(new(
            """{"route":"remember","memory_fact":"测试","memory_kind":"invalid"}""",
            AiCompletionStatus.Completed, "stop"));
        Assert.Equal(QqAiAssistant.App.Services.LocalAi.ChatQuestionRoute.Full, badKind.Route);

        var extra = QqAiAssistant.App.Services.LocalAi.ChatQuestionRouting.Parse(new(
            """{"route":"remember","memory_fact":"测试","extra":"1"}""",
            AiCompletionStatus.Completed, "stop"));
        Assert.Equal(QqAiAssistant.App.Services.LocalAi.ChatQuestionRoute.Full, extra.Route);
    }

    [Fact]
    public async Task Knowledge_review_uses_default_output_token_budget()
    {
        var client = new ScriptedClient("""[{"id":"k1","consistent":true}]""");
        var (approved, _) = await AcademicKnowledgeReview.ReviewAsync(client, "gpt-6.1-terra", "medium",
            [new AcademicKnowledgeReview.Claim("老地方指仙二201", "老地方", "周三老地方见")], CancellationToken.None);

        Assert.Contains(0, approved);
        Assert.Equal(QqAiAssistant.App.Services.AiQuestionBudgetSettings.DefaultMaximumOutputTokens,
            Assert.Single(client.Requests).MaximumOutputTokens);
    }

    [Theory]
    [InlineData("""[{"id":"k1","consistent":true},{"id":"k2","consistent":false}]""")]
    [InlineData("""[{"id":"k1","consistent":true},{"id":"k2","consistent":false},{"consistent":true,"id":"k1"}]""")]
    public async Task Knowledge_review_counts_identical_verdicts_once(string reply)
    {
        var client = new ScriptedClient(reply);
        var (approved, _) = await AcademicKnowledgeReview.ReviewAsync(client, "gpt-6.1-terra", "medium",
            KnowledgeReviewClaims, CancellationToken.None);

        Assert.Equal(0, Assert.Single(approved));
        var request = Assert.Single(client.Requests);
        Assert.Contains(KnowledgeReviewClaims[0].Original, request.Question, StringComparison.Ordinal);
        Assert.Contains(KnowledgeReviewClaims[1].Original, request.Question, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""[{"id":"k1","consistent":true},{"id":"k1","consistent":true}]""")]
    [InlineData("""[{"id":"k1","consistent":true},{"id":"k1","consistent":false},{"id":"k1","consistent":true},{"id":"k2","consistent":false}]""")]
    [InlineData("""[{"id":"k1","consistent":true},{"id":"k2","consistent":false},{"id":"k3","consistent":true}]""")]
    [InlineData("""[{"id":"k1","consistent":false,"consistent":true},{"id":"k2","consistent":false}]""")]
    public async Task Knowledge_review_rejects_missing_ambiguous_or_out_of_scope_verdicts(string reply)
    {
        var client = new ScriptedClient(reply);

        await Assert.ThrowsAsync<InvalidDataException>(() => AcademicKnowledgeReview.ReviewAsync(client, "gpt-6.1-terra", "medium",
            KnowledgeReviewClaims, CancellationToken.None));
    }

    private static readonly AcademicKnowledgeReview.Claim[] KnowledgeReviewClaims =
    [
        new("老地方指仙二201", "老地方", "平时说的老地方就是仙二201"),
        new("答案都要打印", null, "这周请打印答案")
    ];

    [Theory]
    [InlineData("老地方就是仙二201", (int)AcademicKnowledgeKind.Place, "老地方")]
    [InlineData("DDL 指截止时间", (int)AcademicKnowledgeKind.Wording, "DDL")]
    [InlineData("李老师负责收作业", (int)AcademicKnowledgeKind.Person, null)]
    [InlineData("我是二班的学委", (int)AcademicKnowledgeKind.MyRelation, null)]
    [InlineData("作业一律交纸质版", (int)AcademicKnowledgeKind.Convention, null)]
    public void A_stated_fact_gets_a_first_guess_at_its_kind_and_the_phrase_it_explains(string text, int kind, string? key)
    {
        var (readKind, readKey) = AcademicKnowledgeText.ReadStatement(text);
        Assert.Equal((AcademicKnowledgeKind)kind, readKind);
        Assert.Equal(key, readKey);
    }

    [Fact]
    public void The_drawer_lists_a_groups_cards_in_use_read_only()
    {
        var rows = new System.Collections.ObjectModel.ObservableCollection<QqAiAssistant.App.Presentation.AcademicDrawer.GroupBackgroundRow>();
        var snapshot = new QqAiAssistant.App.Presentation.AcademicDrawerSnapshot(null, [], "", false)
        {
            AllVisibleGroups = [new QqAiAssistant.App.Presentation.AcademicDrawerGroup(Group, "线代群")],
            KnowledgeCards =
            [
                Model("老地方指仙二201", "老地方", Group) with { Status = AcademicKnowledgeStatus.UserWritten },
                Model("老地方指仙二203", "老地方", Group) with { Status = AcademicKnowledgeStatus.Pending },
                Model("DDL 指截止时间", "DDL", null)
            ]
        };

        QqAiAssistant.App.Presentation.AcademicDrawer.SynchronizeGroupBackgroundRows(rows, snapshot);

        Assert.Equal(new[] { "地点 · 老地方指仙二201" }, Assert.Single(rows).Knowledge);
    }

    private static AcademicNotice Notice(string messageId, string group, bool community = false) =>
        new(new AcademicSource(messageId, group, "线代群", BaseTime.AddDays(-1), IsCommunity: community), Original, "王老师");

    private static string Row(string source, params string[] knowledge) =>
        "[{\"source\":\"" + source + "\",\"disposition\":\"background\",\"decision_reason\":\"说明交作业的地方。\",\"items\":[]," +
        "\"knowledge\":[" + string.Join(",", knowledge) + "]}]";

    private static HashSet<string> Visible(params string[] groups) => new(groups, StringComparer.Ordinal);

    private static AcademicKnowledgeCard Model(string text, string? key, string? group, DateTimeOffset? seen = null) =>
        new(Guid.NewGuid().ToString("N"), AcademicKnowledgeKind.Place, text, group, AcademicKnowledgeOrigin.Migration,
            AcademicKnowledgeStatus.ModelProposed, BaseTime, seen ?? BaseTime)
        { Key = key, SourceGroupId = group is null ? Group : null };

    private sealed class ScriptedClient(params string[] replies) : ILocalAiClient
    {
        public List<AiRequest> Requests { get; } = [];
        /// <summary>The 1-based number of the request answered as incomplete, if any.</summary>
        public int Incomplete { get; init; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6.1-terra")]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new AiCompletion(replies[Requests.Count - 1],
                Requests.Count == Incomplete ? AiCompletionStatus.Incomplete : AiCompletionStatus.Completed, "stop"));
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

        /// <summary>Puts one synthetic group message into the archive, as questions must quote a stored message.</summary>
        internal AcademicSource Seed(string group, string text, DateTimeOffset sentAt)
        {
            Open();
            var message = new CanonicalMessage(MessageIdentity.CreateStableNative(group, "knowledge-original"), group,
                "线代群", "30009", "合成发信人", sentAt, sentAt, sentAt, [new(0, MessageElementKind.Text, text)],
                new("10001", ConversationKind.Group, group));
            using (var connection = new EncryptedSqliteConnection(_path, _key))
                connection.Execute("INSERT INTO messages VALUES(?,?,?,?,?,?,?)", message.MessageId, group, message.SenderId,
                    sentAt.UtcTicks, StoredMessageCodec.Encode(message), text, "synthetic-knowledge-hash");
            return new(message.MessageId, group, "线代群", sentAt);
        }

        internal AcademicWorkflowStore Reopen()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return new AcademicWorkflowStore(_archive, "10001");
        }

        internal void AddHistoricalCard(AcademicKnowledgeCard card)
        {
            var (previous, _) = _archive!.ReadAcademicWorkflowState("10001");
            var state = System.Text.Json.Nodes.JsonNode.Parse(previous!)!.AsObject();
            state["KnowledgeCards"]!.AsArray().Add(System.Text.Json.JsonSerializer.SerializeToNode(card));
            _archive.WriteAcademicWorkflowState("10001", previous, state.ToJsonString(), [], []);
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
