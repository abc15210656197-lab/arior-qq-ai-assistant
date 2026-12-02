using System.Xml.Linq;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class GroupMemoryManagementTests
{
    private static readonly DateTimeOffset Time = new(2026, 11, 13, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Switching_groups_and_receiving_progress_preserve_each_unsaved_note_and_answer()
    {
        var state = new GroupMemoryManagementState();
        var snapshot = Snapshot();
        state.ApplySnapshot(snapshot);
        var first = state.SelectedGroup!;
        first.Note = "我的个人关系还在填写";
        var question = Assert.Single(state.PendingQuestions);
        question.Answer = "还未保存的报名情况";

        state.SelectGroup("b");
        var second = state.SelectedGroup!;
        Assert.NotSame(first, second);
        second.Note = "另一个群的补充";
        Assert.Equal("q-b", Assert.Single(state.PendingQuestions).Id);
        state.ApplySnapshot(snapshot with
        {
            GroupBackgrounds = [Background("a") with { ReadMessageCount = 70000 }, Background("b")],
            GroupBackgroundNotes = new Dictionary<string, string> { ["a"] = "外部保存的资料" }
        });
        Assert.Same(second, state.SelectedGroup);
        Assert.Equal("另一个群的补充", second.Note);
        state.SelectGroup("a");
        Assert.Same(first, state.SelectedGroup);
        Assert.Contains("70,000", first.ReadCountLabel);
        Assert.Equal("我的个人关系还在填写", first.Note);
        Assert.Same(question, Assert.Single(state.PendingQuestions));
        Assert.Equal("还未保存的报名情况", question.Answer);
    }

    [Fact]
    public void Hiding_a_group_removes_its_summary_questions_and_editors_including_current_selection()
    {
        var state = new GroupMemoryManagementState();
        var snapshot = Snapshot();
        state.ApplySnapshot(snapshot);
        var hidden = state.SelectedGroup!;
        hidden.Note = "不应继续显示";
        state.ApplySnapshot(snapshot with { AllVisibleGroups = [new("b", "B 班级群")] });
        Assert.Equal("b", state.SelectedGroup!.GroupId);
        Assert.All(state.PendingQuestions, question => Assert.Equal("b", question.Source.GroupId));
        state.ApplySnapshot(snapshot);
        state.SelectGroup("a");
        Assert.NotSame(hidden, state.SelectedGroup);
        Assert.DoesNotContain("不应继续显示", state.SelectedGroup!.Note);
    }

    [Fact]
    public void User_answers_are_visible_per_group_and_do_not_become_new_pending_questions()
    {
        var state = new GroupMemoryManagementState();
        state.ApplySnapshot(Snapshot() with
        {
            Clarifications = [Question("a") with { Status = AcademicClarificationStatus.Answered, Answer = "已报名" }, Question("b")]
        });
        Assert.Empty(state.PendingQuestions);
        var answered = Assert.Single(state.ProcessedQuestions);
        Assert.Equal("已报名", answered.Answer);
        Assert.False(answered.CanSaveAnswer);
        Assert.False(answered.CanDismiss);
    }

    [Fact]
    public void Whole_background_edits_survive_switching_progress_and_external_revision_without_losing_the_original_version()
    {
        var state = new GroupMemoryManagementState();
        var snapshot = Snapshot() with
        {
            GroupMemoryRevisions = new Dictionary<string, AcademicGroupMemoryRevision>
            { ["a"] = new("a", "  已保存的背景\n", "v1", Time) }
        };
        state.ApplySnapshot(snapshot);
        var editor = state.SelectedBackground!;
        Assert.Equal("  已保存的背景\n", editor.Draft);
        editor.Draft = "我的新草稿\n";
        state.SelectGroup("b");
        state.ApplySnapshot(snapshot with
        {
            GroupMemoryRevisions = new Dictionary<string, AcademicGroupMemoryRevision>
            { ["a"] = new("a", "外部更新", "v2", Time.AddMinutes(1)) }
        });
        state.SelectGroup("a");
        Assert.Same(editor, state.SelectedBackground);
        Assert.Equal("我的新草稿\n", editor.Draft);
        Assert.Equal("v1", editor.ExpectedVersion);
        Assert.True(editor.HasExternalChanges);
        editor.Reload();
        Assert.Equal("外部更新", editor.Draft);
        Assert.Equal("v2", editor.ExpectedVersion);
        Assert.False(editor.HasUnsavedChanges);
    }

    [Fact]
    public void Confirmed_overwrite_targets_the_revision_seen_at_the_prompt_and_keeps_later_edits_protected()
    {
        var editor = new GroupMemoryBackgroundEditor("a");
        editor.Update(null, new("a", "原文", "v1", Time));
        editor.Draft = "我的修订";
        Assert.True(editor.TryGetSaveVersion(() => throw new InvalidOperationException(), out var initial));
        Assert.Equal("v1", initial);

        editor.Update(null, new("a", "另一处的修订", "v2", Time.AddMinutes(1)));
        Assert.False(editor.TryGetSaveVersion(() => false, out _));
        Assert.Equal("我的修订", editor.Draft);
        Assert.True(editor.TryGetSaveVersion(() =>
        {
            editor.Update(null, new("a", "确认期间的新修订", "v3", Time.AddMinutes(2)));
            return true;
        }, out var confirmed));
        Assert.Equal("v2", confirmed);
        Assert.Equal("我的修订", editor.Draft);
    }

    [Fact]
    public void Incomplete_ai_batch_notes_do_not_become_the_editable_background_and_recent_week_is_labelled()
    {
        var editor = new GroupMemoryBackgroundEditor("a");
        editor.Update(Background("a"), null);
        Assert.Empty(editor.Draft);
        Assert.Contains("尚未完成", editor.EmptyHint);
        editor.Update(Background("a") with { IsComplete = true, CoverageStartUtc = Time.AddDays(-7), CoverageEndUtc = Time }, null);
        Assert.Equal("有来源的群背景", editor.Draft);
        Assert.Contains("最近一周", editor.CoverageLabel);
        Assert.DoesNotContain("全部归档", editor.CoverageLabel);
        editor.Update(Background("a"), new("a", "", "cleared", Time));
        Assert.Empty(editor.Draft); // An explicit empty revision must not resurrect the AI summary.
    }

    [Fact]
    public void New_activity_answers_leave_an_open_group_background_draft_untouched()
    {
        var state = new GroupMemoryManagementState();
        var entry = new AcademicGroupMemoryEntry("answer:q-a", "a", "q-a", "你参加了吗？", "我已经报名参加合成活动。", Time);
        var snapshot = Snapshot() with { GroupMemoryEntries = [entry] };
        state.ApplySnapshot(snapshot);
        var editor = Assert.IsType<GroupMemoryBackgroundEditor>(state.SelectedBackground);
        Assert.Empty(editor.Draft);
        editor.Draft = "我会自行确认活动地点。";
        state.SelectGroup("b");
        Assert.Empty(state.SelectedBackground!.Draft);
        var second = entry with { Id = "answer:q-a2", Answer = "我没有报名参加第二项活动。", UpdatedAtUtc = Time.AddMinutes(1) };
        state.ApplySnapshot(snapshot with { GroupMemoryEntries = [entry, second] });
        state.SelectGroup("a");
        Assert.Same(editor, state.SelectedBackground);
        Assert.Equal("我会自行确认活动地点。", editor.Draft);
        Assert.True(editor.HasUnsavedChanges);
        state.ApplySnapshot(snapshot with { AllVisibleGroups = [new("b", "B 班级群")] });
        Assert.Null(state.SelectedBackground);
    }

    [Fact]
    public void Legacy_body_remains_visible_for_review()
    {
        var editor = new GroupMemoryBackgroundEditor("a");
        var entry = new AcademicGroupMemoryEntry("answer:q-a", "a", "q-a", "你本学期与《合成课程》这门课是什么关系？",
            "已正式选修", Time) { SubjectLabel = "本人" };
        var background = Background("a") with { IsComplete = true };
        editor.Update(background, null);
        Assert.Equal("有来源的群背景", editor.Draft);
        editor.Update(background, new("a", "我的统一正文", "saved", Time)
        { IncludedAnswers = new Dictionary<string, DateTimeOffset> { [entry.Id] = entry.UpdatedAtUtc } });
        Assert.Equal("我的统一正文", editor.Draft);
        Assert.Contains("活动回答", editor.OriginLabel);
        Assert.False(editor.HasUnsavedChanges);
    }

    [Fact]
    public void Weekly_retry_outcome_does_not_claim_complete_archive_coverage()
    {
        var snapshot = Snapshot() with
        {
            GroupBackgrounds = [Background("a") with
                { IsComplete = true, CoverageStartUtc = Time.AddDays(-7), CoverageEndUtc = Time }]
        };
        var row = GroupMemoryOutcomeRow.FromSnapshot(snapshot).Single(result => result.GroupId == "a");
        Assert.Equal(GroupMemoryOutcome.Complete, row.Outcome);
        Assert.Contains("最近一周", row.Detail);
        Assert.DoesNotContain("全部归档", row.Detail);
    }

    [Fact]
    public void Active_run_queues_old_successes_and_counts_only_the_current_targets()
    {
        var snapshot = Snapshot() with
        {
            AllVisibleGroups = [new("a", "已生成过"), new("b", "本轮已完成"), new("c", "本轮失败"), new("d", "本轮未选")],
            GroupBackgrounds = [Background("a") with { IsComplete = true, RunId = "old" },
                Background("b") with { IsComplete = true, RunId = "this" }],
            GroupBackgroundOutcomes = [new("c", null, new("this", "订阅额度已用完"))],
            IsBuildingGroupBackgrounds = true,
            GroupBackgroundActivity = new(3, "gpt-6-astra", "xhigh", 1)
            {
                TargetGroupIds = new HashSet<string> { "a", "b", "c" },
                CompletedGroupIds = new HashSet<string> { "b" },
                FailedGroupIds = new HashSet<string> { "c" }
            }
        };

        var rows = GroupMemoryOutcomeRow.FromSnapshot(snapshot);
        Assert.Equal([GroupMemoryOutcome.Queued, GroupMemoryOutcome.Complete, GroupMemoryOutcome.Failed],
            rows.Select(row => row.Outcome));
        Assert.Equal("上次总结可查看", rows[0].Detail);
        Assert.Equal("订阅额度已用完", rows[2].Detail);
    }

    [Fact]
    public void Incremental_update_shows_new_messages_separately_and_keeps_partial_coverage()
    {
        var updated = Background("a") with
        {
            IsComplete = true, CoverageStartUtc = Time.AddDays(-9), CoverageEndUtc = Time,
            LastUpdateNewMessages = 2, LastUpdateContextMessages = 10
        };
        var editor = new GroupMemoryBackgroundEditor("a");
        editor.Update(updated, null);
        Assert.Contains("上次更新新增 2 条（另带 10 条上下文）", editor.CoverageLabel);
        Assert.Contains("已覆盖范围", editor.CoverageLabel);
        Assert.DoesNotContain("全部归档", editor.CoverageLabel);
        editor.Update(updated, new("a", "用户确认的群背景", "v1", updated.UpdatedAtUtc.AddMinutes(-1)));
        Assert.Equal("用户确认的群背景", editor.Draft);
        Assert.True(editor.HasGeneratedUpdate);
        Assert.Equal("有来源的群背景", editor.GeneratedUpdate);
    }

    [Fact]
    public void Unchanged_incremental_completion_with_a_preserved_reference_is_not_resumable()
    {
        var snapshot = Snapshot() with
        {
            GroupBackgrounds = [Background("a") with { IsComplete = true, RunId = "prior" }],
            GroupBackgroundOutcomes = [new("a", new("snapshot", 0, 0, 0, true, "current")
                { BaselineSnapshotId = "prior-snapshot", Unchanged = true }, null)]
        };
        var result = Assert.Single(GroupMemoryOutcomeRow.FromSnapshot(snapshot), row => row.GroupId == "a");
        Assert.Equal(GroupMemoryOutcome.Unchanged, result.Outcome);
        Assert.Contains("沿用上次记忆", result.Detail);
    }

    [Fact]
    public void Confirmed_profile_contains_explicit_memberships_and_exclusions_without_model_inferences()
    {
        var profile = new AcademicProfile("姜亦铭", "南京大学", "健雄书院", "2026", "技科9班", [new("微积分", "A 班")],
            AudienceMemberships: ["健谈未来"], ExcludedAudiences: ["体育舞蹈"]);
        var text = GroupMemoryManagementState.DescribeProfile(profile);
        Assert.Contains("姜亦铭", text);
        Assert.Contains("微积分（A 班）", text);
        Assert.Contains("已参加或已确认的身份：健谈未来", text);
        Assert.Contains("明确不参加或不适用：体育舞蹈", text);
        Assert.DoesNotContain("班委", text);
    }

    [Fact]
    public void Workspace_exposes_memory_as_a_peer_mode_and_reuses_the_existing_sidebar()
    {
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace app = "clr-namespace:QqAiAssistant.App.Presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var layout = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.layout.xaml"));
        Assert.DoesNotContain(layout.Descendants(ui + "TabItem"), item => (string?)item.Attribute("Header") == "记忆管理");
        var memory = Assert.Single(layout.Descendants(ui + "Grid"), item => (string?)item.Attribute(xaml + "Name") == "MemoryManagementPage");
        Assert.Equal("{Binding IsMemoryManagementVisible, Converter={StaticResource BooleanVisibility}}", (string?)memory.Attribute("Visibility"));
        Assert.Contains(memory.Ancestors(ui + "Grid"), item => (string?)item.Attribute(xaml + "Name") == "WorkspaceBody");
        Assert.Contains(layout.Descendants(ui + "Button"), button => (string?)button.Attribute("Content") == "记忆管理" &&
            (string?)button.Attribute("Click") == "MemoryManagement_OnClick");
        var tabs = Assert.Single(memory.Descendants(ui + "TabControl"));
        Assert.Equal(["整体记忆", "逐群记忆"], tabs.Elements(ui + "TabItem").Select(item => (string?)item.Attribute("Header")));
        var overall = tabs.Elements(ui + "TabItem").First();
        var editor = Assert.Single(overall.Descendants(ui + "TextBox"), input =>
            (string?)input.Attribute("Text") == "{Binding MemoryDocumentDraft, UpdateSourceTrigger=PropertyChanged}");
        var reading = Assert.Single(overall.Descendants(app + "MemoryTextPreview"));
        Assert.Contains(reading.Descendants(ui + "Setter"), setter =>
            (string?)setter.Attribute("Property") == "Markdown" && (string?)setter.Attribute("Value") == "{Binding MemoryDocumentDraft}");
        var paper = editor.Ancestors(ui + "Border").First();
        Assert.Contains(reading, paper.Descendants());
        Assert.Equal("{StaticResource MemoryPaper}", (string?)paper.Attribute("Background"));
        Assert.Equal("Collapsed", (string?)editor.Attribute("Visibility"));
        Assert.Contains(overall.Descendants(ui + "TextBlock"), title => (string?)title.Attribute("Text") == "个人资料与背景");
        Assert.Equal("True", (string?)editor.Attribute("AcceptsReturn"));
        Assert.Contains(overall.Descendants(ui + "Button"), button => (string?)button.Attribute("Command") == "{Binding SaveMemoryDocumentCommand}");
        Assert.Contains(overall.Descendants(ui + "Button"), button => (string?)button.Attribute("Command") == "{Binding ReloadMemoryDocumentCommand}");
        Assert.DoesNotContain(overall.Descendants(ui + "TextBlock"), text =>
            ((string?)text.Attribute("Text"))?.Contains("ProfileSummary", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(overall.Descendants(ui + "Button"), button => (string?)button.Attribute("Click") == "MemoryProfile_OnClick");
        Assert.Empty(overall.Descendants(ui + "ItemsControl"));
        Assert.Empty(overall.Descendants(ui + "Expander"));
        Assert.Single(tabs.Elements(ui + "TabItem").Last().Descendants(app + "GroupMemoryManagementView"));
    }

    [Fact]
    public void Shared_sidebar_selection_survives_progress_but_never_falls_back_to_an_unrequested_group()
    {
        var state = new GroupMemoryManagementState();
        state.SelectGroup("b"); // The shared sidebar can select before the asynchronous snapshot arrives.
        state.ApplySnapshot(Snapshot());
        Assert.Equal("b", state.SelectedGroup!.GroupId);
        state.SelectedGroup.Note = "尚未保存的补充";
        state.ApplySnapshot(Snapshot() with { GroupBackgrounds = [Background("b") with { ReadMessageCount = 80000 }] });
        Assert.Equal("b", state.SelectedGroup!.GroupId);
        Assert.Equal("尚未保存的补充", state.SelectedGroup.Note);
        state.SelectGroup("hidden-or-private");
        state.ApplySnapshot(Snapshot());
        Assert.Null(state.SelectedGroup);
        Assert.Empty(state.PendingQuestions);
        state.SelectGroup("a");
        Assert.Equal("a", state.SelectedGroup!.GroupId);
    }

    [Fact]
    public void Editable_summary_has_plain_text_and_preserves_substantive_numbers()
    {
        var state = new GroupMemoryManagementState();
        state.ApplySnapshot(Snapshot() with { GroupBackgrounds = [Background("a") with
        {
            IsComplete = true, Summary = "技科9班 [1][3] [message_id:internal-id]\n[课程通知](https://example.test/info)于11月13日发布。",
            Citations = [new("internal-id", "引用正文", Time)]
        }] });
        state.SelectGroup("a");
        Assert.Equal("技科9班\n课程通知于11月13日发布。", state.SelectedBackground!.Draft);
    }

    [Fact]
    public void A_newer_ai_summary_during_an_edit_without_a_user_revision_is_detected()
    {
        // Without a user revision both versions are null; only the changed summary text shows the conflict.
        var state = new GroupMemoryManagementState();
        var snapshot = Snapshot() with { GroupBackgrounds = [Background("a") with { IsComplete = true, Summary = "旧总结" }, Background("b")] };
        state.ApplySnapshot(snapshot);
        var editor = state.SelectedBackground!;
        Assert.Equal("旧总结", editor.Draft);
        editor.Draft = "我在旧总结上改的草稿";
        Assert.False(editor.HasExternalChanges);
        state.ApplySnapshot(snapshot with { GroupBackgrounds = [Background("a") with { IsComplete = true, Summary = "AI 新总结" }, Background("b")] });
        Assert.Equal("我在旧总结上改的草稿", editor.Draft);
        Assert.True(editor.HasExternalChanges);
        editor.Reload();
        Assert.Equal("AI 新总结", editor.Draft);
        Assert.False(editor.HasExternalChanges);
    }

    private static AcademicDrawerSnapshot Snapshot() => new(null, [], "", false)
    {
        AllVisibleGroups = [new("a", "A 课程群"), new("b", "B 班级群")],
        GroupBackgrounds = [Background("a"), Background("b")],
        Clarifications = [Question("a"), Question("b")]
    };

    private static AcademicGroupBackground Background(string group) => new(group, "旧群名", "有来源的群背景", [], [],
        100000, 20000, Time.AddMonths(-6), Time, Time, false) { ModelId = "gpt-6-astra", ReasoningEffort = "xhigh" };
    private static AcademicClarificationQuestion Question(string group) => new("q-" + group, "participation", "activity", "活动",
        "你参加这项活动了吗？", "用于判断后续填表是否适用", new("message-" + group, group, "旧群名", Time), "请参与者填表",
        AcademicClarificationStatus.Pending, null, Time, Time);
}
