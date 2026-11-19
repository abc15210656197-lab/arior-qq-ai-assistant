using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicGroupBackgroundStoreTests
{
    private const string Group = "20002";
    private const string Other = "20003";
    private static readonly DateTimeOffset Time = new(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
    private static HashSet<string> Visible(params string[] groups) => groups.ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void Memory_run_pins_model_and_effort_and_never_reuses_legacy_or_other_model_progress()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var legacy = store.BeginOrResumeGroupBackgroundRun([Group], Time);
        var first = store.BeginOrResumeGroupBackgroundRun([Group], Time.AddMinutes(1), "codex-cli", "gpt-6-astra", "xhigh", true);
        Assert.NotEqual(legacy.RunId, first.RunId);
        store = fixture.Open();
        var resumed = store.BeginOrResumeGroupBackgroundRun([Group], Time.AddDays(1), "codex-cli", "gpt-6-astra", "xhigh", true);
        Assert.Equal(first.RunId, resumed.RunId);
        Assert.Equal(first.CutoffUtc, resumed.CutoffUtc);
        Assert.True(store.HasPendingInitialMemoryRun([Group]));
        Assert.True(store.HasPendingInitialMemoryRun([Group, Other]));
        var changed = store.BeginOrResumeGroupBackgroundRun([Group], Time.AddDays(1), "codex-cli", "gpt-6-astra", "high");
        Assert.NotEqual(first.RunId, changed.RunId);
        Assert.False(store.HasPendingInitialMemoryRun([Group]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pending_initial_memory_keeps_Astra_after_scope_changes_without_reusing_snapshot_or_clearing_notes(bool addedGroup)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        string[] firstScope = addedGroup ? [Group] : [Group, Other];
        string[] nextScope = addedGroup ? [Group, Other] : [Group];
        var first = store.BeginOrResumeGroupBackgroundRun(firstScope, Time, "codex-cli", "gpt-6-astra", "xhigh", true);
        var start = new AcademicGroupBackgroundProgress(Guid.NewGuid().ToString("N"), 0, 0, 0, false,
            first.RunId, first.CutoffUtc);
        store.SaveGroupBackgroundProgress(Group, null, start, Background(Group, 0, false));
        var partial = start with { AfterSequence = 1, ReadMessages = 1, BatchCount = 1 };
        store.SaveGroupBackgroundProgress(Group, start, partial, Background(Group, 1, false),
            new("首次已读片段", [], [], 1));
        store.SaveGroupBackgroundNote(Group, "我确认的个人关系");
        store = fixture.Open();

        Assert.True(store.HasPendingInitialMemoryRun(nextScope));
        Assert.False(store.HasPendingInitialMemoryRun([]));
        var next = store.BeginOrResumeGroupBackgroundRun(nextScope, Time.AddDays(1),
            "codex-cli", "gpt-6-astra", "xhigh", store.HasPendingInitialMemoryRun(nextScope));

        Assert.True(next.IsInitialization);
        Assert.Equal("gpt-6-astra", next.ModelId);
        Assert.Equal("xhigh", next.ReasoningEffort);
        Assert.NotEqual(first.RunId, next.RunId);
        Assert.Equal(Time.AddDays(1), next.CutoffUtc);
        Assert.Equal(nextScope, next.GroupIds);
        Assert.Equal(partial, store.ReadGroupBackgroundProgress(Group));
        Assert.False(store.IsGroupBackgroundComplete(Group, next));
        Assert.Equal("首次已读片段", store.ReadGroupBackgroundBatch(Group, partial.SnapshotId, 0).Summary);
        Assert.Equal("我确认的个人关系", store.ReadGroupBackgroundNotes(Visible(Group))[Group]);

        foreach (var group in nextScope) Finish(store, next, group);
        Assert.False(store.HasPendingInitialMemoryRun(nextScope));
        Assert.False(store.HasPendingInitialMemoryRun([Group, Other, "20004"]));
        var normal = store.BeginOrResumeGroupBackgroundRun(nextScope, Time.AddDays(2),
            "codex-cli", "gpt-6.1-sol", "high", store.HasPendingInitialMemoryRun(nextScope));
        Assert.False(normal.IsInitialization);
        Assert.Equal("gpt-6.1-sol", normal.ModelId);
    }

    [Fact]
    public void Merge_checkpoints_survive_reopen_and_cannot_write_after_restart_or_clear()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var run = store.BeginOrResumeGroupBackgroundRun([Group], Time);
        Finish(store, run, Group);
        var progress = store.ReadGroupBackgroundProgress(Group)!;
        var key = new string('A', 64);
        var merged = new AcademicGroupBackgroundBatch("全部片段已合并", [], [], 2);
        store.SaveGroupBackgroundMerge(Group, progress, key, merged);
        store = fixture.Open();
        Assert.Equal(merged.Summary, store.ReadGroupBackgroundMerge(Group, progress.SnapshotId, key)!.Summary);
        Assert.Null(store.ReadGroupBackgroundMerge(Group, Guid.NewGuid().ToString("N"), key));
        Assert.Throws<InvalidDataException>(() => store.SaveGroupBackgroundMerge(Group, progress, key, merged with { ReadMessageCount = 3 }));
        store.ClearGeneratedGroupBackgrounds();
        Assert.Null(store.ReadGroupBackgroundMerge(Group, progress.SnapshotId, key));
        Assert.Throws<InvalidOperationException>(() => store.SaveGroupBackgroundMerge(Group, progress, key, merged));
    }

    [Fact]
    public void Fresh_memory_reset_discards_generated_material_and_questions_but_retains_answers_notes_and_originals()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var message = fixture.SeedMessage();
        var source = new AcademicSource(message.MessageId, Group, "合成测试群", Time);
        store.SaveClarificationProposals([
            new("my_relation", "self", "本人", "你在这个群是普通同学吗？", "决定任务是否适用", source, message.VisibleText),
            new("participation", "activity", "活动", "你参加该活动吗？", "决定是否需要报名", source, message.VisibleText)
        ], Visible(Group), Time);
        var answered = store.ReadClarifications(Visible(Group)).Single(question => question.Topic == "my_relation");
        store.AnswerClarification(answered.Id, "普通同学", Visible(Group), Time.AddMinutes(1));
        store.SaveGroupBackgroundNote(Group, "本人确认：只关注公开活动。");
        var run = store.BeginOrResumeGroupBackgroundRun([Group], Time);
        Finish(store, run, Group);

        store.ResetGeneratedMemoriesForFreshRead();

        Assert.Empty(store.ReadGroupBackgrounds(Visible(Group)));
        Assert.Null(store.ReadGroupBackgroundProgress(Group));
        Assert.Empty(store.ReadLearningSnapshot().Memories);
        Assert.Empty(store.ReadGroupRecentContexts(Visible(Group)));
        Assert.Equal("普通同学", Assert.Single(store.ReadClarifications(Visible(Group))).Answer);
        Assert.Equal("本人确认：只关注公开活动。", store.ReadGroupBackgroundNotes(Visible(Group))[Group]);
        Assert.Equal(message.MessageId, Assert.Single(fixture.Archive!.ReadFullScope(
            new QueryScope([Group], Time.AddMinutes(-1), Time.AddMinutes(1)))).MessageId);
    }

    [Fact]
    public void Checkpoint_and_notes_survive_reopen_and_hidden_groups_are_excluded()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var progress = new AcademicGroupBackgroundProgress(Guid.NewGuid().ToString(), 0, 0, 0, false);
        store.SaveGroupBackgroundProgress(Group, null, progress, Background(Group, 0, false));
        var batch = new AcademicGroupBackgroundBatch("用途：讨论课程与课外活动。", ["你选修了这门课吗？"],
            [new("message-1", "本周课后有自愿交流活动", Time)], 1);
        var next = progress with { AfterSequence = 1, ReadMessages = 1, BatchCount = 1 };
        store.SaveGroupBackgroundProgress(Group, progress, next, Background(Group, 1, false), batch);
        store.SaveGroupBackgroundNote(Group, "我已选这门课，交流活动可选。");
        store.SaveGroupBackgroundNote(Other, "隐藏群补充不应进入模型。");

        store = fixture.Open();
        Assert.Equal(next, store.ReadGroupBackgroundProgress(Group));
        Assert.Equal(batch.Summary, store.ReadGroupBackgroundBatch(Group, next.SnapshotId, 0).Summary);
        Assert.Single(store.ReadGroupBackgrounds(Visible(Group)));
        Assert.Empty(store.ReadGroupBackgrounds(Visible()));
        Assert.Single(store.ReadGroupBackgroundNotes(Visible(Group)));
        Assert.Null(store.BuildGroupBackgroundPrompt(Visible(), Visible(Group, Other)));
        var prompt = store.BuildGroupBackgroundPrompt(Visible(Group), Visible(Group, Other));
        Assert.Contains("我已选这门课", prompt);
        Assert.DoesNotContain("隐藏群补充", prompt);
        Assert.DoesNotContain(batch.Summary, prompt); // Unfinished group conclusions are not reused.
    }

    [Fact]
    public void Stale_checkpoint_cannot_overwrite_a_saved_page_or_advance_count()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var start = new AcademicGroupBackgroundProgress(Guid.NewGuid().ToString(), 0, 0, 0, false);
        store.SaveGroupBackgroundProgress(Group, null, start, Background(Group, 0, false));
        var next = start with { AfterSequence = 1, ReadMessages = 1, BatchCount = 1 };
        var batch = new AcademicGroupBackgroundBatch("第一批笔记", [], [], 1);
        store.SaveGroupBackgroundProgress(Group, start, next, Background(Group, 1, false), batch);
        Assert.Throws<InvalidOperationException>(() => store.SaveGroupBackgroundProgress(Group, start, next,
            Background(Group, 1, false), batch with { Summary = "过期写入" }));
        Assert.Equal("第一批笔记", store.ReadGroupBackgroundBatch(Group, start.SnapshotId, 0).Summary);
        Assert.Equal(1, store.ReadGroupBackgroundProgress(Group)!.ReadMessages);
    }

    [Fact]
    public void Complete_requires_terminal_page_and_equal_counts_and_complete_background_is_reused()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var start = new AcademicGroupBackgroundProgress(Guid.NewGuid().ToString(), 0, 0, 0, false);
        Assert.Throws<InvalidDataException>(() => store.SaveGroupBackgroundProgress(Group, null, start, Background(Group, 0, true)));
        store.SaveGroupBackgroundProgress(Group, null, start, Background(Group, 0, false));
        var done = start with { AfterSequence = 2, ReadMessages = 2, BatchCount = 1, FinishedReading = true };
        store.SaveGroupBackgroundProgress(Group, start, done, Background(Group, 2, true), new("群用途与条件", [], [], 2));
        var prompt = store.BuildGroupBackgroundPrompt(Visible(Group), Visible(Group));
        Assert.Contains("derived_group_background", prompt);
        Assert.Contains("不是整群必须或可选", prompt);
        Assert.Contains("背景总结", prompt);
    }

    [Fact]
    public void Document_writes_are_account_bound_and_note_length_is_enforced()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        Assert.Throws<ArgumentException>(() => store.SaveGroupBackgroundNote(Group, new string('字', 4001)));
        Assert.Throws<ArgumentException>(() => store.SaveGroupBackgroundNote("qqdm:123", "私聊不是群"));
        Assert.Throws<InvalidOperationException>(() => fixture.Archive!.ReadGroupBackgroundDocument("99999", Group, "summary"));
        Assert.Throws<InvalidOperationException>(() => fixture.Archive!.ReadActiveGroupBackgroundRunDocument("99999"));
        Assert.Throws<InvalidOperationException>(() => fixture.Archive!.WriteActiveGroupBackgroundRunDocument("99999", null, "{}"));
    }

    [Fact]
    public void Ordinary_chat_uses_confirmed_notes_and_the_generated_background_of_its_selected_groups_only()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var run = store.BeginOrResumeGroupBackgroundRun([Group], Time);
        Finish(store, run, Group);
        store.SaveGroupBackgroundNote(Group, "我只关注活动，尚未报名。");
        store.SaveGroupBackgroundNote(Other, "另一个隐藏群的私人关系。");
        var prompt = store.BuildDynamicMemoryPrompt(new QueryScope([Group], Time, Time.AddDays(1), allowContext: true), "总结");
        Assert.Contains("我只关注活动，尚未报名", prompt);
        Assert.Contains(QqAiAssistant.App.Services.LocalAi.AcademicExtractionWire.BackgroundGroupId(Group), prompt);
        Assert.Contains("背景总结", prompt);
        Assert.Contains("derived_group_background", prompt);
        Assert.DoesNotContain("另一个隐藏群", prompt);
    }

    [Fact]
    public void FailureReasonSurvivesReopenAndIsScopedToTheActiveRound()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var run = store.BeginOrResumeGroupBackgroundRun([Group, Other], Time);
        store.SaveGroupBackgroundFailure(Group, run, "模型请求超时");
        store = fixture.Open();
        Assert.Equal("模型请求超时", Assert.Single(store.ReadGroupBackgroundOutcomes(Visible(Group))).Failure?.Reason);
        Assert.Null(Assert.Single(store.ReadGroupBackgroundOutcomes(Visible(Other))).Failure);
        store.BeginOrResumeGroupBackgroundRun([Group], Time.AddDays(1));
        Assert.Null(Assert.Single(store.ReadGroupBackgroundOutcomes(Visible(Group))).Failure);
    }

    [Fact]
    public void ReadCheckpointSurvivesReopeningAndPreservesTheLastCompleteSummaryUntilReplacement()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var previous = store.BeginOrResumeGroupBackgroundRun([Group, Other], Time);
        Finish(store, previous, Group);
        Finish(store, previous, Other);
        var previousGroup = fixture.Archive!.ReadGroupBackgroundDocument("10001", Group, "summary");
        var previousOther = fixture.Archive.ReadGroupBackgroundDocument("10001", Other, "summary");
        var run = store.BeginOrResumeGroupBackgroundRun([Group, Other], Time.AddDays(1));
        var start = new AcademicGroupBackgroundProgress(Guid.NewGuid().ToString("N"), 0, 0, 0, false, run.RunId, run.CutoffUtc);
        store.SaveGroupBackgroundProgress(Group, store.ReadGroupBackgroundProgress(Group), start, Background(Group, 0, false));
        var key = new string('a', 64);
        var batch = new AcademicGroupBackgroundBatch("已校验的子批次", [], [], 1);
        store.SaveGroupBackgroundReadCheckpoint(Group, start, key, new(batch));

        store = fixture.Open();
        Assert.Equal(run.RunId, store.BeginOrResumeGroupBackgroundRun([Group, Other], Time.AddDays(2)).RunId);
        Assert.Equal(batch.Summary, store.ReadGroupBackgroundReadCheckpoint(Group, start.SnapshotId, key)?.Batch?.Summary);
        Assert.Equal(previousGroup, fixture.Archive!.ReadGroupBackgroundDocument("10001", Group, "last-complete"));
        Assert.All(store.ReadGroupBackgrounds(Visible(Group, Other)), summary => Assert.True(summary.IsComplete));
        Assert.False(store.IsGroupBackgroundComplete(Group, run));

        var done = start with { AfterSequence = 2, ReadMessages = 2, BatchCount = 1, FinishedReading = true };
        store.SaveGroupBackgroundProgress(Group, start, done, Background(Group, 2, false), batch with { ReadMessageCount = 2 });
        Assert.Null(store.ReadGroupBackgroundReadCheckpoint(Group, start.SnapshotId, key));
        Assert.Throws<InvalidOperationException>(() => store.SaveGroupBackgroundReadCheckpoint(Group, start, key, new(batch)));
        Assert.Equal(previousGroup, fixture.Archive.ReadGroupBackgroundDocument("10001", Group, "last-complete"));
        store.SaveGroupBackgroundProgress(Group, done, done, Background(Group, 2, true) with { Summary = "新的完整背景" });
        Assert.Equal("新的完整背景", Assert.Single(store.ReadGroupBackgrounds(Visible(Group))).Summary);
        Assert.Equal(previousOther, fixture.Archive.ReadGroupBackgroundDocument("10001", Other, "summary"));
        Assert.True(store.IsGroupBackgroundComplete(Group, run));
    }

    [Fact]
    public void AnIncrementalRoundKeepsTheSavedBackgroundUntilMergeAndSkipsAnEmptyDelta()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var first = store.BeginOrResumeGroupBackgroundRun([Group], Time);
        Finish(store, first, Group);
        var original = Assert.IsType<AcademicGroupBackground>(store.ReadCompletedGroupBackground(Group));
        var baseline = Assert.IsType<AcademicGroupBackgroundProgress>(store.ReadGroupBackgroundProgress(Group));
        var second = store.BeginOrResumeGroupBackgroundRun([Group], Time.AddDays(1));
        var start = new AcademicGroupBackgroundProgress(Guid.NewGuid().ToString("N"), 0, 0, 0, false, second.RunId, second.CutoffUtc)
            { BaselineSnapshotId = baseline.SnapshotId };
        store.SaveGroupBackgroundProgress(Group, baseline, start, Background(Group, 0, false));
        var done = start with { AfterSequence = 1, ReadMessages = 1, BatchCount = 1, FinishedReading = true };
        store.SaveGroupBackgroundProgress(Group, start, done, Background(Group, 1, false), new("新的归档消息", [], [], 1));

        store = fixture.Open();
        Assert.Equal(original.Summary, store.ReadCompletedGroupBackground(Group)?.Summary);
        Assert.False(store.IsGroupBackgroundComplete(Group, second));
        store.SaveGroupBackgroundProgress(Group, done, done, Background(Group, 3, true) with
        {
            ArchivedMessageCount = 3, CompletedSnapshotId = done.SnapshotId, LastUpdateNewMessages = 1,
            RunId = second.RunId, Summary = "保留旧背景并补入新事项"
        });
        Assert.True(store.IsGroupBackgroundComplete(Group, second));
        var merged = Assert.IsType<AcademicGroupBackground>(store.ReadCompletedGroupBackground(Group));
        var unchanged = store.BeginOrResumeGroupBackgroundRun([Group], Time.AddDays(2));
        store.SaveUnchangedGroupBackground(Group, done, new(Guid.NewGuid().ToString("N"), 0, 0, 0, true, unchanged.RunId, unchanged.CutoffUtc)
            { BaselineSnapshotId = done.SnapshotId, Unchanged = true }, merged);

        store = fixture.Open();
        Assert.True(store.IsGroupBackgroundComplete(Group, unchanged));
        Assert.True(store.ReadGroupBackgroundProgress(Group)?.Unchanged);
        Assert.Equal(merged.CompletedSnapshotId, store.ReadCompletedGroupBackground(Group)?.CompletedSnapshotId);
        Assert.Equal(merged.Summary, store.ReadCompletedGroupBackground(Group)?.Summary);
        Assert.Equal(merged.UpdatedAtUtc, store.ReadCompletedGroupBackground(Group)?.UpdatedAtUtc);
    }

    [Fact]
    public void A_resumed_round_does_not_skip_groups_completed_only_in_an_older_round()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var first = store.BeginOrResumeGroupBackgroundRun([Group, Other], Time);
        Finish(store, first, Group);
        Finish(store, first, Other);
        Assert.True(store.IsGroupBackgroundComplete(Other, first));

        var second = store.BeginOrResumeGroupBackgroundRun([Group, Other], Time.AddDays(1));
        Assert.NotEqual(first.RunId, second.RunId);
        var start = new AcademicGroupBackgroundProgress(Guid.NewGuid().ToString("N"), 0, 0, 0, false, second.RunId, second.CutoffUtc);
        store.SaveGroupBackgroundProgress(Group, store.ReadGroupBackgroundProgress(Group), start, Background(Group, 0, false));
        var partial = start with { AfterSequence = 1, ReadMessages = 1, BatchCount = 1 };
        store.SaveGroupBackgroundProgress(Group, start, partial, Background(Group, 1, false), new("本轮已读片段", [], [], 1));

        store = fixture.Open();
        var resumed = store.BeginOrResumeGroupBackgroundRun([Other, Group], Time.AddDays(2));
        Assert.Equal(second.RunId, resumed.RunId);
        Assert.Equal(second.CutoffUtc, resumed.CutoffUtc);
        Assert.Equal(partial, store.ReadGroupBackgroundProgress(Group));
        Assert.False(store.IsGroupBackgroundComplete(Group, resumed));
        Assert.False(store.IsGroupBackgroundComplete(Other, resumed));

        Finish(store, resumed, Group);
        Assert.True(store.IsGroupBackgroundComplete(Group, resumed));
        Assert.False(store.IsGroupBackgroundComplete(Other, resumed));
        Assert.Equal(resumed.RunId, store.BeginOrResumeGroupBackgroundRun([Group, Other], Time.AddDays(3)).RunId);
        Finish(store, resumed, Other);
        Assert.NotEqual(resumed.RunId, store.BeginOrResumeGroupBackgroundRun([Group, Other], Time.AddDays(3)).RunId);
    }

    [Fact]
    public void Round_manifest_survives_a_pause_before_any_group_starts_and_scope_changes_start_a_new_round()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var first = store.BeginOrResumeGroupBackgroundRun([Group, Other], Time);
        store = fixture.Open();
        var resumed = store.BeginOrResumeGroupBackgroundRun([Group, Other], Time.AddDays(1));
        Assert.Equal(first.RunId, resumed.RunId);
        Assert.Equal(Time, resumed.CutoffUtc);
        Assert.Equal([Group, Other], resumed.GroupIds);
        var narrower = store.BeginOrResumeGroupBackgroundRun([Group], Time.AddDays(2));
        Assert.NotEqual(first.RunId, narrower.RunId);
        Assert.False(store.IsGroupBackgroundComplete(Other, narrower));
        // Switching the first group and then restoring the old scope must not revive the
        // old scope's manifest/cutoff. The single account-level pointer tracks the latest run.
        var differentAnchor = store.BeginOrResumeGroupBackgroundRun([Other], Time.AddDays(3));
        var restored = store.BeginOrResumeGroupBackgroundRun([Group, Other], Time.AddDays(4));
        Assert.NotEqual(first.RunId, restored.RunId);
        Assert.NotEqual(differentAnchor.RunId, restored.RunId);
        Assert.Equal(Time.AddDays(4), restored.CutoffUtc);
        var activePayload = fixture.Archive!.ReadActiveGroupBackgroundRunDocument("10001");
        Assert.Throws<InvalidOperationException>(() => fixture.Archive.WriteActiveGroupBackgroundRunDocument("10001", "stale", "{}"));
        Assert.Equal(activePayload, fixture.Archive.ReadActiveGroupBackgroundRunDocument("10001"));
    }

    [Fact]
    public async Task Changed_snapshot_restarts_once_from_zero_and_preserves_the_user_note()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var run = store.BeginOrResumeGroupBackgroundRun([Group], Time);
        var first = new AcademicGroupBackgroundProgress(Guid.NewGuid().ToString("N"), 0, 0, 0, false, run.RunId, run.CutoffUtc);
        store.SaveGroupBackgroundProgress(Group, null, first, Background(Group, 0, false));
        var partial = first with { AfterSequence = 1, ReadMessages = 1, BatchCount = 1 };
        store.SaveGroupBackgroundProgress(Group, first, partial, Background(Group, 1, false), new("失效快照片段", [], [], 1));
        store.SaveGroupBackgroundNote(Group, "我已经选修这门课。");
        var attempts = new List<bool>();
        var restartNotices = 0;

        await AcademicWorkflowController.ReadWithSnapshotRecoveryAsync(restart =>
        {
            attempts.Add(restart);
            if (!restart) throw new GroupMessageSnapshotChangedException();
            var reset = first with { SnapshotId = Guid.NewGuid().ToString("N") };
            store.SaveGroupBackgroundProgress(Group, partial, reset, Background(Group, 0, false));
            return Task.CompletedTask;
        }, () => restartNotices++, CancellationToken.None);

        Assert.Equal([false, true], attempts);
        Assert.Equal(1, restartNotices);
        var progress = store.ReadGroupBackgroundProgress(Group)!;
        Assert.NotEqual(first.SnapshotId, progress.SnapshotId);
        Assert.Equal(0, progress.ReadMessages);
        Assert.Equal(0, progress.BatchCount);
        Assert.Equal(run.RunId, progress.RunId);
        Assert.Equal(run.CutoffUtc, progress.CutoffUtc);
        Assert.Equal("我已经选修这门课。", store.ReadGroupBackgroundNotes(Visible(Group))[Group]);
        Assert.Throws<InvalidDataException>(() => store.ReadGroupBackgroundBatch(Group, progress.SnapshotId, 0));
    }

    [Fact]
    public async Task Repeated_snapshot_changes_stop_after_one_retry_and_cancellation_never_restarts()
    {
        var attempts = 0;
        await Assert.ThrowsAsync<GroupMessageSnapshotChangedException>(() =>
            AcademicWorkflowController.ReadWithSnapshotRecoveryAsync(_ =>
            {
                attempts++;
                throw new GroupMessageSnapshotChangedException();
            }, () => { }, CancellationToken.None));
        Assert.Equal(2, attempts);

        using var cancellation = new CancellationTokenSource();
        attempts = 0;
        var restartNotices = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AcademicWorkflowController.ReadWithSnapshotRecoveryAsync(_ =>
            {
                attempts++;
                cancellation.Cancel();
                throw new GroupMessageSnapshotChangedException();
            }, () => restartNotices++, cancellation.Token));
        Assert.Equal(1, attempts);
        Assert.Equal(0, restartNotices);
    }

    [Fact]
    public void Clear_generated_backgrounds_preserves_confirmed_notes_messages_schedule_timetable_and_other_account_data()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.SaveManual(null, new("保留手动安排", AcademicItemKind.Task, ""));
        store.ReplaceTimetable("2026-1", "秋季学期", "https://ehall.nju.edu.cn/",
            [new("线性代数", new(2026, 11, 13), new(8, 0), new(9, 40))], Time);
        var workflowBefore = fixture.Archive!.ReadAcademicWorkflowState("10001").State;
        var run = store.BeginOrResumeGroupBackgroundRun([Group, Other], Time);
        Finish(store, run, Group);
        Finish(store, run, Other);
        var oldProgress = store.ReadGroupBackgroundProgress(Group)!;
        var otherProgress = store.ReadGroupBackgroundProgress(Other)!;
        store.SaveGroupBackgroundNote(Group, "用户确认：我是本班普通同学。");
        store.SaveGroupBackgroundNote(Other, "用户确认：只关注活动，尚未报名。");
        var oldBatchKey = "batch/" + Guid.NewGuid().ToString("N") + "/0";
        fixture.Archive.WriteGroupBackgroundDocuments("10001", Group, oldBatchKey, null,
            new Dictionary<string, string> { [oldBatchKey] = "旧轮次的生成片段" });
        var retainedStates = new Dictionary<string, string>
        {
            ["group-background/v1:100011:20002:summary"] = "另一个账号的背景",
            ["group-background-run/v1:100011"] = "另一个账号的轮次",
            ["group-background/v1:10001:20002:note-history"] = "未知扩展字段不得删除",
            ["group-background/v1:10001:bad:summary"] = "不匹配有效群身份的记录保留",
            ["unrelated-learning-memory"] = "其他背景记忆保留"
        };
        foreach (var pair in retainedStates) fixture.Archive.SetState(pair.Key, pair.Value);
        var message = fixture.SeedMessage();
        var scope = new QueryScope([Group], Time.AddMinutes(-1), Time.AddMinutes(1));
        var snapshot = fixture.Archive.CreateGroupReadSnapshot("10001", scope);

        Assert.Equal(2, store.ClearGeneratedGroupBackgrounds());
        Assert.Equal(0, store.ClearGeneratedGroupBackgrounds());

        Assert.Empty(store.ReadGroupBackgrounds(Visible(Group, Other)));
        Assert.Null(store.ReadGroupBackgroundProgress(Group));
        Assert.Null(store.ReadGroupBackgroundProgress(Other));
        Assert.Null(fixture.Archive.ReadActiveGroupBackgroundRunDocument("10001"));
        Assert.Null(fixture.Archive.ReadGroupBackgroundDocument("10001", Group, oldBatchKey));
        Assert.Throws<InvalidDataException>(() => store.ReadGroupBackgroundBatch(Group, oldProgress.SnapshotId, 0));
        Assert.Throws<InvalidDataException>(() => store.ReadGroupBackgroundBatch(Other, otherProgress.SnapshotId, 0));
        // An in-flight writer holding an old checkpoint cannot recreate the cleared summary.
        Assert.Throws<InvalidOperationException>(() => store.SaveGroupBackgroundProgress(Group, oldProgress, oldProgress,
            Background(Group, 2, true)));

        store = fixture.Open();
        Assert.Empty(store.ReadGroupBackgrounds(Visible(Group, Other)));
        Assert.Equal("用户确认：我是本班普通同学。", store.ReadGroupBackgroundNotes(Visible(Group))[Group]);
        Assert.Equal("用户确认：只关注活动，尚未报名。", store.ReadGroupBackgroundNotes(Visible(Other))[Other]);
        Assert.Equal(workflowBefore, fixture.Archive!.ReadAcademicWorkflowState("10001").State);
        Assert.Contains(store.Snapshot().Items, item => item.IsManual && item.Value.Title == "保留手动安排");
        Assert.Contains(store.Snapshot().Items, item => item.Timetable?.Occurrence.Course == "线性代数");
        Assert.Equal(message.VisibleText, Assert.Single(fixture.Archive.ReadFullScope(scope)).VisibleText);
        Assert.Equal(message.MessageId, Assert.Single(fixture.Archive.ReadGroupSnapshotPage("10001", scope, snapshot.SnapshotId).Messages).MessageId);
        foreach (var pair in retainedStates) Assert.Equal(pair.Value, fixture.Archive.GetState(pair.Key));
        var prompt = store.BuildGroupBackgroundPrompt(Visible(Group), Visible(Group));
        Assert.Contains("用户确认：我是本班普通同学。", prompt);
        Assert.DoesNotContain("背景总结", prompt);
        Assert.NotEqual(run.RunId, store.BeginOrResumeGroupBackgroundRun([Group, Other], Time.AddDays(1)).RunId);
    }

    [Fact]
    public void Clear_generated_backgrounds_rejects_a_different_account_before_mutating_anything()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var run = store.BeginOrResumeGroupBackgroundRun([Group], Time);
        Finish(store, run, Group);
        store.SaveGroupBackgroundNote(Group, "已确认背景");
        var before = fixture.Archive!.ReadGroupBackgroundDocument("10001", Group, "summary");

        Assert.Throws<InvalidOperationException>(() => fixture.Archive.ClearGeneratedGroupBackgrounds("99999"));

        Assert.Equal(before, fixture.Archive.ReadGroupBackgroundDocument("10001", Group, "summary"));
        Assert.True(store.IsGroupBackgroundComplete(Group, run));
        Assert.Equal("已确认背景", store.ReadGroupBackgroundNotes(Visible(Group))[Group]);
    }

    private static void Finish(AcademicWorkflowStore store, AcademicGroupBackgroundRun run, string group)
    {
        var start = new AcademicGroupBackgroundProgress(Guid.NewGuid().ToString("N"), 0, 0, 0, false, run.RunId, run.CutoffUtc);
        store.SaveGroupBackgroundProgress(group, store.ReadGroupBackgroundProgress(group), start, Background(group, 0, false));
        var done = start with { AfterSequence = 2, ReadMessages = 2, BatchCount = 1, FinishedReading = true };
        store.SaveGroupBackgroundProgress(group, start, done, Background(group, 2, true), new("本轮完整背景", [], [], 2));
    }

    private static AcademicGroupBackground Background(string group, long read, bool complete) =>
        new(group, "合成测试群", "背景总结", [], [], 2, read, Time, Time, Time, complete);

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "group-background-store-" + Guid.NewGuid().ToString("N") + ".db");
        internal EncryptedMessageArchive? Archive;
        internal AcademicWorkflowStore Open()
        {
            Archive?.Dispose();
            Archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            Archive.BindAccount("10001");
            return new(Archive, "10001");
        }
        internal CanonicalMessage SeedMessage()
        {
            var message = new CanonicalMessage(MessageIdentity.CreateStableNative(Group, "cleanup-original"),
                Group, "合成测试群", "30003", "合成发送者", Time, Time, Time,
                [new(0, MessageElementKind.Text, "必须保留的原始消息")]);
            using var connection = new EncryptedSqliteConnection(_path, _key);
            connection.Execute("INSERT INTO messages VALUES(?,?,?,?,?,?,?)", message.MessageId, Group, message.SenderId,
                Time.UtcTicks, StoredMessageCodec.Encode(message), message.VisibleText, "synthetic-cleanup-hash");
            return message;
        }
        public void Dispose()
        {
            Archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
