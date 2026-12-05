using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>The store side of the advanced options: who may change an item, held items, and re-run batches (synthetic data).</summary>
public sealed class AcademicAdvancedOptionsTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 21, 10, 0, 0, TimeSpan.Zero);
    private const string Official = "20001";
    private const string OtherOfficial = "20002";
    private const string Community = "20003";
    private static readonly string Teacher = new('A', 64);
    private static readonly string Assistant = new('B', 64);

    [Fact]
    public void Options_round_trip_and_an_unknown_saved_name_reads_as_the_default_choice()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        Assert.Equal(AcademicAdvancedOptions.Default, store.AdvancedOptions);
        var chosen = AcademicAdvancedOptions.Default with
        {
            VerifiedDateReview = AcademicVerifiedDateReview.All,
            ReviewTentativeDates = false,
            ChangePublisher = AcademicChangePublisher.AnyoneInSameGroup,
            BatchRerun = AcademicBatchRerun.AskEachTime,
            ChatContextCarry = AcademicChatContextCarry.ClearOnScopeChange,
            ReviewModel = AcademicReviewModel.Separate,
            ReviewModelId = "gpt-6-astra"
        };
        store.SaveAdvancedOptions(chosen);
        store = fixture.Reopen();
        Assert.Equal(chosen, store.AdvancedOptions);
        Assert.Throws<ArgumentException>(() =>
            store.SaveAdvancedOptions(chosen with { HeldItemChange = (AcademicHeldItemChange)7 }));

        var parsed = JsonSerializer.Deserialize<AcademicAdvancedOptions>(
            """{"VerifiedDateReview":"Sometimes","ChangePublisher":"1","BatchRerun":2,"HeldItemChange":{"x":1},"ReviewTentativeDates":false}""")!;
        Assert.Equal(AcademicVerifiedDateReview.WhenSeveralDates, parsed.VerifiedDateReview);
        Assert.Equal(AcademicChangePublisher.AnyoneInOfficialGroup, parsed.ChangePublisher);
        Assert.Equal(AcademicBatchRerun.AskEachTime, parsed.BatchRerun);
        Assert.Equal(AcademicHeldItemChange.MoveAutomatically, parsed.HeldItemChange);
        Assert.False(parsed.ReviewTentativeDates);
        Assert.Equal("\"SamePublisher\"", JsonSerializer.Serialize(AcademicChangePublisher.SamePublisher));
    }

    [Fact]
    public void Chat_import_detection_restores_legacy_settings_and_writes_the_current_names()
    {
        Assert.Equal(AcademicChatImportDetection.ModelOnly, AcademicAdvancedOptions.Default.ChatImportDetection);
        Assert.Equal(AcademicChatImportDetection.ModelOnly,
            JsonSerializer.Deserialize<AcademicAdvancedOptions>("{}")!.ChatImportDetection);
        Assert.Equal(AcademicChatImportDetection.ModelOnly,
            JsonSerializer.Deserialize<AcademicChatImportDetection>("\"Automatic\""));
        Assert.Equal(AcademicChatImportDetection.ModelOnly, JsonSerializer.Deserialize<AcademicChatImportDetection>("0"));
        Assert.Equal(AcademicChatImportDetection.ModelOnly, JsonSerializer.Deserialize<AcademicChatImportDetection>("1"));
        Assert.Equal(AcademicChatImportDetection.Off, JsonSerializer.Deserialize<AcademicChatImportDetection>("2"));
        Assert.Equal(AcademicChatImportDetection.Off,
            JsonSerializer.Deserialize<AcademicChatImportDetection>("\"Off\""));
        Assert.Equal("\"ModelOnly\"", JsonSerializer.Serialize(AcademicChatImportDetection.ModelOnly));
    }

    [Fact]
    public void The_expired_item_window_defaults_to_30_days_and_round_trips()
    {
        Assert.Equal(AcademicExpiredCatalogWindow.Days30, AcademicAdvancedOptions.Default.ExpiredCatalogWindow);
        Assert.Equal(30, AcademicAdvancedOptions.Default.ExpiredCatalogDays);
        // A state saved before this option existed has no such field; a damaged value reads as the default too.
        Assert.Equal(30, JsonSerializer.Deserialize<AcademicAdvancedOptions>("""{"BatchRerun":"AddOnly"}""")!.ExpiredCatalogDays);
        Assert.Equal(30, JsonSerializer.Deserialize<AcademicAdvancedOptions>("""{"ExpiredCatalogWindow":"Days45"}""")!.ExpiredCatalogDays);
        Assert.Equal(AcademicExpiredCatalogWindow.Days180,
            JsonSerializer.Deserialize<AcademicAdvancedOptions>("""{"ExpiredCatalogWindow":"Days180"}""")!.ExpiredCatalogWindow);
        Assert.Equal([60, 90, 180], new[] { AcademicExpiredCatalogWindow.Days60, AcademicExpiredCatalogWindow.Days90,
            AcademicExpiredCatalogWindow.Days180 }.Select(window => (AcademicAdvancedOptions.Default with { ExpiredCatalogWindow = window }).ExpiredCatalogDays));

        using var fixture = new TestArchive();
        var store = fixture.Open();
        var chosen = AcademicAdvancedOptions.Default with { ExpiredCatalogWindow = AcademicExpiredCatalogWindow.Days90 };
        store.SaveAdvancedOptions(chosen);
        store = fixture.Reopen();
        Assert.Equal(AcademicExpiredCatalogWindow.Days90, store.AdvancedOptions.ExpiredCatalogWindow);
        Assert.Throws<ArgumentException>(() =>
            store.SaveAdvancedOptions(chosen with { ExpiredCatalogWindow = (AcademicExpiredCatalogWindow)9 }));
    }

    [Theory]
    [InlineData(null, new[] { "电路课程设计" })]
    [InlineData((int)AcademicExpiredCatalogWindow.Days90, new[] { "电路课程设计", "力学实验报告" })]
    public void The_catalog_lists_expired_items_within_the_chosen_window(int? window, string[] expected)
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable([Official], BaseTime.AddDays(-200));
        if (window is { } chosen)
            store.SaveAdvancedOptions(AcademicAdvancedOptions.Default with { ExpiredCatalogWindow = (AcademicExpiredCatalogWindow)chosen });
        void Seed(string title, int age)
        {
            var sent = BaseTime.AddDays(-age);
            Process(store, title, sent, _ => new(title, AcademicItemKind.Event, title + "当天举行",
                Date: DateOnly.FromDateTime(sent.Date), DateRole: AcademicDateRole.Start));
        }
        Seed("线代小测", 120);
        Seed("力学实验报告", 60);
        Seed("电路课程设计", 20);
        Assert.Equal(3, store.Snapshot().Items.Count);

        var notices = new List<AcademicNotice> { new(new AcademicSource("late", Official, "通知群", BaseTime), "之前那次安排有更正。") };
        fixture.Reopen().AttachSavedItemComparisons(notices, new HashSet<string>(StringComparer.Ordinal) { Official }, BaseTime);
        Assert.Equal(expected.Order(StringComparer.Ordinal),
            notices[0].SavedItemsForComparison.Select(item => item.Title).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_rule_groups_checks_round_trip_and_damaged_checks_read_as_unset()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        var checks = AcademicRuleChecks.Default with
        {
            VerifiedDateReview = AcademicVerifiedDateReview.All,
            ReviewTentativeDates = false,
            ReviewModel = AcademicReviewModel.Separate,
            ReviewModelId = "gpt-6-astra",
            NoonWording = AcademicNoonWording.Noon
        };
        var defaults = AcademicReadingRule.Defaults();
        var rules = AcademicWorkflowStore.NormalizeReadingRules([
            defaults[0] with { Reading = AcademicReadingOptions.OfficialDefaults with { Checks = checks } },
            defaults[1]
        ]);
        store.SaveReadingRules(rules, new HashSet<string> { "academic" }, new HashSet<string>(), BaseTime);

        var reopened = fixture.Reopen().ReadReadingRules();
        Assert.Equal(checks, reopened[0].Options.Checks);
        Assert.Null(reopened[1].Options.Checks);
        Assert.Null((AcademicReadingOptions.OfficialDefaults with { Checks = checks with { ReviewModelId = " padded" } })
            .Normalized().Checks);
        var account = AcademicAdvancedOptions.Default with { NoonWording = AcademicNoonWording.Noon, ChangePublisher = AcademicChangePublisher.SamePublisher };
        Assert.Equal(AcademicNoonWording.Noon, AcademicRuleChecks.From(account).NoonWording);
        var merged = account.WithChecks(AcademicRuleChecks.Default);
        Assert.Equal(AcademicNoonWording.KeepWording, merged.NoonWording);
        Assert.Equal(AcademicChangePublisher.SamePublisher, merged.ChangePublisher);
    }

    [Fact]
    public async Task Each_extraction_flow_reads_the_checks_it_was_given_while_others_run()
    {
        var extractor = new AcademicNoticeExtractor(new NoCallsClient());
        var account = AcademicAdvancedOptions.Default with { ChangePublisher = AcademicChangePublisher.SamePublisher };
        extractor.Options = account;
        var official = account.WithChecks(AcademicRuleChecks.Default with { NoonWording = AcademicNoonWording.Noon });
        var community = account.WithChecks(AcademicRuleChecks.Default with { EveningClock = AcademicEveningClock.ReadLocally });
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<AcademicAdvancedOptions> Read(AcademicAdvancedOptions batch)
        {
            using (AcademicNoticeExtractor.UseBatchOptions(batch))
            {
                await gate.Task;
                return extractor.Options;
            }
        }

        var first = Task.Run(() => Read(official));
        var second = Task.Run(() => Read(community));
        gate.SetResult();
        Assert.Same(official, await first);
        Assert.Same(community, await second);
        Assert.Same(account, extractor.Options);
    }

    [Fact]
    public void The_review_uses_the_model_and_reasoning_level_the_option_chose()
    {
        var same = AcademicAdvancedOptions.Default;
        Assert.Equal(("gpt-6-astra", "high"), AcademicNoticeExtractor.ReviewModelFor(same, "gpt-6-astra", "high"));
        var lower = same with { ReviewModel = AcademicReviewModel.LowerEffort };
        Assert.Equal(("gpt-6-astra", "medium"), AcademicNoticeExtractor.ReviewModelFor(lower, "gpt-6-astra", "high"));
        Assert.Equal(("gpt-6-astra", "low"), AcademicNoticeExtractor.ReviewModelFor(lower, "gpt-6-astra", "low"));
        var separate = same with { ReviewModel = AcademicReviewModel.Separate, ReviewModelId = "gpt-6-astra" };
        Assert.Equal(("gpt-6-astra", "xhigh"),
            AcademicNoticeExtractor.ReviewModelFor(separate, LocalAiDefaults.PreferredModelId, "xhigh"));
        Assert.False((same with { ReviewModelId = " padded" }).IsValid);
    }

    [Theory]
    [InlineData((int)AcademicChangePublisher.AnyoneInOfficialGroup, true)]
    [InlineData((int)AcademicChangePublisher.AnyoneInSameGroup, true)]
    [InlineData((int)AcademicChangePublisher.SamePublisher, false)]
    public void A_change_from_another_sender_in_the_same_official_group_follows_the_publisher_option(int option, bool applied)
    {
        var rule = (AcademicChangePublisher)option;
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable([Official, OtherOfficial], BaseTime.AddHours(-1));
        store.SaveAdvancedOptions(AcademicAdvancedOptions.Default with { ChangePublisher = rule });
        var exam = Exam(new(2026, 11, 26));
        var update = exam with { Date = new(2026, 11, 27), Evidence = "期中考试改为周五", Change = AcademicChange.Update };
        Process(store, "teacher", BaseTime, _ => exam, publisher: Teacher);
        Process(store, "assistant", BaseTime.AddMinutes(1), _ => update, publisher: Assistant);

        var items = fixture.Reopen().Snapshot().Items;
        Assert.Equal(applied ? update.Date : exam.Date, Assert.Single(items, item => item.Status == AcademicItemStatus.Active).Value.Date);
        Assert.Equal(applied ? 0 : 1, items.Count(item => item.Status == AcademicItemStatus.Review));
    }

    [Theory]
    [InlineData((int)AcademicChangePublisher.AnyoneInOfficialGroup, true)]
    [InlineData((int)AcademicChangePublisher.AnyoneInSameGroup, false)]
    [InlineData((int)AcademicChangePublisher.SamePublisher, false)]
    public void A_change_posted_in_another_official_group_applies_by_default_and_waits_under_a_same_group_rule(
        int option, bool applied)
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable([Official, OtherOfficial], BaseTime.AddHours(-1));
        store.SaveAdvancedOptions(AcademicAdvancedOptions.Default with { ChangePublisher = (AcademicChangePublisher)option });
        var exam = Exam(new(2026, 11, 26));
        Process(store, "teacher", BaseTime, _ => exam, publisher: Teacher);
        Process(store, "elsewhere", BaseTime.AddMinutes(1),
            _ => exam with { Date = new(2026, 11, 27), Evidence = "期中考试改为周五", Change = AcademicChange.Update },
            group: OtherOfficial, publisher: Assistant);

        var items = store.Snapshot().Items;
        Assert.Equal(applied ? new DateOnly(2026, 11, 27) : exam.Date,
            Assert.Single(items, item => item.Status == AcademicItemStatus.Active).Value.Date);
        Assert.Equal(applied ? 0 : 1, items.Count(item => item.Status == AcademicItemStatus.Review));
    }

    [Theory]
    [InlineData((int)AcademicChangePublisher.AnyoneInOfficialGroup, true, true)]
    [InlineData((int)AcademicChangePublisher.AnyoneInSameGroup, false, true)]
    [InlineData((int)AcademicChangePublisher.SamePublisher, false, false)]
    public void A_confirmed_new_time_from_another_sender_moves_an_item_as_the_publisher_option_says(
        int option, bool otherGroupMoves, bool otherSenderMoves)
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable([Official, OtherOfficial], BaseTime.AddHours(-1));
        store.SaveAdvancedOptions(AcademicAdvancedOptions.Default with { ChangePublisher = (AcademicChangePublisher)option });
        Process(store, "teacher", BaseTime, source => Lecture(source, 24, 18, 30), publisher: Teacher);
        var saved = Assert.Single(store.Snapshot().Items);

        Process(store, "elsewhere", BaseTime.AddMinutes(1), source => Lecture(source, 25, 19, 0) with
            { SameSavedItemId = saved.Id, ConfirmedScheduleChange = true }, group: OtherOfficial, publisher: Assistant);
        var afterOtherGroup = Assert.Single(store.Snapshot().Items);
        Assert.Equal(otherGroupMoves ? new DateOnly(2026, 11, 25) : new DateOnly(2026, 11, 24), afterOtherGroup.Value.Date);
        Assert.Equal(otherGroupMoves ? 0 : 1, afterOtherGroup.PendingScheduleProposals.Count);

        Process(store, "assistant", BaseTime.AddMinutes(2), source => Lecture(source, 26, 19, 0) with
            { SameSavedItemId = saved.Id, ConfirmedScheduleChange = true }, publisher: Assistant);
        var afterOtherSender = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(saved.Id, afterOtherSender.Id);
        Assert.Equal(otherSenderMoves ? new DateOnly(2026, 11, 26) : afterOtherGroup.Value.Date, afterOtherSender.Value.Date);
        if (otherSenderMoves) Assert.NotEmpty(afterOtherSender.PreviousValues!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_held_item_keeps_its_time_until_the_user_adopts_the_change(bool suggestOnly)
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable([Official], BaseTime.AddHours(-1));
        store.SaveAdvancedOptions(AcademicAdvancedOptions.Default with
        {
            HeldItemChange = suggestOnly ? AcademicHeldItemChange.SuggestOnly : AcademicHeldItemChange.MoveAutomatically
        });
        Process(store, "teacher", BaseTime, source => Lecture(source, 24, 18, 30), publisher: Teacher);
        var saved = Assert.Single(store.Snapshot().Items);
        store.SetItemDisposition(saved.Id, AcademicItemDisposition.Held);

        Process(store, "moved", BaseTime.AddMinutes(1), source => Lecture(source, 25, 19, 0) with
            { SameSavedItemId = saved.Id, ConfirmedScheduleChange = true }, publisher: Teacher);
        var kept = Assert.Single(store.Snapshot().Items);
        Assert.Equal(new DateOnly(2026, 11, 24), kept.Value.Date);
        Assert.Equal(kept.Value.Date, Assert.Single(kept.GetCalendarItems()).Value.Date);
        var proposed = Assert.Single(kept.UserScheduleUpdates ?? []);
        Assert.True(proposed.CanAdopt);
        Assert.Equal(new DateOnly(2026, 11, 25), proposed.Current.Date);
        store.AdoptUserScheduleUpdate(saved.Id, proposed.Key);
        var moved = Assert.Single(store.Snapshot().Items);
        Assert.Equal(proposed.Current.Date, Assert.Single(moved.GetCalendarItems()).Value.Date);
        Assert.False(Assert.Single(moved.UserScheduleUpdates ?? []).CanAdopt);

        Process(store, "cancelled", BaseTime.AddMinutes(2), source => Lecture(source, 24, 18, 30) with
            { Evidence = "取消低碳建筑分享", ScheduleEvidence = null, Change = AcademicChange.Cancel },
            publisher: Teacher);
        var items = fixture.Reopen().Snapshot().Items;
        Assert.Equal(AcademicItemStatus.Active, Assert.Single(items, item => item.Id == saved.Id).Status);
        Assert.Contains("取消", Assert.Single(items, item => item.Status == AcademicItemStatus.Review).Value.ReviewReason);
    }

    [Theory]
    [InlineData((int)AcademicCommunityOverOfficial.SuggestOnly, false)]
    [InlineData((int)AcademicCommunityOverOfficial.ApplyWhenReviewAgrees, true)]
    public void Another_group_chat_moves_an_official_item_only_when_the_option_allows_it(int option, bool moved)
    {
        var rule = (AcademicCommunityOverOfficial)option;
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable([Official], BaseTime.AddHours(-2));
        store.SetCommunityScope([Community], BaseTime.AddHours(-2));
        store.SaveAdvancedOptions(AcademicAdvancedOptions.Default with { CommunityOverOfficial = rule });
        Process(store, "official", BaseTime.AddMinutes(-30), source => Lecture(source, 24, 18, 30), publisher: Teacher);
        var saved = Assert.Single(store.Snapshot().Items);

        var source = CommunitySource("chat", BaseTime.AddMinutes(-5), Assistant);
        var (notice, candidate) = CommunityLecture(source, 25, 19, 0);
        var scope = store.Snapshot();
        Assert.True(store.TryApplyCommunityBatch(scope.CommunityAuthorizationVersion, scope.CommunityThroughUtc!.Value, BaseTime,
            [(source, [candidate with { SameSavedItemId = saved.Id, ConfirmedScheduleChange = true }])], [notice]));

        var after = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(moved ? new DateOnly(2026, 11, 25) : new DateOnly(2026, 11, 24), after.Value.Date);
        Assert.Equal(moved ? 0 : 1, after.PendingScheduleProposals.Count);
    }

    [Theory]
    [InlineData((int)AcademicChangePublisher.AnyoneInOfficialGroup, false)]
    [InlineData((int)AcademicChangePublisher.AnyoneInSameGroup, true)]
    public void In_another_group_chat_by_default_only_the_publisher_moves_an_item(int option, bool otherSenderMoves)
    {
        var rule = (AcademicChangePublisher)option;
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable([Official], BaseTime.AddHours(-2));
        store.SetCommunityScope([Community], BaseTime.AddHours(-2));
        store.SaveAdvancedOptions(AcademicAdvancedOptions.Default with { ChangePublisher = rule });
        var first = CommunitySource("posted", BaseTime.AddMinutes(-30), Teacher);
        var (firstNotice, firstCandidate) = CommunityLecture(first, 24, 18, 30);
        var scope = store.Snapshot();
        Assert.True(store.TryApplyCommunityBatch(scope.CommunityAuthorizationVersion, scope.CommunityThroughUtc!.Value, BaseTime,
            [(first, [firstCandidate])], [firstNotice]));
        var saved = Assert.Single(store.Snapshot().Items);

        var other = CommunitySource("other", BaseTime.AddMinutes(5), Assistant);
        var (otherNotice, otherCandidate) = CommunityLecture(other, 25, 19, 0);
        Assert.True(store.TryApplyCommunityBatch(scope.CommunityAuthorizationVersion, BaseTime, BaseTime.AddHours(1),
            [(other, [otherCandidate with { SameSavedItemId = saved.Id, ConfirmedScheduleChange = true }])], [otherNotice]));
        var afterOther = Assert.Single(store.Snapshot().Items);
        Assert.Equal(otherSenderMoves ? new DateOnly(2026, 11, 25) : new DateOnly(2026, 11, 24), afterOther.Value.Date);
        if (otherSenderMoves) return;

        var again = CommunitySource("publisher", BaseTime.AddHours(1).AddMinutes(5), Teacher);
        var (againNotice, againCandidate) = CommunityLecture(again, 26, 19, 0);
        Assert.True(store.TryApplyCommunityBatch(scope.CommunityAuthorizationVersion, BaseTime.AddHours(1), BaseTime.AddHours(2),
            [(again, [againCandidate with { SameSavedItemId = saved.Id, ConfirmedScheduleChange = true }])], [againNotice]));
        Assert.Equal(new DateOnly(2026, 11, 26), Assert.Single(fixture.Reopen().Snapshot().Items).Value.Date);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rerunning_an_official_message_replaces_only_what_the_user_has_not_touched(bool replace)
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable([Official], BaseTime.AddHours(-1));
        var sent = BaseTime;
        Assert.True(store.Enqueue(new AcademicSource("batch", Official, "通知群", sent)));
        store.Apply(Assert.Single(store.GetDueJobs(sent, 2)),
            [Todo("交实验报告", "请交实验报告"), Todo("填写问卷", "请填写问卷")], sent);
        var held = Assert.Single(store.Snapshot().Items, item => item.Value.Title == "填写问卷");
        store.SetItemDisposition(held.Id, AcademicItemDisposition.Held);

        Assert.Equal(1, store.ReenqueueOfficialMessagesForRetry(Official, "通知群", [("batch", sent)], sent.AddMinutes(5), replace));
        var job = Assert.Single(store.GetDueJobs(sent.AddMinutes(5), 2));
        Assert.Equal(replace, job.ReplacesEarlierResults);
        store.Apply(job, [Todo("交实验报告（第二版）", "请交实验报告"), Todo("填写问卷", "请填写问卷")], sent.AddMinutes(5));

        var titles = fixture.Reopen().Snapshot().Items.Select(item => item.Value.Title).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(replace
            ? ["交实验报告（第二版）", "填写问卷"]
            : ["交实验报告", "交实验报告（第二版）", "填写问卷"], titles);
        Assert.Contains(fixture.Reopen().Snapshot().Items, item => item.Id == held.Id);
    }

    [Fact]
    public void Rerunning_a_community_batch_replaces_its_untouched_results()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable([Official], BaseTime);
        store.SetCommunityScope([Community], BaseTime);
        var scope = store.Snapshot();
        var through = BaseTime.AddHours(2);
        var source = CommunitySource("old", BaseTime.AddMinutes(10), Teacher);
        var (notice, first) = CommunityLecture(source, 24, 19, 0);
        Assert.True(store.TryApplyCommunityRetryBatch(scope.CommunityAuthorizationVersion, Community, through,
            [(source, [first])], [notice]));
        var earlier = Assert.Single(store.Snapshot().Items);

        var (_, second) = CommunityLecture(source, 24, 19, 0);
        Assert.True(store.TryApplyCommunityRetryBatch(scope.CommunityAuthorizationVersion, Community, through,
            [(source, [second with { Title = "低碳建筑分享会" }])], [notice], replaceEarlierResults: true));

        var after = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.NotEqual(earlier.Id, after.Id);
        Assert.Equal("低碳建筑分享会", after.Value.Title);
    }

    [Theory]
    [InlineData("""{"route":"archive_academic_import"}""", true)]
    [InlineData("""{"route":"archive_academic_import","answer":null,"memory_fact":null}""", true)]
    [InlineData("""{"route":"archive_academic_import","extra":"1"}""", false)]
    public void Router_parses_archive_academic_import_route_strictly(string json, bool expectArchiveImport)
    {
        var parsed = ChatQuestionRouting.Parse(new(json, AiCompletionStatus.Completed, "stop"));
        Assert.Equal(expectArchiveImport ? ChatQuestionRoute.ArchiveAcademicImport : ChatQuestionRoute.Full, parsed.Route);
    }

    [Fact]
    public async Task Only_the_recording_conversations_the_view_still_carries_go_with_the_saved_history()
    {
        var scope = new QueryScope(["g-1"], BaseTime, BaseTime.AddDays(1));
        var provenance = ChatHistoryScope.Capture("10001", scope);
        var kept = RecordingTurn("[整理为学业事项] 周五前交高数作业") with { ContextScope = provenance };
        var dropped = RecordingTurn("[整理为学业事项] 周三晚上开班会") with { ContextScope = provenance };
        var store = new HistoryStore([kept, dropped]);

        var all = await HarnessConversationHistory.ReadEligibleAsync(store, "session-1", scope);
        Assert.Equal([kept.Question, dropped.Question], all.Select(turn => turn.Question).ToArray());
        var carried = await HarnessConversationHistory.ReadEligibleAsync(store, "session-1", scope,
            carriedAcademicTurnIds: new HashSet<string>([kept.TurnId], StringComparer.Ordinal));
        Assert.Equal([kept.Question], carried.Select(turn => turn.Question).ToArray());
    }

    private static ChatHistoryTurn RecordingTurn(string question) => new(Guid.NewGuid().ToString("N"),
        question, "已生成 1 张待办预览卡片。", "", "对话随手录入", "gpt-6.1-terra",
        [], null, BaseTime, BaseTime.AddSeconds(2), TimeSpan.FromSeconds(2).Ticks,
        new AiTokenUsage(100, 30, 130), 1, 1, ChatHistoryTurnStatus.Completed) { IsAcademicChatContext = true };

    private sealed class NoCallsClient : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Reading the options makes no model call.");
    }

    private sealed class HistoryStore(IReadOnlyList<ChatHistoryTurn> turns) : IChatHistoryStore
    {
        public string AccountId => "10001";
        public IReadOnlyList<ChatHistorySession> ListSessions(int offset = 0, int count = 50) => [];
        public ChatHistoryPage ReadTurns(string sessionId, long? beforeSequence = null, int count = 50) => new(turns, null);
        public void SaveTurn(ChatHistorySession session, ChatHistoryTurn turn) => throw new NotSupportedException();
    }

    private static void Process(AcademicWorkflowStore store, string id, DateTimeOffset sent,
        Func<AcademicSource, AcademicCandidate> value, string group = Official, string? publisher = null)
    {
        var source = new AcademicSource(id, group, "通知群", sent) { PublisherKey = publisher };
        Assert.True(store.Enqueue(source));
        var job = Assert.Single(store.GetDueJobs(sent, 2));
        store.Apply(job, [value(job.Source)], sent);
    }

    private static AcademicCandidate Exam(DateOnly date) =>
        new("期中考试", AcademicItemKind.Event, "期中考试在周四举行", Course: "线性代数", Date: date);

    private static AcademicCandidate Todo(string title, string evidence) => new(title, AcademicItemKind.Task, evidence);

    private static AcademicCandidate Lecture(AcademicSource source, int day, int hour, int minute)
    {
        var quote = $"低碳建筑分享于11月{day}日{hour}:{minute:00}开始。";
        return new("低碳建筑分享", AcademicItemKind.Event, quote, Date: new DateOnly(2026, 11, day), Time: new TimeOnly(hour, minute),
            ScheduleEvidence: new AcademicScheduleEvidence(source, quote));
    }

    private static AcademicSource CommunitySource(string id, DateTimeOffset sent, string publisher) =>
        new(id, Community, "同学群", sent, IsCommunity: true) { PublisherKey = publisher };

    private static (AcademicNotice Notice, AcademicCandidate Candidate) CommunityLecture(AcademicSource source, int day, int hour, int minute)
    {
        var candidate = Lecture(source, day, hour, minute);
        return (new AcademicNotice(source, candidate.Evidence), candidate);
    }

    private sealed class TestArchive : IDisposable
    {
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"arior-advanced-{Guid.NewGuid():N}.db");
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
