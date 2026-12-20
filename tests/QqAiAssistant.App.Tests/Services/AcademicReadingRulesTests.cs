using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicReadingRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void GroupOverrideWinsOverCategoryBeforeFallback()
    {
        var rules = AcademicReadingRule.Defaults();
        AcademicReadingRule[] configured = [rules[0], new("club", "摄影", AcademicReadingMode.Excluded, "", ["clubs"], ["override"]), rules[1]];
        var match = AcademicReadingRule.Match(configured,
            [new(new("admin", "同名"), "academic", true, true), new(new("override", "同名"), "academic", true, true),
                new(new("photo", "摄影"), "clubs", true, true), new(new("general", "杂谈"), "social", true, true)]);
        Assert.Equal(AcademicReadingMode.Official, match["admin"].Mode);
        Assert.Equal(AcademicReadingMode.Excluded, match["override"].Mode);
        Assert.Equal(AcademicReadingMode.Excluded, match["photo"].Mode);
        Assert.Equal(AcademicReadingMode.Community, match["general"].Mode);
    }

    [Fact]
    public void A_direct_fallback_assignment_overrides_category_membership()
    {
        var rules = AcademicReadingRule.Defaults();
        rules[1] = rules[1] with { GroupIds = ["reassigned"] };
        var normalized = AcademicWorkflowStore.NormalizeReadingRules(rules);
        var match = AcademicReadingRule.Match(normalized,
            [new(new("reassigned", "合成群"), "academic", true, true), new(new("other", "另一群"), "academic", true, true)]);
        Assert.True(match["reassigned"].IsFallback);
        Assert.False(match["other"].IsFallback);
    }

    [Fact]
    public void InterruptedCommunityRunKeepsTheSixHourCadenceAndReadsAllUnfinishedMessagesAtTheNextRun()
    {
        using var fixture = new ArchiveFixture();
        var store = fixture.Open();
        store.Enable(["official"], Now);
        store.SetCommunityScope(["community"], Now);
        store.SaveLearningInterval(AcademicLearningInterval.CommunitySummary, 360);
        var first = store.ReadCommunitySchedule(Now);
        var cursor = Assert.IsType<DateTimeOffset>(first.Cursor);
        Assert.Equal(Now.AddDays(-7), cursor);
        Assert.Null(first.LastStarted);
        Assert.True(store.TryMarkCommunityStarted(store.Snapshot(false).CommunityAuthorizationVersion, cursor, Now));

        store = fixture.Open();
        var persisted = store.ReadCommunitySchedule(Now.AddMinutes(15));
        Assert.Equal(360, persisted.IntervalMinutes);
        Assert.Equal(Now, persisted.LastStarted);
        Assert.Equal(cursor, persisted.Cursor);
        Assert.Null(AcademicWorkflowController.CommunityReadStart(cursor, Now.AddHours(6).AddSeconds(-1),
            persisted.IntervalMinutes, persisted.LastStarted));
        Assert.Equal(cursor, AcademicWorkflowController.CommunityReadStart(cursor, Now.AddHours(6),
            persisted.IntervalMinutes, persisted.LastStarted));
        Assert.Equal(cursor, AcademicWorkflowController.CommunityReadStart(cursor, Now.AddMinutes(20), 0, persisted.LastStarted));
        store.SaveLearningInterval(AcademicLearningInterval.CommunitySummary, 60);
        var shortened = store.ReadCommunitySchedule(Now.AddHours(1));
        Assert.Equal(cursor, AcademicWorkflowController.CommunityReadStart(cursor, Now.AddHours(1),
            shortened.IntervalMinutes, shortened.LastStarted));
    }

    [Fact]
    public void ExistingConsentsSurviveMigrationAndSaveOnlyNarrowsThem()
    {
        using var fixture = new ArchiveFixture();
        var store = fixture.Open();
        store.Enable(["official-old", "official-keep"], Now);
        store.SetCommunityScope(["community-old", "community-keep"], Now);
        Assert.True(store.Enqueue(new("message-old", "official-old", "课程", Now.AddMinutes(1))));
        var before = store.Snapshot(false);
        var rules = store.ReadReadingRules();
        store.SaveReadingRules(rules, Ids("official-old", "official-keep", "official-new"),
            Ids("community-old", "community-keep", "community-new"), Now);
        Assert.Equal(before.AuthorizationVersion, store.Snapshot(false).AuthorizationVersion);
        Assert.Equal(before.CommunityAuthorizationVersion, store.Snapshot(false).CommunityAuthorizationVersion);
        Assert.Equal(before.GroupIds, store.Snapshot(false).GroupIds);
        Assert.Equal(before.CommunityGroupIds, store.Snapshot(false).CommunityGroupIds);

        rules[0] = rules[0] with { Instructions = "只整理面向我的考试通知。" };
        store.SaveReadingRules(rules, Ids("official-keep", "official-new"), Ids("community-keep", "community-new"), Now);
        store = fixture.Open();
        Assert.Equal("只整理面向我的考试通知。", store.ReadReadingRules()[0].Instructions);
        var narrowed = store.Snapshot(false);
        Assert.Equal(["official-keep"], narrowed.GroupIds);
        Assert.Equal(["community-keep"], narrowed.CommunityGroupIds);
        Assert.Equal(0, narrowed.Pending);
        store.AuthorizeReadingRule(AcademicReadingMode.Official, ["official-new"], Ids("official-keep", "official-new", "official-unapproved"),
            Ids("community-keep", "community-new"), Now);
        Assert.Equal(["official-keep", "official-new"], store.Snapshot(false).GroupIds);
        Assert.Equal(["community-keep"], store.Snapshot(false).CommunityGroupIds);
    }

    [Fact]
    public void ACommunityOnlyScopeCanBeAuthorizedPausedAndResumed()
    {
        using var fixture = new ArchiveFixture();
        var store = fixture.Open();
        store.AuthorizeReadingRule(AcademicReadingMode.Community, ["confirmed-community"], Ids("optional-priority"),
            Ids("confirmed-community", "optional-community"), Now);
        store = fixture.Open();
        var snapshot = store.Snapshot(false);
        Assert.True(snapshot.Enabled);
        Assert.Empty(snapshot.GroupIds);
        Assert.Equal(["confirmed-community"], snapshot.CommunityGroupIds);
        Assert.Equal(Now.AddDays(-7), snapshot.CommunityThroughUtc);
        store.Disable();
        Assert.Null(store.PrepareCommunityCursor(Now));
        store.ResumeReading(Now);
        Assert.Equal(Now.AddDays(-7), store.PrepareCommunityCursor(Now));
    }

    [Fact]
    public void AddingACommunityRulePreservesTheRetainedScopeCursorAndPause()
    {
        using var fixture = new ArchiveFixture();
        var store = fixture.Open();
        var eligible = Ids("existing", "added", "unapproved");
        store.AuthorizeReadingRule(AcademicReadingMode.Community, ["existing"], Ids(), eligible, Now);
        var previous = store.Snapshot(false);
        var cursor = Now.AddHours(-2);
        Assert.True(store.TryApplyCommunityBatch(previous.CommunityAuthorizationVersion, previous.CommunityThroughUtc!.Value, cursor, []));
        store.Disable();

        store.AuthorizeReadingRule(AcademicReadingMode.Community, ["added"], Ids(), eligible, Now.AddHours(1));

        var saved = fixture.Open().Snapshot(false);
        Assert.False(saved.Enabled);
        Assert.Equal(["added", "existing"], saved.CommunityGroupIds);
        Assert.Equal(cursor, saved.CommunityThroughUtc);
    }

    [Fact]
    public void NewRecipientReceivesOnlyTheExplicitlyConfirmedRule()
    {
        using var fixture = new ArchiveFixture();
        var store = fixture.Open();
        const string account = "10001";
        var official = Ids("old-priority", "unapproved-priority");
        var community = Ids("confirmed", "unapproved-periodic");
        store.Enable(["old-priority"], Now);
        store.SetCommunityScope(["confirmed", "unapproved-periodic"], Now);
        var (payload, _) = fixture.Archive.ReadAcademicWorkflowState(account);
        var legacy = JsonNode.Parse(payload!)!.AsObject();
        Assert.True(legacy.Remove("Recipient"));
        fixture.Archive.WriteAcademicWorkflowState(account, payload, legacy.ToJsonString(), [], []);

        store = fixture.Open();
        Assert.True(store.Snapshot(false).RequiresProviderAuthorization);
        store.AuthorizeReadingRule(AcademicReadingMode.Community, ["confirmed"], official, community, Now.AddHours(2));

        var saved = fixture.Open().Snapshot(false);
        Assert.False(saved.RequiresProviderAuthorization);
        Assert.Empty(saved.GroupIds);
        Assert.Equal(["confirmed"], saved.CommunityGroupIds);
    }

    [Fact]
    public void SwitchingModelProviderPreservesOnlyExistingGrantsAndPendingProgress()
    {
        using var fixture = new ArchiveFixture();
        var store = fixture.Open();
        store.Enable(["official"], Now);
        store.SetCommunityScope(["community"], Now);
        var initial = store.Snapshot(false);
        var cursor = Now.AddHours(-2);
        Assert.True(store.TryApplyCommunityBatch(initial.CommunityAuthorizationVersion, initial.CommunityThroughUtc!.Value, cursor, []));
        Assert.True(store.Enqueue(new("notice", "official", "课程", Now.AddMinutes(1))));
        store.Disable();
        var before = store.Snapshot(false);
        var settings = store.ReadLearningSnapshot().Settings;

        store.SelectProviderRecipient(useQwen: true, authorizeExistingScope: false);
        Assert.True(store.Snapshot(false).RequiresProviderAuthorization);
        store.SelectProviderRecipient(useQwen: true, authorizeExistingScope: true);

        store = fixture.Open();
        Assert.True(store.Snapshot(false).RequiresProviderAuthorization);
        store.SelectProviderRecipient(useQwen: true, authorizeExistingScope: false);
        AssertPreserved(store);
        store.SelectProviderRecipient(useQwen: false, authorizeExistingScope: true);
        AssertPreserved(fixture.Open());

        void AssertPreserved(AcademicWorkflowStore current)
        {
            var snapshot = current.Snapshot(false);
            Assert.False(snapshot.RequiresProviderAuthorization);
            Assert.False(snapshot.Enabled);
            Assert.Equal(before.AuthorizationVersion, snapshot.AuthorizationVersion);
            Assert.Equal(before.CommunityAuthorizationVersion, snapshot.CommunityAuthorizationVersion);
            Assert.Equal(before.GroupIds, snapshot.GroupIds);
            Assert.Equal(before.CommunityGroupIds, snapshot.CommunityGroupIds);
            Assert.Equal(1, snapshot.Pending);
            Assert.Equal(cursor, snapshot.CommunityThroughUtc);
            Assert.Equal(settings, current.ReadLearningSnapshot().Settings);
        }
    }

    [Fact]
    public async Task SwitchingModelProviderKeepsActiveEditOnItsCapturedClient()
    {
        using var fixture = new ArchiveFixture();
        fixture.Open();
        var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
        typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, fixture.Archive);
        var codex = new DeferredEditClient("gpt-6-astra");
        var qwen = new DeferredEditClient(QwenAiDefaults.ModelId);
        await using var controller = new AcademicWorkflowController(session, codex, _ => Task.CompletedTask,
            captureProviderOverride: () => AcademicGroupBackgroundModelSelection.Capture(true, QwenAiDefaults.ModelId,
                "none", codex, qwen));
        controller.SetContext("10001", []);
        var beforeSwitch = controller.GetSnapshot().ReadingRulesContext;
        var first = controller.ProposeMemoryEditAsync("合成记忆", "旧内容", "更新", CancellationToken.None);
        Assert.Equal("gpt-6-astra", (await codex.Started.Task.WaitAsync(TimeSpan.FromSeconds(5))).ModelId);

        controller.SelectProviderRecipient(useQwen: true);
        Assert.NotEqual(beforeSwitch, controller.GetSnapshot().ReadingRulesContext);
        var second = controller.ProposeMemoryEditAsync("合成记忆", "旧内容", "更新", CancellationToken.None);
        Assert.Equal(QwenAiDefaults.ModelId, (await qwen.Started.Task.WaitAsync(TimeSpan.FromSeconds(5))).ModelId);
        codex.Finish();
        qwen.Finish();
        Assert.Equal("新内容", (await first).Text);
        Assert.Equal("新内容", (await second).Text);
    }

    [Fact]
    public async Task ControllerAuthorizesTheExactVisibleRuleAndRejectsStaleMembership()
    {
        using var fixture = new ArchiveFixture();
        var store = fixture.Open();
        store.Enable(["prior"], Now);
        store.Disable();
        var session = (LiveDesktopSession)RuntimeHelpers.GetUninitializedObject(typeof(LiveDesktopSession));
        typeof(LiveDesktopSession).GetField("_archive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, fixture.Archive);
        await using var controller = new AcademicWorkflowController(session, new NoAiClient(), _ => Task.CompletedTask);
        AcademicReadingCandidate[] groups =
        [
            new(new("prior", "先前已授权"), "academic", true, true),
            new(new("other", "同模式待授权"), "academic", true, true),
            new(new("selected", "本规则待授权"), "academic", true, true),
            new(new("periodic", "定时待授权"), "general", false, true)
        ];
        controller.SetContext("10001", [], readingCandidates: groups);
        var snapshot = controller.GetSnapshot();
        var rules = snapshot.ReadingRules;
        await controller.SaveReadingRulesAsync([rules[0], new("extra", "单独规则", AcademicReadingMode.Official, "", [], ["selected"]), rules[1]],
            snapshot.ReadingRulesContext);
        snapshot = controller.GetSnapshot();
        Assert.Equal(["selected"], snapshot.ReadingScopesByRule["extra"].EligibleGroupIds);
        Assert.Empty(snapshot.ReadingScopesByRule["extra"].AuthorizedGroupIds);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.AuthorizeReadingRuleAsync("extra", ["selected", "other"], snapshot.ReadingRulesContext));

        await controller.AuthorizeReadingRuleAsync("extra", ["selected"], snapshot.ReadingRulesContext);
        snapshot = controller.GetSnapshot();
        Assert.False(snapshot.ReadingScopesByRule["extra"].NeedsAuthorization);
        Assert.True(snapshot.ReadingScopesByRule["official"].NeedsAuthorization);
        Assert.True(snapshot.ReadingScopesByRule["other"].NeedsAuthorization);
        Assert.Equal(["prior", "selected"], snapshot.Workflow!.GroupIds);
        Assert.Empty(snapshot.Workflow.CommunityGroupIds);
        Assert.True(snapshot.IsPaused);

        controller.SetContext("10001", [], readingCandidates: groups.Where(group => group.Group.Id != "selected").ToArray());
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.AuthorizeReadingRuleAsync("extra", ["selected"], snapshot.ReadingRulesContext));
        Assert.Empty(controller.GetSnapshot().ReadingScopesByRule["extra"].EligibleGroupIds);
    }

    [Fact]
    public void RuleIsSentWithExactEvidenceGroupBindingEvenForSameDisplayNames()
    {
        var source = new AcademicSource("message", "matching-only", "同名群", Now);
        var instructions = "请只整理老师布置的作业。\n保留截止时间。";
        var rule = AcademicReadingRule.Defaults()[0] with { Instructions = instructions };
        var prompt = AcademicWorkflowStore.BuildReadingRulesPrompt([(source, rule)]);
        using var parsed = JsonDocument.Parse(Assert.IsType<string>(prompt));
        var groupRule = parsed.RootElement.GetProperty("user_academic_reading_rule");
        Assert.Equal(AcademicExtractionWire.BackgroundGroupId("matching-only"), groupRule.GetProperty("group_id").GetString());
        Assert.Equal("同名群", groupRule.GetProperty("group_name").GetString());
        Assert.Equal(instructions, groupRule.GetProperty("instructions").GetString());
        Assert.DoesNotContain("matching-only", prompt, StringComparison.Ordinal);
    }

    private static HashSet<string> Ids(params string[] ids) => ids.ToHashSet(StringComparer.Ordinal);

    private sealed class ArchiveFixture : IDisposable
    {
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "academic-rules-" + Guid.NewGuid().ToString("N") + ".db");
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private EncryptedMessageArchive? _archive;
        internal EncryptedMessageArchive Archive => _archive!;

        internal AcademicWorkflowStore Open()
        {
            _archive?.Dispose();
            _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return new(_archive, "10001");
        }

        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }

    private sealed class NoAiClient : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken token = default) =>
            throw new InvalidOperationException("Authorization recording does not need a model.");
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken token = default) =>
            throw new InvalidOperationException("Authorization recording does not need a model.");
    }

    private sealed class DeferredEditClient(string modelId) : ILocalAiClient
    {
        private readonly TaskCompletionSource<AiCompletion> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<AiRequest> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken token = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new(modelId)]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken token = default)
        {
            Started.SetResult(request);
            return _answer.Task.WaitAsync(token);
        }

        internal void Finish() =>
            _answer.SetResult(new("""{"text":"新内容","explanation":"已按要求更新"}""", AiCompletionStatus.Completed, "stop"));
    }
}
