using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicLearningStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 9, 1, 0, 0, TimeSpan.Zero);
    private const string Official = "10002";
    private const string Other = "10003";
    private static HashSet<string> Groups(params string[] ids) => ids.ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void SummariesRemainRecentActivityWithoutRuleLearningEvenWhenLearningIsDisabled()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official], Now);
        store.SaveLearningSettings(new(Enabled: false, LearnFromSummaries: false, LearnFromFeedback: false, UseLearnedMemory: false));
        Record(store, "summary", "周五提交报告", "周五提交报告");
        store = f.Open();
        Assert.Null(store.GetLearningBatch()); Assert.Empty(store.ReadLearningSnapshot().RecentRecords);
        Assert.Equal(0, store.ReadLearningSnapshot().Pending);
        Assert.Equal("周五提交报告", Assert.Single(Assert.Single(store.ReadGroupRecentContexts(Groups(Official))).RecentUpdates).Text);
        var prompt = store.BuildDynamicMemoryPrompt(Groups(Official), [new(Source("current", Official), "报告")]);
        prompt ??= string.Empty;
        Assert.DoesNotContain("周五提交报告", prompt); Assert.DoesNotContain("unrefined_record", prompt); Assert.DoesNotContain("review_rule", prompt);
        Assert.All(f.Records(), record => Assert.Contains(record.Id, f.Processed()));
    }

    [Fact]
    public void Saving_notification_frequency_does_not_invalidate_an_in_flight_rule_learning_batch()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official], Now);
        Feedback(store, "pending", Official);
        var batch = Assert.IsType<AcademicLearningBatch>(store.GetLearningBatch());
        Assert.Equal(1440, store.SaveLearningInterval(AcademicLearningInterval.CommunitySummary, 1440).CommunitySummaryIntervalMinutes);
        Assert.True(store.TryApplyLearning(batch, [], Now));
        Assert.Equal(1440, f.Open().ReadLearningSnapshot().Settings.CommunitySummaryIntervalMinutes);
    }

    [Fact]
    public void LargeSummaryPreservesOriginalAndContextWithoutBreakingSurrogatePairs()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official], Now);
        var text = string.Concat(Enumerable.Repeat("学业🙂", 4000)); var source = Source("long", Official);
        store.Enqueue(source);
        store.ApplyBatch([(Assert.Single(store.GetDueJobs(Now, 1)), [])], Now,
            learningNotices: [new(source, text, Context: [new(Source("context", Official), "较早的背景")])]);
        var records = f.Records();
        Assert.Equal(text, string.Concat(records.Where(record => record.Sources.Length == 1).Select(record => record.EvidenceText)));
        Assert.Contains(records, record => record.EvidenceText == "较早的背景");
        Assert.All(records, record => Assert.False(char.IsHighSurrogate(record.EvidenceText[^1])));
        Assert.Null(store.GetLearningBatch());
    }

    [Fact]
    public void OnlyExplicitMovesEnterLearningAndObsoleteFeedbackToggleDoesNotDisableThem()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official], Now);
        store.SaveLearningSettings(new(LearnFromFeedback: false));
        var active = AddItem(store, "active", Official, false);
        store.SaveManual(active.Id, active.Value with { Details = "修改已确认事项" });
        AddItem(store, "bulk", Official);
        Assert.Equal(1, store.DismissReviewsBefore(Now.AddDays(1), Groups(Official)));
        var ignored = AddItem(store, "ignore", Official);
        store.Dismiss(ignored.Id, "这次没空");
        var adopted = AddItem(store, "adopt", Official);
        store.Approve(adopted.Id, "我参加");
        Assert.Null(store.GetLearningBatch());
        Feedback(store, "pending", Official);
        var record = Assert.Single(store.GetLearningBatch()!.Records);
        Assert.Equal(AcademicFeedbackAction.Ignored, record.ReviewAction);
        Assert.True(record.MarkedUnrelated);
        Assert.Equal("pending", Assert.Single(record.Sources).MessageId);
    }

    [Fact]
    public void HiddenGroupFeedbackRemainsStoredButIsNotReadUntilVisibleAgain()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official, Other], Now);
        Feedback(store, "a", Official); Feedback(store, "b", Other);
        var batch = store.GetLearningBatch(Groups(Official))!;
        Assert.Equal(Official, Assert.Single(Assert.Single(batch.Records).Sources).GroupId);
        Assert.True(store.TryApplyLearning(batch, [], Now)); Assert.Null(store.GetLearningBatch(Groups(Official)));
        Assert.Null(store.GetLearningBatch(Groups())); store = f.Open();
        Assert.Equal(1, store.ReadLearningSnapshot().Pending); Assert.Equal(0, store.ReadLearningSnapshot(Groups(Official)).Pending);
        Assert.Equal(Other, Assert.Single(Assert.Single(store.GetLearningBatch()!.Records).Sources).GroupId);
    }

    [Fact]
    public void LegacyBackgroundAndUnmarkedFeedbackRemainOnDiskButAreNotRulesOrQueueWork()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official], Now);
        var record = new AcademicLearningRecord("legacy-feedback", "feedback", Now, [Source("old", Official)], "用户操作：忽略") { FeedbackItemId = "old-item" };
        var legacy = new AcademicLearnedMemory("legacy", "旧偏好", "用户应该少参加活动。", "preference", [new(record.Id, "用户操作")], [Official], Now);
        f.Change(learning => { Array(learning, "Records").Add(JsonSerializer.SerializeToNode(record)); Array(learning, "Memories").Add(JsonSerializer.SerializeToNode(legacy)); });
        store = f.Open();
        Assert.Null(store.GetLearningBatch()); Assert.Empty(store.ReadLearningSnapshot().Memories); Assert.Empty(store.ReadLearningSnapshot().RecentRecords);
        Assert.Null(store.BuildDynamicMemoryPrompt(Groups(Official), [new(Source("current", Official), "活动")]));
        Assert.Null(store.BuildDynamicMemoryPrompt(new QueryScope([Official], Now.AddDays(-1), Now.AddDays(1)), "活动"));
        Assert.Single(f.Records()); Assert.Single(f.Memories());
    }

    [Fact]
    public void PreviouslyValidReviewRulesRemainOnDiskButAreNeverSentToExtractionOrLearning()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official], Now);
        Feedback(store, "a", Official); Feedback(store, "b", Official);
        var previous = store.GetLearningBatch()!;
        var rule = Rule(previous) with { Kind = "review_rule" };
        f.Change(learning =>
        {
            var records = Array(learning, "Records");
            records.Clear();
            foreach (var record in previous.Records)
                records.Add(JsonSerializer.SerializeToNode(record with { MarkedUnrelated = false }));
            Array(learning, "Memories").Add(JsonSerializer.SerializeToNode(rule));
        });
        store = f.Open();
        Assert.Null(store.GetLearningBatch());
        Assert.Empty(store.ReadLearningSnapshot().Memories);
        Assert.Null(store.BuildDynamicMemoryPrompt(Groups(Official), [new(Source("current", Official), "活动")]));
        Feedback(store, "new", Official);
        Assert.Empty(store.GetLearningBatch()!.ExistingMemory);
        Assert.Equal(rule.Id, Assert.Single(f.Memories()).Id);
    }

    [Fact]
    public void RulesNeedTwoIndependentSameActionsExactQuotesAndBoundedRuleText()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official], Now);
        Feedback(store, "a", Official); var single = store.GetLearningBatch()!;
        Assert.Throws<ArgumentException>(() => store.TryApplyLearning(single, [Rule(single)], Now));
        Feedback(store, "b", Official); var batch = store.GetLearningBatch()!; var rule = Rule(batch);
        Assert.Throws<ArgumentException>(() => store.TryApplyLearning(batch, [rule with { Kind = "context" }], Now));
        Assert.Throws<ArgumentException>(() => store.TryApplyLearning(batch, [rule with { Topic = new string('题', 41) }], Now));
        Assert.Throws<ArgumentException>(() => store.TryApplyLearning(batch, [rule with { Summary = new string('规', 101) }], Now));
        Assert.Throws<ArgumentException>(() => store.TryApplyLearning(batch, [rule with { Citations = [new(batch.Records[0].Id, "捏造证据"), rule.Citations[1]] }], Now));
        Assert.True(batch.Settings.AutoApplyLearnedRules);
        Assert.True(store.TryApplyLearning(batch, [rule], Now));
        store = f.Open();
        var snapshot = store.ReadLearningSnapshot();
        Assert.Empty(snapshot.PendingProposals);
        Assert.Equal(rule.Id, Assert.Single(snapshot.Memories).Id);
        Assert.Equal(rule.Id, Assert.Single(store.ReadActiveRelevanceRules(Groups(Official))).Key);
    }

    [Fact]
    public void OppositeActionsAndDuplicatedSourcesCannotFormOneRule()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official], Now);
        Feedback(store, "a", Official); Feedback(store, "b", Official, AcademicFeedbackAction.Accepted);
        var batch = store.GetLearningBatch()!;
        Assert.Throws<ArgumentException>(() => store.TryApplyLearning(batch, [Rule(batch)], Now));
        store.ClearLearnedMemory(); Feedback(store, "c", Official);
        var first = Assert.Single(store.GetLearningBatch()!.Records);
        f.Change(learning => Array(learning, "Records").Add(JsonSerializer.SerializeToNode(first with
            { Id = "duplicate-source", FeedbackItemId = "different-item", RecordedAtUtc = first.RecordedAtUtc.AddSeconds(1) })));
        store = f.Open(); batch = store.GetLearningBatch()!;
        Assert.Equal(2, batch.Records.Count); Assert.Throws<ArgumentException>(() => store.TryApplyLearning(batch, [Rule(batch)], Now));
    }

    [Fact]
    public void LatestActionForSameItemInvalidatesInflightBatchAndExistingRule()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official], Now);
        Feedback(store, "a", Official); Feedback(store, "b", Official); var batch = store.GetLearningBatch()!;
        var rule = Rule(batch); Assert.True(store.TryApplyLearning(batch, [rule], Now));
        Assert.Equal(rule.Id, Assert.Single(store.ReadLearningSnapshot().Memories).Id);
        var first = batch.Records[0];
        f.Change(learning => Array(learning, "Records").Add(JsonSerializer.SerializeToNode(first with
            { Id = "corrected", ReviewAction = AcademicFeedbackAction.Accepted, MarkedUnrelated = false,
                RecordedAtUtc = first.RecordedAtUtc.AddMinutes(1), Text = "用户操作：放回事项", EvidenceText = "用户操作：放回事项" })));
        store = f.Open(); Assert.Empty(store.ReadLearningSnapshot().Memories); Assert.False(store.TryApplyLearning(batch, [rule], Now));
        Assert.Null(store.GetLearningBatch());
        Feedback(store, "next", Official);
        var current = store.GetLearningBatch()!;
        Assert.Equal("next", Assert.Single(Assert.Single(current.Records).Sources).MessageId);
        Assert.DoesNotContain(current.PriorFeedback, record => record.Id == first.Id || record.Id == "corrected");
        Assert.DoesNotContain("relevance_rule", store.BuildDynamicMemoryPrompt(Groups(Official), [new(Source("new", Official), "活动")]) ?? "");
    }

    [Fact]
    public void SequentialFeedbackCanLearnAcrossRoundsButRejectsMutatedHistory()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official], Now);
        Feedback(store, "a", Official); var old = store.GetLearningBatch()!; var first = Assert.Single(old.Records);
        Assert.True(store.TryApplyLearning(old, [], Now)); Feedback(store, "b", Official); var batch = store.GetLearningBatch()!;
        Assert.Equal(first.Id, Assert.Single(batch.PriorFeedback).Id);
        Assert.False(store.TryApplyLearning(batch with { PriorFeedback = [first with { EvidenceText = "伪造历史" }] }, [], Now));
        Assert.False(store.TryApplyLearning(batch with { PriorFeedback = [first with { ReviewAction = AcademicFeedbackAction.Accepted }] }, [], Now));
        Feedback(store, "c", Official); Assert.True(store.TryApplyLearning(batch, [Rule(batch)], Now));
        Assert.Equal(1, store.ReadLearningSnapshot().Pending);
    }

    [Fact]
    public void RulesRequireTheirOwnGroupInCurrentNoticesAndNeverEnterQuestionsOrBackground()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official, Other], Now);
        store.SaveGroupBackgroundNote(Official, "用户亲自填写的背景"); Feedback(store, "a", Official); Feedback(store, "b", Official);
        var batch = store.GetLearningBatch()!; var rule = Rule(batch); Assert.True(store.TryApplyLearning(batch, [rule], Now));
        AcademicNotice a = new(Source("current-a", Official), "活动"), b = new(Source("current-b", Other), "活动");
        Assert.DoesNotContain(rule.Summary, store.BuildDynamicMemoryPrompt(Groups(Official, Other), [b]) ?? "");
        Assert.DoesNotContain(rule.Summary, store.BuildDynamicMemoryPrompt(Groups(Other), [a, b]) ?? "");
        Assert.Contains(rule.Summary, store.BuildDynamicMemoryPrompt(Groups(Official, Other), [a, b]));
        var question = store.BuildDynamicMemoryPrompt(new QueryScope([Official, Other], Now.AddDays(-1), Now.AddDays(1)), "活动");
        Assert.Contains("用户亲自填写的背景", question); Assert.DoesNotContain(rule.Summary, question); Assert.DoesNotContain("relevance_rule", question);
        Assert.DoesNotContain(rule.Summary, store.BuildGroupBackgroundPrompt(Groups(Official, Other), Groups(Official, Other)));
        Assert.Empty(store.ReadGroupRecentContexts(Groups(Official, Other)));
        store.SaveLearningSettings(batch.Settings with { UseLearnedMemory = false });
        Assert.DoesNotContain(rule.Summary, store.BuildDynamicMemoryPrompt(Groups(Official, Other), [a, b]) ?? "");
    }

    [Fact]
    public void PendingRawFeedbackIsNotInjectedBeforeValidatedRuleExists()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official], Now); Feedback(store, "a", Official);
        Assert.Null(store.BuildDynamicMemoryPrompt(Groups(Official), [new(Source("current", Official), "活动")]));
        Assert.Null(store.BuildDynamicMemoryPrompt(new QueryScope([Official], Now.AddDays(-1), Now.AddDays(1)), "活动"));
    }

    [Fact]
    public void AccountAuthorizationAndSettingsChangesRejectInflightLearning()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official, Other], Now); Feedback(store, "a", Official);
        var batch = store.GetLearningBatch()!; Assert.False(store.TryApplyLearning(batch with { AccountKey = "other" }, [], Now));
        store.SaveLearningSettings(batch.Settings with { Enabled = false }); Assert.False(store.TryApplyLearning(batch, [], Now)); Assert.Null(store.GetLearningBatch());
        store.SaveLearningSettings(batch.Settings); batch = store.GetLearningBatch()!; store.Enable([Other], Now);
        Assert.False(store.TryApplyLearning(batch, [], Now)); Assert.Null(store.GetLearningBatch());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AutoApplyPersistsIndependentlyOfRoutingAndKeepsExistingDraftsPending(bool useLearnedMemory)
    {
        using var f = new Fixture();
        var store = f.Open();
        store.Enable([Official], Now);
        var scope = Groups(Official);
        var originalSettings = store.ReadLearningSnapshot(scope).Settings with
        {
            UseLearnedMemory = useLearnedMemory,
            LearningIntervalMinutes = 45,
            ReasoningEffort = "medium"
        };
        store.SaveLearningSettings(originalSettings);
        Assert.True(originalSettings.AutoApplyLearnedRules);

        Feedback(store, "a", Official);
        Feedback(store, "b", Official);
        var automaticBatch = store.GetLearningBatch(scope)!;
        var manualSettings = store.SaveLearningAutoApply(false);
        Assert.Equal(originalSettings with { AutoApplyLearnedRules = false }, manualSettings);
        Assert.False(store.TryApplyLearning(automaticBatch, [Rule(automaticBatch)], Now));
        var manualBatch = store.GetLearningBatch(scope)!;
        Assert.Equal(automaticBatch.Records.Select(record => record.Id), manualBatch.Records.Select(record => record.Id));
        var draft = Rule(manualBatch);
        Assert.True(store.TryApplyLearning(manualBatch, [draft], Now));

        Feedback(store, "c", Official);
        var staleBatch = store.GetLearningBatch(scope)!;
        Assert.Equal(originalSettings, store.SaveLearningAutoApply(true));
        Assert.False(store.TryApplyLearning(staleBatch, [Rule(staleBatch)], Now));
        store = f.Open();
        var snapshot = store.ReadLearningSnapshot(scope);
        Assert.Equal(originalSettings, snapshot.Settings);
        Assert.Equal(draft.Id, Assert.Single(snapshot.PendingProposals).Id);
        Assert.Empty(snapshot.Memories);
        var latest = store.GetLearningBatch(scope)!;
        Assert.Empty(latest.ExistingMemory);

        var newRule = Rule(latest) with { Topic = "校园展览", Summary = "展览转发可归入与我无关。" };
        Assert.True(store.TryApplyLearning(latest, [newRule], Now));
        store = f.Open();
        snapshot = store.ReadLearningSnapshot(scope);
        Assert.Equal(draft.Id, Assert.Single(snapshot.PendingProposals).Id);
        Assert.Equal(newRule.Id, Assert.Single(snapshot.Memories).Id);
        var active = store.ReadActiveRelevanceRules(scope);
        Assert.Equal(useLearnedMemory, active.ContainsKey(newRule.Id));
    }

    [Fact]
    public void PendingRuleReplacementsRequireApprovalAndCannotOutliveTheirSupportingFeedback()
    {
        using var f = new Fixture();
        var store = f.Open();
        store.Enable([Official, Other], Now);
        store.SaveLearningAutoApply(false);
        var scope = Groups(Official);
        var current = new AcademicNotice(Source("current", Official), "活动");
        Feedback(store, "a", Official);
        Feedback(store, "b", Official);
        var initialBatch = store.GetLearningBatch()!;
        var original = Rule(initialBatch);
        Assert.True(store.TryApplyLearning(initialBatch, [original], Now));
        Assert.Single(store.ReadLearningSnapshot(scope).PendingProposals);
        Assert.Empty(store.ReadActiveRelevanceRules(scope));
        Assert.DoesNotContain(original.Summary, store.BuildDynamicMemoryPrompt(scope, [current]) ?? "");
        Assert.Null(store.GetLearningBatch(scope));
        Feedback(store, "c", Official);
        Assert.Empty(store.GetLearningBatch(scope)!.ExistingMemory);
        Assert.True(store.ResolveLearningProposal(original.Id, approve: true, scope));

        var replacementBatch = store.GetLearningBatch()!;
        Assert.Equal(original.Id, Assert.Single(replacementBatch.ExistingMemory).Id);
        var proposed = Rule(replacementBatch) with { ReplacesId = original.Id, Summary = "开放日宣传可归入与我无关。" };
        Assert.True(store.TryApplyLearning(replacementBatch, [proposed], Now));
        store = f.Open();
        Assert.Equal(original.Id, Assert.Single(store.ReadLearningSnapshot(scope).Memories).Id);
        Assert.Single(store.ReadLearningSnapshot(scope).PendingProposals);
        Assert.Empty(store.ReadLearningSnapshot(Groups(Other)).PendingProposals);
        Assert.False(store.ResolveLearningProposal(proposed.Id, approve: true, Groups(Other)));
        Assert.False(store.ResolveLearningProposal(proposed.Id, approve: false, Groups(Other)));
        Assert.Contains(original.Summary, store.BuildDynamicMemoryPrompt(scope, [current]));
        Assert.DoesNotContain(proposed.Summary, store.BuildDynamicMemoryPrompt(scope, [current]) ?? "");
        var feedbackCount = store.ReadFeedback().Count;
        Assert.True(store.ResolveLearningProposal(proposed.Id, approve: false, scope));

        store = f.Open();
        Assert.Empty(store.ReadLearningSnapshot(scope).PendingProposals);
        Assert.Equal(original.Id, Assert.Single(store.ReadActiveRelevanceRules(scope)).Key);
        Assert.Null(store.GetLearningBatch(scope));
        Assert.Equal(feedbackCount, store.ReadFeedback().Count);
        Assert.False(store.ResolveLearningProposal(proposed.Id, approve: true, scope));

        store.SaveLearningAutoApply(true);
        Feedback(store, "repeat", Official);
        var repeatBatch = store.GetLearningBatch()!;
        var repeated = Rule(repeatBatch) with { ReplacesId = original.Id, Summary = proposed.Summary };
        Assert.True(store.TryApplyLearning(repeatBatch, [repeated], Now));
        Assert.Empty(store.ReadLearningSnapshot(scope).PendingProposals);
        Assert.Equal(original.Id, Assert.Single(store.ReadActiveRelevanceRules(scope)).Key);
        Assert.Null(store.GetLearningBatch(scope));

        store.SaveLearningAutoApply(false);
        Feedback(store, "d", Official);
        var approvedBatch = store.GetLearningBatch()!;
        Assert.Equal(original.Id, Assert.Single(approvedBatch.ExistingMemory).Id);
        var approved = Rule(approvedBatch) with { ReplacesId = original.Id, Summary = "往届开放日宣传可归入与我无关。" };
        Assert.True(store.TryApplyLearning(approvedBatch, [approved], Now));
        Assert.True(store.ResolveLearningProposal(approved.Id, approve: true, scope));
        Assert.Equal(approved.Id, Assert.Single(store.ReadActiveRelevanceRules(scope)).Key);

        Feedback(store, "e", Official);
        var corrected = AddItem(store, "f", Official);
        store.SetItemDisposition(corrected.Id, AcademicItemDisposition.Unrelated);
        var staleBatch = store.GetLearningBatch()!;
        var stale = Rule(staleBatch with { PriorFeedback = [] }) with
        {
            Topic = "展会宣传",
            Summary = "只供浏览的展会宣传可归入与我无关。"
        };
        Assert.True(store.TryApplyLearning(staleBatch, [stale], Now));
        Assert.Single(store.ReadLearningSnapshot(scope).PendingProposals);
        store.SetItemDisposition(corrected.Id, AcademicItemDisposition.Pending);
        store = f.Open();

        Assert.False(store.ResolveLearningProposal(stale.Id, approve: true, scope));
        Assert.Equal(approved.Id, Assert.Single(store.ReadActiveRelevanceRules(scope)).Key);
    }

    [Fact]
    public void LegacyCapacityDoesNotBlockNewRules()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official], Now); Record(store, "old", "旧事实", "旧总结");
        var source = Assert.Single(f.Records());
        f.Change(learning =>
        {
            learning["Settings"]!.AsObject().Remove(nameof(AcademicLearningSettings.AutoApplyLearnedRules));
            for (var i = 0; i < 512; i++)
                Array(learning, "Memories").Add(JsonSerializer.SerializeToNode(new AcademicLearnedMemory(
                    "legacy-" + i, "旧主题", "保留旧事实", "context", [new(source.Id, "旧事实")], [Official], Now)));
        });
        store = f.Open();
        Assert.True(store.ReadLearningSnapshot().Settings.AutoApplyLearnedRules);
        Feedback(store, "a", Official); Feedback(store, "b", Official); var batch = store.GetLearningBatch()!;
        var rule = Rule(batch);
        Assert.Empty(batch.ExistingMemory); Assert.True(store.TryApplyLearning(batch, [rule], Now)); store = f.Open();
        Assert.Single(store.ReadLearningSnapshot().Memories); Assert.Equal(513, f.Memories().Length);
    }

    [Fact]
    public void ClearAtomicallyDeletesRulesFeedbackAndLineageButPreservesSummaryActivityAndNotes()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official], Now); store.SaveGroupBackgroundNote(Official, "用户背景");
        Record(store, "summary", "提交报告", "提交报告"); Feedback(store, "a", Official); Feedback(store, "b", Official);
        var batch = store.GetLearningBatch()!; var rule = Rule(batch);
        Assert.True(store.TryApplyLearning(batch, [rule], Now));
        store.SaveLearningAutoApply(false);
        Feedback(store, "to-review", Official);
        var proposal = store.GetLearningBatch()!;
        Assert.True(store.TryApplyLearning(proposal, [Rule(proposal) with { Topic = "另一个可选事项" }], Now));
        Assert.Single(store.ReadLearningSnapshot().PendingProposals);
        Feedback(store, "pending", Official); var inFlight = store.GetLearningBatch()!; store.ClearLearnedMemory();
        Assert.False(store.TryApplyLearning(inFlight, [], Now)); store = f.Open();
        Assert.Empty(store.ReadLearningSnapshot().Memories); Assert.Empty(store.ReadLearningSnapshot().PendingProposals);
        Assert.Empty(store.ReadLearningSnapshot().RecentRecords); Assert.Equal(0, store.ReadLearningSnapshot().Pending);
        Assert.Empty(store.ReadFeedback()); Assert.Empty(f.Memories()); Assert.Empty(f.Learning()["History"]!.AsArray());
        Assert.All(f.Records(), record => { Assert.Equal("summary", record.Kind); Assert.Contains(record.Id, f.Processed()); });
        Assert.Null(store.GetLearningBatch()); Assert.Single(store.ReadGroupRecentContexts(Groups(Official)));
        Assert.Equal("用户背景", store.ReadGroupBackgroundNotes(Groups(Official))[Official]); Assert.Equal(5, store.Snapshot().Items.Count);
    }

    [Fact]
    public void GroupRebuildPreservesRelevanceRulesAndFeedback()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official], Now); Record(store, "summary", "报告", "报告");
        Feedback(store, "a", Official); Feedback(store, "b", Official); var batch = store.GetLearningBatch()!; var rule = Rule(batch);
        Assert.True(store.TryApplyLearning(batch, [rule], Now));
        store.ResetGeneratedMemoriesForFreshRead(); store = f.Open();
        Assert.Equal(rule.Id, Assert.Single(store.ReadLearningSnapshot().Memories).Id); Assert.Equal(2, store.ReadFeedback().Count);
        Assert.Empty(store.ReadGroupRecentContexts(Groups(Official)));
    }

    [Fact]
    public void ForgetRemovesRevisionLineageButPreservesEvidenceSharedByAnotherRule()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official], Now); Feedback(store, "a", Official); Feedback(store, "b", Official);
        var batch = store.GetLearningBatch()!; var first = Rule(batch); var shared = first with { Id = "shared", Topic = "另一个条件" };
        Assert.True(store.TryApplyLearning(batch, [first, shared], Now));
        Feedback(store, "c", Official); var revisedBatch = store.GetLearningBatch()!;
        var revised = Rule(revisedBatch) with { ReplacesId = first.Id, Topic = "修订条件" };
        Assert.True(store.TryApplyLearning(revisedBatch, [revised], Now));
        Assert.Equal(first.Id, Assert.Single(f.Learning()["History"]!.Deserialize<AcademicLearnedMemory[]>()!).Id);
        store.SaveLearningAutoApply(false);
        Feedback(store, "d", Official);
        var pending = store.GetLearningBatch()!;
        Assert.True(store.TryApplyLearning(pending, [Rule(pending) with
            { ReplacesId = revised.Id, Topic = "等待确认的修改" }], Now));
        store.ForgetLearnedMemory(revised.Id); store = f.Open();
        Assert.Equal(shared.Id, Assert.Single(store.ReadLearningSnapshot().Memories).Id); Assert.Equal(2, store.ReadLearningSnapshot().RecentRecords.Count);
        Assert.Empty(store.ReadLearningSnapshot().PendingProposals);
        Assert.Empty(f.Learning()["History"]!.AsArray()); Assert.Null(store.GetLearningBatch());
        store.ClearFeedback(); Assert.Empty(store.ReadLearningSnapshot().Memories); Assert.Empty(store.ReadLearningSnapshot().RecentRecords);
    }

    [Fact]
    public void ProcessedFeedbackSurvivesSummaryCompactionAndPriorEvidenceIsBounded()
    {
        using var f = new Fixture(); var store = f.Open(); store.Enable([Official], Now);
        for (var i = 0; i < 13; i++) { Feedback(store, "feedback-" + i, Official); Assert.True(store.TryApplyLearning(store.GetLearningBatch()!, [], Now)); }
        Record(store, "many-chunks", new string('x', 6000 * 105)); Feedback(store, "new", Official); store = f.Open();
        var batch = store.GetLearningBatch()!; Assert.Single(batch.Records);
        Assert.Equal(AcademicWorkflowStore.MaximumPriorFeedbackRecords, batch.PriorFeedback.Count);
        Assert.All(batch.PriorFeedback, record => Assert.Equal(AcademicFeedbackAction.Ignored, record.ReviewAction));
    }

    [Fact]
    public void StandaloneReviewPoolSuppliesSameGroupComparisonWithoutQueueingOrAuthorizingCitations()
    {
        using var f = new Fixture();
        var store = f.Open();
        store.Enable([Official, Other], Now);
        var records = Enumerable.Range(0, 262).Select(i =>
        {
            var id = "review-" + i;
            return new AcademicLearningRecord(id, "feedback", Now, [Source(id, i == 261 ? Other : Official)], "群内原文")
            {
                FeedbackItemId = "item-" + id,
                StandaloneReviewDecision = i % 2 == 0 ? AcademicStandaloneReviewDecision.Read : AcademicStandaloneReviewDecision.Hold
            };
        }).ToArray();
        f.Change(learning =>
        {
            learning["Records"] = JsonSerializer.SerializeToNode(records);
            learning["ProcessedIds"] = JsonSerializer.SerializeToNode(records.Select(record => record.Id).ToArray());
        });
        store = f.Open();
        Assert.Null(store.GetLearningBatch());
        Feedback(store, "new-ignore-one", Official);
        Feedback(store, "new-ignore-two", Official);
        var batch = Assert.IsType<AcademicLearningBatch>(store.GetLearningBatch());
        Assert.Equal(261, batch.PriorFeedback.Count);
        Assert.All(batch.PriorFeedback, record =>
        {
            Assert.True(record.IsStandaloneComparison);
            Assert.Equal(Official, Assert.Single(record.Sources).GroupId);
        });
        var rule = Rule(batch with { PriorFeedback = [] });
        var comparison = batch.PriorFeedback[0];
        Assert.Throws<ArgumentException>(() => store.TryApplyLearning(batch, [rule with
            { Citations = [.. rule.Citations, new(comparison.Id, comparison.EvidenceText)] }], Now));
        Assert.True(store.TryApplyLearning(batch, [rule], Now));
        Assert.Empty(store.ReadLearningSnapshot().PendingProposals);
        Assert.Equal(rule.Id, Assert.Single(store.ReadLearningSnapshot().Memories).Id);
    }

    [Theory]
    [InlineData(5, 30, 5, 15, 0, true)]
    [InlineData(30, 300, 60, 1440, 1440, true)]
    [InlineData(1, 60, 20, 180, 0, false)]
    [InlineData(10, 45, 20, 180, 0, false)]
    [InlineData(15, 60, 10, 180, 0, false)]
    [InlineData(10, 60, 20, 14, 0, false)]
    [InlineData(10, 60, 20, 1441, 0, false)]
    [InlineData(10, 60, 20, 180, -1, false)]
    [InlineData(10, 60, 20, 180, 1441, false)]
    public void CadenceBoundariesPersistAndRejectInvalidValues(int cooldown, int settle, int maxSpan,
        int community, int learning, bool valid)
    {
        using var f = new Fixture(); var store = f.Open(); var original = store.ReadLearningSnapshot().Settings;
        var changed = original with
        {
            OfficialGroupQuietWindowMinutes = cooldown,
            OfficialQuietSettleSeconds = settle,
            OfficialGroupMaxAgeMinutes = maxSpan,
            CommunitySummaryIntervalMinutes = community,
            LearningIntervalMinutes = learning
        };
        if (valid) { store.SaveLearningSettings(changed); Assert.Equal(changed, f.Open().ReadLearningSnapshot().Settings); }
        else { Assert.Throws<ArgumentException>(() => store.SaveLearningSettings(changed)); Assert.Equal(original, store.ReadLearningSnapshot().Settings); }
    }

    private static AcademicItem AddItem(AcademicWorkflowStore store, string id, string group, bool review = true)
    {
        store.Enqueue(Source(id, group));
        store.Apply(Assert.Single(store.GetDueJobs(Now, 1)), [new("报名活动-" + id, AcademicItemKind.Task, "自愿报名-" + id, NeedsReview: review)], Now);
        return store.Snapshot().Items.Single(item => item.Sources.Any(source => source.MessageId == id));
    }
    private static void Feedback(AcademicWorkflowStore store, string id, string group, AcademicFeedbackAction action = AcademicFeedbackAction.Ignored)
    {
        var item = AddItem(store, id, group);
        if (action == AcademicFeedbackAction.Accepted) store.Approve(item.Id, "需要确认"); else store.MarkItemUnrelated(item.Id);
    }
    private static void Record(AcademicWorkflowStore store, string id, string text, string? title = null)
    {
        var source = Source(id, Official); store.Enqueue(source); IReadOnlyList<AcademicCandidate> values = title is null ? [] : [new(title, AcademicItemKind.Task, text)];
        store.ApplyBatch([(Assert.Single(store.GetDueJobs(Now, 1)), values)], Now, learningNotices: [new(source, text)]);
    }
    private static AcademicLearnedMemory Rule(AcademicLearningBatch batch) => new(Guid.NewGuid().ToString("N"), "开放活动",
        "仅供浏览的同类自愿活动转发可归入与我无关。", "relevance_rule",
        batch.Records.Concat(batch.PriorFeedback).Select(record => new AcademicLearningCitation(record.Id, "用户操作")).ToArray(),
        batch.Records.Concat(batch.PriorFeedback).SelectMany(record => record.Sources).Select(source => source.GroupId).Distinct().Order(StringComparer.Ordinal).ToArray(), Now);
    private static AcademicSource Source(string id, string group) => new(id, group, "合成测试群", Now);
    private static JsonArray Array(JsonObject learning, string name) => learning[name]!.AsArray();

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "academic-learning-" + Guid.NewGuid().ToString("N") + ".db");
        private EncryptedMessageArchive? _archive;
        internal AcademicWorkflowStore Open() { _archive?.Dispose(); _archive = EncryptedMessageArchive.OpenForTests(_path, _key); _archive.BindAccount("10001"); return new(_archive, "10001"); }
        private JsonObject State() => JsonNode.Parse(_archive!.ReadAcademicWorkflowState("10001").State!)!.AsObject();
        internal JsonObject Learning() => State()["Learning"]!.AsObject();
        internal AcademicLearningRecord[] Records() => Learning()["Records"]!.Deserialize<AcademicLearningRecord[]>()!;
        internal AcademicLearnedMemory[] Memories() => Learning()["Memories"]!.Deserialize<AcademicLearnedMemory[]>()!;
        internal string[] Processed() => Learning()["ProcessedIds"]!.Deserialize<string[]>()!;
        internal void Change(Action<JsonObject> change)
        {
            var state = State(); state["Learning"] ??= new JsonObject { ["Version"] = 0, ["Settings"] = JsonSerializer.SerializeToNode(new AcademicLearningSettings()),
                ["Records"] = new JsonArray(), ["ProcessedIds"] = new JsonArray(), ["Memories"] = new JsonArray(), ["History"] = new JsonArray() };
            change(state["Learning"]!.AsObject()); using var connection = new EncryptedSqliteConnection(_path, _key);
            connection.Execute("UPDATE app_state SET payload=? WHERE name=?", state.ToJsonString(), "academic-workflow/v1:10001");
        }
        public void Dispose() { _archive?.Dispose(); CryptographicOperations.ZeroMemory(_key); foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix); }
    }
}
