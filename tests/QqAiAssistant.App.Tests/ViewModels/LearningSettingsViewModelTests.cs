using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class LearningSettingsViewModelTests
{
    [Fact]
    public void Learning_and_notification_models_have_independent_defaults_and_never_change_the_chat_model()
    {
        using var vm = Create();
        var chatModel = vm.SelectedAiModel;
        var chatReasoning = vm.SelectedAiReasoningOption?.Value;

        Assert.Equal("gpt-6-astra", vm.LearningModelId);
        Assert.Equal("high", vm.LearningReasoning);
        Assert.Equal("gpt-6.1-terra", vm.SummaryModelId);
        Assert.Equal("medium", vm.SummaryReasoning);
        Assert.True(vm.AutoApplyLearnedRules);

        vm.LearningModelId = "gpt-6.1-terra";
        vm.LearningReasoning = "max";
        vm.SummaryModelId = "gpt-6-astra";
        vm.SummaryReasoning = "low";

        Assert.Equal("gpt-6.1-terra", vm.LearningModelId);
        Assert.Equal("max", vm.LearningReasoning);
        Assert.Equal("gpt-6-astra", vm.SummaryModelId);
        Assert.Equal("low", vm.SummaryReasoning);
        Assert.Equal(chatModel, vm.SelectedAiModel);
        Assert.Equal(chatReasoning, vm.SelectedAiReasoningOption?.Value);
    }

    [Fact]
    public void Unsupported_model_and_effort_cannot_enter_the_learning_draft()
    {
        using var vm = Create();
        vm.LearningModelId = "not-in-the-catalog";
        vm.LearningReasoning = "none";
        vm.SummaryReasoning = "unknown";
        Assert.Equal("gpt-6-astra", vm.LearningModelId);
        Assert.Equal("high", vm.LearningReasoning);
        Assert.Equal("medium", vm.SummaryReasoning);
    }

    [Fact]
    public void Each_background_schedule_is_independent_and_rejects_invalid_intervals()
    {
        using var vm = Create();
        Assert.Equal(10, vm.OfficialGroupQuietWindowMinutes);
        Assert.Equal(60, vm.OfficialQuietSettleSeconds);
        Assert.Equal(20, vm.OfficialGroupMaxAgeMinutes);
        Assert.Equal(180, vm.CommunitySummaryIntervalMinutes);
        Assert.Equal(0, vm.LearningIntervalMinutes);
        vm.OfficialGroupQuietWindowMinutes = 5;
        vm.OfficialQuietSettleSeconds = 120;
        vm.OfficialGroupMaxAgeMinutes = 15;
        vm.CommunitySummaryIntervalMinutes = 360;
        vm.LearningIntervalMinutes = 30;
        vm.OfficialGroupQuietWindowMinutes = -1;
        vm.OfficialQuietSettleSeconds = 45;
        vm.OfficialGroupMaxAgeMinutes = 99;
        vm.CommunitySummaryIntervalMinutes = 0;
        vm.LearningIntervalMinutes = -1;
        Assert.Equal(5, vm.OfficialGroupQuietWindowMinutes);
        Assert.Equal(120, vm.OfficialQuietSettleSeconds);
        Assert.Equal(15, vm.OfficialGroupMaxAgeMinutes);
        Assert.Equal(360, vm.CommunitySummaryIntervalMinutes);
        Assert.Equal(30, vm.LearningIntervalMinutes);
        Assert.Contains("未保存", vm.LearningSaveStatus);
    }

    [Fact]
    public async Task Selecting_frequency_saves_to_the_account_and_retains_unsaved_model_choices()
    {
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"arior-learning-settings-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        const string account = "10001";
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(path, key);
            archive.BindAccount(account);
            var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
            typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, archive);
            await using var workflow = new AcademicWorkflowController(session, new NoAiClient(), _ => Task.CompletedTask);
            workflow.SetContext(account, []);
            using (var vm = Create())
            {
                vm.ConfigureAcademicFeedback(workflow);
                vm.ApplyLearningSnapshot(Assert.IsType<AcademicLearningSnapshot>(workflow.ReadLearningSnapshot()));
                vm.LearningReasoning = "medium";
                vm.CommunitySummaryIntervalMinutes = 1440;
                await vm.PendingLearningIntervalSave;
                vm.OfficialGroupQuietWindowMinutes = 15;
                await vm.PendingLearningIntervalSave;
                vm.LearningIntervalMinutes = 15;
                await vm.PendingLearningIntervalSave;
                vm.AutoApplyLearnedRules = false;
                await vm.PendingLearningApplicationSave;

                Assert.Equal("频率已保存", vm.SummaryIntervalSaveStatus);
                Assert.Equal("频率已保存", vm.ReviewLearningIntervalSaveStatus);
                Assert.Equal("生效方式已保存。", vm.LearningApplicationSaveStatus);
                Assert.Equal("medium", vm.LearningReasoning);
                Assert.Contains("未保存", vm.LearningSaveStatus);
            }

            var saved = new AcademicWorkflowStore(archive, account).ReadLearningSnapshot();
            using var restarted = Create();
            restarted.ApplyLearningSnapshot(saved);
            Assert.Equal(1440, restarted.CommunitySummaryIntervalMinutes);
            Assert.Equal(15, restarted.OfficialGroupQuietWindowMinutes);
            Assert.Equal(15, restarted.LearningIntervalMinutes);
            Assert.False(restarted.AutoApplyLearnedRules);
            Assert.Equal("high", restarted.LearningReasoning);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
        }
    }

    [Fact]
    public async Task Picking_an_advanced_option_saves_it_at_once_without_leaving_other_settings_unsaved()
    {
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"arior-advanced-options-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        const string account = "10001";
        const string publisherRow = "谁发的改期或取消可以直接生效";
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(path, key);
            archive.BindAccount(account);
            var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
            typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, archive);
            await using var workflow = new AcademicWorkflowController(session, new NoAiClient(), _ => Task.CompletedTask);
            workflow.SetContext(account, []);
            using (var vm = Create())
            {
                vm.ConfigureAcademicFeedback(workflow);
                vm.ApplyLearningSnapshot(Assert.IsType<AcademicLearningSnapshot>(workflow.ReadLearningSnapshot()));
                var row = vm.AdvancedOptionSections.SelectMany(section => section.Rows).Single(item => item.Title == publisherRow);
                Assert.False(row.IsChanged);
                Assert.Equal("按群类型区分（默认）", row.Selected.Label);

                row.Selected = row.Choices.Single(choice => choice.Label == "只认原发布者");
                await vm.PendingAdvancedOptionsSave;

                Assert.True(row.IsChanged);
                Assert.True(vm.HasChangedAdvancedOptions);
                Assert.Equal("已保存，从下一次判断开始生效。", vm.AdvancedOptionsSaveStatus);
                Assert.Equal(string.Empty, vm.LearningSaveStatus);
                Assert.Equal(AcademicChangePublisher.SamePublisher, workflow.ReadAdvancedOptions().ChangePublisher);
            }

            var saved = new AcademicWorkflowStore(archive, account).ReadLearningSnapshot();
            using var restarted = Create();
            restarted.ApplyLearningSnapshot(saved);
            var restored = restarted.AdvancedOptionSections.SelectMany(section => section.Rows).Single(item => item.Title == publisherRow);
            Assert.Equal("只认原发布者", restored.Selected.Label);
            Assert.True(restored.IsChanged);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
        }
    }

    [Fact]
    public void Learning_status_updates_preserve_unsaved_edits_and_existing_memory_rows()
    {
        using var vm = Create();
        var snapshot = Snapshot("account-a");
        vm.ApplyLearningSnapshot(snapshot);
        var firstRow = Assert.Single(vm.LearnedMemories);
        var collectionChanges = 0;
        vm.LearnedMemories.CollectionChanged += (_, _) => collectionChanges++;
        vm.LearningReasoning = "medium";
        vm.CommunitySummaryIntervalMinutes = 60;

        vm.ApplyLearningSnapshot(snapshot with { Status = "正在学习", Pending = 2 });

        Assert.Equal("正在学习", vm.LearningStatus);
        Assert.Equal("medium", vm.LearningReasoning);
        Assert.Equal(60, vm.CommunitySummaryIntervalMinutes);
        Assert.Contains("未保存", vm.LearningSaveStatus);
        Assert.Same(firstRow, Assert.Single(vm.LearnedMemories));
        Assert.Equal(0, collectionChanges);
    }

    [Fact]
    public void Refresh_loads_a_saved_frequency_even_with_an_unrelated_draft()
    {
        using var vm = Create();
        var snapshot = Snapshot("account-a");
        vm.ApplyLearningSnapshot(snapshot);
        vm.LearningReasoning = "medium";
        vm.ApplyLearningSnapshot(snapshot with
        {
            Settings = snapshot.Settings with { CommunitySummaryIntervalMinutes = 1440, AutoApplyLearnedRules = false }
        });
        Assert.Equal(1440, vm.CommunitySummaryIntervalMinutes);
        Assert.False(vm.AutoApplyLearnedRules);
        Assert.Equal("medium", vm.LearningReasoning);
        Assert.Contains("未保存", vm.LearningSaveStatus);
    }

    [Fact]
    public void Switching_accounts_discards_old_drafts_and_invalidates_old_forget_actions()
    {
        using var vm = Create();
        vm.ApplyLearningSnapshot(Snapshot("account-a"));
        var firstRow = Assert.Single(vm.LearnedMemories);
        Assert.True(firstRow.ForgetCommand.CanExecute(null));
        vm.LearningReasoning = "medium";
        vm.ApplyLearningSnapshot(Snapshot("account-b"));

        Assert.Equal("high", vm.LearningReasoning);
        Assert.Empty(vm.LearningSaveStatus);
        Assert.False(firstRow.ForgetCommand.CanExecute(null));
        Assert.NotSame(firstRow, Assert.Single(vm.LearnedMemories));
    }

    [Fact]
    public void Late_refresh_cannot_repopulate_a_disposed_view_model()
    {
        var vm = Create();
        vm.Dispose();
        vm.ApplyLearningSnapshot(Snapshot("account-a"));
        Assert.Empty(vm.LearnedMemories);
        Assert.False(vm.CanEditLearning);
    }

    [Fact]
    public void Pending_proposals_keep_scoped_evidence_and_are_shared_with_additional_chat_windows()
    {
        using var vm = Create(new GroupOptionViewModel("water-id", "当前水群名称"));
        var water = Assert.Single(vm.GroupingAssignments);
        water.SelectedCategory = vm.ConversationCategories.Single(category => category.Id == "social");
        using var child = Create();
        child.SetLearningReviewOwner(vm);
        var snapshot = Snapshot("account-a");
        var time = DateTimeOffset.Parse("2026-11-09T05:00:00Z");
        var evidence = new AcademicLearningRecord("record", "feedback", time,
            [new("message-a", "water-id", "旧水群名称", time, IsCommunity: true),
             new("message-b", "other-id", "社团活动群", time, IsCommunity: true)], "仅供参考")
            { MarkedUnrelated = true };
        var proposal = snapshot.Memories[0] with { Id = "proposal", GroupIds = ["water-id", "other-id", "missing-id"] };
        vm.ApplyLearningSnapshot(snapshot with { PendingProposals = [proposal], RecentRecords = [evidence] });

        var row = Assert.Single(child.LearningReviewOwner.PendingLearningProposals);
        Assert.Equal("1 条规则待确认", child.LearningReviewOwner.PendingLearningProposalCountLabel);
        Assert.Equal("1", child.LearningReviewOwner.PendingLearningProposalBadge);
        Assert.Single(vm.LearnedMemories);
        Assert.Contains("水群 · 当前水群名称", row.SourceGroups);
        Assert.Contains("其他群 · 社团活动群", row.SourceGroups);
        Assert.DoesNotContain("-id", row.SourceGroups);
        Assert.Contains("移到与我无关", row.Evidence);
        Assert.Contains("仅供参考", row.Evidence);
        Assert.True(row.ApproveCommand.CanExecute(null) && row.RejectCommand.CanExecute(null));

        vm.ApplyLearningSnapshot(snapshot with { PendingProposals = [proposal], RecentRecords = [evidence], Status = "状态变化" });
        Assert.Same(row, Assert.Single(vm.PendingLearningProposals));
        vm.ApplyLearningSnapshot(Snapshot("account-b"));
        Assert.False(row.ApproveCommand.CanExecute(null));
        Assert.False(row.RejectCommand.CanExecute(null));
        Assert.False(child.LearningReviewOwner.HasPendingLearningProposals);
    }

    [Fact]
    public void Rule_presentation_keeps_full_saved_text_and_does_not_rewrite_legacy_source_flags()
    {
        using var vm = Create();
        var snapshot = Snapshot("account-a");
        var fullText = string.Concat(Enumerable.Repeat("这类仅供参考的校外展览转发可放入与我无关。", 20));
        snapshot = snapshot with
        {
            Settings = snapshot.Settings with { LearnFromSummaries = false, LearnFromFeedback = false },
            Memories = [snapshot.Memories[0] with { Summary = fullText }]
        };
        vm.ApplyLearningSnapshot(snapshot);

        Assert.Equal("已学规则 · 1 条", vm.LearnedMemoryCount);
        Assert.Equal(fullText, Assert.Single(vm.LearnedMemories).Summary);
        Assert.Equal("与我无关 · 更新于 11-09 13:00", Assert.Single(vm.LearnedMemories).Detail);
        vm.UseLearnedMemory = false;
        vm.LearningReasoning = "medium";
        vm.ApplyLearningSnapshot(snapshot with { Status = "等待处理记录" });
        Assert.False(vm.LearnFromSummaries);
        Assert.False(vm.LearnFromFeedback);
        Assert.False(vm.UseLearnedMemory);
        Assert.Equal("medium", vm.LearningReasoning);
        Assert.Equal(fullText, Assert.Single(vm.LearnedMemories).Summary);
    }

    [Fact]
    public async Task QuietWindowAndManualRejectRulesPersistThroughViewModel()
    {
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"arior-quiet-reject-{Guid.NewGuid():N}.db");
        var key = RandomNumberGenerator.GetBytes(32);
        const string account = "10002";
        try
        {
            using var archive = EncryptedMessageArchive.OpenForTests(path, key);
            archive.BindAccount(account);
            var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
            typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, archive);
            await using var workflow = new AcademicWorkflowController(session, new NoAiClient(), _ => Task.CompletedTask);
            workflow.SetContext(account, []);
            using (var vm = Create())
            {
                vm.ConfigureAcademicFeedback(workflow);
                vm.ApplyLearningSnapshot(Assert.IsType<AcademicLearningSnapshot>(workflow.ReadLearningSnapshot()));
                Assert.Equal(10, vm.OfficialGroupQuietWindowMinutes);
                Assert.Equal(60, vm.OfficialQuietSettleSeconds);
                Assert.Equal(20, vm.OfficialGroupMaxAgeMinutes);
                Assert.False(vm.HasCustomOfficialCadence);
                Assert.Equal("第一条通知到达后至少等 10 分钟；到点时若距最后一条已过 1 分钟（可与冷静期重叠）就立即打包，否则继续等安静满 1 分钟，最多 20 分钟。", vm.OfficialCadenceRuleSummary);

                vm.OfficialGroupQuietWindowMinutes = 5;
                await vm.PendingLearningIntervalSave;
                Assert.Equal(5, vm.OfficialGroupQuietWindowMinutes);
                Assert.True(vm.HasCustomOfficialCadence);

                vm.OfficialQuietSettleSeconds = 120;
                await vm.PendingLearningIntervalSave;
                Assert.Equal(120, vm.OfficialQuietSettleSeconds);

                vm.OfficialGroupMaxAgeMinutes = 15;
                await vm.PendingLearningIntervalSave;
                Assert.Equal(15, vm.OfficialGroupMaxAgeMinutes);
                Assert.Equal("第一条通知到达后至少等 5 分钟；到点时若距最后一条已过 2 分钟（可与冷静期重叠）就立即打包，否则继续等安静满 2 分钟，最多 15 分钟。", vm.OfficialCadenceRuleSummary);

                // Unified max-span raise rule: raising cooldown from 5 -> 15 when maxSpan=10 raises maxSpan to 15 (matching NormalizeOfficialCadence).
                vm.OfficialGroupMaxAgeMinutes = 10;
                await vm.PendingLearningIntervalSave;
                vm.OfficialGroupQuietWindowMinutes = 15;
                await vm.PendingLearningIntervalSave;
                Assert.Equal(15, vm.OfficialGroupMaxAgeMinutes);

                // Raising cooldown above current MaxAge (15 -> 30) automatically raises MaxAge >= Cooldown;
                // lowering MaxAge below Cooldown (10 < 30) is rejected/ignored.
                vm.OfficialGroupQuietWindowMinutes = 30;
                await vm.PendingLearningIntervalSave;
                Assert.Equal(30, vm.OfficialGroupQuietWindowMinutes);
                Assert.Equal(30, vm.OfficialGroupMaxAgeMinutes);
                var raisedSnapshot = Assert.IsType<AcademicLearningSnapshot>(workflow.ReadLearningSnapshot()).Settings;
                Assert.Equal(30, raisedSnapshot.OfficialGroupMaxAgeMinutes);
                vm.OfficialGroupMaxAgeMinutes = 10;
                Assert.True(vm.OfficialGroupMaxAgeMinutes >= vm.OfficialGroupQuietWindowMinutes);

                // Restore 5 / 120 / 15 before testing race rollback and verifying persistence across restart.
                vm.OfficialGroupQuietWindowMinutes = 5;
                await vm.PendingLearningIntervalSave;
                vm.OfficialGroupMaxAgeMinutes = 15;
                await vm.PendingLearningIntervalSave;

                // Race guard: if cooldown was raised on the controller before VM refreshed, setting a smaller MaxSpan
                // is rejected by store validation and VM rolls back to the saved state (no illegal MaxSpan < Cooldown left behind).
                var store = (AcademicWorkflowStore)typeof(AcademicWorkflowController)
                    .GetField("_store", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(workflow)!;
                store.SaveLearningInterval(AcademicLearningInterval.OfficialQuietWindow, 20);
                Assert.Equal(5, vm.OfficialGroupQuietWindowMinutes); // before snapshot refresh arrives
                vm.OfficialGroupMaxAgeMinutes = 10;
                await vm.PendingLearningIntervalSave;
                Assert.True(vm.OfficialGroupMaxAgeMinutes >= vm.OfficialGroupQuietWindowMinutes);
                Assert.Equal(20, vm.OfficialGroupQuietWindowMinutes);
                Assert.Equal(20, vm.OfficialGroupMaxAgeMinutes);
                Assert.Contains("未保存", vm.SummaryIntervalSaveStatus);

                // Restore 5 / 120 / 15 again for restart persistence assertion.
                vm.OfficialGroupQuietWindowMinutes = 5;
                await vm.PendingLearningIntervalSave;
                vm.OfficialGroupMaxAgeMinutes = 15;
                await vm.PendingLearningIntervalSave;

                vm.NewManualRejectRuleText = "· 拼多多助力链接不要\n- 早安晚安打卡不要";
                Assert.True(vm.AddManualRejectRuleCommand!.CanExecute(null));
                await vm.AddManualRejectRuleAsync();
                Assert.Equal(2, vm.ManualRejectRules.Count);
                Assert.Contains(vm.ManualRejectRules, r => r.Text == "拼多多助力链接不要");
                Assert.Contains(vm.ManualRejectRules, r => r.Text == "早安晚安打卡不要");
            }

            var saved = new AcademicWorkflowStore(archive, account).ReadLearningSnapshot();
            using var restarted = Create();
            restarted.ApplyLearningSnapshot(saved);
            Assert.Equal(5, restarted.OfficialGroupQuietWindowMinutes);
            Assert.Equal(120, restarted.OfficialQuietSettleSeconds);
            Assert.Equal(15, restarted.OfficialGroupMaxAgeMinutes);
            Assert.Equal(2, restarted.ManualRejectRules.Count);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(path + suffix);
        }
    }

    private static AcademicLearningSnapshot Snapshot(string account) => new(new(),
        [new("memory", "校外展览", "仅供参考的校外展览转发可放入与我无关。", "relevance_rule",
            [new("record", "仅供参考")], ["group"],
            DateTimeOffset.Parse("2026-11-09T05:00:00Z"))], [], 0, "等待新记录", null) { AccountKey = account };

    private static MainWindowViewModel Create(params GroupOptionViewModel[] groups)
    {
        var start = DateTimeOffset.Parse("2026-11-01T00:00:00Z");
        return new(new LocalMessageQueryService(new EmptyStore()), groups,
            new TimeRangeViewModel(start, start.AddDays(10), TimeZoneInfo.Utc, allowSampleFallback: false));
    }

    private sealed class EmptyStore : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => [];
    }

    private sealed class NoAiClient : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Frequency preferences do not contact the model.");
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Frequency preferences do not contact the model.");
    }
}
