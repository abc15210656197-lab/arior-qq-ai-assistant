using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class ModelMonitorTests
{
    [Fact]
    public void Planet_spring_settles_without_overshoot_at_different_frame_rates()
    {
        static (double Position, double Velocity) Travel(int frames)
        {
            var position = 0.0;
            var velocity = 0.0;
            for (var i = 0; i < frames; i++)
            {
                var next = ModelMonitorCanvas.AdvanceSpring(position, velocity, 150.0, 17.0, 0.5 / frames);
                Assert.InRange(next.Position, position, 150.0);
                (position, velocity) = next;
            }
            return (position, velocity);
        }

        var at60Hz = Travel(30);
        var at120Hz = Travel(60);
        Assert.Equal(at60Hz.Position, at120Hz.Position, 8);
        Assert.Equal(at60Hz.Velocity, at120Hz.Velocity, 8);
        Assert.InRange(at60Hz.Position, 149.5, 150.0);
    }

    [Theory]
    [InlineData(120)]
    [InlineData(880)]
    public void Detail_stays_near_its_ball_on_either_side(int x)
    {
        var anchor = new Point(x, 300);
        var viewport = new Rect(12, 12, 976, 676);
        var bounds = Assert.IsType<Rect>(ModelMonitorView.FindNearbyBounds(anchor, 26, viewport, new Size(320, 270), []));
        Assert.True(viewport.Contains(bounds));
        AssertNearAnchor(bounds, anchor);
        Assert.Equal(x < 500, bounds.Left + bounds.Width / 2 < 500);
    }

    [Fact]
    public void OfficialBufferDisplay_formats_all_states_and_Beijing_timestamps()
    {
        Assert.Equal("共 0 条", ModelMonitorView.FormatQueueCountLabel(0, 0));
        Assert.Equal("共 2 条", ModelMonitorView.FormatQueueCountLabel(2, 0));
        Assert.Equal("共 5 条", ModelMonitorView.FormatQueueCountLabel(5, 5));
        Assert.Equal("共 7 条", ModelMonitorView.FormatQueueCountLabel(7, 5));
        Assert.Equal("共 8 条", ModelMonitorView.FormatQueueCountLabel(0, 5, 2, 1));
        Assert.Equal("共 12 条", ModelMonitorView.FormatQueueCountLabel(12, 12, 0, 0));

        // 10:02:40 Beijing = 02:02:40 UTC
        var first = new DateTimeOffset(2026, 11, 28, 2, 2, 40, TimeSpan.Zero);
        var earliest = first.AddMinutes(10); // 10:12:40
        var latest = first.AddMinutes(20);   // 10:22:40

        // State 1: Cooldown (10:06:00 Beijing)
        var coolingNow = new DateTimeOffset(2026, 11, 28, 2, 6, 0, TimeSpan.Zero);
        var cooling = new AcademicOfficialBufferState(7, 3, first, coolingNow.AddMinutes(-1), earliest, latest, earliest, 60);
        var d1 = ModelMonitorView.FormatOfficialBufferDisplay(cooling, coolingNow);
        Assert.Equal("缓冲区 7 条 · 来自 3 个群", d1.Headline);
        Assert.Equal("冷静期中", d1.Status);
        Assert.True(d1.ShowTimeline);
        Assert.Equal("预计 10:12:40 打包", d1.EtaMain);
        Assert.Equal(" 若之后无人再发", d1.EtaNote);
        Assert.Equal(0.5, d1.CooldownFraction, 3);
        Assert.InRange(d1.NowFraction, 0.16, 0.18);
        Assert.Equal(0.5, d1.ExpectedFraction, 3);
        Assert.Equal("10:02 第一条", d1.TickStart);
        Assert.Equal("10:12 冷静期到", d1.TickCooldown);
        Assert.Equal("10:22 最晚", d1.TickLatest);

        // State 2: Still sending after cooldown (10:13:20 Beijing, expected 10:14:05)
        var activeNow = new DateTimeOffset(2026, 11, 28, 2, 13, 20, TimeSpan.Zero);
        var activeExpected = new DateTimeOffset(2026, 11, 28, 2, 14, 5, TimeSpan.Zero);
        var waitingSettle = new AcademicOfficialBufferState(12, 3, first, activeExpected.AddMinutes(-1),
            earliest, latest, activeExpected, 60);
        var d2 = ModelMonitorView.FormatOfficialBufferDisplay(waitingSettle, activeNow);
        Assert.Equal("缓冲区 12 条 · 来自 3 个群", d2.Headline);
        Assert.Equal("有人还在发，等安静 1 分钟", d2.Status);
        Assert.True(d2.ShowTimeline);
        Assert.Equal("预计 10:14:05 打包", d2.EtaMain);
        Assert.Equal(" 再有人发会顺延", d2.EtaNote);
        Assert.InRange(d2.NowFraction, 0.53, 0.54);
        Assert.InRange(d2.ExpectedFraction, 0.56, 0.58);

        // Capped at max span
        var capped = waitingSettle with { ExpectedPackAtUtc = latest };
        var dCap = ModelMonitorView.FormatOfficialBufferDisplay(capped, activeNow);
        Assert.Equal("预计 10:22:40 打包", dCap.EtaMain);
        Assert.Equal(" 已达最长跨度，不再顺延", dCap.EtaNote);

        // About to pack boundary
        var dSoon = ModelMonitorView.FormatOfficialBufferDisplay(waitingSettle with { ExpectedPackAtUtc = activeNow }, activeNow);
        Assert.Equal("即将打包", dSoon.Status);

        // State 3: Packed / sending (10:14:06 Beijing)
        var packedNow = new DateTimeOffset(2026, 11, 28, 2, 14, 6, TimeSpan.Zero);
        var sealedQuiet = new AcademicOfficialSealedState(12, 3, activeExpected, AcademicOfficialSealReason.QuietSettled, 60);
        var d3 = ModelMonitorView.FormatOfficialSealedDisplay(sealedQuiet, packedNow, isRateLimited: false);
        Assert.Equal("已打包 12 条 · 来自 3 个群", d3.Headline);
        Assert.Equal("正在送去整理", d3.Status);
        Assert.Equal("10:14:05 打包（安静满 1 分钟）\n之后来的消息会进入新的缓冲区", d3.DetailText);

        var d3Max = ModelMonitorView.FormatOfficialSealedDisplay(
            sealedQuiet with { Reason = AcademicOfficialSealReason.MaxSpanReached }, packedNow, isRateLimited: true);
        Assert.Equal("等待限流结束", d3Max.Status);
        Assert.Contains("10:14:05 打包（最长跨度到点）", d3Max.DetailText, StringComparison.Ordinal);

        var d3Manual = ModelMonitorView.FormatOfficialSealedDisplay(
            sealedQuiet with { Reason = AcademicOfficialSealReason.ManualFlush }, packedNow, isRateLimited: false);
        Assert.Contains("手动封批", d3Manual.DetailText, StringComparison.Ordinal);

        var d3Bypass = ModelMonitorView.FormatOfficialSealedDisplay(
            sealedQuiet with { Reason = AcademicOfficialSealReason.BypassRefresh }, packedNow, isRateLimited: false);
        Assert.Contains("全面刷新", d3Bypass.DetailText, StringComparison.Ordinal);

        // State 4: Deferred startup backfill
        var backfillFirst = new DateTimeOffset(2026, 11, 28, 1, 41, 0, TimeSpan.Zero); // 09:41
        var deferred = new AcademicOfficialBufferState(46, 5, backfillFirst, packedNow,
            backfillFirst.AddMinutes(10), backfillFirst.AddMinutes(20), backfillFirst.AddMinutes(10), 60, IsDeferred: true);
        var d4 = ModelMonitorView.FormatOfficialBufferDisplay(deferred, packedNow);
        Assert.Equal("缓冲区 46 条 · 来自 5 个群", d4.Headline);
        Assert.Equal("启动补查中，补查完成后一起打包", d4.Status);
        Assert.False(d4.ShowTimeline);
        Assert.Equal("补查期间不打包，也不按最长跨度截断\n第一条到达：09:41", d4.DetailText);
    }

    [Fact]
    public void ModelActivityHub_tracks_concurrent_calls_materials_streaming_abort_and_rate_limits()
    {
        var hub = new ModelActivityHub();
        var acadReq = new AiRequest(
            "gpt-6.1-terra",
            "整理学业通知并提取日程待办。",
            [new AiEvidence("m1", "明晚18:30在新教202开展健雄自习室答疑。", "2026级健雄书院通知群 · 赵老师")])
        {
            IsAcademicExtraction = true,
            AcademicGroupName = "2026级健雄书院通知群",
            WorkspaceMemory = "南京大学 2026 级技术科学试验班。",
            DynamicContextMemory = "群聊背景用于理解当前消息\n{\"knowledge_card\":\"健雄自习室=新教202/204\"}",
            AcademicExistingItems = [new AiAcademicExistingItem("m0", "item-1", "m0", "微积分作业", "Task", "微积分", null, null)]
        };
        var memReq = new AiRequest(
            "gpt-6.1-terra",
            "提炼群聊背景与知识卡。",
            [new AiEvidence("m1", "明晚18:30在新教202开展健雄自习室答疑。", "2026级健雄书院通知群 · 赵老师")])
        {
            IsAcademicMemoryLearning = true,
            IsAcademicGroupBackground = true,
            AcademicGroupName = "2026级健雄书院通知群",
            WorkspaceMemory = "南京大学 2026 级技术科学试验班。",
            DynamicContextMemory = "群聊背景用于理解当前消息\n{\"derived_group_background\":\"官方通知群\"}"
        };

        using var acadLease = hub.BeginCall(TokenAuditProvider.CodexCli, acadReq, "gpt-6.1-terra", "medium",
            4200, 1800, 600, null, false, true, CancellationToken.None, out var acadToken);
        using var memLease = hub.BeginCall(TokenAuditProvider.CodexCli, memReq, "gpt-6.1-terra", "low",
            2800, 1200, 400, null, false, true, CancellationToken.None, out var memToken);

        var activeSnap = hub.GetSnapshot();
        Assert.Equal(2, activeSnap.ActiveCallCount);
        Assert.Contains(activeSnap.ActiveCalls, c => c.Planet == ModelPlanetKind.Academic && c.Materials.Any(m => m.Kind == ModelMaterialKind.Dedup));
        Assert.Contains(activeSnap.ActiveCalls, c => c.Planet == ModelPlanetKind.Memory && c.Materials.Any(m => m.Kind == ModelMaterialKind.Profile));

        acadLease.ReportProgress(new AiStreamingProgress(0, "") { Stage = "模型正在思考", ReasoningDelta = "正在核对时间地点…" });
        acadLease.ReportProgress(new AiStreamingProgress(14, "{\"items\":[{}]}"));

        // Per-call abort cancels ONLY the targeted call's effective token.
        Assert.True(hub.AbortCall(memLease.CallId));
        Assert.True(memToken.IsCancellationRequested);
        Assert.False(acadToken.IsCancellationRequested);
        memLease.CompleteCancelled();

        var afterAbort = hub.GetSnapshot();
        Assert.Single(afterAbort.ActiveCalls);
        Assert.Contains("正在核对时间地点", afterAbort.ActiveCalls[0].ReasoningText, StringComparison.Ordinal);
        Assert.Contains("{\"items\"}".Replace("}", ""), afterAbort.ActiveCalls[0].OutputText, StringComparison.Ordinal);

        // Rate-limit failure flips top Star health to rate-limited, then a succeeding call clears it.
        var retryAt = DateTimeOffset.UtcNow.AddMinutes(15);
        acadLease.CompleteFailed(new LocalAiException("rate_limited", "请求频率或额度受限") { RetryAtUtc = retryAt, IsAccountQuota = true });
        var limited = hub.GetSnapshot();
        Assert.Empty(limited.ActiveCalls);
        Assert.True(limited.IsRateLimited);
        Assert.Equal(retryAt, limited.RateLimitRetryAtUtc);
        Assert.Equal(2, limited.RecentCalls.Count);

        using var recoveryLease = hub.BeginCall(TokenAuditProvider.CodexCli, acadReq, "gpt-6.1-terra", "medium",
            1000, 500, 200, null, false, false, CancellationToken.None, out _);
        recoveryLease.CompleteSucceeded(new AiCompletion("{\"ok\":true}", AiCompletionStatus.Completed, "stop")
        {
            Usage = new AiTokenUsage(500, 80, 580) { CachedInputTokens = 300 }
        });
        var recovered = hub.GetSnapshot();
        Assert.False(recovered.IsRateLimited);
        Assert.Equal(3, recovered.RecentCalls.Count);
        Assert.Equal("{\"ok\":true}", recovered.RecentCalls[0].OutputText);
    }

    [Fact]
    public void ModelActivityHub_bounds_recent_history_to_80_calls()
    {
        var hub = new ModelActivityHub();
        var req = new AiRequest("gpt-6.1-terra", "测试", [new AiEvidence("m1", "内容", "测试群")]);
        for (var i = 0; i < 95; i++)
        {
            using var lease = hub.BeginCall(TokenAuditProvider.CodexCli, req, "gpt-6.1-terra", null,
                400, 200, 100, null, false, false, CancellationToken.None, out _);
            lease.CompleteSucceeded(new AiCompletion($"ok-{i}", AiCompletionStatus.Completed, "stop"));
        }
        var snap = hub.GetSnapshot();
        Assert.Equal(ModelActivityHub.MaximumRecentCalls, snap.RecentCalls.Count);
        Assert.Equal("ok-94", snap.RecentCalls[0].OutputText);
    }

    [Fact]
    public void ModelActivityHub_extracts_group_name_from_learning_context_and_builds_plain_summaries()
    {
        var hub = new ModelActivityHub();
        var req = new AiRequest(
            "gpt-6.1-terra",
            "提炼群聊背景。",
            [
                new AiEvidence("r1", "请问转专业笔试大纲什么时候发？",
                    "{\"record_kind\":\"message\",\"record_scope\":\"current\",\"sent_at\":\"2026-12-01T10:15:00Z\"}")
                {
                    QqMessageSources = [new("g9", "2026级转专业交流群", "m1")],
                    AcademicLearningContext = "{\"original_sources\":[{\"group_id\":\"g9\",\"group_name\":\"2026级转专业交流群\",\"sender\":\"张三\",\"source_sent_at\":\"2026-12-01T10:15:00Z\"}]}"
                }
            ])
        {
            IsAcademicMemoryLearning = true,
            IsAcademicGroupBackground = true,
            DynamicContextMemory = "{\"user_confirmed_clarifications\":null,\"user_group_note\":null}"
        };

        using var lease = hub.BeginCall(TokenAuditProvider.CodexCli, req, "gpt-6.1-terra", "medium",
            3200, 1200, 400, null, false, true, CancellationToken.None, out _);

        var active = Assert.Single(hub.GetSnapshot().ActiveCalls);
        Assert.Equal("2026级转专业交流群", active.Title);

        var bgMat = Assert.Single(active.Materials, m => m.Kind == ModelMaterialKind.GroupBackground);
        Assert.Contains("空模板", bgMat.EffectivePlainSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("user_confirmed_clarifications", bgMat.EffectivePlainSummary, StringComparison.Ordinal);
        Assert.Contains("user_confirmed_clarifications", bgMat.PreviewText, StringComparison.Ordinal);

        var msgMat = Assert.Single(active.Materials, m => m.Kind == ModelMaterialKind.QqMessages);
        Assert.Contains("2026级转专业交流群", msgMat.EffectivePlainSummary, StringComparison.Ordinal);
        Assert.Equal(["m1"], Assert.Single(msgMat.QqMessageGroups).MessageIds);
        Assert.DoesNotContain("record_scope", msgMat.EffectivePlainSummary, StringComparison.Ordinal);

        var plainLive = ModelActivityHub.FormatPlainLiveOutput(
            "[{\"topic\":\"用途\",\"summary\":\"群内交流转专业与大类分流\",\"kind\":\"context\"");
        Assert.NotNull(plainLive);
        Assert.Contains("【用途】群内交流转专业与大类分流", plainLive!, StringComparison.Ordinal);
    }

    [Fact]
    public void ModelActivityHub_dedup_material_includes_dates_prioritizes_expanded_items_and_avoids_wire_aliases()
    {
        var hub = new ModelActivityHub();
        var req = new AiRequest(
            "gpt-6.1-terra",
            "整理学业通知。",
            [new AiEvidence("m1", "关于期中考试地点变更的通知。", "2026级健雄书院通知群 · 教务")])
        {
            IsAcademicExtraction = true,
            AcademicGroupName = "2026级健雄书院通知群",
            AcademicSavedItemComparisons =
            [
                new("线性代数期中测验", AcademicItemKind.Event, "线性代数", null, AcademicDateRole.Start,
                    new DateOnly(2026, 12, 6), new TimeOnly(14, 0), new TimeOnly(16, 0), "仙II-205", null, null, null, true, false)
                {
                    ItemId = "item-la-mid"
                },
                new("微积分第六章作业", AcademicItemKind.Task, "微积分", null, AcademicDateRole.Deadline,
                    new DateOnly(2026, 12, 4), new TimeOnly(23, 59), null, null, null, null, null, true, false)
                {
                    ItemId = "item-calc-6"
                },
                new("健雄自习室系列答疑", AcademicItemKind.Event, null, null, AcademicDateRole.Start,
                    null, null, null, null, null, null, null, true, false)
                {
                    ItemId = "item-sessions",
                    HasSessions = true
                },
                new("线性代数带星号内容不考", AcademicItemKind.Notice, "线性代数", null, AcademicDateRole.Unspecified,
                    null, null, null, null, null, null, null, true, false)
                {
                    ItemId = "item-notice"
                }
            ],
            AcademicExpandedSavedItems =
            [
                new("m1", new AcademicSavedItemDetail(
                    "item-la-mid", "线性代数期中测验", AcademicItemKind.Event, "线性代数", "2026级",
                    AcademicDateRole.Start, new DateOnly(2026, 12, 6), new TimeOnly(14, 0), new TimeOnly(16, 0),
                    "仙II-205", null, "闭卷考试", "教务通知原文", null, null, true, false, false))
            ],
            AcademicExistingItems =
            [
                new("m1", "t1", "m0", "英语读写补课", "Event", "大学英语", new DateOnly(2026, 12, 8), new TimeOnly(19, 0))
            ]
        };

        using var lease = hub.BeginCall(TokenAuditProvider.CodexCli, req, "gpt-6.1-terra", "medium",
            4800, 1200, 600, null, false, true, CancellationToken.None, out _);

        var dedup = Assert.Single(Assert.Single(hub.GetSnapshot().ActiveCalls).Materials,
            m => m.Kind == ModelMaterialKind.Dedup);

        Assert.Equal(5, dedup.DedupItems.Count);
        Assert.True(dedup.DedupItems[0].IsExpandedDetail);
        Assert.Equal("item-la-mid", dedup.DedupItems[0].ItemId);
        Assert.Equal("2026-12-06 14:00–16:00", dedup.DedupItems[0].TimeLabel);

        var calc = Assert.Single(dedup.DedupItems, i => i.ItemId == "item-calc-6");
        Assert.Equal("2026-12-04 23:59 截止", calc.TimeLabel);
        Assert.Equal("待办", calc.KindLabel);

        var multi = Assert.Single(dedup.DedupItems, i => i.ItemId == "item-sessions");
        Assert.Equal("多场次日程", multi.TimeLabel);

        var notice = Assert.Single(dedup.DedupItems, i => i.ItemId == "item-notice");
        Assert.Equal("未定时间", notice.TimeLabel);

        var existing = Assert.Single(dedup.DedupItems, i => i.Title == "英语读写补课");
        Assert.Equal("", existing.ItemId); // wire alias "t1" must never leak as a persisted ItemId
        Assert.Equal("2026-12-08 19:00", existing.TimeLabel);

        Assert.Contains("2026-12-06 14:00–16:00", dedup.EffectivePlainSummary, StringComparison.Ordinal);
        Assert.Contains("已按模型请求展开完整详情", dedup.EffectivePlainSummary, StringComparison.Ordinal);
        Assert.Contains("2026-12-04 23:59 截止", dedup.PreviewText, StringComparison.Ordinal);
    }

    [Fact]
    public void ModelActivityHub_truthfulness_guards_rate_limits_providers_model_default_and_continuations()
    {
        var hub = new ModelActivityHub();
        Assert.Equal("", hub.GetSnapshot().ActiveModelId);

        var req = new AiRequest("qwen3.5-plus", "整理学业通知。",
            [new AiEvidence("m1", "今天下午答疑改到 204。", "2026级健雄书院通知群 · 助教")])
        {
            IsAcademicExtraction = true,
            WorkspaceMemory = "个人档案"
        };

        // 1. HTTP 503 with Retry-After must NOT be misclassified as rate-limited.
        using (var outage = hub.BeginCall(TokenAuditProvider.CodexCli, req, "gpt-6.1-terra", "medium",
            1200, 400, 200, null, false, false, CancellationToken.None, out _))
        {
            outage.CompleteFailed(new LocalAiException("request_failed", "服务暂不可用") { RetryAtUtc = DateTimeOffset.UtcNow.AddMinutes(5) });
        }
        var afterOutage = hub.GetSnapshot();
        Assert.False(afterOutage.IsRateLimited);
        Assert.Equal(ModelCallOutcome.Failed, afterOutage.RecentCalls[0].Outcome);

        // 2. Codex provider_rate_limited WITHOUT RetryAtUtc must keep RateLimitRetryAtUtc == null (never fabricate +2 min!).
        using (var rl = hub.BeginCall(TokenAuditProvider.CodexCli, req, "gpt-6.1-terra", "medium",
            1200, 400, 200, null, false, false, CancellationToken.None, out _))
        {
            rl.CompleteFailed(new LocalAiException("provider_rate_limited", "请求过于频繁"));
        }
        var afterRl = hub.GetSnapshot();
        Assert.True(afterRl.IsRateLimited);
        Assert.False(afterRl.IsAccountQuotaLimited);
        Assert.Null(afterRl.RateLimitRetryAtUtc);
        Assert.Equal(ModelCallOutcome.RateLimited, afterRl.RecentCalls[0].Outcome);

        // 3. Succeeding on a DIFFERENT provider (QwenApi) must not wipe CodexCli's rate-limit state.
        using (var qwen = hub.BeginCall(TokenAuditProvider.QwenApi, req, "qwen3.5-plus", null,
            1200, 400, 200, null, false, false, CancellationToken.None, out _))
        {
            qwen.CompleteSucceeded(new AiCompletion("ok", AiCompletionStatus.Completed, "stop"));
        }
        Assert.True(hub.GetSnapshot().IsRateLimited);

        // 4. SwitchToContinuation replaces full materials with truthful delta bytes.
        using (var cont = hub.BeginCall(TokenAuditProvider.CodexCli, req, "gpt-6.1-terra", "medium",
            18000, 4000, 2000, null, false, true, CancellationToken.None, out _))
        {
            cont.SwitchToContinuation(320);
            var active = Assert.Single(hub.GetSnapshot().ActiveCalls);
            Assert.Equal(320, active.TotalInputBytes);
            var mat = Assert.Single(active.Materials);
            Assert.Equal("续接增量", mat.ShortName);
            Assert.Equal(320, mat.Bytes);
            cont.CompleteSucceeded(new AiCompletion("ok", AiCompletionStatus.Completed, "stop"));
        }
        // Same provider succeeding clears the CodexCli rate-limit state.
        Assert.False(hub.GetSnapshot().IsRateLimited);

        // 5. Cross-day and cross-year timestamps never strip their date.
        var nowUtc = new DateTimeOffset(2026, 12, 2, 3, 52, 0, TimeSpan.Zero); // 2026-12-02 11:52 Beijing
        Assert.Equal("11:58", ModelMonitorView.FormatBeijingStamp(nowUtc.AddMinutes(6), nowUtc));
        Assert.Equal("12-05 11:53", ModelMonitorView.FormatBeijingStamp(nowUtc.AddDays(3).AddMinutes(1), nowUtc));
        Assert.Equal("2027-01-02 11:53", ModelMonitorView.FormatBeijingStamp(new DateTimeOffset(2027, 1, 2, 3, 53, 0, TimeSpan.Zero), nowUtc));
    }

    // Invoked inside GroupMemoryManagementRenderTests.WpfHost so Application resources are loaded.
    internal static void AssertModelMonitorWindowRendersAndControls()
    {
        AssertSnapshotRefreshFollowsVisibilityAndCooldownExpiresInLedger();

        var now = DateTimeOffset.UtcNow;
        var hub = new ModelActivityHub();
        var acadReq = new AiRequest(
            "gpt-6.1-terra",
            "整理学业通知并核对查重清单。",
            [
                new AiEvidence("m1", "【健雄自习室预告】明晚 18:30-20:30 在新教202与204开放，设微积分/线代/智c/信物答疑。", "2026级健雄书院通知群 · 赵老师"),
                new AiEvidence("m2", "以上同学成功报名秋游活动，请尽快加入活动QQ群。", "2026级健雄书院通知群 · 杜元丰")
            ])
        {
            IsAcademicExtraction = true,
            AcademicGroupName = "2026级健雄书院通知群",
            WorkspaceMemory = "南京大学 2026 级技术科学试验班，健雄书院。",
            DynamicContextMemory = "群聊背景用于理解当前消息\n{\"knowledge_card\":\"健雄自习室=新教202/204\"}",
            AcademicSavedItemComparisons =
            [
                new("微积分第六章作业", AcademicItemKind.Task, "微积分", null, AcademicDateRole.Deadline,
                    new DateOnly(2026, 12, 4), new TimeOnly(23, 59), null, null, null, null, null, true, false)
                {
                    ItemId = "item-calc-6"
                }
            ]
        };
        var memReq = new AiRequest(
            "gpt-6.1-terra",
            "增量提炼群聊背景与知识卡。",
            [new AiEvidence("m1", "【健雄自习室预告】明晚 18:30-20:30 在新教202与204开放。", "2026级健雄书院通知群 · 赵老师")])
        {
            IsAcademicMemoryLearning = true,
            IsAcademicGroupBackground = true,
            AcademicGroupName = "2026级健雄书院通知群",
            WorkspaceMemory = "南京大学 2026 级技术科学试验班，健雄书院。",
            DynamicContextMemory = "群聊背景用于理解当前消息\n{\"derived_group_background\":\"官方通知群\"}"
        };

        var mergedRateLimit = new AcademicProcessingRunRecord(
            "run-rl-1", now.AddMinutes(-25), now.AddMinutes(-4),
            AcademicProcessingRunMode.Official, "g1", "2026级健雄书院通知群", "gpt-6.1-terra",
            AcademicProcessingRunStatus.Failed, 2, 0, 0, 0, 0, "模型请求频率或额度受限，稍后自动重试。",
            [new AcademicProcessingRunEntry("m1", now.AddMinutes(-30), "赵老师", "自习室通知", AcademicProcessingEntryOutcome.Failed, "额度受限", [])])
        {
            ConsecutiveRepeatCount = 5
        };

        var workflow = new AcademicWorkflowSnapshot(true, DateTimeOffset.UnixEpoch, ["g1"], [], 2, 0, true, true, null, 1);
        var source = new MonitorTestDrawerSource(new AcademicDrawerSnapshot(workflow, [new("g1", "2026级健雄书院通知群")], "整理中", false)
        {
            ProcessingLedger = [mergedRateLimit],
            ProcessingLiveState = new AcademicProcessingLiveState(true, "2026级健雄书院通知群", "模型核对中", now.AddSeconds(-15), 2, [])
        });

        // 1. AcademicDrawer hides the retired LedgerTab from user navigation.
        var drawer = new AcademicDrawer(source);
        var ledgerTab = Assert.IsType<ToggleButton>(drawer.FindName("LedgerTab"));
        Assert.Equal(Visibility.Collapsed, ledgerTab.Visibility);
        drawer.Detach();

        // 2. MainWindow embeds ModelMonitorView directly inside the purple shell and updates capsule state.
        using var mainVm = new MainWindowViewModel(
            new LocalMessageQueryService(new InMemoryMessageCatalog()), [],
            new(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(7), TimeZoneInfo.Utc));
        var mainWindow = new MainWindow
        {
            DataContext = mainVm,
            Width = 1280,
            Height = 800,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000,
            Top = -10000,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        try
        {
            mainWindow.ConfigureAcademicDrawer(source);
            mainWindow.ConfigureModelMonitor(hub);
            mainWindow.Show();
            FlushDispatcher();

            var capsuleText = Assert.IsType<TextBlock>(mainWindow.FindName("ModelMonitorCapsuleText"));
            Assert.Equal("监控", capsuleText.Text);
            Assert.False(mainWindow.IsModelMonitorOpen);
            hub.ObserveProviderCooldown(DateTimeOffset.UtcNow.AddSeconds(2));
            FlushDispatcher();
            Assert.Equal("监控 · 受限", capsuleText.Text);
            Assert.True(WaitForMonitorState(() => capsuleText.Text == "监控"));

            using var l1 = hub.BeginCall(TokenAuditProvider.CodexCli, acadReq, "gpt-6.1-terra", "medium",
                12400, 6200, 2100, null, false, true, CancellationToken.None, out var t1);
            using var l2 = hub.BeginCall(TokenAuditProvider.CodexCli, memReq, "gpt-6.1-terra", "low",
                7800, 3100, 1100, null, false, true, CancellationToken.None, out _);
            l1.ReportProgress(new AiStreamingProgress(0, "") { Stage = "模型核对中", ReasoningDelta = "正在识别自习室时间与地点，并与 1 项已存作业比对去重…" });
            l1.ReportProgress(new AiStreamingProgress(38, "{\"decisions\":[{\"action\":\"create\"}]}"));
            FlushDispatcher();
            Assert.Equal("监控 · 2", capsuleText.Text);

            // 3. Open embedded ModelMonitorView inside MainWindow and verify rendering, demo scenarios, tabs, and live abort.
            mainWindow.OpenModelMonitor();
            FlushDispatcher();
            mainWindow.UpdateLayout();
            FlushDispatcher();
            Assert.True(mainWindow.IsModelMonitorOpen);

            var monitor = Assert.IsType<ModelMonitorView>(mainWindow.FindName("ModelMonitorPanel"));
            var monitorHost = Assert.IsType<Grid>(mainWindow.FindName("ModelMonitorHost"));
            var canvas = Assert.IsType<ModelMonitorCanvas>(monitor.FindName("OrbitCanvas"));
            var detailHost = Assert.IsType<Canvas>(monitor.FindName("OrbitDetailHost"));
            var headerSummary = Assert.IsType<TextBlock>(monitor.FindName("HeaderSummaryText"));
            Assert.Contains("进行中 2", headerSummary.Text, StringComparison.Ordinal);

            var pageTabs = Assert.IsType<StackPanel>(monitor.FindName("MonitorPageTabs"));
            Assert.Equal(new[] { "实时监控", "整理流水" }, pageTabs.Children.OfType<RadioButton>().Select(tab => (string)tab.Content));
            var simulationBar = Assert.IsType<Border>(monitor.FindName("DemoScenarioBar"));
            var testMode = Assert.IsType<Button>(monitor.FindName("TestModeButton"));
            Assert.False(simulationBar.IsVisible);
            Assert.True(testMode.IsVisible);
            Assert.Equal("测试模式", testMode.Content);
            var shortcut = Assert.IsType<Button>(monitor.FindName("MemoryLane"));
            var memoryLaneStatus = Assert.IsType<TextBlock>(monitor.FindName("MemoryStatusSummary"));
            Assert.Empty(detailHost.Children);
            Assert.Null(monitor.FindName("FocusTitleText"));
            canvas.SettleLayoutForTest();
            var academicSelection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Academic, CallId: l1.CallId);
            var memorySelection = new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Memory);
            var originalPlanet = canvas.GetSelectionAnchor(academicSelection).Center;
            var distantPlanet = canvas.GetSelectionAnchor(memorySelection).Center;
            var academic = monitor.OpenDetail(academicSelection);
            canvas.SettleLayoutForTest();
            mainWindow.UpdateLayout();
            AssertNearAnchor(DetailBounds(academic), originalPlanet);
            Assert.Equal(originalPlanet, canvas.GetSelectionAnchor(academicSelection).Center);
            var stream = Assert.IsType<Expander>(academic.FindName("StreamExpander"));
            var preview = Assert.IsType<TextBlock>(academic.FindName("StreamPreviewText"));
            var streamBody = Assert.IsType<TextBox>(academic.FindName("StreamBodyText"));
            Assert.NotEmpty(memoryLaneStatus.Text);
            Assert.False(stream.IsExpanded);
            Assert.True(preview.IsVisible);
            Assert.Contains("已收到模型返回", preview.Text, StringComparison.Ordinal);
            Assert.StartsWith("【实时输出】", streamBody.Text, StringComparison.Ordinal);

            var materialRows = Assert.IsType<StackPanel>(academic.FindName("MaterialsListHost"));
            var materialRow = Assert.IsType<Border>(materialRows.Children[0]);
            var materialStack = Assert.IsType<StackPanel>(materialRow.Child);
            var materialHeader = Assert.IsType<DockPanel>(materialStack.Children[0]);
            var details = Assert.IsType<Border>(materialStack.Children[1]);
            materialHeader.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            Assert.True(details.IsVisible);
            var detailsBody = Assert.IsType<StackPanel>(details.Child);
            var rawButton = Assert.IsType<Button>(detailsBody.Children[1]);
            rawButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, rawButton));
            var raw = Assert.IsType<Border>(detailsBody.Children[2]);
            Assert.True(raw.IsVisible);
            mainWindow.UpdateLayout();
            FlushDispatcher();
            var scroll = Assert.IsType<ScrollViewer>(academic.FindName("MonitorInspectorScroll"));
            var offset = scroll.VerticalOffset;
            l1.ReportProgress(new AiStreamingProgress(0, "") { Stage = "模型核对输出中", ReasoningDelta = "继续核对地点。" });
            FlushDispatcher();
            Assert.Same(materialRow, materialRows.Children[0]);
            Assert.True(raw.IsVisible);
            Assert.Equal(offset, scroll.VerticalOffset);
            rawButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, rawButton));
            materialHeader.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            Assert.False(details.IsVisible);

            l2.ReportProgress(new AiStreamingProgress(26, "已找到自习室的群聊背景。"));
            FlushDispatcher();
            Assert.Equal("已有输出", memoryLaneStatus.Text);
            var memoryAnchor = canvas.GetSelectionAnchor(memorySelection).Center;
            shortcut.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, shortcut));
            var memory = Assert.Single(detailHost.Children.OfType<Border>()
                .Select(surface => surface.Child).OfType<ModelMonitorDetails>(), pane => pane.Selection == memorySelection);
            mainWindow.UpdateLayout();
            FlushDispatcher();
            Assert.Equal("群聊记忆", Assert.IsType<TextBlock>(memory.FindName("FocusTitleText")).Text);
            var memoryPreview = Assert.IsType<TextBlock>(memory.FindName("StreamPreviewText"));
            var memoryStream = Assert.IsType<Expander>(memory.FindName("StreamExpander"));
            Assert.True(memoryPreview.IsVisible);
            Assert.Equal("已找到自习室的群聊背景。", memoryPreview.Text);
            memoryStream.IsExpanded = true;
            FlushDispatcher();
            Assert.False(memoryPreview.IsVisible);
            Assert.True(preview.IsVisible);
            memoryStream.IsExpanded = false;
            Assert.Equal(2, detailHost.Children.Count);
            AssertNearAnchor(DetailBounds(memory), memoryAnchor);
            Assert.False(DetailBounds(academic).IntersectsWith(DetailBounds(memory)));
            canvas.SettleLayoutForTest();
            Assert.Equal(originalPlanet, canvas.GetSelectionAnchor(academicSelection).Center);
            Assert.Equal(distantPlanet, canvas.GetSelectionAnchor(memorySelection).Center);
            foreach (var box in new[] { DetailBounds(academic), DetailBounds(memory) })
            {
                foreach (var selection in new[] { academicSelection, memorySelection })
                {
                    var node = canvas.GetSelectionAnchor(selection);
                    var nearestX = Math.Clamp(node.Center.X, box.Left, box.Right);
                    var nearestY = Math.Clamp(node.Center.Y, box.Top, box.Bottom);
                    Assert.True((node.Center - new Point(nearestX, nearestY)).Length >= node.Radius);
                }
            }
            var panelCapturePath = Environment.GetEnvironmentVariable("ARIOR_CAPTURE_MONITOR_PNG");
            if (!string.IsNullOrWhiteSpace(panelCapturePath) && mainWindow.Content is FrameworkElement rootForPanels)
            {
                WaitForMonitorMotion();
                SaveElementPng(rootForPanels, Path.Combine(Path.GetDirectoryName(panelCapturePath)!, "wpf-monitor-overlay.png"));
            }
            var orbitHost = Assert.IsType<Grid>(monitor.FindName("OrbitHost"));
            orbitHost.Width = 345;
            orbitHost.Height = 370;
            mainWindow.UpdateLayout();
            FlushDispatcher();
            WaitForMonitorMotion();
            Assert.Same(memory.Parent, Assert.Single(detailHost.Children.Cast<UIElement>()));
            Assert.Null(VisualTreeHelper.GetParent(Assert.IsType<Border>(academic.Parent)));
            var closeDetail = Assert.IsType<Button>(memory.FindName("CloseDetailButton"));
            closeDetail.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, closeDetail));
            WaitForMonitorMotion();
            Assert.Empty(detailHost.Children);
            orbitHost.ClearValue(FrameworkElement.WidthProperty);
            orbitHost.ClearValue(FrameworkElement.HeightProperty);
            mainWindow.UpdateLayout();

            // Verify 16px top-left geometric clip is applied cleanly to the right galaxy host.
            var galaxyClipHost = Assert.IsType<Grid>(monitor.FindName("GalaxyClipHost"));
            Assert.NotNull(galaxyClipHost.Clip);

            testMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, testMode));
            Assert.True(simulationBar.IsVisible);
            Assert.Equal("退出测试", testMode.Content);
            Assert.Equal(0, canvas.ActivePlanetNodeCount);
            monitor.ExecuteFocusAction(("refresh", "", ModelPlanetKind.Academic));
            Assert.Equal(0, source.RefreshCalls);
            Assert.IsType<RadioButton>(monitor.FindName("DemoDualRadio")).IsChecked = true;
            FlushDispatcher();
            monitor.UpdateLayout();
            FlushDispatcher();
            Assert.True(monitor.IsDemoMode);
            Assert.Equal(2, hub.GetSnapshot().ActiveCallCount);

            // Verify window resize snaps planet/material positions immediately on the same layout pass (zero lag).
            // The demo change just closed the open panes. Start the resize check from the settled full width.
            canvas.SettleLayoutForTest();
            var beforePos = canvas.GetNodePositions(ModelPlanetKind.Academic, ModelMaterialKind.GroupBackground);
            mainWindow.Width = 1020;
            mainWindow.Height = 680;
            mainWindow.UpdateLayout();
            FlushDispatcher();
            var shrunkPos = canvas.GetNodePositions(ModelPlanetKind.Academic, ModelMaterialKind.GroupBackground);
            Assert.NotEqual(beforePos.Planet.X, shrunkPos.Planet.X);
            Assert.True(shrunkPos.Planet.X < beforePos.Planet.X, "Planet should immediately snap left when window narrows.");
            mainWindow.Width = 1280;
            mainWindow.Height = 800;
            mainWindow.UpdateLayout();
            FlushDispatcher();

            // Optional real WPF visual capture of MainWindow + embedded ModelMonitorView in dual mode.
            var capturePath = Environment.GetEnvironmentVariable("ARIOR_CAPTURE_MONITOR_PNG");
            if (!string.IsNullOrWhiteSpace(capturePath) && mainWindow.Content is FrameworkElement rootElement)
            {
                SaveElementPng(rootElement, capturePath);
            }

            // Inspect a Material Planet directly: verifies plain-language Layer 1 card + collapsed Layer 2 raw expander.
            var material = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Material, Material: ModelMaterialKind.GroupBackground));
            FlushDispatcher();
            monitor.UpdateLayout();
            FlushDispatcher();
            var matPanel = Assert.IsType<StackPanel>(material.FindName("MaterialFocusPanel"));
            var matPlain = Assert.IsType<TextBlock>(material.FindName("MaterialPlainSummaryText"));
            var matRawExpander = Assert.IsType<Expander>(material.FindName("MaterialRawExpander"));
            Assert.Equal(Visibility.Visible, matPanel.Visibility);
            Assert.Contains("健雄书院", matPlain.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("derived_group_background", matPlain.Text, StringComparison.Ordinal);
            Assert.False(matRawExpander.IsExpanded);
            AssertInspectorKeepsTextWidth(material, matPlain, matRawExpander);

            if (!string.IsNullOrWhiteSpace(capturePath) && mainWindow.Content is FrameworkElement rootForMaterial)
            {
                var matCapturePath = Path.Combine(Path.GetDirectoryName(capturePath)!, "wpf-monitor-material.png");
                SaveElementPng(rootForMaterial, matCapturePath);
            }

            monitor.SelectDemoScenario("split3");
            canvas.SettleLayoutForTest();
            FlushDispatcher();
            monitor.UpdateLayout();
            FlushDispatcher();
            Assert.Equal(3, canvas.ActivePlanetNodeCount);
            Assert.Equal(5, canvas.PlanetNodeCount);
            var splitCoords = canvas.GetActivePlanetPositions();
            ModelMonitorOrbitTests.AssertSharedTriangle(splitCoords, canvas.ActualWidth);
            var parallel = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Planet, Planet: ModelPlanetKind.Memory));
            var splitHost = Assert.IsType<StackPanel>(parallel.FindName("SplitCallsHost"));
            Assert.Equal(Visibility.Visible, splitHost.Visibility);
            Assert.Equal(3, splitHost.Children.Count);
            var splitCard = splitHost.Children[0];
            monitor.RefreshInspectors();
            Assert.Same(splitCard, splitHost.Children[0]);

            // Clicking a specific split planet (non-null CallId) focuses that single lane rather than repeating the 3-way list.
            var splitSingle = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Planet,
                Planet: ModelPlanetKind.Memory, CallId: "demo-mem-2"));
            Assert.Equal(Visibility.Collapsed, Assert.IsType<StackPanel>(splitSingle.FindName("SplitCallsHost")).Visibility);
            Assert.Equal("群聊记忆 2", Assert.IsType<TextBlock>(splitSingle.FindName("FocusTitleText")).Text);
            Assert.True(monitor.TryCloseTopDetailPane());
            WaitForMonitorMotion();
            if (!string.IsNullOrWhiteSpace(capturePath) && mainWindow.Content is FrameworkElement rootForSplit)
            {
                var splitCapturePath = Path.Combine(Path.GetDirectoryName(capturePath)!, "wpf-monitor-split3.png");
                SaveElementPng(rootForSplit, splitCapturePath);
            }

            var splitClose = Assert.IsType<Button>(parallel.FindName("CloseDetailButton"));
            splitClose.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, splitClose));
            WaitForMonitorMotion();
            var qq = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Material, Material: ModelMaterialKind.QqMessages));
            mainWindow.UpdateLayout();
            WaitForMonitorMotion();
            var qqRows = Assert.IsType<StackPanel>(qq.FindName("MaterialQqGroupsHost"));
            Assert.Equal(3, qqRows.Children.Count);
            Assert.All(qqRows.Children.Cast<FrameworkElement>(), row => Assert.IsType<Button>(row));
            Assert.All(qqRows.Children.Cast<FrameworkElement>(), ModelMonitorSourceRowsTests.AssertQqGroupRowIsReadable);
            Assert.InRange(DetailBounds(qq).Height, 100, 185);
            Assert.False(Assert.IsType<TextBlock>(qq.FindName("FocusMetaText")).IsVisible);
            Assert.False(Assert.IsType<Button>(qq.FindName("MaterialBackToPlanetButton")).IsVisible);
            if (!string.IsNullOrWhiteSpace(capturePath) && mainWindow.Content is FrameworkElement rootForQq)
                SaveElementPng(rootForQq, Path.Combine(Path.GetDirectoryName(capturePath)!, "monitor-qq-groups.png"));

            monitor.SelectDemoScenario("triple");
            FlushDispatcher();
            Assert.Contains("进行中 3", headerSummary.Text, StringComparison.Ordinal);

            monitor.SelectDemoScenario("ratelimit");
            FlushDispatcher();
            var star = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Star));
            var focusTitle = Assert.IsType<TextBlock>(star.FindName("FocusTitleText"));
            Assert.DoesNotContain("恒星", focusTitle.Text, StringComparison.Ordinal);
            var starRows = Assert.IsType<StackPanel>(star.FindName("StarPlanetsList"));
            var firstStar = starRows.Children[0];
            monitor.RefreshInspectors();
            Assert.Same(firstStar, starRows.Children[0]);

            // Return to live data and test History/Control tabs + real abort.
            testMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, testMode));
            FlushDispatcher();
            Assert.False(monitor.IsDemoMode);
            Assert.False(simulationBar.IsVisible);
            Assert.Equal("测试模式", testMode.Content);

            Assert.Null(monitor.FindName("HistoryTabButton"));
            Assert.Null(monitor.FindName("ControlTabButton"));
            Assert.True(Assert.IsType<StackPanel>(monitor.FindName("ControlPanel")).IsVisible);
            Assert.True(shortcut.IsVisible);
            // Group memory must be an explicit action button, NOT a misleading persistent toggle switch.
            Assert.Null(monitor.FindName("GroupMemoryRunningToggle"));
            var memActionBtn = Assert.IsType<Button>(monitor.FindName("GroupMemoryActionButton"));
            Assert.Equal("立即更新群记忆", memActionBtn.Content);
            if (!string.IsNullOrWhiteSpace(capturePath) && mainWindow.Content is FrameworkElement rootForControl)
            {
                var ctrlCapturePath = Path.Combine(Path.GetDirectoryName(capturePath)!, "wpf-monitor-control.png");
                SaveElementPng(rootForControl, ctrlCapturePath);
            }

            // Clicking a Dedup saved item jumps straight to AcademicDrawer with return route back to ModelMonitor.
            var dedupDetail = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Material, Material: ModelMaterialKind.Dedup));
            mainWindow.UpdateLayout();
            FlushDispatcher();
            var dedupJump = Assert.IsType<Button>(dedupDetail.FindName("MaterialJumpActionButton"));
            Assert.Equal(Visibility.Visible, dedupJump.Visibility);
            var dedupHost = Assert.IsType<StackPanel>(dedupDetail.FindName("MaterialDedupItemsHost"));
            Assert.Equal(Visibility.Visible, dedupHost.Visibility);
            var dedupRow = Assert.IsType<Button>(Assert.Single(dedupHost.Children.Cast<UIElement>()));
            var dedupTag = Assert.IsType<ModelMonitorDedupItemTarget>(dedupRow.Tag);
            Assert.Equal("item-calc-6", dedupTag.ItemId);
            Assert.Equal("2026-12-04 23:59 截止", dedupTag.TimeLabel);
            dedupRow.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, dedupRow));
            FlushDispatcher();
            Assert.False(mainWindow.IsModelMonitorOpen);
            Assert.True(mainWindow.CanReturnToModelMonitor);
            Assert.True(mainWindow.ReturnToModelMonitor());
            WaitForMonitorMotion(() => monitor.MonitorSidebarRail.OpacityMask is null);
            Assert.True(mainWindow.IsModelMonitorOpen);
            Assert.False(mainWindow.CanReturnToModelMonitor);

            // Clicking Profile material jump button opens Personal Memory tab and returns cleanly to ModelMonitor.
            var profileDetail = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Material, Material: ModelMaterialKind.Profile));
            mainWindow.UpdateLayout();
            FlushDispatcher();
            var profileJump = Assert.IsType<Button>(profileDetail.FindName("MaterialJumpActionButton"));
            Assert.Equal(Visibility.Visible, profileJump.Visibility);
            profileJump.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, profileJump));
            FlushDispatcher();
            Assert.False(mainWindow.IsModelMonitorOpen);
            Assert.True(mainVm.IsMemoryManagementVisible);
            Assert.Equal(0, Assert.IsType<TabControl>(mainWindow.FindName("MemoryManagementTabs")).SelectedIndex);
            Assert.True(mainWindow.CanReturnToModelMonitor);
            Assert.True(mainWindow.ReturnToModelMonitor());
            WaitForMonitorMotion(() => monitor.MonitorSidebarRail.OpacityMask is null);
            Assert.True(mainWindow.IsModelMonitorOpen);
            Assert.False(mainVm.IsMemoryManagementVisible);
            Assert.False(mainWindow.CanReturnToModelMonitor);

            var liveDetail = monitor.OpenDetail(new MonitorSelection(MonitorSelectionKind.Planet,
                Planet: ModelPlanetKind.Academic, CallId: l1.CallId));
            var abortBtn = Assert.IsType<Button>(liveDetail.FindName("FocusPrimaryActionButton"));
            Assert.Equal("中止调用", abortBtn.Content);
            abortBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, abortBtn));
            Assert.True(t1.IsCancellationRequested);

            var ledgerTabButton = Assert.IsType<RadioButton>(monitor.FindName("MonitorLedgerPageTab"));
            var livePageButton = Assert.IsType<RadioButton>(monitor.FindName("MonitorLivePageTab"));
            ledgerTabButton.IsChecked = true;
            mainWindow.UpdateLayout();
            var ledgerHost = Assert.IsType<ContentControl>(monitor.FindName("MonitorLedgerHost"));
            Assert.True(ledgerHost.RenderTransform.Value.IsIdentity);
            var legacyLedger = Assert.IsType<AcademicDrawer>(ledgerHost.Content);
            Assert.True(SpinWait.SpinUntil(() =>
            {
                FlushDispatcher();
                return legacyLedger.SnapshotRefreshTask.IsCompleted;
            }, TimeSpan.FromSeconds(5)));
            mainWindow.UpdateLayout();
            Assert.True(legacyLedger.IsVisible);
            Assert.False(canvas.IsVisible);
            Assert.True(Assert.IsType<ScrollViewer>(monitor.FindName("MonitorInspectorScroll")).IsVisible);
            var ledgerList = Assert.IsAssignableFrom<ItemsControl>(legacyLedger.FindName("LedgerList"));
            Assert.Single(ledgerList.Items.Cast<object>());
            var memoryFilter = Assert.IsType<ToggleButton>(legacyLedger.FindName("LedgerFilterGroupMemoryButton"));
            memoryFilter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, memoryFilter));
            Assert.Empty(ledgerList.Items.Cast<object>());
            var failedFilter = Assert.IsType<ToggleButton>(legacyLedger.FindName("LedgerFilterFailedButton"));
            failedFilter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, failedFilter));
            Assert.Single(ledgerList.Items.Cast<object>());
            livePageButton.IsChecked = true;
            Assert.False(legacyLedger.IsVisible);
            Assert.True(canvas.IsVisible);
            Assert.True(Assert.IsType<Grid>(monitor.FindName("LiveGalaxyPanel")).RenderTransform.Value.IsIdentity);
            ledgerTabButton.IsChecked = true;
            Assert.Same(legacyLedger, ledgerHost.Content);
            Assert.True(failedFilter.IsChecked == true);
            if (!string.IsNullOrWhiteSpace(capturePath) && mainWindow.Content is FrameworkElement rootForLedger)
            {
                WaitForMonitorMotion();
                mainWindow.UpdateLayout();
                FlushDispatcher();
                SaveElementPng(rootForLedger, Path.Combine(Path.GetDirectoryName(capturePath)!, "wpf-monitor-legacy-ledger.png"));
            }
            var closeLedger = Assert.IsType<Button>(legacyLedger.FindName("CloseDrawerButton"));
            closeLedger.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, closeLedger));
            Assert.False(mainWindow.IsModelMonitorOpen);
            if (SystemParameters.ClientAreaAnimation) Assert.False(monitorHost.IsHitTestVisible);
            mainWindow.OpenModelMonitor();
            WaitForMonitorMotion(() => monitor.MonitorSidebarRail.OpacityMask is null);
            Assert.True(mainWindow.IsModelMonitorOpen);
            Assert.True(monitorHost.IsHitTestVisible);
            Assert.Equal(1.0, monitorHost.Opacity);
            Assert.Same(legacyLedger, ledgerHost.Content);

            // Close button returns cleanly to MainWindow workspace.
            var closeBtn = Assert.IsType<Button>(monitor.FindName("HeaderCloseButton"));
            closeBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, closeBtn));
            Assert.False(mainWindow.IsModelMonitorOpen);
            WaitForMonitorMotion(() => monitorHost.Visibility == Visibility.Collapsed);
            Assert.Equal(Visibility.Collapsed, monitorHost.Visibility);
            Assert.Equal(1.0, monitorHost.Opacity);
        }
        finally
        {
            mainWindow.Close();
        }
    }

    private static void AssertInspectorKeepsTextWidth(ModelMonitorDetails detail, TextBlock summary, Expander raw)
    {
        var scroll = Assert.IsType<ScrollViewer>(detail.FindName("MonitorInspectorScroll"));
        var surface = Assert.IsType<Border>(detail.Parent);
        var height = surface.Height;
        var maxHeight = scroll.MaxHeight;
        try
        {
            // Start with room for the summary, then cross the scrollbar threshold by opening the actual raw input.
            surface.Height = 640;
            surface.UpdateLayout();
            scroll.MaxHeight = Math.Ceiling(scroll.ExtentHeight + scroll.Padding.Top + scroll.Padding.Bottom) + 2;
            surface.UpdateLayout();
            Assert.Equal(0, scroll.ScrollableHeight);
            var textWidth = summary.ActualWidth;
            var textHeight = summary.ActualHeight;
            var viewportWidth = scroll.ViewportWidth;
            Assert.True(textWidth > 0);
            var bar = Assert.IsType<ScrollBar>(scroll.Template.FindName("PART_VerticalScrollBar", scroll));
            Assert.False(bar.IsHitTestVisible);
            raw.IsExpanded = true;
            surface.UpdateLayout();
            Assert.True(scroll.ScrollableHeight > 0);
            Assert.True(bar.IsHitTestVisible);
            Assert.Equal(viewportWidth, scroll.ViewportWidth, 2);
            Assert.Equal(textWidth, summary.ActualWidth, 2);
            Assert.Equal(textHeight, summary.ActualHeight, 2);
            scroll.ScrollToEnd();
            surface.UpdateLayout();
            Assert.True(scroll.VerticalOffset > 0);
            Assert.Equal(textWidth, summary.ActualWidth, 2);
            raw.IsExpanded = false;
            surface.UpdateLayout();
            Assert.Equal(0, scroll.ScrollableHeight);
            Assert.Equal(textWidth, summary.ActualWidth, 2);
        }
        finally
        {
            raw.IsExpanded = false;
            scroll.MaxHeight = maxHeight;
            surface.Height = height;
            surface.UpdateLayout();
        }
    }

    private static void AssertSnapshotRefreshFollowsVisibilityAndCooldownExpiresInLedger()
    {
        var hub = new ModelActivityHub();
        var workflow = new AcademicWorkflowSnapshot(true, DateTimeOffset.UnixEpoch, ["g1"], [], 2, 0, true, true, null, 1);
        var initial = new AcademicDrawerSnapshot(workflow, [new("g1", "测试群")], "", false);
        var source = new MonitorTestDrawerSource(initial);
        var monitor = new ModelMonitorView { Visibility = Visibility.Collapsed };
        var window = new Window
        {
            Content = monitor,
            Width = 1000,
            Height = 650,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000,
            Top = -10000,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        try
        {
            monitor.Configure(hub, source, workspaceViewModel: null);
            window.Show();
            Assert.False(WaitForMonitorState(() => source.SnapshotReads > 0, 250));

            var queue = Assert.IsType<TextBlock>(monitor.FindName("QueueCountText"));
            monitor.Visibility = Visibility.Visible;
            Assert.True(WaitForMonitorState(() => queue.Text == "共 2 条"));

            monitor.Visibility = Visibility.Collapsed;
            var readsBeforeChange = source.SnapshotReads;
            Task.Run(() => source.PublishSnapshot(initial with { Workflow = workflow with { Pending = 7 } }))
                .GetAwaiter().GetResult();
            Assert.False(WaitForMonitorState(() => source.SnapshotReads > readsBeforeChange, 250));

            monitor.Visibility = Visibility.Visible;
            Assert.True(WaitForMonitorState(() => queue.Text == "共 7 条"));

            var bufferCard = Assert.IsType<Border>(monitor.FindName("OfficialBufferCard"));
            var headlineText = Assert.IsType<TextBlock>(monitor.FindName("BufferHeadlineText"));
            var statusText = Assert.IsType<TextBlock>(monitor.FindName("BufferStatusText"));
            var etaText = Assert.IsType<TextBlock>(monitor.FindName("BufferEtaText"));
            var etaMainRun = Assert.IsType<System.Windows.Documents.Run>(monitor.FindName("BufferEtaMainRun"));
            var etaNoteRun = Assert.IsType<System.Windows.Documents.Run>(monitor.FindName("BufferEtaNoteRun"));
            var progressPanel = Assert.IsType<StackPanel>(monitor.FindName("BufferProgressPanel"));
            var progressBar = Assert.IsType<BufferProgressTimeline>(monitor.FindName("BufferProgressBar"));
            var tickStart = Assert.IsType<TextBlock>(monitor.FindName("BufferTickStartText"));
            var tickCooldown = Assert.IsType<TextBlock>(monitor.FindName("BufferTickCooldownText"));
            var tickLatest = Assert.IsType<TextBlock>(monitor.FindName("BufferTickLatestText"));
            var detailText = Assert.IsType<TextBlock>(monitor.FindName("BufferDetailText"));
            var flushButton = Assert.IsType<Button>(monitor.FindName("FlushQuietButton"));
            var quietList = Assert.IsType<ItemsControl>(monitor.FindName("QuietQueueList"));
            Assert.Equal(Visibility.Collapsed, bufferCard.Visibility);

            var nowUtc = DateTimeOffset.UtcNow;
            var buffer = new AcademicOfficialBufferState(
                MessageCount: 5,
                GroupCount: 2,
                FirstMessageAtUtc: nowUtc.AddMinutes(-2),
                LastMessageAtUtc: nowUtc.AddSeconds(-10),
                EarliestPackAtUtc: nowUtc.AddMinutes(8),
                LatestPackAtUtc: nowUtc.AddMinutes(18),
                ExpectedPackAtUtc: nowUtc.AddMinutes(8),
                QuietSettleSeconds: 60);
            var live = new AcademicProcessingLiveState(false, null, null, null, 7,
                [new AcademicQuietWaitingGroup("g1", "测试甲群", 3, buffer.ExpectedPackAtUtc),
                 new AcademicQuietWaitingGroup("g2", "测试乙群", 2, buffer.ExpectedPackAtUtc)])
            {
                OfficialBuffer = buffer
            };
            Task.Run(() => source.PublishSnapshot(initial with
            {
                Workflow = workflow with { Pending = 7 },
                ProcessingLiveState = live
            })).GetAwaiter().GetResult();
            Assert.True(WaitForMonitorState(() => bufferCard.Visibility == Visibility.Visible
                && headlineText.Text == "缓冲区 5 条 · 来自 2 个群"));
            Assert.Equal("共 7 条", queue.Text);
            Assert.Equal("冷静期中", statusText.Text);
            Assert.Equal(Visibility.Visible, etaText.Visibility);
            Assert.Equal(Visibility.Visible, progressPanel.Visibility);
            Assert.Equal(Visibility.Collapsed, detailText.Visibility);
            Assert.Equal($"预计 {ModelMonitorView.FormatBeijingStamp(buffer.ExpectedPackAtUtc, nowUtc, includeSeconds: true)} 打包", etaMainRun.Text);
            Assert.Equal(" 若之后无人再发", etaNoteRun.Text);
            Assert.Contains("第一条", tickStart.Text, StringComparison.Ordinal);
            Assert.Contains("冷静期到", tickCooldown.Text, StringComparison.Ordinal);
            Assert.Contains("最晚", tickLatest.Text, StringComparison.Ordinal);
            Assert.InRange(progressBar.NowFraction, 0.05, 0.25);
            Assert.Equal(Visibility.Visible, flushButton.Visibility);
            var rows = quietList.ItemsSource!.Cast<object>().ToArray();
            Assert.Equal(2, rows.Length);
            Assert.DoesNotContain(rows, row => row.ToString()!.Contains("封批", StringComparison.Ordinal));

            // When all pending items are inside the buffer, QueueCountText shows a single non-duplicated count.
            var shiftedExpected = buffer.ExpectedPackAtUtc.AddSeconds(45);
            Task.Run(() => source.PublishSnapshot(initial with
            {
                Workflow = workflow with { Pending = 5 },
                ProcessingLiveState = live with
                {
                    PendingCount = 5,
                    OfficialBuffer = buffer with { ExpectedPackAtUtc = shiftedExpected }
                }
            })).GetAwaiter().GetResult();
            Assert.True(WaitForMonitorState(() => queue.Text == "共 5 条"
                && etaMainRun.Text.Contains(ModelMonitorView.FormatBeijingStamp(shiftedExpected, nowUtc, includeSeconds: true), StringComparison.Ordinal)));

            // Startup backfill hold state hides timeline & ETA and explains why packing holds.
            Task.Run(() => source.PublishSnapshot(initial with
            {
                Workflow = workflow with { Pending = 5 },
                ProcessingLiveState = live with
                {
                    PendingCount = 5,
                    OfficialBuffer = buffer with { IsDeferred = true }
                }
            })).GetAwaiter().GetResult();
            Assert.True(WaitForMonitorState(() => statusText.Text == "启动补查中，补查完成后一起打包"
                && etaText.Visibility == Visibility.Collapsed
                && progressPanel.Visibility == Visibility.Collapsed
                && detailText.Visibility == Visibility.Visible
                && detailText.Text.Contains("补查期间不打包", StringComparison.Ordinal)));

            // State 3: Packed batch shows sealed card, group rows "N 条 · 已封批", and hides manual flush.
            Task.Run(() => source.PublishSnapshot(initial with
            {
                Workflow = workflow with { Pending = 5 },
                ProcessingLiveState = new AcademicProcessingLiveState(false, null, null, null, 5, [])
                {
                    SealedWaitingGroups = [new("g1", "测试甲群", 3), new("g2", "测试乙群", 2)],
                    OfficialSealed = new AcademicOfficialSealedState(5, 2, nowUtc.AddSeconds(-1),
                        AcademicOfficialSealReason.QuietSettled, 60)
                }
            })).GetAwaiter().GetResult();
            Assert.True(WaitForMonitorState(() => headlineText.Text == "已打包 5 条 · 来自 2 个群"
                && statusText.Text == "正在送去整理"
                && etaText.Visibility == Visibility.Collapsed
                && progressPanel.Visibility == Visibility.Collapsed
                && detailText.Visibility == Visibility.Visible
                && flushButton.Visibility == Visibility.Collapsed));
            var sealedRows = quietList.ItemsSource!.Cast<object>().ToArray();
            Assert.All(sealedRows, row => Assert.Contains("条 · 已封批", row.ToString()!, StringComparison.Ordinal));

            Task.Run(() => source.PublishSnapshot(initial with
            {
                Workflow = workflow with { Pending = 2 },
                ProcessingLiveState = null
            })).GetAwaiter().GetResult();
            Assert.True(WaitForMonitorState(() => bufferCard.Visibility == Visibility.Collapsed && queue.Text == "共 2 条"));

            var ledgerTab = Assert.IsType<RadioButton>(monitor.FindName("MonitorLedgerPageTab"));
            ledgerTab.IsChecked = true;
            var header = Assert.IsType<TextBlock>(monitor.FindName("HeaderSummaryText"));
            hub.ObserveProviderCooldown(DateTimeOffset.UtcNow.AddSeconds(2), isAccountQuota: false);
            FlushDispatcher();
            Assert.Equal("频率受限", header.Text);
            Assert.True(WaitForMonitorState(() => header.Text == "空闲"));

            monitor.Visibility = Visibility.Collapsed;
            var replacement = new MonitorTestDrawerSource(initial);
            monitor.Configure(hub, replacement, workspaceViewModel: null);
            Assert.False(WaitForMonitorState(() => replacement.SnapshotReads > 0, 250));
            monitor.Visibility = Visibility.Visible;
            Assert.True(WaitForMonitorState(() => queue.Text == "共 2 条"));
        }
        finally
        {
            monitor.Detach();
            window.Close();
        }
    }

    internal static void AssertQueueStatesRenderAndCapture()
    {
        var hub = new ModelActivityHub();
        var workflow = new AcademicWorkflowSnapshot(true, DateTimeOffset.UnixEpoch, ["g1", "g2", "g3", "g4", "g5"],
            [], 7, 0, true, true, null, 1);
        var groups = new AcademicDrawerGroup[]
        {
            new("g1", "微积分课程群"),
            new("g2", "书院通知群"),
            new("g3", "班级通知群"),
            new("g4", "英语课程群"),
            new("g5", "工作坊通知群")
        };
        var initial = new AcademicDrawerSnapshot(workflow, groups, "", false);
        var source = new MonitorTestDrawerSource(initial);
        var monitor = new ModelMonitorView();
        var window = new Window
        {
            Content = monitor,
            Width = 280,
            Height = 680,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000,
            Top = -10000,
            ShowInTaskbar = false,
            ShowActivated = false
        };
        window.Resources["WorkspaceShellTintBrush"] = new SolidColorBrush(Color.FromRgb(0x6A, 0x00, 0x5E));
        window.Resources["WorkspaceRailWidth"] = new GridLength(280);

        var captureDir = Environment.GetEnvironmentVariable("ARIOR_CAPTURE_QUEUE_STATES_DIR");
        var captured = new List<(string Label, BitmapSource Image)>();
        var currentNow = new DateTimeOffset(2026, 11, 28, 2, 6, 0, TimeSpan.Zero); // 10:06:00 Beijing

        try
        {
            monitor.Configure(hub, source, workspaceViewModel: null);
            window.Show();
            FlushDispatcher();

            var queue = Assert.IsType<TextBlock>(monitor.FindName("QueueCountText"));
            var card = Assert.IsType<Border>(monitor.FindName("OfficialBufferCard"));
            var headline = Assert.IsType<TextBlock>(monitor.FindName("BufferHeadlineText"));
            var status = Assert.IsType<TextBlock>(monitor.FindName("BufferStatusText"));
            var etaText = Assert.IsType<TextBlock>(monitor.FindName("BufferEtaText"));
            var progressBar = Assert.IsType<BufferProgressTimeline>(monitor.FindName("BufferProgressBar"));
            var detailText = Assert.IsType<TextBlock>(monitor.FindName("BufferDetailText"));
            var flushBtn = Assert.IsType<Button>(monitor.FindName("FlushQuietButton"));

            void RenderState(string fileName, string label, DateTimeOffset nowUtc, int pending,
                AcademicProcessingLiveState liveState, string expectedHeadline, string expectedStatus, bool capture = true)
            {
                currentNow = nowUtc;
                monitor.UtcNowOverride = () => currentNow;
                source.PublishSnapshot(initial with
                {
                    Workflow = workflow with { Pending = pending },
                    ProcessingLiveState = liveState
                });
                Assert.True(WaitForMonitorState(() =>
                    card.Visibility == Visibility.Visible &&
                    headline.Text == expectedHeadline &&
                    status.Text == expectedStatus));
                monitor.RefreshForTest();
                window.UpdateLayout();
                FlushDispatcher();

                if (!capture || string.IsNullOrWhiteSpace(captureDir)) return;
                var queuePanel = Assert.IsType<StackPanel>(monitor.FindName("QueueSectionPanel"));
                var bmp = CaptureQueueSectionBitmap(monitor, queuePanel, (Brush)window.Resources["WorkspaceShellTintBrush"]);
                SaveBitmapPng(bmp, Path.Combine(captureDir, fileName));
                captured.Add((label, bmp));
            }
            var first = new DateTimeOffset(2026, 11, 28, 2, 2, 40, TimeSpan.Zero);   // 10:02:40
            var earliest = first.AddMinutes(10);                                     // 10:12:40
            var latest = first.AddMinutes(20);                                       // 10:22:40

            // State 1: Cooldown (10:06:00)
            var state1Live = new AcademicProcessingLiveState(false, null, null, null, 7,
                [new("g1", "微积分课程群", 4, earliest), new("g2", "书院通知群", 2, earliest), new("g3", "班级通知群", 1, earliest)])
            {
                OfficialBuffer = new AcademicOfficialBufferState(7, 3, first, currentNow.AddMinutes(-1), earliest, latest, earliest, 60)
            };
            RenderState("actual-1-cooling.png", "① 冷静期中（10:06:00）", currentNow, 7, state1Live,
                "缓冲区 7 条 · 来自 3 个群", "冷静期中");
            Assert.Equal("共 7 条", queue.Text);
            Assert.Equal(Visibility.Visible, card.Visibility);
            Assert.Equal("预计 10:12:40 打包 若之后无人再发", etaText.Text);
            var fracAt1006 = progressBar.NowFraction;

            // Advance now by 2 minutes to verify live timeline needle movement.
            RenderState("", "", currentNow.AddMinutes(2), 7, state1Live,
                "缓冲区 7 条 · 来自 3 个群", "冷静期中", capture: false);
            Assert.True(progressBar.NowFraction > fracAt1006 + 0.08);

            // State 2: Still sending after cooldown (10:13:20, expected 10:14:05)
            var t2Now = new DateTimeOffset(2026, 11, 28, 2, 13, 20, TimeSpan.Zero);
            var t2Expected = new DateTimeOffset(2026, 11, 28, 2, 14, 5, TimeSpan.Zero);
            var state2Live = new AcademicProcessingLiveState(false, null, null, null, 12,
                [new("g1", "微积分课程群", 6, t2Expected), new("g2", "书院通知群", 5, t2Expected), new("g3", "班级通知群", 1, t2Expected)])
            {
                OfficialBuffer = new AcademicOfficialBufferState(12, 3, first, t2Expected.AddMinutes(-1), earliest, latest, t2Expected, 60)
            };
            RenderState("actual-2-active.png", "② 有人还在发（10:13:20）", t2Now, 12, state2Live,
                "缓冲区 12 条 · 来自 3 个群", "有人还在发，等安静 1 分钟");
            Assert.Equal("共 12 条", queue.Text);
            Assert.Equal("预计 10:14:05 打包 再有人发会顺延", etaText.Text);
            Assert.Equal(Visibility.Visible, flushBtn.Visibility);

            // State 3: Packed / sending (10:14:06)
            var t3Now = t2Expected.AddSeconds(1);
            var state3Live = new AcademicProcessingLiveState(false, null, null, null, 12, [])
            {
                SealedWaitingGroups = [new("g1", "微积分课程群", 6), new("g2", "书院通知群", 5), new("g3", "班级通知群", 1)],
                OfficialSealed = new AcademicOfficialSealedState(12, 3, t2Expected, AcademicOfficialSealReason.QuietSettled, 60)
            };
            RenderState("actual-3-packed.png", "③ 到点打包（10:14:06）", t3Now, 12, state3Live,
                "已打包 12 条 · 来自 3 个群", "正在送去整理");
            Assert.Equal("共 12 条", queue.Text);
            Assert.Equal("10:14:05 打包（安静满 1 分钟）\n之后来的消息会进入新的缓冲区", detailText.Text);
            Assert.Equal(Visibility.Collapsed, flushBtn.Visibility);

            // State 4: Deferred startup backfill (46 msgs / 5 groups)
            var t4Now = new DateTimeOffset(2026, 11, 28, 1, 50, 0, TimeSpan.Zero);
            var t4First = new DateTimeOffset(2026, 11, 28, 1, 41, 0, TimeSpan.Zero);
            var state4Live = new AcademicProcessingLiveState(false, null, null, null, 46,
                [
                    new("g2", "书院通知群", 18, t4First.AddMinutes(10)),
                    new("g1", "微积分课程群", 13, t4First.AddMinutes(10)),
                    new("g3", "班级通知群", 9, t4First.AddMinutes(10)),
                    new("g4", "英语课程群", 5, t4First.AddMinutes(10)),
                    new("g5", "工作坊通知群", 1, t4First.AddMinutes(10))
                ])
            {
                OfficialBuffer = new AcademicOfficialBufferState(46, 5, t4First, t4Now,
                    t4First.AddMinutes(10), t4First.AddMinutes(20), t4First.AddMinutes(10), 60, IsDeferred: true)
            };
            RenderState("actual-4-backfill.png", "④ 启动补查中（09:50:00）", t4Now, 46, state4Live,
                "缓冲区 46 条 · 来自 5 个群", "启动补查中，补查完成后一起打包");
            Assert.Equal("共 46 条", queue.Text);
            Assert.Equal("补查期间不打包，也不按最长跨度截断\n第一条到达：09:41", detailText.Text);
            Assert.Equal(Visibility.Visible, flushBtn.Visibility);

            if (!string.IsNullOrWhiteSpace(captureDir) && captured.Count == 4)
            {
                SaveContactSheetPng(captured, Path.Combine(captureDir, "actual-all-states.png"),
                    background: Color.FromRgb(0x36, 0x05, 0x31), labelColor: Color.FromRgb(0xF1, 0xDD, 0xA8));

                // Also verify light theme resource swap renders cleanly and stays legible.
                var lightBackdrop = new SolidColorBrush(Color.FromRgb(0xF3, 0xED, 0xE3));
                window.Resources["WorkspaceShellTintBrush"] = lightBackdrop;
                monitor.Resources["RailInk"] = new SolidColorBrush(Color.FromRgb(0x30, 0x27, 0x1E));
                monitor.Resources["RailGold"] = new SolidColorBrush(Color.FromRgb(0x7A, 0x55, 0x1F));
                monitor.Resources["RailMuted"] = new SolidColorBrush(Color.FromRgb(0x69, 0x58, 0x44));
                monitor.Resources["RailDim"] = new SolidColorBrush(Color.FromRgb(0x79, 0x69, 0x4F));
                monitor.Resources["RailLine"] = new SolidColorBrush(Color.FromRgb(0xE4, 0xD7, 0xC2));
                monitor.Resources["RailGoldLine"] = new SolidColorBrush(Color.FromRgb(0xD8, 0xBF, 0x95));
                monitor.Resources["RailCardBg"] = new SolidColorBrush(Color.FromRgb(0xF7, 0xEF, 0xE1));
                monitor.Resources["RailGoldCardBg"] = new SolidColorBrush(Color.FromRgb(0xF7, 0xEF, 0xE1));
                monitor.Resources["RailDanger"] = new SolidColorBrush(Color.FromRgb(0x93, 0x3A, 0x32));
                monitor.Resources["RailDangerBorder"] = new SolidColorBrush(Color.FromRgb(0xE3, 0xB5, 0xAE));
                monitor.Resources["RailButtonBorder"] = new SolidColorBrush(Color.FromRgb(0xC9, 0xB6, 0x91));

                var lightCaptured = new List<(string Label, BitmapSource Image)>();
                foreach (var (name, nUtc, pend, state, expHeadline, expStatus) in new (string, DateTimeOffset, int, AcademicProcessingLiveState, string, string)[]
                {
                    ("① 冷静期（浅色）", new DateTimeOffset(2026, 11, 28, 2, 6, 0, TimeSpan.Zero), 7, state1Live, "缓冲区 7 条 · 来自 3 个群", "冷静期中"),
                    ("② 还在发（浅色）", t2Now, 12, state2Live, "缓冲区 12 条 · 来自 3 个群", "有人还在发，等安静 1 分钟"),
                    ("③ 已打包（浅色）", t3Now, 12, state3Live, "已打包 12 条 · 来自 3 个群", "正在送去整理"),
                    ("④ 补查中（浅色）", t4Now, 46, state4Live, "缓冲区 46 条 · 来自 5 个群", "启动补查中，补查完成后一起打包")
                })
                {
                    currentNow = nUtc;
                    source.PublishSnapshot(initial with { Workflow = workflow with { Pending = pend }, ProcessingLiveState = state });
                    Assert.True(WaitForMonitorState(() =>
                        card.Visibility == Visibility.Visible &&
                        headline.Text == expHeadline &&
                        status.Text == expStatus));
                    monitor.RefreshForTest();
                    window.UpdateLayout();
                    FlushDispatcher();
                    var queuePanel = Assert.IsType<StackPanel>(monitor.FindName("QueueSectionPanel"));
                    lightCaptured.Add((name, CaptureQueueSectionBitmap(monitor, queuePanel, lightBackdrop)));
                }
                SaveContactSheetPng(lightCaptured, Path.Combine(captureDir, "actual-light-preview.png"),
                    background: Color.FromRgb(0xE9, 0xE1, 0xD3), labelColor: Color.FromRgb(0x7A, 0x55, 0x1F));
            }
        }
        finally
        {
            monitor.UtcNowOverride = null;
            monitor.Detach();
            window.Close();
        }
    }

    private static BitmapSource CaptureQueueSectionBitmap(ModelMonitorView monitor, StackPanel section, Brush backdropBrush)
    {
        const double dpi = 192.0;
        const double scale = dpi / 96.0;
        const double railWidth = 280.0;
        var visualWidth = (int)Math.Ceiling(railWidth * scale);
        var sectionHeight = Math.Max(120, Math.Ceiling(section.ActualHeight + 24));
        var visualHeight = (int)Math.Ceiling(sectionHeight * scale);
        var topInMonitor = section.TranslatePoint(new Point(0, 0), monitor);

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(backdropBrush, null, new Rect(0, 0, railWidth, sectionHeight));
            var vb = new VisualBrush(section) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top };
            dc.DrawRectangle(vb, null, new Rect(topInMonitor.X, 10, section.ActualWidth, section.ActualHeight));
        }
        var rtb = new RenderTargetBitmap(visualWidth, visualHeight, dpi, dpi, PixelFormats.Pbgra32);
        rtb.Render(dv);
        return rtb;
    }

    private static void SaveBitmapPng(BitmapSource source, string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    private static void SaveContactSheetPng(IReadOnlyList<(string Label, BitmapSource Image)> panels, string path,
        Color background, Color labelColor)
    {
        const int pad = 28;
        const int header = 42;
        var colW = panels.Max(p => p.Image.PixelWidth);
        var colH = panels.Max(p => p.Image.PixelHeight);
        var totalW = pad + panels.Count * (colW + pad);
        var totalH = pad + header + colH + pad;
        var dv = new DrawingVisual();
        var typeface = new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var labelBrush = new SolidColorBrush(labelColor);
        labelBrush.Freeze();
        var bgBrush = new SolidColorBrush(background);
        bgBrush.Freeze();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(bgBrush, null, new Rect(0, 0, totalW, totalH));
            for (var i = 0; i < panels.Count; i++)
            {
                var x = pad + i * (colW + pad);
                var text = new FormattedText(panels[i].Label, System.Globalization.CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, typeface, 22, labelBrush, 1.0);
                dc.DrawText(text, new Point(x, pad));
                dc.DrawImage(panels[i].Image, new Rect(x, pad + header, panels[i].Image.PixelWidth, panels[i].Image.PixelHeight));
            }
        }
        var sheet = new RenderTargetBitmap(totalW, totalH, 96, 96, PixelFormats.Pbgra32);
        sheet.Render(dv);
        SaveBitmapPng(sheet, path);
    }

    private static bool WaitForMonitorState(Func<bool> until, int timeoutMs = 5000)
    {
        if (until()) return true;
        var frame = new DispatcherFrame();
        var deadline = Environment.TickCount64 + timeoutMs;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) =>
        {
            if (!until() && Environment.TickCount64 < deadline) return;
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        return until();
    }

    private static Rect DetailBounds(ModelMonitorDetails detail)
    {
        var surface = Assert.IsType<Border>(detail.Parent);
        return new Rect(Canvas.GetLeft(surface), Canvas.GetTop(surface), surface.Width, surface.Height);
    }

    private static void AssertNearAnchor(Rect bounds, Point anchor)
    {
        var nearest = new Point(Math.Clamp(anchor.X, bounds.Left, bounds.Right), Math.Clamp(anchor.Y, bounds.Top, bounds.Bottom));
        Assert.InRange((nearest - anchor).Length, 0.1, 100);
    }

    private static void SaveElementPng(FrameworkElement element, string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var rtb = new RenderTargetBitmap(
            Math.Max(1, (int)Math.Ceiling(element.ActualWidth)),
            Math.Max(1, (int)Math.Ceiling(element.ActualHeight)),
            96, 96, PixelFormats.Pbgra32);
        rtb.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    private static void FlushDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void WaitForMonitorMotion(Func<bool>? until = null)
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        var frame = new DispatcherFrame();
        var deadline = Environment.TickCount64 + 3000;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(until is null ? 520 : 10) };
        timer.Tick += (_, _) =>
        {
            if (until is not null && !until() && Environment.TickCount64 < deadline) return;
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        if (until is not null) Assert.True(until(), "监控页面过渡未结束。");
    }

    private sealed class MonitorTestDrawerSource(AcademicDrawerSnapshot snapshot) : IAcademicDrawerSource
    {
        private AcademicDrawerSnapshot _snapshot = snapshot;
        private int _snapshotReads;
        public event Action? Changed;
        public int RefreshCalls { get; private set; }
        public int SnapshotReads => Volatile.Read(ref _snapshotReads);
        public AcademicDrawerSnapshot GetSnapshot()
        {
            Interlocked.Increment(ref _snapshotReads);
            return Volatile.Read(ref _snapshot);
        }
        public void PublishSnapshot(AcademicDrawerSnapshot value)
        {
            Volatile.Write(ref _snapshot, value);
            Changed?.Invoke();
        }
        public Task EnableAsync(IReadOnlyList<string> groupIds) => Task.CompletedTask;
        public Task EnableCommunityAsync(IReadOnlyList<string> groupIds) => Task.CompletedTask;
        public Task SetPausedAsync(bool paused) { Changed?.Invoke(); return Task.CompletedTask; }
        public Task ImportPreviewAsync() => Task.CompletedTask;
        public Task RetryAsync() => Task.CompletedTask;
        public Task RefreshAsync() { RefreshCalls++; return Task.CompletedTask; }
        public Task RecheckItemAsync(string itemId) => Task.CompletedTask;
        public Task SaveAsync(AcademicDrawerDraft draft) => Task.CompletedTask;
        public Task SetCompletedAsync(string itemId, bool completed) => Task.CompletedTask;
        public Task ResolveReviewAsync(string itemId, bool accept) => Task.CompletedTask;
        public Task OpenEvidenceAsync(AcademicSource source) => Task.CompletedTask;
        public Task<AcademicProfileDiscovery?> DiscoverProfileAsync() => Task.FromResult<AcademicProfileDiscovery?>(null);
        public Task SaveProfileAsync(AcademicProfile profile) => Task.CompletedTask;
        public Task KeepItemAsync(string itemId) => Task.CompletedTask;
    }
}
