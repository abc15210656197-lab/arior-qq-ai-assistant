using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicClarificationStoreTests
{
    private const string Group = "20002";
    private const string Other = "20003";
    private static readonly DateTimeOffset Time = new(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
    private static HashSet<string> Groups(params string[] ids) => ids.ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void A_question_still_proposed_in_the_same_result_vetoes_its_resolution()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = fixture.Seed(Group, "请已报名的同学填写资料。", "conflicting-resolution");
        var proposal = Proposal(source);
        store.SaveClarificationProposals([proposal], Groups(Group), Time);
        var question = Assert.Single(store.ReadClarifications(Groups(Group)));
        var resolution = new AcademicClarificationResolution(question.Id, "不再需要回答。", source, question.Quote);
        Assert.Equal(0, store.SaveClarificationResolutions([resolution], Groups(Group), [source], Time.AddMinutes(1),
            [proposal with { Question = "你是否报名了这次活动？" }]));
        Assert.Equal(AcademicClarificationStatus.Pending, Assert.Single(store.ReadClarifications(Groups(Group))).Status);
        Assert.Equal(1, store.SaveClarificationResolutions([resolution], Groups(Group), [source], Time.AddMinutes(2), []));
    }

    [Fact]
    public void Explicit_same_source_resolution_closes_only_existing_pending_and_preserves_user_answers()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = fixture.Seed(Group, "请已报名的同学填写资料。", "resolved");
        store.SaveClarificationProposals([Proposal(source), Proposal(source) with { SubjectKey = "answered" },
            Proposal(source) with { SubjectKey = "dismissed" }], Groups(Group), Time);
        var original = store.ReadClarifications(Groups(Group));
        var pending = original.Single(question => question.SubjectKey == "self");
        var answered = original.Single(question => question.SubjectKey == "answered");
        var dismissed = original.Single(question => question.SubjectKey == "dismissed");
        store.AnswerClarification(answered.Id, "用户亲自填写的答案", Groups(Group), Time.AddMinutes(1));
        store.DismissClarification(dismissed.Id, Groups(Group), Time.AddMinutes(1));

        Assert.Equal(1, store.SaveClarificationResolutions(original.Select(question =>
            new AcademicClarificationResolution(question.Id, "原文已明确限定对象，无需回答。", source, question.Quote)).ToArray(),
            Groups(Group), [source], Time.AddMinutes(2)));
        var restored = fixture.Open();
        var saved = restored.ReadClarifications(Groups(Group));
        var resolved = saved.Single(question => question.Id == pending.Id);
        Assert.Equal(AcademicClarificationStatus.Resolved, resolved.Status);
        Assert.Null(resolved.Answer);
        Assert.Equal(pending.Question, resolved.Question);
        Assert.Equal(pending.Quote, resolved.Quote);
        Assert.Equal(AcademicClarificationStatus.Answered, saved.Single(question => question.Id == answered.Id).Status);
        Assert.Equal("用户亲自填写的答案", saved.Single(question => question.Id == answered.Id).Answer);
        Assert.Equal(AcademicClarificationStatus.Dismissed, saved.Single(question => question.Id == dismissed.Id).Status);
        Assert.Equal(0, restored.SaveClarificationProposals([Proposal(source)], Groups(Group), Time.AddMinutes(3)));
        Assert.Contains("\"status\":\"resolved\"", restored.BuildClarificationPrompt(Groups(Group), Groups(Group)));
        restored.AnswerClarification(pending.Id, "收起后仍可主动补充。", Groups(Group), Time.AddMinutes(3));
        Assert.Equal("收起后仍可主动补充。", restored.ReadClarifications(Groups(Group)).Single(question => question.Id == pending.Id).Answer);
    }

    [Fact]
    public void Missing_acceptance_wrong_source_or_quote_and_empty_results_never_close_pending_questions()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = fixture.Seed(Group, "请已报名的同学填写资料。", "pending");
        var otherMessage = fixture.Seed(Group, "请已报名的同学填写资料。", "same-group-other-message");
        var otherGroup = fixture.Seed(Other, "请已报名的同学填写资料。", "other-group");
        store.SaveClarificationProposals([Proposal(source)], Groups(Group), Time);
        var question = Assert.Single(store.ReadClarifications(Groups(Group)));
        var resolution = new AcademicClarificationResolution(question.Id, "已解决", source, question.Quote);
        Assert.Equal(0, store.SaveClarificationResolutions([], Groups(Group), [source], Time.AddMinutes(1)));
        Assert.Equal(0, store.SaveClarificationResolutions([resolution], Groups(Group), [], Time.AddMinutes(1)));
        Assert.Equal(0, store.SaveClarificationResolutions([resolution], Groups(Other), [source], Time.AddMinutes(1)));
        Assert.Equal(0, store.SaveClarificationResolutions([resolution with { Source = otherMessage }, resolution with { Source = otherGroup },
            resolution with { Quote = "伪造的原句" }, resolution with { Reason = "" }, resolution with { QuestionId = "missing" }],
            Groups(Group, Other), [source, otherMessage, otherGroup], Time.AddMinutes(1)));
        var unchanged = Assert.Single(fixture.Open().ReadClarifications(Groups(Group)));
        Assert.Equal(AcademicClarificationStatus.Pending, unchanged.Status);
        Assert.Equal(question.UpdatedAtUtc, unchanged.UpdatedAtUtc);
        Assert.Null(unchanged.Answer);
    }

    [Fact]
    public void Registry_budget_omission_does_not_authorize_a_resolution_even_if_the_id_is_known()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = fixture.Seed(Group, "请已报名的同学填写资料。", "budget");
        store.SaveClarificationProposals([Proposal(source)], Groups(Group), Time);
        var question = Assert.Single(store.ReadClarifications(Groups(Group)));
        var full = store.BuildClarificationPrompt(Groups(Group), Groups(Group))!;
        Assert.Contains(question.Id, full);
        var headingBytes = Encoding.UTF8.GetByteCount(full.Split('\n')[0] + "\n");
        var limited = store.BuildClarificationPrompt(Groups(Group), Groups(Group), headingBytes + 256)!;
        Assert.DoesNotContain(question.Id, limited);
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new[]
            { new { resolve_question_id = question.Id, reason = "已解决", evidence = question.Quote } }));
        Assert.Empty(AcademicNoticeExtractor.ReadClarificationResolutions(json.RootElement,
            new(source, question.Quote), limited));
        Assert.Single(AcademicNoticeExtractor.ReadClarificationResolutions(json.RootElement,
            new(source, question.Quote), full));
    }

    [Fact]
    public void Apply_batch_returns_only_current_jobs_and_stale_results_cannot_authorize_resolution()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Time.AddHours(-1));
        var source = fixture.Seed(Group, "请已报名的同学填写资料。", "acceptance");
        store.SaveClarificationProposals([Proposal(source)], Groups(Group), Time);
        Assert.True(store.Enqueue(source));
        var job = Assert.Single(store.GetDueJobs(Time.AddMinutes(1), 10));
        Assert.Equal(source, Assert.Single(store.ApplyBatch([(job, [])], Time.AddMinutes(1))));
        var stale = store.ApplyBatch([(job, [])], Time.AddMinutes(2));
        Assert.Empty(stale);
        var question = Assert.Single(store.ReadClarifications(Groups(Group)));
        Assert.Equal(0, store.SaveClarificationResolutions([new(question.Id, "已解决", source, question.Quote)],
            Groups(Group), stale, Time.AddMinutes(2)));
        Assert.Equal(AcademicClarificationStatus.Pending, Assert.Single(store.ReadClarifications(Groups(Group))).Status);
    }

    [Fact]
    public void Resummary_rejects_stale_targets_and_authorization_before_accepting_resolution_sources()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.Enable([Group], Time.AddHours(-1));
        var source = fixture.Seed(Group, "请已报名的同学填写资料。", "resummary-acceptance");
        var candidate = new AcademicCandidate("填写资料", AcademicItemKind.Task, "请已报名的同学填写资料。");
        store.Enqueue(source);
        store.Apply(Assert.Single(store.GetDueJobs(Time.AddMinutes(1), 10)), [candidate], Time.AddMinutes(1));
        var version = store.Snapshot().AuthorizationVersion;
        store.StartResummary(version);
        var target = Assert.Single(store.GetResummaryBatch(Groups(Group), version, 10).Targets);
        Assert.Empty(store.ApplyResummaryBatch([(target, candidate)], version + 1));
        store.SaveManual(target.Original.Id, candidate with { Title = "用户亲自修改的事项" });
        Assert.Empty(store.ApplyResummaryBatch([(target, candidate)], version));
    }

    [Fact]
    public void Choice_options_survive_reopen_and_never_replace_a_free_text_confirmed_answer()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = fixture.Seed(Group, "请已报名的同学填写资料。", "choices");
        var options = new[] { " 已报名并获通过 ", "尚未报名本次活动", "暂不确定" };
        Assert.Equal(1, store.SaveClarificationProposals([Proposal(source) with { Options = options }], Groups(Group), Time));
        options[0] = "外部修改不应改变已保存内容";
        store = fixture.Open();
        var question = Assert.Single(store.ReadClarifications(Groups(Group)));
        Assert.Equal(new[] { "已报名并获通过", "尚未报名本次活动", "暂不确定" }, question.Options);
        Assert.Null(question.Answer);
        var prompt = store.BuildClarificationPrompt(Groups(Group), Groups(Group));
        Assert.DoesNotContain("\"user_confirmed_answer\"", prompt);
        Assert.DoesNotContain("已报名并获通过", prompt);
        const string answer = "我叫姜亦铭；报名名单尚未核实，请先核对图片。";
        store.AnswerClarification(question.Id, answer, Groups(Group), Time.AddMinutes(1));
        Assert.Equal(0, store.SaveClarificationProposals([Proposal(source) with { Options = ["已报名", "未报名"] }],
            Groups(Group), Time.AddMinutes(2)));

        store = fixture.Open();
        var saved = Assert.Single(store.ReadClarifications(Groups(Group)));
        Assert.Equal(answer, saved.Answer);
        Assert.Equal(question.Options, saved.Options);
        Assert.DoesNotContain(answer, store.BuildClarificationPrompt(Groups(Group), Groups(Group)));
        store.Enable([Group], Time.AddHours(-1));
        var activity = store.BuildActivityClarificationContext(new(source, question.Quote), Groups(Group));
        Assert.Contains(answer, activity);
        Assert.DoesNotContain("已报名并获通过", activity);
    }

    [Fact]
    public void Legacy_questions_without_options_keep_their_answers_and_new_invalid_options_allow_free_text()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = fixture.Seed(Group, "请已报名的同学填写资料。", "legacy-choices");
        Assert.Equal(1, store.SaveClarificationProposals([Proposal(source) with { Options = ["Ａ", "a"] }], Groups(Group), Time));
        var question = Assert.Single(store.ReadClarifications(Groups(Group)));
        Assert.Empty(question.Options);
        store.AnswerClarification(question.Id, "这是已有的自由回答。", Groups(Group), Time.AddMinutes(1));
        var before = fixture.Archive!.ReadAcademicClarificationState("10001")!;
        var legacy = JsonNode.Parse(before)!.AsArray();
        legacy[0]!.AsObject().Remove("Options");
        fixture.Archive.WriteAcademicClarificationState("10001", before, legacy.ToJsonString());

        var restored = Assert.Single(fixture.Open().ReadClarifications(Groups(Group)));

        Assert.Empty(restored.Options);
        Assert.Equal("这是已有的自由回答。", restored.Answer);
        Assert.Equal(AcademicClarificationStatus.Answered, restored.Status);
    }

    [Fact]
    public void Proposals_require_the_exact_authorized_source_and_invalid_entries_do_not_discard_valid_questions()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = fixture.Seed(Group, "请已报名的同学填写资料。", "source");
        var otherSource = fixture.Seed(Other, "请班委填写资料。", "outside");
        var valid = Proposal(source);
        var added = store.SaveClarificationProposals([
            valid with { Quote = "原文中没有这句话" },
            valid with { Question = new string('问', 601) },
            valid with { Source = otherSource, Quote = "请班委填写资料。" },
            valid with { Source = source with { SentAtUtc = Time.AddSeconds(1) } },
            valid with { Source = source with { MessageId = "missing-message" } },
            valid with { SubjectKey = "\uD800" },
            valid with { Source = null! },
            valid
        ], Groups(Group), Time.AddMinutes(1));

        Assert.Equal(1, added);
        var question = Assert.Single(store.ReadClarifications(Groups(Group)));
        Assert.Equal(AcademicClarificationStatus.Pending, question.Status);
        Assert.Null(question.Answer);
        Assert.Equal(source.MessageId, question.Source.MessageId);
        Assert.Equal(valid.Quote, question.Quote);
        Assert.Empty(store.ReadClarifications(Groups(Other)));
        var prompt = store.BuildClarificationPrompt(Groups(Group), Groups(Group));
        Assert.Contains("\"question_registry\"", prompt);
        Assert.DoesNotContain("\"user_confirmed_answer\"", prompt);
    }

    [Fact]
    public void Identity_deduplication_keeps_pending_wording_and_source_stable_for_in_progress_answer_drafts()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = fixture.Seed(Group, "请已报名的同学填写资料。", "first");
        var other = fixture.Seed(Other, "请已报名的同学填写资料。", "same-question-other-group");
        var newer = fixture.Seed(Group, "请参加新活动的同学登记。", "newer-source");
        Assert.Equal(2, store.SaveClarificationProposals([Proposal(source), Proposal(other)], Groups(Group, Other), Time));
        var first = Assert.Single(store.ReadClarifications(Groups(Group)));
        var revised = Proposal(newer) with { Topic = " MY_RELATION ", SubjectKey = "ＳＥＬＦ",
            Question = "你已经报名这个活动了吗？", Quote = "请参加新活动的同学登记。" };

        Assert.Equal(0, store.SaveClarificationProposals([revised], Groups(Group), Time.AddMinutes(1)));

        var updated = Assert.Single(store.ReadClarifications(Groups(Group)));
        Assert.Equal(first.Id, updated.Id);
        Assert.Equal(first.CreatedAtUtc, updated.CreatedAtUtc);
        Assert.Equal(first.Question, updated.Question);
        Assert.Equal(first.Source, updated.Source);
        Assert.Equal(first.Quote, updated.Quote);
        Assert.Equal(Time, updated.UpdatedAtUtc);
        Assert.NotEqual(updated.Id, Assert.Single(store.ReadClarifications(Groups(Other))).Id);
    }

    [Fact]
    public void Answered_questions_survive_reopen_and_generated_background_cleanup_and_are_not_asked_again()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = fixture.Seed(Group, "请已报名的同学填写资料。", "answered");
        store.SaveClarificationProposals([Proposal(source)], Groups(Group), Time);
        var question = Assert.Single(store.ReadClarifications(Groups(Group)));
        store.AnswerClarification(question.Id, "我尚未报名，只关注公开活动。", Groups(Group), Time.AddMinutes(1));
        store.SaveGroupBackgroundNote(Group, "这是用户确认的群背景。");
        var before = fixture.Archive!.ReadAcademicClarificationState("10001");

        store.ClearGeneratedGroupBackgrounds();
        Assert.Equal(before, fixture.Archive.ReadAcademicClarificationState("10001"));
        store = fixture.Open();
        Assert.Equal(0, store.SaveClarificationProposals([Proposal(source) with { Question = "请再次确认是否报名？" }], Groups(Group), Time.AddMinutes(2)));

        var answered = Assert.Single(store.ReadClarifications(Groups(Group)));
        Assert.Equal(AcademicClarificationStatus.Answered, answered.Status);
        Assert.Equal("我尚未报名，只关注公开活动。", answered.Answer);
        Assert.Equal(question.Question, answered.Question);
        Assert.Equal("这是用户确认的群背景。", store.ReadGroupBackgroundNotes(Groups(Group))[Group]);
        var prompt = store.BuildClarificationPrompt(Groups(Group), Groups(Group));
        Assert.Contains("\"status\":\"answered\"", prompt);
        Assert.DoesNotContain(answered.Answer!, prompt);
        store.Enable([Group], Time.AddHours(-1));
        var activity = store.BuildActivityClarificationContext(new(source, question.Quote), Groups(Group));
        Assert.Contains(answered.Answer!, activity);
        Assert.Contains(question.Quote, activity);
    }

    [Fact]
    public void Dismissed_questions_stay_dismissed_and_explicit_answers_can_be_corrected_without_silent_truncation()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = fixture.Seed(Group, "请已报名的同学填写资料。", "dismissed");
        store.SaveClarificationProposals([Proposal(source)], Groups(Group), Time);
        var id = Assert.Single(store.ReadClarifications(Groups(Group))).Id;
        store.DismissClarification(id, Groups(Group), Time.AddMinutes(1));
        Assert.Equal(0, store.SaveClarificationProposals([Proposal(source)], Groups(Group), Time.AddMinutes(2)));
        Assert.Equal(AcademicClarificationStatus.Dismissed, Assert.Single(store.ReadClarifications(Groups(Group))).Status);
        var dismissedPrompt = store.BuildClarificationPrompt(Groups(Group), Groups(Group));
        Assert.Contains("\"status\":\"dismissed\"", dismissedPrompt);
        Assert.DoesNotContain("\"user_confirmed_answer\"", dismissedPrompt);

        var fullAnswer = new string('答', AcademicWorkflowStore.MaximumClarificationAnswerCharacters);
        store.AnswerClarification(id, fullAnswer, Groups(Group), Time.AddMinutes(3));
        Assert.Equal(fullAnswer, Assert.Single(store.ReadClarifications(Groups(Group))).Answer);
        Assert.Throws<ArgumentException>(() => store.AnswerClarification(id, fullAnswer + "答", Groups(Group), Time.AddMinutes(4)));
        Assert.Throws<ArgumentException>(() => store.AnswerClarification(id, " ", Groups(Group), Time.AddMinutes(4)));
        Assert.Throws<ArgumentException>(() => store.AnswerClarification(id, "坏\0字符", Groups(Group), Time.AddMinutes(4)));
        Assert.Throws<ArgumentException>(() => store.AnswerClarification(id, "\uD800", Groups(Group), Time.AddMinutes(4)));
        Assert.Equal(fullAnswer, Assert.Single(store.ReadClarifications(Groups(Group))).Answer);

        store.AnswerClarification(id, "更正：已经报名。\n只参加周末活动。", Groups(Group), Time.AddMinutes(5));
        store.DismissClarification(id, Groups(Group), Time.AddMinutes(6));
        var answered = Assert.Single(store.ReadClarifications(Groups(Group)));
        Assert.Equal(AcademicClarificationStatus.Answered, answered.Status);
        Assert.Equal("更正：已经报名。\n只参加周末活动。", answered.Answer);
        Assert.Equal(Time, answered.CreatedAtUtc);
        Assert.Equal(Time.AddMinutes(5), answered.UpdatedAtUtc);
    }

    [Fact]
    public void Hidden_or_unrelated_group_answers_never_enter_the_prompt_or_accept_changes_and_budget_omissions_are_explicit()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var first = fixture.Seed(Group, "请已报名的同学填写资料。", "first-visible");
        var second = fixture.Seed(Other, "请已报名的同学填写资料。", "other-hidden");
        store.SaveClarificationProposals([Proposal(first), Proposal(second)], Groups(Group, Other), Time);
        var visibleId = Assert.Single(store.ReadClarifications(Groups(Group))).Id;
        var hiddenId = Assert.Single(store.ReadClarifications(Groups(Other))).Id;
        store.AnswerClarification(visibleId, "本人已报名", Groups(Group), Time.AddMinutes(1));
        store.AnswerClarification(hiddenId, "隐藏群的本人关系", Groups(Other), Time.AddMinutes(1));
        Assert.Throws<InvalidOperationException>(() => store.AnswerClarification(hiddenId, "越界修改", Groups(Group), Time.AddMinutes(2)));
        Assert.Throws<InvalidOperationException>(() => store.DismissClarification(hiddenId, Groups(Group), Time.AddMinutes(2)));
        Assert.Null(store.BuildClarificationPrompt(Groups(Group), Groups(Other)));
        var prompt = store.BuildClarificationPrompt(Groups(Group), Groups(Group, Other));
        Assert.DoesNotContain("本人已报名", prompt);
        Assert.DoesNotContain("隐藏群的本人关系", prompt);
        store.Enable([Group, Other], Time.AddHours(-1));
        var activity = store.BuildActivityClarificationContext(new(first, Proposal(first).Quote), Groups(Group));
        Assert.Contains("本人已报名", activity);
        Assert.Null(store.BuildActivityClarificationContext(new(second, Proposal(second).Quote), Groups(Group)));

        store.AnswerClarification(visibleId, new string('长', 4000), Groups(Group), Time.AddMinutes(3));
        var limited = store.BuildClarificationPrompt(Groups(Group), Groups(Group), maximumBytes: 1500);
        Assert.NotNull(limited);
        Assert.True(Encoding.UTF8.GetByteCount(limited) <= 1500);
        Assert.True(limited.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length > 1);
        Assert.DoesNotContain("\"user_confirmed_answer\":", limited);
        Assert.DoesNotContain(new string('长', 20), limited);
        Assert.Null(store.BuildActivityClarificationContext(new(first, Proposal(first).Quote), Groups(Group), maximumBytes: 1500));
        Assert.Equal(4000, Assert.Single(store.ReadClarifications(Groups(Group))).Answer!.Length);
    }

    [Fact]
    public void Clarification_storage_is_account_bound_and_stale_writes_do_not_overwrite_answers()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = fixture.Seed(Group, "请已报名的同学填写资料。", "cas");
        store.SaveClarificationProposals([Proposal(source)], Groups(Group), Time);
        var before = fixture.Archive!.ReadAcademicClarificationState("10001");
        var id = Assert.Single(store.ReadClarifications(Groups(Group))).Id;
        store.AnswerClarification(id, "已确认的真实回答", Groups(Group), Time.AddMinutes(1));
        var after = fixture.Archive.ReadAcademicClarificationState("10001");

        Assert.Throws<InvalidOperationException>(() => fixture.Archive.ReadAcademicClarificationState("99999"));
        Assert.Throws<InvalidOperationException>(() => fixture.Archive.WriteAcademicClarificationState("99999", null, "[]"));
        Assert.Throws<InvalidOperationException>(() => fixture.Archive.WriteAcademicClarificationState("10001", before, "[]"));
        Assert.Equal(after, fixture.Archive.ReadAcademicClarificationState("10001"));
    }

    [Fact]
    public void Group_registry_contains_status_but_only_the_activity_source_receives_the_answer()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var source = fixture.Seed(Group, "请已报名的同学填写资料。", "registry");
        var answeredProposal = Proposal(source);
        var pendingProposal = Proposal(source) with { Topic = "participation", SubjectKey = "周末活动", Question = "你计划参加周末活动吗？" };
        var dismissedProposal = Proposal(source) with { Topic = "member_role", SubjectKey = "班委", Question = "这个发信人是班委吗？" };
        store.SaveClarificationProposals([answeredProposal, pendingProposal, dismissedProposal], Groups(Group), Time);
        var questions = store.ReadClarifications(Groups(Group));
        store.AnswerClarification(questions.Single(question => question.Topic == "my_relation").Id,
            "我是普通同学。", Groups(Group), Time.AddMinutes(1));
        store.DismissClarification(questions.Single(question => question.Topic == "member_role").Id,
            Groups(Group), Time.AddMinutes(2));

        var prompt = store.BuildClarificationPrompt(Groups(Group), Groups(Group));
        Assert.NotNull(prompt);
        Assert.DoesNotContain("我是普通同学。", prompt);
        store.Enable([Group], Time.AddHours(-1));
        var activity = store.BuildActivityClarificationContext(new(source, answeredProposal.Quote), Groups(Group));
        Assert.Contains("\"user_confirmed_answer\":\"我是普通同学。\"", activity);
        Assert.Contains("\"status\":\"pending\"", prompt);
        Assert.Contains("\"status\":\"dismissed\"", prompt);
        Assert.DoesNotContain("\"user_confirmed_answer\":\"这个发信人是班委吗？\"", prompt);
        Assert.DoesNotContain(source.MessageId, prompt);
        Assert.Contains("\"source_quote\":\"" + pendingProposal.Quote + "\"", prompt);

        // Force at least one omission regardless of how the guidance is worded.
        var budget = Encoding.UTF8.GetByteCount(prompt) - 1;
        var limited = store.BuildClarificationPrompt(Groups(Group), Groups(Group), budget);
        Assert.NotNull(limited);
        Assert.True(Encoding.UTF8.GetByteCount(limited) <= budget);
        Assert.DoesNotContain("我是普通同学。", limited);
        Assert.True(limited.Split('\n').Count(line => line.Contains("\"question_registry\":", StringComparison.Ordinal)) < 3);
        Assert.Contains(limited.Split('\n', StringSplitOptions.RemoveEmptyEntries),
            line => !line.StartsWith('{') && !prompt.Contains(line, StringComparison.Ordinal));
    }

    private static AcademicClarificationProposal Proposal(AcademicSource source) =>
        new("my_relation", "self", "你与这个活动的关系", "你是否已报名？", "需要判断填表要求是否适用于你。", source, "请已报名的同学填写资料。");

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "clarifications-" + Guid.NewGuid().ToString("N") + ".db");
        internal EncryptedMessageArchive? Archive;
        internal AcademicWorkflowStore Open()
        {
            Archive?.Dispose();
            Archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            Archive.BindAccount("10001");
            return new(Archive, "10001");
        }
        internal AcademicSource Seed(string group, string text, string nativeId)
        {
            var message = new CanonicalMessage(MessageIdentity.CreateStableNative(group, nativeId), group,
                "合成测试群", "30003", "发信人", Time, Time, Time, [new(0, MessageElementKind.Text, text)],
                new("10001", ConversationKind.Group, group));
            using var connection = new EncryptedSqliteConnection(_path, _key);
            connection.Execute("INSERT INTO messages VALUES(?,?,?,?,?,?,?)", message.MessageId, group, message.SenderId,
                Time.UtcTicks, StoredMessageCodec.Encode(message), text, "synthetic-clarification-hash");
            return new(message.MessageId, group, message.GroupDisplayName, Time);
        }
        public void Dispose()
        {
            Archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
