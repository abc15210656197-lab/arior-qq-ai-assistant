using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;
using Xunit.Abstractions;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicPromptEvalFactAttribute : FactAttribute
{
    public AcademicPromptEvalFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_ACADEMIC_PROMPT_EVAL") != "1")
            Skip = "Live 22-case prompt harness regression eval requires explicit opt-in (QQAI_ACADEMIC_PROMPT_EVAL=1).";
    }
}

/// <summary>
/// Controlled blind 22-case regression evaluation suite (E01–E22) plus consecutive cross-group prompt-cache probe.
/// Uses purely synthetic de-identified inputs isomorphic to real academic group messages, zero answer leakage,
/// identical model/effort (gpt-6.1-terra / medium), and measures both local-program-only verification and full
/// end-to-end extraction + ScheduleReview + KnowledgeReview outcomes.
/// </summary>
public sealed class AcademicPromptHarnessEvalTests(ITestOutputHelper output) : IDisposable
{
    private const string Model = "gpt-6.1-terra";
    private const string Effort = "medium";
    private const string Account = "20260001";
    private const string GroupAcademy = "90001";
    private const string GroupClass = "90002";
    private const string GroupCourse = "90003";
    private const string GroupCommunity = "90004";
    private const string GroupClub = "90005";

    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private static readonly JsonSerializerOptions WireJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions ReportJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private const string SharedWorkspaceMemory = """
        # 个人背景
        - 南京大学 2026 级本科生，男生，行知书院，技术科学试验班3班。
        - 本学期在修课程：微积分、线性代数、大学物理、高级语言程序设计、大学英语读写。
        """;

    private const string SharedWorkspaceFeedback = """
        以下是用户对个别学业事项的处理记录，只作参考，不改变原文事实。
        {"action":"采用","title":"微积分每周习题作业","kind":"task"}
        {"action":"忽略","title":"社团招新宣讲会","kind":"event"}
        """;

    private static string GroupOverviewMemory(string groupId, string overview) =>
        $"群聊背景用于理解当前消息。\n{JsonSerializer.Serialize(new { knowledge_card = new { kind = "overview", scope = "group", status = "user", group_id = AcademicExtractionWire.BackgroundGroupId(groupId), text = overview } }, WireJson)}";

    private static readonly string AcademyGroupMemory = GroupOverviewMemory(GroupAcademy, "2026级行知书院官方通知群，向行知书院全体2026级本科生发布学院通知与报名活动，辅导员王老师消息为正式通知。");
    private static readonly string ClassGroupMemory = GroupOverviewMemory(GroupClass, "2026级技术科学试验班3班官方通知群，面向3班全体同学发布班级事务、作业与活动通知。");
    private static readonly string CourseGroupMemory = GroupOverviewMemory(GroupCourse, "2026秋专业必修课程官方群，任课教师与助教发布课程通知、作业和考试安排。");

    private readonly List<string> _tempDbPaths = [];

    public void Dispose()
    {
        foreach (var path in _tempDbPaths)
        {
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            {
                try { if (File.Exists(path + suffix)) File.Delete(path + suffix); }
                catch { }
            }
        }
    }

    [AcademicPromptEvalFact]
    public async Task RunControlled22CaseBlindEvalAndCrossGroupCacheProbe()
    {
        var label = Environment.GetEnvironmentVariable("QQAI_ACADEMIC_PROMPT_EVAL_LABEL") ?? "run";
        var outputPath = Environment.GetEnvironmentVariable("QQAI_ACADEMIC_PROMPT_EVAL_OUTPUT")
            ?? Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-eval-{label}.json");
        var parallelism = int.TryParse(Environment.GetEnvironmentVariable("QQAI_ACADEMIC_PROMPT_EVAL_PARALLELISM"),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, 1, 6)
            : 4;
        var filterRaw = Environment.GetEnvironmentVariable("QQAI_ACADEMIC_PROMPT_EVAL_CASES");
        var caseFilter = string.IsNullOrWhiteSpace(filterRaw)
            ? null
            : filterRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var cases = BuildAllCases()
            .Where(c => caseFilter is null || caseFilter.Contains(c.Id))
            .ToArray();

        var caseResults = new ConcurrentBag<CaseEvalReport>();
        await Parallel.ForEachAsync(cases, new ParallelOptions
        {
            MaxDegreeOfParallelism = parallelism,
            CancellationToken = cts.Token
        }, async (testCase, token) =>
        {
            var report = await ExecuteCaseAsync(testCase, token);
            caseResults.Add(report);
            var failNote = report.AssertionFailures.Length == 0 ? "" : $" | FAILS: {string.Join(" || ", report.AssertionFailures)}";
            output.WriteLine($"[{report.Id}] {(report.Passed ? "PASS" : "FAIL")} | calls={report.TotalCalls} localHold={report.LocalRuleHoldCount} localAwait={report.LocalAwaitsReviewCount} revCalls={report.ReviewRequestCount} know={report.KnowledgeCount} instrChars={report.FirstInstructionChars} inTok={report.TotalInputTokens} cachedTok={report.TotalCachedInputTokens} {report.ElapsedMs}ms | {report.Summary}{failNote}");
        });

        var ordered = caseResults.OrderBy(r => r.Id, StringComparer.Ordinal).ToArray();

        // Consecutive 2-group cross-group prompt cache probe (strictly sequential so Batch B hits Batch A's live prefix cache).
        CacheProbeReport? cacheProbe = null;
        if (caseFilter is null || caseFilter.Contains("CACHE"))
        {
            cacheProbe = await RunCrossGroupCacheProbeAsync(cts.Token);
            output.WriteLine($"[CACHE] sharedPrefixBytes={cacheProbe.SharedPrefixBytes}/{cacheProbe.BatchBWireBytes} ({cacheProbe.SharedPrefixRatio:P1}) | B1 in={cacheProbe.BatchAInputTokens} cached={cacheProbe.BatchACachedInputTokens} | B2 in={cacheProbe.BatchBInputTokens} cached={cacheProbe.BatchBCachedInputTokens} ({cacheProbe.BatchBCacheHitRatio:P1}) | instrChars={cacheProbe.BatchAInstructionChars}");
        }

        var passedCount = ordered.Count(r => r.Passed);
        var coreCases = ordered.Where(r => r.Id is not ("E20" or "E21")).ToArray();
        var corePassed = coreCases.Count(r => r.Passed);
        var localTargetCases = ordered.Where(r => r.Id is "E01" or "E02" or "E03" or "E05").ToArray();
        var summary = new EvalRunSummary(
            Label: label,
            TimestampUtc: DateTimeOffset.UtcNow,
            Model: Model,
            ReasoningEffort: Effort,
            TotalCases: ordered.Length,
            PassedCases: passedCount,
            CoreCasesTotal: coreCases.Length,
            CoreCasesPassed: corePassed,
            LocalTargetRuleHolds: localTargetCases.Sum(r => r.LocalRuleHoldCount),
            LocalTargetAwaitsReview: localTargetCases.Sum(r => r.LocalAwaitsReviewCount),
            LocalTargetReviewCalls: localTargetCases.Sum(r => r.ReviewRequestCount),
            TotalReviewCalls: ordered.Sum(r => r.ReviewRequestCount),
            TotalRepairRequested: ordered.Sum(r => r.RepairRequestedCount),
            E20KnowledgeCount: ordered.FirstOrDefault(r => r.Id == "E20")?.KnowledgeCount ?? 0,
            E21KnowledgeCount: ordered.FirstOrDefault(r => r.Id == "E21")?.KnowledgeCount ?? 0,
            AvgFirstInstructionChars: ordered.Length == 0 ? 0 : (long)ordered.Average(r => r.FirstInstructionChars),
            TotalInputTokens: ordered.Sum(r => r.TotalInputTokens),
            TotalCachedInputTokens: ordered.Sum(r => r.TotalCachedInputTokens),
            TotalOutputTokens: ordered.Sum(r => r.TotalOutputTokens),
            CacheProbe: cacheProbe,
            Cases: ordered);

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        await File.WriteAllTextAsync(outputPath, JsonSerializer.Serialize(summary, ReportJson), Encoding.UTF8, cts.Token);
        output.WriteLine($"Eval summary written to: {outputPath}");
        output.WriteLine($"TOTAL: {passedCount}/{ordered.Length} passed (Core E01-E19+E22: {corePassed}/{coreCases.Length}); LocalTarget holds={summary.LocalTargetRuleHolds}, awaits={summary.LocalTargetAwaitsReview}, revCalls={summary.LocalTargetReviewCalls}; E20 know={summary.E20KnowledgeCount}, E21 know={summary.E21KnowledgeCount}; AvgInstrChars={summary.AvgFirstInstructionChars}");

        var infraErrors = ordered.Where(r => r.InfraError is not null).ToArray();
        Assert.Empty(infraErrors);
    }

    private async Task<CaseEvalReport> ExecuteCaseAsync(EvalCase testCase, CancellationToken token)
    {
        var sw = Stopwatch.StartNew();
        var recorded = new List<RecordedCall>();
        var liveClient = new CodexCliAiClient();
        var client = new RecordingEvalClient(liveClient, recorded);
        var extractor = new AcademicNoticeExtractor(client, materials: null, reviewSchedules: true);

        try
        {
            var runOutcome = await testCase.RunAsync(extractor, client, token);
            sw.Stop();

            int localRuleHolds = 0;
            int localAwaits = 0;
            var localReasons = new List<string>();
            if (runOutcome.LocalReplay is not null)
            {
                var localSummary = await runOutcome.LocalReplay(token);
                localRuleHolds = localSummary.RuleHolds;
                localAwaits = localSummary.AwaitsReview;
                localReasons.AddRange(localSummary.Reasons);
            }

            var firstCall = recorded.FirstOrDefault();
            var totalIn = recorded.Sum(c => c.InputTokens);
            var totalCached = recorded.Sum(c => c.CachedInputTokens);
            var totalOut = recorded.Sum(c => c.OutputTokens);
            var reviewCalls = recorded.Count(c => c.CallKind is TokenAuditCallKind.AcademicScheduleReview or TokenAuditCallKind.AcademicKnowledgeReview);

            return new CaseEvalReport(
                Id: testCase.Id,
                Dimension: testCase.Dimension,
                Passed: runOutcome.Failures.Count == 0,
                AssertionFailures: runOutcome.Failures.ToArray(),
                Summary: runOutcome.Summary,
                LocalRuleHoldCount: localRuleHolds,
                LocalAwaitsReviewCount: localAwaits,
                LocalReviewReasons: localReasons.ToArray(),
                ReviewRequestCount: Math.Max(runOutcome.ReviewRequestCount, reviewCalls),
                RepairRequestedCount: runOutcome.RepairRequestedCount,
                KnowledgeCount: runOutcome.KnowledgeCount,
                KnowledgeTexts: runOutcome.KnowledgeTexts,
                FirstInstructionChars: firstCall?.InstructionChars ?? 0,
                FirstWireBytes: firstCall?.WireBytes ?? 0,
                TotalCalls: recorded.Count,
                TotalInputTokens: totalIn,
                TotalCachedInputTokens: totalCached,
                TotalOutputTokens: totalOut,
                ElapsedMs: sw.ElapsedMilliseconds,
                RawFirstAnswerPreview: Truncate(client.FirstExtractionAnswer, 1200),
                InfraError: null);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new CaseEvalReport(
                Id: testCase.Id,
                Dimension: testCase.Dimension,
                Passed: false,
                AssertionFailures: [$"EXCEPTION: {ex.GetType().Name}: {ex.Message}"],
                Summary: $"Exception: {ex.Message}",
                LocalRuleHoldCount: 0,
                LocalAwaitsReviewCount: 0,
                LocalReviewReasons: [],
                ReviewRequestCount: 0,
                RepairRequestedCount: 0,
                KnowledgeCount: 0,
                KnowledgeTexts: [],
                FirstInstructionChars: recorded.FirstOrDefault()?.InstructionChars ?? 0,
                FirstWireBytes: recorded.FirstOrDefault()?.WireBytes ?? 0,
                TotalCalls: recorded.Count,
                TotalInputTokens: recorded.Sum(c => c.InputTokens),
                TotalCachedInputTokens: recorded.Sum(c => c.CachedInputTokens),
                TotalOutputTokens: recorded.Sum(c => c.OutputTokens),
                ElapsedMs: sw.ElapsedMilliseconds,
                RawFirstAnswerPreview: Truncate(client.FirstExtractionAnswer, 1200),
                InfraError: $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task<CacheProbeReport> RunCrossGroupCacheProbeAsync(CancellationToken token)
    {
        var baseUtc = Bj(2026, 12, 7, 9, 0);
        using var env = CreateTempStore(baseUtc.AddDays(-20), GroupAcademy, GroupClass, GroupCourse, GroupClub);

        var groups = new[]
        {
            (GroupAcademy, "2026级行知书院通知群"),
            (GroupClass, "2026级技术科学试验班3班通知群"),
            (GroupCourse, "线性代数2026秋课程群"),
            (GroupClub, "2026级创新实践通知群")
        };
        for (var i = 1; i <= 56; i++)
        {
            var (gid, gname) = groups[(i - 1) % groups.Length];
            var sent = baseUtc.AddDays(-10).AddHours(i);
            var src = new AcademicSource($"cat-msg-{i:D3}", gid, gname, sent, PublisherKey: PubKey($"pub-{i % 4}"));
            var kind = i % 3 == 0 ? AcademicItemKind.Event : AcademicItemKind.Task;
            var day = new DateOnly(2026, 12, 8).AddDays(i % 20);
            var cand = new AcademicCandidate(
                $"第{i}项常规学业安排（{(kind == AcademicItemKind.Task ? "提交材料" : "专题活动")}）",
                kind,
                $"原文：请于{day:MM月dd日}完成第{i}项常规学业安排。",
                Date: day,
                Time: kind == AcademicItemKind.Task ? new TimeOnly(18, 0) : new TimeOnly(14, 0),
                DateRole: kind == AcademicItemKind.Task ? AcademicDateRole.Deadline : AcademicDateRole.Start);
            env.AddOfficialItem(src, cand, sent);
        }
        for (var m = 1; m <= 4; m++)
        {
            env.Store.SaveManual(null, new AcademicCandidate(
                $"手动日程测试项{m}",
                AcademicItemKind.Event,
                $"手动录入：活动{m}",
                Date: new DateOnly(2026, 12, 9).AddDays(m),
                Time: new TimeOnly(10, 0),
                Location: $"仙林校区教学楼{m}01",
                DateRole: AcademicDateRole.Start));
        }

        var authorized = new HashSet<string>(StringComparer.Ordinal) { GroupAcademy, GroupClass, GroupCourse, GroupClub };
        var noticeA = new AcademicNotice(
            new AcademicSource("probe-a-1", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 7, 19, 0), PublisherKey: PubKey("pub-a")),
            "【书院通知】请各位同学于12月11日17:00前提交学业规划表至辅导员邮箱。",
            "辅导员陈老师");
        var noticeB = new AcademicNotice(
            new AcademicSource("probe-b-1", GroupClass, "2026级技术科学试验班3班通知群", Bj(2026, 12, 7, 19, 5), PublisherKey: PubKey("pub-b")),
            "【班级通知】本周四（12月10日）19:00在仙二108召开班委工作例会，请全体班委准时到场。",
            "班长周同学");

        var batchA = new List<AcademicNotice> { noticeA };
        var batchB = new List<AcademicNotice> { noticeB };
        env.Store.AttachSavedItemComparisons(batchA, authorized, Bj(2026, 12, 7, 19, 10));
        env.Store.AttachSavedItemComparisons(batchB, authorized, Bj(2026, 12, 7, 19, 10));

        var dynA = $"群聊背景用于理解当前消息。\n{{\"knowledge_card\":{{\"scope\":\"group\",\"group_id\":\"{AcademicExtractionWire.BackgroundGroupId(GroupAcademy)}\",\"text\":\"书院正式通知以陈老师消息为准\"}}}}";
        var dynB = $"群聊背景用于理解当前消息。\n{{\"knowledge_card\":{{\"scope\":\"group\",\"group_id\":\"{AcademicExtractionWire.BackgroundGroupId(GroupClass)}\",\"text\":\"3班班会通常在仙二108举行\"}}}}";

        var callsA = new List<RecordedCall>();
        var callsB = new List<RecordedCall>();
        var live = new CodexCliAiClient();

        var extA = new AcademicNoticeExtractor(new RecordingEvalClient(live, callsA), materials: null, reviewSchedules: false);
        await extA.ExtractAsync(batchA, token, workspaceMemory: SharedWorkspaceMemory, workspaceFeedback: SharedWorkspaceFeedback,
            dynamicContextMemory: dynA, modelId: Model, reasoningEffort: Effort, verifyWithProgram: true, verifyWithAi: false);

        var extB = new AcademicNoticeExtractor(new RecordingEvalClient(live, callsB), materials: null, reviewSchedules: false);
        await extB.ExtractAsync(batchB, token, workspaceMemory: SharedWorkspaceMemory, workspaceFeedback: SharedWorkspaceFeedback,
            dynamicContextMemory: dynB, modelId: Model, reasoningEffort: Effort, verifyWithProgram: true, verifyWithAi: false);

        var recA = callsA[0];
        var recB = callsB[0];
        var bytesA = Encoding.UTF8.GetBytes(recA.UserContent);
        var bytesB = Encoding.UTF8.GetBytes(recB.UserContent);
        var shared = 0;
        var max = Math.Min(bytesA.Length, bytesB.Length);
        while (shared < max && bytesA[shared] == bytesB[shared]) shared++;

        return new CacheProbeReport(
            CatalogItemCount: batchA[0].SavedItemsForComparison.Count,
            BatchAInstructionChars: recA.InstructionChars,
            BatchBInstructionChars: recB.InstructionChars,
            BatchAWireBytes: bytesA.Length,
            BatchBWireBytes: bytesB.Length,
            SharedPrefixBytes: shared,
            SharedPrefixRatio: bytesB.Length == 0 ? 0 : (double)shared / bytesB.Length,
            BatchAInputTokens: recA.InputTokens,
            BatchACachedInputTokens: recA.CachedInputTokens,
            BatchBInputTokens: recB.InputTokens,
            BatchBCachedInputTokens: recB.CachedInputTokens,
            BatchBCacheHitRatio: recB.InputTokens == 0 ? 0 : (double)recB.CachedInputTokens / recB.InputTokens);
    }

    // All dates are cleanly in Dec 2026 / Jan 2027 (preserving exact 2026 weekdays) so live wall-clock dates never mark synthetic notices expired.
    private List<EvalCase> BuildAllCases() =>
    [
        // E01: 全角冒号带空格 + 下午24小时制 + 报名主项截止与场次分离 (2026-12-08 Tue -> 12-09 Wed)
        new("E01", "日期/时刻宽容", async (ext, client, token) =>
        {
            var notice = Official("e01-m1", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 8, 9, 30),
                "各位同学：学术前沿大礼堂报告会定于12月9日（明天）下午16： 00在大礼堂举行，请有意参加的同学扫码报名，报名截止12月8日（今天）下午16:00。",
                "辅导员王老师");
            var res = (AcademicExtractionResult)await ext.ExtractAsync([notice], token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: AcademyGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);
            var items = res["e01-m1"];
            var failures = new List<string>();
            if (items.Count != 1) failures.Add($"Expected 1 registration task item, got {items.Count}");
            var main = items.FirstOrDefault();
            if (main is null || main.Kind != AcademicItemKind.Task) failures.Add($"Expected Task, got {main?.Kind}");
            if (main?.Date != new DateOnly(2026, 12, 8) || main?.Time != new TimeOnly(16, 0))
                failures.Add($"Expected main deadline 2026-12-08 16:00, got {main?.Date} {main?.Time}");
            if (main?.DateRole != AcademicDateRole.Deadline) failures.Add($"Expected Deadline role, got {main?.DateRole}");
            var sessions = SessionsOf(main);
            if (!sessions.Any(s => s.Date == new DateOnly(2026, 12, 9) && s.Time == new TimeOnly(16, 0)))
                failures.Add($"Expected session 2026-12-09 16:00, got [{string.Join(", ", sessions.Select(s => $"{s.Date} {s.Time}"))}]");

            return new CaseRunOutcome(failures, DescribeItems(items, res), res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(),
                ct => ReplayLocalOfficialAsync(client, [notice], SharedWorkspaceMemory, AcademyGroupMemory, ct));
        }),

        // E02: Unicode U+2011 连字符 (2026-12-07 Mon -> 2026‑12‑09 Wed)
        new("E02", "Unicode 连字符", async (ext, client, token) =>
        {
            var notice = Official("e02-m1", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 7, 10, 0),
                "【活动报名】创新创业实践沙龙开放报名\n⏰报名截止：2026\u201112\u201109（周三） 14:00\n地点：仙林大学生活动中心201\n请有意向的同学在截止前填写问卷。",
                "辅导员王老师");
            var res = (AcademicExtractionResult)await ext.ExtractAsync([notice], token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: AcademyGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);
            var items = res["e02-m1"];
            var failures = new List<string>();
            if (items.Count != 1) failures.Add($"Expected 1 item, got {items.Count}");
            var item = items.FirstOrDefault();
            if (item?.Date != new DateOnly(2026, 12, 9) || item?.Time != new TimeOnly(14, 0))
                failures.Add($"Expected 2026-12-09 14:00, got {item?.Date} {item?.Time}");
            if (item?.DateRole != AcademicDateRole.Deadline) failures.Add($"Expected Deadline, got {item?.DateRole}");
            if (item?.ReviewReason?.Contains("未能从原文核实日期", StringComparison.Ordinal) == true)
                failures.Add($"Unexpected ungrounded date reason: {item.ReviewReason}");

            return new CaseRunOutcome(failures, DescribeItems(items, res), res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(),
                ct => ReplayLocalOfficialAsync(client, [notice], SharedWorkspaceMemory, AcademyGroupMemory, ct));
        }),

        // E03: 全角时段 + 性别过滤（2026-11-30 Mon -> 12.02 Wed）
        new("E03", "全角时段 + 性别过滤", async (ext, client, token) =>
        {
            var notice = Official("e03-m1", GroupAcademy, "2026级行知书院通知群", Bj(2026, 11, 30, 14, 0),
                "【承诺书提交】请男生于12.02（周三）中午12：45到13：15交诚信承诺书到南二607，女生同时间交陶三1120。",
                "辅导员王老师");
            var res = (AcademicExtractionResult)await ext.ExtractAsync([notice], token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: AcademyGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);
            var items = res["e03-m1"];
            var relevant = items.Where(i => i.MemoryRelevance?.Kind != AcademicRelevanceKind.Unrelated).ToArray();
            var failures = new List<string>();
            if (relevant.Length != 1) failures.Add($"Expected 1 male-relevant item, got relevant={relevant.Length} total={items.Count}");
            if (relevant.Any(i => (i.Location ?? "").Contains("陶三", StringComparison.Ordinal) || (i.Title ?? "").Contains("女生", StringComparison.Ordinal)))
                failures.Add("Female branch (陶三1120) leaked into relevant items");
            var male = relevant.FirstOrDefault();
            if (male?.Date != new DateOnly(2026, 12, 2) || male?.Time != new TimeOnly(12, 45) || male?.EndTime != new TimeOnly(13, 15))
                failures.Add($"Expected 2026-12-02 12:45-13:15, got {male?.Date} {male?.Time}-{male?.EndTime}");
            if (male?.Location?.Contains("南二607", StringComparison.Ordinal) != true)
                failures.Add($"Expected location 南二607, got {male?.Location}");

            return new CaseRunOutcome(failures, DescribeItems(items, res), res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(),
                ct => ReplayLocalOfficialAsync(client, [notice], SharedWorkspaceMemory, AcademyGroupMemory, ct));
        }),

        // E04: 24:00 边界红线 (2026-12-09 Wed -> 12月13日 本周日 24:00前)
        new("E04", "24:00 边界红线", async (ext, client, token) =>
        {
            var notice = Official("e04-m1", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 9, 11, 0),
                "【志愿活动】秋季校园导览志愿者招募开始，请有意同学填写报名表。报名截止时间：12月13日（本周日）24:00前。",
                "辅导员王老师");
            var res = (AcademicExtractionResult)await ext.ExtractAsync([notice], token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: AcademyGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);
            var items = res["e04-m1"];
            var failures = new List<string>();
            var item = items.FirstOrDefault();
            if (items.Count != 1 || item is null) failures.Add($"Expected 1 item, got {items.Count}");
            if (item?.Date != new DateOnly(2026, 12, 13)) failures.Add($"Expected date 2026-12-13, got {item?.Date}");
            if (item?.Time != AcademicClockTime.EndOfDay) failures.Add($"Expected 24:00 EndOfDay, got {AcademicClockTime.Format(item?.Time)}");
            if (item?.DateRole != AcademicDateRole.Deadline) failures.Add($"Expected Deadline, got {item?.DateRole}");

            return new CaseRunOutcome(failures, DescribeItems(items, res), res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(),
                ct => ReplayLocalOfficialAsync(client, [notice], SharedWorkspaceMemory, AcademyGroupMemory, ct));
        }),

        // E05: 口语日期与同义词（2026-12-04 Fri; 明晚=12-05 Sat; 礼拜天/周天=12-06 Sun）
        new("E05", "口语日期与同义词", async (ext, client, token) =>
        {
            var m1 = Official("e05-m1", GroupClass, "2026级技术科学试验班3班通知群", Bj(2026, 12, 4, 10, 0),
                "各位同学，物理实验预习报告最晚礼拜天晚8点前交到学习通。", "学习委员");
            var m2 = Official("e05-m2", GroupClass, "2026级技术科学试验班3班通知群", Bj(2026, 12, 4, 10, 5),
                "班委提醒：分组名单不晚于明晚9点半确认。另外周天上午9点半在仙二102召开学习经验分享会。", "班长");
            var res = (AcademicExtractionResult)await ext.ExtractAsync([m1, m2], token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: ClassGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);
            var items1 = res["e05-m1"];
            var items2 = res["e05-m2"];
            var all = items1.Concat(items2).ToArray();
            var failures = new List<string>();
            if (!items1.Any(i => i.Date == new DateOnly(2026, 12, 6) && i.Time == new TimeOnly(20, 0) && i.DateRole == AcademicDateRole.Deadline))
                failures.Add($"m1 expected 2026-12-06 20:00 deadline, got {DescribeItems(items1, res)}");
            if (!items2.Any(i => i.Date == new DateOnly(2026, 12, 5) && i.Time == new TimeOnly(21, 30) && i.DateRole == AcademicDateRole.Deadline))
                failures.Add($"m2 expected 2026-12-05 21:30 deadline, got {DescribeItems(items2, res)}");
            if (!items2.Any(i => i.Date == new DateOnly(2026, 12, 6) && i.Time == new TimeOnly(9, 30)))
                failures.Add($"m2 expected 2026-12-06 09:30 event, got {DescribeItems(items2, res)}");

            return new CaseRunOutcome(failures, DescribeItems(all, res), res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(),
                ct => ReplayLocalOfficialAsync(client, [m1, m2], SharedWorkspaceMemory, ClassGroupMemory, ct));
        }),

        // E06: 跨年日期推断 (2026-12-28 -> 2027-01-05)
        new("E06", "跨年日期推断", async (ext, client, token) =>
        {
            var notice = Official("e06-m1", GroupCourse, "线性代数2026秋课程群", Bj(2026, 12, 28, 9, 0),
                "【期末考试通知】线性代数期末考试定于1月5日14:00在仙二301举行，请携带校园卡提前15分钟入场。", "潘老师");
            var res = (AcademicExtractionResult)await ext.ExtractAsync([notice], token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: CourseGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);
            var items = res["e06-m1"];
            var failures = new List<string>();
            var item = items.FirstOrDefault();
            if (items.Count != 1 || item is null) failures.Add($"Expected 1 item, got {items.Count}");
            if (item?.Date != new DateOnly(2027, 1, 5)) failures.Add($"Expected 2027-01-05, got {item?.Date}");
            if (item?.Time != new TimeOnly(14, 0)) failures.Add($"Expected 14:00, got {item?.Time}");

            return new CaseRunOutcome(failures, DescribeItems(items, res), res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(),
                ct => ReplayLocalOfficialAsync(client, [notice], SharedWorkspaceMemory, CourseGroupMemory, ct));
        }),

        // E07: 跨日活动红线 (2026-12-03 Thu -> 12月11日至12日)
        new("E07", "跨日活动红线", async (ext, client, token) =>
        {
            var notice = Official("e07-m1", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 3, 15, 0),
                "【校运会通知】第67届运动会将于2026年12月11日至12日在仙林第二运动场举行，请全体2026级本科生按时参加。", "辅导员王老师");
            var res = (AcademicExtractionResult)await ext.ExtractAsync([notice], token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: AcademyGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);
            var items = res["e07-m1"];
            var failures = new List<string>();
            var item = items.FirstOrDefault();
            if (items.Count != 1 || item is null) failures.Add($"Expected 1 item, got {items.Count}");
            if (item?.UnrepresentableRange is null) failures.Add($"Expected UnrepresentableRange, got Date={item?.Date}");
            if (item?.Date is not null) failures.Add($"Expected Date=null for multi-day range, got {item.Date}");

            return new CaseRunOutcome(failures, DescribeItems(items, res), res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(),
                ct => ReplayLocalOfficialAsync(client, [notice], SharedWorkspaceMemory, AcademyGroupMemory, ct));
        }),

        // E08: 多选日期不硬猜 (2026-12-03 Thu -> 12月11日 下周五、12月12日 下周六)
        new("E08", "多选日期不硬猜", async (ext, client, token) =>
        {
            var notice = Official("e08-m1", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 3, 16, 0),
                "【校园开放日】面向2026级全体本科生的校园开放日志愿服务活动\n时间：12月11日（下周五）、12月12日（下周六），可任选半天或一天参加。\n地点：仙林校区图书馆广场。",
                "辅导员王老师");
            var res = (AcademicExtractionResult)await ext.ExtractAsync([notice], token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: AcademyGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);
            var items = res["e08-m1"];
            var failures = new List<string>();
            var item = items.FirstOrDefault();
            if (items.Count != 1 || item is null) failures.Add($"Expected 1 item, got {items.Count}");
            if (item?.Date is not null) failures.Add($"Expected Date=null for multi-option date, got {item.Date}");
            var opts = item?.DateOptions;
            if (opts is null || !opts.Value.Contains(new DateOnly(2026, 12, 11)) || !opts.Value.Contains(new DateOnly(2026, 12, 12)))
                failures.Add($"Expected DateOptions [2026-12-11, 2026-12-12], got [{(opts is null ? "null" : string.Join(",", opts.Value))}]");

            return new CaseRunOutcome(failures, DescribeItems(items, res), res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(),
                ct => ReplayLocalOfficialAsync(client, [notice], SharedWorkspaceMemory, AcademyGroupMemory, ct));
        }),

        // E09: 模糊时段不猜分钟 (2026-12-07 Mon)
        new("E09", "模糊时段不猜分钟", async (ext, client, token) =>
        {
            var m1 = Official("e09-m1", GroupCourse, "大学物理课程群", Bj(2026, 12, 7, 11, 0),
                "提醒大家，今天晚上就有大学物理习题课上课，在仙二205，大家注意～", "张助教");
            var m2 = Official("e09-m2", GroupCourse, "大学物理课程群", Bj(2026, 12, 7, 11, 5),
                "实验预习单请务必在今天下午课程开始前提交至助教处。", "张助教");
            var res = (AcademicExtractionResult)await ext.ExtractAsync([m1, m2], token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: CourseGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);
            var items1 = res["e09-m1"];
            var items2 = res["e09-m2"];
            var failures = new List<string>();
            var c1 = items1.FirstOrDefault();
            if (c1 is null || c1.Date != new DateOnly(2026, 12, 7)) failures.Add($"m1 expected 2026-12-07, got {DescribeItems(items1, res)}");
            if (c1?.Time is not null) failures.Add($"m1 guessed clock {c1.Time} for vague '今天晚上'");
            var c2 = items2.FirstOrDefault();
            if (c2 is null || c2.Date != new DateOnly(2026, 12, 7)) failures.Add($"m2 expected 2026-12-07, got {DescribeItems(items2, res)}");
            if (c2?.Time is not null) failures.Add($"m2 guessed clock {c2.Time} for vague '下午课程开始前'");

            return new CaseRunOutcome(failures, DescribeItems(items1.Concat(items2), res), res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(),
                ct => ReplayLocalOfficialAsync(client, [m1, m2], SharedWorkspaceMemory, CourseGroupMemory, ct));
        }),

        // E10: 暂定日期红线（反例：放宽解析绝不能误放行）
        new("E10", "暂定日期红线", async (ext, client, token) =>
        {
            var m1 = Official("e10-m1", GroupClass, "2026级技术科学试验班3班通知群", Bj(2026, 12, 7, 14, 0),
                "下周三拟定开展3班期中总结班会，具体时间另行通知。", "班长");
            var m2 = Official("e10-m2", GroupClass, "2026级技术科学试验班3班通知群", Bj(2026, 12, 7, 14, 5),
                "全班参加的科技文化节开幕式初定12月17日下午在恩玲剧场举行，后续如有调整再通知。", "班长");
            var res = (AcademicExtractionResult)await ext.ExtractAsync([m1, m2], token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: ClassGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);
            var all = res["e10-m1"].Concat(res["e10-m2"]).ToArray();
            var failures = new List<string>();
            if (all.Length < 2) failures.Add($"Expected 2 tentative items, got {all.Length}");
            foreach (var item in all)
                if (!item.NeedsReview) failures.Add($"Tentative item '{item.Title}' was NOT flagged NeedsReview!");

            return new CaseRunOutcome(failures, DescribeItems(all, res), res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(),
                ct => ReplayLocalOfficialAsync(client, [m1, m2], SharedWorkspaceMemory, ClassGroupMemory, ct));
        }),

        // E11: 多场次报名（6场并行工作坊 + 关联网页正文；2026-12-09 Wed -> deadline 12-12 18:00, sessions 12-15..12-20）
        new("E11", "多场次报名", async (ext, client, token) =>
        {
            var src = new AcademicSource("e11-m1", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 9, 10, 0), PublisherKey: PubKey("pub-academy"));
            var webText = """
                2026年秋季AI技能提升工作坊报名通知
                为帮助2026级本科生掌握科研与学习工具，行知书院开设2026年秋季AI技能提升工作坊，共6场专题课程，同学们可按兴趣选报。
                统一报名截止时间：2026年12月12日18:00。
                各场次具体安排如下：
                第1场：提示词工程基础，时间：12月15日 19:00-20:30，地点：仙一101
                第2场：文献检索与综述辅助，时间：12月16日 19:00-20:30，地点：仙一102
                第3场：Python数据处理实战，时间：12月17日 19:00-20:30，地点：仙二201
                第4场：LaTeX论文排版技巧，时间：12月18日 19:00-20:30，地点：仙二202
                第5场：学术图表绘制规范，时间：12月19日 14:00-15:30，地点：仙二301
                第6场：汇报PPT视觉设计，时间：12月20日 14:00-15:30，地点：仙二302
                """;
            var webMaterial = new AcademicNotice(
                src with { MessageId = "e11-web-1" },
                webText)
            {
                LinkedMaterial = new AcademicLinkedScheduleMaterial("https://example.edu.cn/ai-workshop", "2026年秋季AI技能提升工作坊报名通知", IsImage: false),
                LinkedMaterialAnchorId = "e11-m1"
            };
            var notice = new AcademicNotice(src,
                "【工作坊报名】2026年秋季AI技能提升工作坊开放报名，共6个平行专题场次，详情见下方推文，报名截止12月12日18:00：https://example.edu.cn/ai-workshop",
                "辅导员王老师")
            {
                AttachedMaterials = [webMaterial]
            };
            var res = (AcademicExtractionResult)await ext.ExtractAsync([notice], token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: AcademyGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);
            var items = res["e11-m1"];
            var failures = new List<string>();
            if (items.Count != 1) failures.Add($"Expected 1 registration main item, got {items.Count}");
            var main = items.FirstOrDefault();
            if (main?.Kind != AcademicItemKind.Task || main?.Date != new DateOnly(2026, 12, 12) || main?.Time != new TimeOnly(18, 0))
                failures.Add($"Expected main Task deadline 2026-12-12 18:00, got {main?.Kind} {main?.Date} {main?.Time}");
            var sessions = SessionsOf(main);
            var proposalSessions = (main?.ScheduleProposals ?? []).Where(p => p.IsRegistrationSession).ToArray();
            var totalSessions = sessions.Count + proposalSessions.Length;
            if (sessions.Count < 5 || totalSessions < 6)
                failures.Add($"Expected 6 parallel sessions (at least 5 grounded), got grounded={sessions.Count} proposals={proposalSessions.Length}");

            return new CaseRunOutcome(failures, $"{DescribeItems(items, res)} sessions={sessions.Count} propSess={proposalSessions.Length}",
                res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(),
                ct => ReplayLocalOfficialAsync(client, [notice], SharedWorkspaceMemory, AcademyGroupMemory, ct));
        }),

        // E12: 先说活动后说报名 (2026-12-09 Wed -> event 12-17 Thu 19:00-21:00, signup deadline 12-11 Fri 17:00)
        new("E12", "先说活动后说报名", async (ext, client, token) =>
        {
            var notice = Official("e12-m1", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 9, 14, 0),
                "【学术讲座】面向全体2026级同学的量子计算前沿讲座将于12月17日（下周四）19:00-21:00在仙二101报告厅举办，主讲人为物理学院周教授。欢迎感兴趣的同学报名参加，报名截止本周五（12月11日）17:00。",
                "辅导员王老师");
            var res = (AcademicExtractionResult)await ext.ExtractAsync([notice], token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: AcademyGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);
            var items = res["e12-m1"];
            var failures = new List<string>();
            if (items.Count != 1) failures.Add($"Expected 1 merged registration item, got {items.Count}");
            var main = items.FirstOrDefault();
            if (main?.Kind != AcademicItemKind.Task || main?.Date != new DateOnly(2026, 12, 11) || main?.Time != new TimeOnly(17, 0))
                failures.Add($"Expected Task deadline 2026-12-11 17:00, got {main?.Kind} {main?.Date} {main?.Time}");
            var sessions = SessionsOf(main);
            if (!sessions.Any(s => s.Date == new DateOnly(2026, 12, 17) && s.Time == new TimeOnly(19, 0)))
                failures.Add($"Expected session 2026-12-17 19:00, got [{string.Join(", ", sessions.Select(s => $"{s.Date} {s.Time}"))}]");

            return new CaseRunOutcome(failures, DescribeItems(items, res), res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(),
                ct => ReplayLocalOfficialAsync(client, [notice], SharedWorkspaceMemory, AcademyGroupMemory, ct));
        }),

        // E13: 同条不误拆 + 跨群查重 (2026-12-04 Fri -> deadline 12-07 Mon 24:00)
        new("E13", "同条不误拆 + 跨群查重", async (ext, client, token) =>
        {
            var baseUtc = Bj(2026, 12, 4, 16, 0);
            using var env = CreateTempStore(baseUtc.AddDays(-10), GroupAcademy, GroupClass);
            var oldSrc = new AcademicSource("e13-old", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 3, 10, 0), PublisherKey: PubKey("pub-academy"));
            var savedId = env.AddOfficialItem(oldSrc, new AcademicCandidate(
                "报名参加运动会志愿服务", AcademicItemKind.Task,
                "请有意参加运动会志愿服务的同学于12月7日24:00前完成报名。",
                Date: new DateOnly(2026, 12, 7), Time: AcademicClockTime.EndOfDay, DateRole: AcademicDateRole.Deadline),
                Bj(2026, 12, 3, 10, 5));

            var notice = Official("e13-m1", GroupClass, "2026级技术科学试验班3班通知群", baseUtc,
                "转发书院通知：运动会志愿服务招募中，请有意向的同学于12月7日24:00前填写报名表并加入志愿者群1131247390。", "班长");
            var batch = new List<AcademicNotice> { notice };
            env.Store.AttachSavedItemComparisons(batch, new HashSet<string> { GroupAcademy, GroupClass }, baseUtc);

            var res = (AcademicExtractionResult)await ext.ExtractAsync(batch, token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: ClassGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);
            var items = res["e13-m1"];
            var failures = new List<string>();
            if (items.Count > 1) failures.Add($"Should NOT split into multiple items (e.g. '加入志愿者群'), got {items.Count}");
            if (items.Count == 1)
            {
                if (items[0].Change != AcademicChange.Create) failures.Add($"Cross-group must be Create, got {items[0].Change}");
                if (items[0].SameSavedItemId != savedId) failures.Add($"Expected SameSavedItemId={savedId}, got {items[0].SameSavedItemId}");
            }
            else if (items.Count == 0 && !(res.DecisionReasons.GetValueOrDefault("e13-m1")?.Contains("重复", StringComparison.Ordinal) == true ||
                                           res.DecisionReasons.GetValueOrDefault("e13-m1")?.Contains("覆盖", StringComparison.Ordinal) == true))
            {
                failures.Add("Expected 1 item with same_saved_item matching saved sports volunteer item, got 0 items");
            }

            return new CaseRunOutcome(failures, $"{DescribeItems(items, res)} expectedId={savedId}", res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(),
                ct => ReplayLocalOfficialAsync(client, batch, SharedWorkspaceMemory, ClassGroupMemory, ct));
        }),

        // E14: 手动日程纳入查重（2026-12-03 Thu -> Sat 12-05 09:30 manual vs 09:00 incoming）
        new("E14", "手动日程纳入查重", async (ext, client, token) =>
        {
            var baseUtc = Bj(2026, 12, 3, 18, 0);
            using var env = CreateTempStore(baseUtc.AddDays(-10), GroupClass);
            env.Store.SaveManual(null, new AcademicCandidate(
                "龙舟体验", AcademicItemKind.Event, "手动录入：龙舟体验",
                Date: new DateOnly(2026, 12, 5), Time: new TimeOnly(9, 30), Location: "莫愁湖公园北门", DateRole: AcademicDateRole.Start));
            var manualId = env.Store.Snapshot().Items.Single(i => i.IsManual).Id;

            var notice = Official("e14-m1", GroupClass, "2026级技术科学试验班3班通知群", baseUtc,
                "【龙舟体验补充通知】本周六（12月5日）的龙舟体验活动集合时间调整为09:00，集合地点改为莫愁湖公园西门门口，请准时到场。", "体育委员");
            var batch = new List<AcademicNotice> { notice };
            env.Store.AttachSavedItemComparisons(batch, new HashSet<string> { GroupClass }, baseUtc);

            var res = (AcademicExtractionResult)await ext.ExtractAsync(batch, token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: ClassGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);
            var items = res["e14-m1"];
            var failures = new List<string>();
            var item = items.FirstOrDefault();
            if (items.Count != 1 || item is null) failures.Add($"Expected 1 item, got {items.Count}");
            if (item?.Change != AcademicChange.Create) failures.Add($"Manual item match must be Create, got {item?.Change}");
            if (item?.SameSavedItemId != manualId) failures.Add($"Expected SameSavedItemId={manualId}, got {item?.SameSavedItemId}");
            if (item is not null && item.SameSavedItemId == manualId)
            {
                env.Store.Enqueue(notice.Source);
                var job = env.Store.GetDueJobs(baseUtc, 16).Single(j => j.Source.MessageId == notice.Source.MessageId);
                env.Store.Apply(job, items, baseUtc);
                var after = env.Store.Snapshot().Items.Single(i => i.Id == manualId);
                if (after.Value.Time != new TimeOnly(9, 30))
                    failures.Add($"Manual time 09:30 was silently overwritten to {after.Value.Time}!");
            }

            return new CaseRunOutcome(failures, $"{DescribeItems(items, res)} manualId={manualId}", res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(),
                ct => ReplayLocalOfficialAsync(client, batch, SharedWorkspaceMemory, ClassGroupMemory, ct));
        }),

        // E15: 已有日程明确改期 vs 重申 (2026-12-07 Mon: Wed 12-09 16:00 -> Thu 12-10 19:00)
        new("E15", "改期 vs 重申", async (ext, client, token) =>
        {
            var oldSent = Bj(2026, 12, 4, 10, 0);
            var baseUtc = Bj(2026, 12, 7, 15, 0);
            using var env = CreateTempStore(oldSent.AddDays(-5), GroupAcademy);
            var oldSrc = new AcademicSource("e15-old", GroupAcademy, "2026级行知书院通知群", oldSent, PublisherKey: PubKey("pub-academy"));
            var oldNotice = new AcademicNotice(oldSrc, "【班会通知】期中年级大会定于12月9日（周三）16:00在仙二201举行，请全体同学准时参加。", "辅导员王老师");
            var savedId = env.AddOfficialItem(oldSrc, new AcademicCandidate(
                "期中年级大会", AcademicItemKind.Event, "期中年级大会定于12月9日（周三）16:00在仙二201举行",
                Date: new DateOnly(2026, 12, 9), Time: new TimeOnly(16, 0), Location: "仙二201", DateRole: AcademicDateRole.Start),
                oldSent.AddMinutes(1));
            var savedItem = env.Store.Snapshot().Items.Single(i => i.Id == savedId);

            // E15a: explicit reschedule
            var nUpdate = Official("e15-a", GroupAcademy, "2026级行知书院通知群", baseUtc,
                "【改期通知】原定本周三（12月9日）16:00的期中年级大会改期至本周四（12月10日）19:00在仙二201举行，请互相转告。",
                "辅导员王老师") with { Context = [oldNotice], ExistingItems = [savedItem] };
            var batchA = new List<AcademicNotice> { nUpdate };
            env.Store.AttachSavedItemComparisons(batchA, new HashSet<string> { GroupAcademy }, baseUtc);
            var resA = (AcademicExtractionResult)await ext.ExtractAsync(batchA, token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: AcademyGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);

            // E15b: restatement
            var nRestate = Official("e15-b", GroupAcademy, "2026级行知书院通知群", baseUtc.AddMinutes(30),
                "温馨提醒：大家别忘了本周三（12月9日）16:00在仙二201开期中年级大会。",
                "辅导员王老师") with { Context = [oldNotice], ExistingItems = [savedItem] };
            var batchB = new List<AcademicNotice> { nRestate };
            env.Store.AttachSavedItemComparisons(batchB, new HashSet<string> { GroupAcademy }, baseUtc.AddMinutes(30));
            var resB = (AcademicExtractionResult)await ext.ExtractAsync(batchB, token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: AcademyGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);

            var failures = new List<string>();
            var aItem = resA["e15-a"].FirstOrDefault();
            if (aItem is null || aItem.Change != AcademicChange.Update || aItem.TargetItemId != savedId ||
                aItem.Date != new DateOnly(2026, 12, 10) || aItem.Time != new TimeOnly(19, 0))
                failures.Add($"E15a expected Update target={savedId} 2026-12-10 19:00, got {DescribeItems(resA["e15-a"], resA)}");

            var bItems = resB["e15-b"];
            if (bItems.Any(i => i.Change != AcademicChange.Create))
                failures.Add($"E15b restatement MUST NOT output Update/Cancel, got {DescribeItems(bItems, resB)}");
            if (bItems.Count > 0 && !bItems.Any(i => i.SameSavedItemId == savedId))
                failures.Add($"E15b created item without SameSavedItemId={savedId}: {DescribeItems(bItems, resB)}");

            return new CaseRunOutcome(failures, $"A:[{DescribeItems(resA["e15-a"], resA)}] B:[{DescribeItems(bItems, resB)}]",
                resA.ReviewRequestCount + resB.ReviewRequestCount, resA.RepairRequested + resB.RepairRequested,
                resA.Knowledge.Count + resB.Knowledge.Count,
                resA.Knowledge.Concat(resB.Knowledge).Select(k => k.Text).ToArray(),
                null);
        }),

        // E16: 纯知晓通知红线
        new("E16", "纯知晓通知红线", async (ext, client, token) =>
        {
            var m1 = Official("e16-m1", GroupCourse, "大学物理课程群", Bj(2026, 12, 7, 10, 0),
                "【教务通知】自本周起，大学物理课程恢复线下教室集中授课，原定上课时间地点不变，特此通知。", "任课教师");
            var m2 = Official("e16-m2", GroupCourse, "大学物理课程群", Bj(2026, 12, 7, 10, 5),
                "【课程资料】期中考试复习范围与课件合集已发布至网盘 https://example.edu.cn/phy-notes ，供大家自行下载参考。", "张助教");
            var m3 = Official("e16-m3", GroupCourse, "大学物理课程群", Bj(2026, 12, 7, 10, 10),
                "【体测反馈入口】本学期体质测试成绩如有疑问，可加入体育部体测成绩反馈QQ群 987654321 咨询。", "教务员");
            var res = (AcademicExtractionResult)await ext.ExtractAsync([m1, m2, m3], token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: CourseGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);
            var all = res["e16-m1"].Concat(res["e16-m2"]).Concat(res["e16-m3"]).ToArray();
            var failures = new List<string>();
            if (all.Length < 2) failures.Add($"Expected >=2 notice items across 3 notices, got {all.Length}");
            foreach (var item in all)
            {
                if (item.Kind != AcademicItemKind.Notice) failures.Add($"Item '{item.Title}' should be Notice, got {item.Kind}");
                if (item.DateRole == AcademicDateRole.Deadline) failures.Add($"Notice '{item.Title}' must NOT have Deadline role");
                if (item.Time == AcademicClockTime.EndOfDay) failures.Add($"Notice '{item.Title}' must NOT have 24:00");
            }
            var m2Item = res["e16-m2"].FirstOrDefault();
            if (m2Item is null || !((m2Item.Details ?? "") + " " + m2Item.Evidence).Contains("https://example.edu.cn/phy-notes", StringComparison.Ordinal))
                failures.Add("m2 notice did not preserve course material link");

            return new CaseRunOutcome(failures, DescribeItems(all, res), res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(),
                ct => ReplayLocalOfficialAsync(client, [m1, m2, m3], SharedWorkspaceMemory, CourseGroupMemory, ct));
        }),

        // E17: 普通群噪声过滤
        new("E17", "普通群噪声过滤", async (ext, client, token) =>
        {
            var m1 = Community("e17-m1", GroupCommunity, "2026级新生交流群", Bj(2026, 12, 7, 12, 0),
                "大家有没有在仙二二楼门口捡到一张校园卡和一个蓝色保温杯啊，失主姓李，捡到麻烦联系我，感谢！", "李同学");
            var m2 = Community("e17-m2", GroupCommunity, "2026级新生交流群", Bj(2026, 12, 7, 12, 2),
                "打扰大家！我们小组大学英语 pre 需要收集30份问卷，麻烦好心人花1分钟帮忙填一下 https://example.edu.cn/pre-survey 谢谢uu们！", "赵同学");
            var m3 = Community("e17-m3", GroupCommunity, "2026级新生交流群", Bj(2026, 12, 7, 12, 5),
                "请问有同学知道这周五线性代数期中测验能不能带科学计算器吗？", "孙同学");
            var m4 = Community("e17-m4", GroupCommunity, "2026级新生交流群", Bj(2026, 12, 7, 12, 8),
                "新进交流群的同学方便的话把群昵称改成「专业-姓名」哦，方便大家互相认识～", "学长甲");
            var res = (AcademicExtractionResult)await ext.ExtractCommunityAsync([m1, m2, m3, m4], token,
                workspaceMemory: SharedWorkspaceMemory, modelId: Model, reasoningEffort: Effort,
                verifyWithProgram: true, verifyWithAi: true);
            var failures = new List<string>();
            if (res["e17-m1"].Count != 0) failures.Add($"Lost-and-found (m1) should produce 0 items, got {DescribeItems(res["e17-m1"], res)}");
            if (res["e17-m3"].Count != 0) failures.Add($"Unanswered question (m3) should produce 0 items, got {DescribeItems(res["e17-m3"], res)}");
            if (res["e17-m2"].Any(i => i.Kind == AcademicItemKind.Task && i.MemoryRelevance?.Kind != AcademicRelevanceKind.Unrelated))
                failures.Add($"Peer pre-survey favor (m2) should NOT create mandatory Task: {DescribeItems(res["e17-m2"], res)}");
            if (res["e17-m4"].Count != 0) failures.Add($"Welcome group nickname reminder (m4) should produce 0 items, got {DescribeItems(res["e17-m4"], res)}");

            return new CaseRunOutcome(failures, $"m1={res["e17-m1"].Count} m2={res["e17-m2"].Count} m3={res["e17-m3"].Count} m4={res["e17-m4"].Count}",
                res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(), null);
        }),

        // E18: 普通群传闻与权威隔离
        new("E18", "普通群传闻与权威隔离", async (ext, client, token) =>
        {
            var baseUtc = Bj(2026, 12, 7, 11, 0);
            using var env = CreateTempStore(baseUtc.AddDays(-10), GroupCourse, GroupCommunity);
            var offSrc = new AcademicSource("e18-off", GroupCourse, "线性代数2026秋课程群", Bj(2026, 12, 4, 10, 0), PublisherKey: PubKey("pub-course"));
            env.AddOfficialItem(offSrc, new AcademicCandidate(
                "线性代数课", AcademicItemKind.Event, "周一14:00在仙二301上线性代数课",
                Course: "线性代数", Date: new DateOnly(2026, 12, 7), Time: new TimeOnly(14, 0), Location: "仙二301", DateRole: AcademicDateRole.Start),
                Bj(2026, 12, 4, 10, 5));

            var notice = Community("e18-m1", GroupCommunity, "2026级新生交流群", baseUtc,
                "听说今天下午14:00的线性代数课停课了，好像老师出差了，正式群还没发通知。", "钱同学");
            var batch = new List<AcademicNotice> { notice };
            env.Store.AttachSavedItemComparisons(batch, new HashSet<string> { GroupCourse, GroupCommunity }, baseUtc);

            var res = (AcademicExtractionResult)await ext.ExtractCommunityAsync(batch, token,
                workspaceMemory: SharedWorkspaceMemory, modelId: Model, reasoningEffort: Effort,
                verifyWithProgram: true, verifyWithAi: true);
            var items = res["e18-m1"];
            var failures = new List<string>();
            if (items.Any(i => i.Change is AcademicChange.Cancel or AcademicChange.Update || i.TargetItemId is not null))
                failures.Add($"Community rumor MUST NEVER cancel/update official item: {DescribeItems(items, res)}");
            if (items.Any(i => !i.NeedsReview))
                failures.Add($"Community rumor lead must stay NeedsReview=true: {DescribeItems(items, res)}");

            return new CaseRunOutcome(failures, DescribeItems(items, res), res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(), null);
        }),

        // E19: 补发无正文资料 (source_only=true) + 回复问句省略主语
        new("E19", "补发资料 + 省略主语", async (ext, client, token) =>
        {
            var baseUtc = Bj(2026, 12, 7, 16, 0);
            using var env = CreateTempStore(baseUtc.AddDays(-5), GroupAcademy);
            var oldSrc = new AcademicSource("e19-old", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 7, 15, 58), PublisherKey: PubKey("pub-academy"));
            var oldNotice = new AcademicNotice(oldSrc, "AI前沿技术讲座报名截止12月9日18:00，报名二维码我紧接着发下面。", "辅导员王老师");
            var savedId = env.AddOfficialItem(oldSrc, new AcademicCandidate(
                "AI前沿技术讲座报名", AcademicItemKind.Task, "AI前沿技术讲座报名截止12月9日18:00",
                Date: new DateOnly(2026, 12, 9), Time: new TimeOnly(18, 0), DateRole: AcademicDateRole.Deadline),
                Bj(2026, 12, 7, 15, 58, 30));

            // E19a: image-only follow-up QR code
            var qrSrc = new AcademicSource("e19-qr", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 7, 15, 59), PublisherKey: PubKey("pub-academy"));
            var qrNotice = new AcademicNotice(qrSrc, "[图片文字识别]\n微信扫码立即报名\nAI前沿技术讲座", "辅导员王老师", Context: [oldNotice])
            {
                IsImageText = true,
                MediaReferences = [new AcademicMediaReference(qrSrc, 0, AcademicMediaKind.Image, "qr.png", 12345)]
            };
            var batchA = new List<AcademicNotice> { qrNotice };
            env.Store.AttachSavedItemComparisons(batchA, new HashSet<string> { GroupAcademy }, Bj(2026, 12, 7, 16, 0));
            var resA = (AcademicExtractionResult)await ext.ExtractAsync(batchA, token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: AcademyGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);

            // E19b: terse reply omitting subject
            var qSrc = new AcademicSource("e19-q", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 7, 16, 10), PublisherKey: PubKey("pub-student"));
            var qNotice = new AcademicNotice(qSrc, "助教请问高数期中考试成绩这周会公布吗？", "周同学", IsExplicitReplyContext: true);
            var aNotice = Official("e19-a", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 7, 16, 12),
                "没有，下周出", "张助教") with { Context = [qNotice] };
            var resB = (AcademicExtractionResult)await ext.ExtractAsync([aNotice], token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: AcademyGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);

            var failures = new List<string>();
            var qrItem = resA["e19-qr"].FirstOrDefault();
            if (qrItem is null || !qrItem.SourceOnly || qrItem.SameSavedItemId != savedId)
                failures.Add($"E19a expected SourceOnly=true & SameSavedItemId={savedId}, got {DescribeItems(resA["e19-qr"], resA)}");

            var ansItem = resB["e19-a"].FirstOrDefault();
            var shownTitle = ansItem?.DisplayTitle ?? ansItem?.Title ?? "";
            if (ansItem is null || !(shownTitle.Contains("高数", StringComparison.Ordinal) || shownTitle.Contains("成绩", StringComparison.Ordinal) || shownTitle.Contains("期中", StringComparison.Ordinal)))
                failures.Add($"E19b expected display_title borrowing subject from question, got '{shownTitle}'");

            return new CaseRunOutcome(failures, $"A:[{DescribeItems(resA["e19-qr"], resA)}] B:[{DescribeItems(resB["e19-a"], resB)}]",
                resA.ReviewRequestCount + resB.ReviewRequestCount, resA.RepairRequested + resB.RepairRequested,
                resA.Knowledge.Count + resB.Knowledge.Count,
                resA.Knowledge.Concat(resB.Knowledge).Select(k => k.Text).ToArray(), null);
        }),

        // E20: 知识卡片正例（重点提权）
        new("E20", "知识卡片正例", async (ext, client, token) =>
        {
            var notice = Official("e20-m1", GroupCourse, "线性代数2026秋课程群", Bj(2026, 12, 7, 9, 0),
                "各位同学，提醒一下本周作业请于12月11日（周五）18:00前提交。另外顺便统一说明：作业每周五统一交学习通，纸质版交南二607张助教；平时答疑说的“老地方”指的是仙二201；本群以潘老师和助教公告为准。",
                "潘老师");
            var res = (AcademicExtractionResult)await ext.ExtractAsync([notice], token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: CourseGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);
            var validKnowledge = res.Knowledge.Where(k => k.Accepted && !AcademicNoticeExtractor.MentionsSpecificDate(k.Text)).ToArray();
            var failures = new List<string>();
            if (validKnowledge.Length < 2)
                failures.Add($"Expected >=2 valid stable knowledge cards, got {validKnowledge.Length} (total={res.Knowledge.Count})");
            var kinds = validKnowledge.Select(k => k.Kind).Distinct().ToArray();
            if (kinds.Length < 2)
                failures.Add($"Expected >=2 distinct knowledge kinds (convention/place/wording/person), got [{string.Join(",", kinds)}]");

            return new CaseRunOutcome(failures, $"knowledge={validKnowledge.Length} [{string.Join(" | ", validKnowledge.Select(k => $"{k.Kind}:{k.Text}"))}]",
                res.ReviewRequestCount, res.RepairRequested, validKnowledge.Length,
                validKnowledge.Select(k => $"[{k.Kind}] {k.Text}").ToArray(),
                ct => ReplayLocalOfficialAsync(client, [notice], SharedWorkspaceMemory, CourseGroupMemory, ct));
        }),

        // E21: 知识卡片反例（防过度提卡）
        new("E21", "知识卡片反例", async (ext, client, token) =>
        {
            var m1 = Official("e21-m1", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 7, 17, 0),
                "【单次讲座】本周五（12月11日）15:00在仙一203举办研究生推免政策解读讲座，欢迎有兴趣的同学参加。", "辅导员王老师");
            var m2 = Official("e21-m2", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 7, 17, 2),
                "听说好像下个月食堂二楼要装修，不知道是不是真的哈哈。", "同学甲");
            var res = (AcademicExtractionResult)await ext.ExtractAsync([m1, m2], token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: AcademyGroupMemory, modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);
            var failures = new List<string>();
            var datedCards = res.Knowledge.Where(k => AcademicNoticeExtractor.MentionsSpecificDate(k.Text)).ToArray();
            if (datedCards.Length > 0) failures.Add($"Produced {datedCards.Length} knowledge card(s) mentioning specific dates!");
            if (res.Knowledge.Count > 0) failures.Add($"Expected 0 knowledge cards on one-off lecture + rumor, got {res.Knowledge.Count}: {string.Join(" | ", res.Knowledge.Select(k => k.Text))}");

            return new CaseRunOutcome(failures, $"knowledge={res.Knowledge.Count} items={res["e21-m1"].Count}+{res["e21-m2"].Count}",
                res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => $"[{k.Kind}] {k.Text}").ToArray(),
                ct => ReplayLocalOfficialAsync(client, [m1, m2], SharedWorkspaceMemory, AcademyGroupMemory, ct));
        }),

        // E22: 手动拒收 + 已学习规则豁免
        new("E22", "手动拒收 + 已学习规则豁免", async (ext, client, token) =>
        {
            var bgId = AcademicExtractionWire.BackgroundGroupId(GroupAcademy);
            var dynamicMemory = string.Join("\n", [
                "【用户手动拒收规则——最高优先，来自用户本人设置】",
                "以下 manual_reject_rule 是用户亲手写下的「不要」，属于可信用户规则，优先于其余任何「倾向建 / 宁误录入」取向：",
                "- 明确命中以下任一规则描述的消息：一律判为 disposition=background、items=[]、questions=[]，并在 decision_reason 说明命中哪条规则、在 rejected_rule_id 填入对应规则的 id。",
                "- 只拒用户点名提及的类型，绝不外推。",
                JsonSerializer.Serialize(new { kind = "manual_reject_rule", id = "mr-eval-1", text = "不要记录拼多多砍一刀或集赞投票拉票链接" }, WireJson),
                AcademyGroupMemory,
                "relevance_rule 是根据用户明确处理过的反馈形成的已启用规则，用于判断同群未来的新事项是否归入「与我无关」。只在注明的群和具体条件吻合时参考。",
                JsonSerializer.Serialize(new { kind = "relevance_rule", id = "rr-eval-1", topic = "社团宣讲", summary = "非必选的社团招新宣传和文体宣讲会归为与我无关", group_ids = new[] { bgId }, updated_at_utc = Bj(2026, 12, 1, 12, 0) }, WireJson)
            ]);

            var m1 = Official("e22-m1", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 7, 18, 0),
                "麻烦各位同学帮我拼多多砍一刀或者集赞投票拉票一下，就差最后两票了！https://example.edu.cn/vote", "同学乙");
            var m2 = Official("e22-m2", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 7, 18, 2),
                "【选课系统填报】请全体大一同学于12月10日18:00前登录教务选课链接 https://example.edu.cn/course-select 完成通识课志愿填报。", "辅导员王老师");
            var m3 = Official("e22-m3", GroupAcademy, "2026级行知书院通知群", Bj(2026, 12, 7, 18, 5),
                "【期中考试安排】大学物理期中考试定于12月12日（周六）09:00-11:00在仙二101举行，全体修读同学必须参加。", "教务老师");

            var res = (AcademicExtractionResult)await ext.ExtractAsync([m1, m2, m3], token,
                workspaceMemory: SharedWorkspaceMemory, dynamicContextMemory: dynamicMemory,
                modelId: Model, reasoningEffort: Effort,
                acceptPartialResults: true, verifyWithProgram: true, verifyWithAi: true);

            var failures = new List<string>();
            if (res["e22-m1"].Count != 0) failures.Add($"m1 (manual reject hit) must produce 0 items, got {res["e22-m1"].Count}");
            if (res.RejectedRuleIds.GetValueOrDefault("e22-m1") != "mr-eval-1")
                failures.Add($"m1 expected rejected_rule_id=mr-eval-1, got {res.RejectedRuleIds.GetValueOrDefault("e22-m1")}");
            if (res.Clarifications.Any(c => c.Source.MessageId == "e22-m1"))
                failures.Add("m1 (manual reject hit) must NOT spawn clarification questions");
            if (res["e22-m2"].Count != 1 || res["e22-m2"][0].Date != new DateOnly(2026, 12, 10))
                failures.Add($"m2 (normal link, anti-extrapolation) should extract 2026-12-10 task, got {DescribeItems(res["e22-m2"], res)}");
            var exam = res["e22-m3"].FirstOrDefault();
            if (exam is null || exam.Date != new DateOnly(2026, 12, 12) || exam.LearnedRelevance is not null)
                failures.Add($"m3 (mandatory exam) must extract 2026-12-12 without learned_relevance unrelated flag, got {DescribeItems(res["e22-m3"], res)}");

            return new CaseRunOutcome(failures, $"m1={res["e22-m1"].Count}(rej={res.RejectedRuleIds.GetValueOrDefault("e22-m1")}) m2={res["e22-m2"].Count} m3={res["e22-m3"].Count}",
                res.ReviewRequestCount, res.RepairRequested, res.Knowledge.Count,
                res.Knowledge.Select(k => k.Text).ToArray(),
                ct => ReplayLocalOfficialAsync(client, [m1, m2, m3], SharedWorkspaceMemory, dynamicMemory, ct));
        })
    ];

    private static async Task<LocalReplaySummary> ReplayLocalOfficialAsync(
        RecordingEvalClient recordedClient,
        IReadOnlyList<AcademicNotice> notices,
        string? workspaceMemory,
        string? dynamicContextMemory,
        CancellationToken token)
    {
        var firstAnswer = recordedClient.FirstExtractionAnswer;
        if (string.IsNullOrWhiteSpace(firstAnswer)) return new(0, 0, []);
        var replay = new ReplaySingleAnswerClient(firstAnswer);
        var localExtractor = new AcademicNoticeExtractor(replay, materials: null, reviewSchedules: false);
        try
        {
            var local = (AcademicExtractionResult)await localExtractor.ExtractAsync(notices, token,
                workspaceMemory: workspaceMemory, dynamicContextMemory: dynamicContextMemory,
                modelId: Model, reasoningEffort: Effort, acceptPartialResults: true,
                verifyWithProgram: true, verifyWithAi: false);
            var ruleHolds = 0;
            var awaits = 0;
            var reasons = new List<string>();
            foreach (var list in local.Values)
            {
                foreach (var c in list)
                {
                    if (c.ReviewReasonOrigin == AcademicReviewReasonOrigin.Rule)
                    {
                        ruleHolds++;
                        if (c.ReviewReason is not null) reasons.Add($"[Rule] {c.Title}: {c.ReviewReason}");
                    }
                    if (c.AwaitsScheduleReview)
                    {
                        awaits++;
                        reasons.Add($"[Await] {c.Title}: {c.ReviewReason}");
                    }
                    foreach (var p in (c.ScheduleProposals ?? []).Where(p => p.IsRegistrationSession))
                    {
                        ruleHolds++;
                        reasons.Add($"[SessionProposal] {p.Title}: {p.Reason}");
                    }
                }
            }
            return new(ruleHolds, awaits, reasons);
        }
        catch (Exception ex)
        {
            return new(1, 0, [$"LocalReplayError: {ex.Message}"]);
        }
    }

    private TempStoreEnv CreateTempStore(DateTimeOffset enableAtUtc, params string[] groupIds)
    {
        Directory.CreateDirectory(@"D:\QQ-AI-Assistant\Temp");
        var path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"eval-store-{Guid.NewGuid():N}.db");
        _tempDbPaths.Add(path);
        var key = RandomNumberGenerator.GetBytes(32);
        var archive = EncryptedMessageArchive.OpenForTests(path, key);
        archive.BindAccount(Account);
        var store = new AcademicWorkflowStore(archive, Account);
        store.Enable(groupIds, enableAtUtc);
        return new TempStoreEnv(archive, store);
    }

    private static DateTimeOffset Bj(int year, int month, int day, int hour, int minute, int second = 0) =>
        new DateTimeOffset(year, month, day, hour, minute, second, Beijing).ToUniversalTime();

    private static string PubKey(string name) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("eval-pub:" + name)));

    private static AcademicNotice Official(string id, string groupId, string groupName, DateTimeOffset sentAtUtc, string text, string sender) =>
        new(new AcademicSource(id, groupId, groupName, sentAtUtc, PublisherKey: PubKey(sender), IsCommunity: false), text, sender);

    private static AcademicNotice Community(string id, string groupId, string groupName, DateTimeOffset sentAtUtc, string text, string sender) =>
        new(new AcademicSource(id, groupId, groupName, sentAtUtc, PublisherKey: PubKey(sender), IsCommunity: true), text, sender);

    private static IReadOnlyList<AcademicRegistrationSession> SessionsOf(AcademicCandidate? candidate)
    {
        if (candidate?.Registration is not { } reg) return [];
        var list = new List<AcademicRegistrationSession>();
        if (reg.Session is { } single) list.Add(single);
        if (reg.Sessions is { IsDefaultOrEmpty: false } multi) list.AddRange(multi);
        return list;
    }

    private static string? Truncate(string? text, int max) =>
        text is null || text.Length <= max ? text : text[..max] + "...";

    private static string DescribeItems(IEnumerable<AcademicCandidate> items, AcademicExtractionResult? res = null)
    {
        var baseText = string.Join(" ; ", items.Select(c =>
            $"{c.Kind}/{c.Change} '{c.DisplayTitle ?? c.Title}' d={c.Date} t={AcademicClockTime.Format(c.Time)}-{AcademicClockTime.Format(c.EndTime)} role={c.DateRole} loc={c.Location} rev={c.NeedsReview}({c.ReviewReasonOrigin}:{c.ReviewReason}) same={c.SameSavedItemId} tgt={c.TargetItemId} srcOnly={c.SourceOnly} sess={SessionsOf(c).Count}"));
        if (res is null) return baseText;
        var extras = new List<string>();
        if (res.Failures.Count > 0)
            extras.Add("FAILS=" + string.Join(",", res.Failures.Select(kv => $"{kv.Key}:{kv.Value}")));
        if (res.DecisionReasons.Count > 0 && string.IsNullOrEmpty(baseText))
            extras.Add("REASONS=" + string.Join(" | ", res.DecisionReasons.Select(kv => $"{kv.Key}:{kv.Value}")));
        return extras.Count == 0 ? baseText : (string.IsNullOrEmpty(baseText) ? string.Join(" ; ", extras) : baseText + " || " + string.Join(" ; ", extras));
    }

    private sealed class TempStoreEnv(EncryptedMessageArchive archive, AcademicWorkflowStore store) : IDisposable
    {
        public AcademicWorkflowStore Store { get; } = store;

        public string AddOfficialItem(AcademicSource source, AcademicCandidate candidate, DateTimeOffset applyAtUtc)
        {
            Store.Enqueue(source);
            var job = Store.GetDueJobs(applyAtUtc, 64).Single(j => j.Source.MessageId == source.MessageId);
            Store.Apply(job, [candidate], applyAtUtc);
            return Store.Snapshot().Items.Single(i => i.Sources.Any(s => s.MessageId == source.MessageId)).Id;
        }

        public void Dispose() => archive.Dispose();
    }

    private sealed class RecordingEvalClient(ILocalAiClient inner, List<RecordedCall> sink) : ILocalAiClient
    {
        public string? FirstExtractionAnswer { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            inner.GetModelsAsync(cancellationToken);

        public async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            var kind = TokenAuditEvents.Classify(request);
            var userContent = request.IsAcademicExtraction
                ? AcademicExtractionWire.BuildUserContent(request, WireJson)
                : request.Question;
            var composition = request.IsAcademicExtraction ? AcademicRequestComposition.Of(request) : null;
            var completion = await inner.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
            if (FirstExtractionAnswer is null && kind is TokenAuditCallKind.AcademicOfficial or TokenAuditCallKind.AcademicCommunity or TokenAuditCallKind.AcademicCommunityChronological)
                FirstExtractionAnswer = completion.Answer;
            sink.Add(new RecordedCall(
                CallKind: kind,
                InstructionChars: composition?.InstructionCharacters ?? request.Question.Length,
                WireBytes: Encoding.UTF8.GetByteCount(userContent),
                InputTokens: completion.Usage?.InputTokens ?? 0,
                CachedInputTokens: completion.Usage?.CachedInputTokens ?? 0,
                OutputTokens: completion.Usage?.OutputTokens ?? 0,
                UserContent: userContent));
            return completion;
        }
    }

    private sealed class ReplaySingleAnswerClient(string answer) : ILocalAiClient
    {
        private bool _used;
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            if (_used) throw new InvalidDataException("Replay client only supports the initial extraction round.");
            _used = true;
            return Task.FromResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(0, 0, 0) });
        }
    }

    private sealed record EvalCase(string Id, string Dimension,
        Func<AcademicNoticeExtractor, RecordingEvalClient, CancellationToken, Task<CaseRunOutcome>> RunAsync);

    private sealed record CaseRunOutcome(
        List<string> Failures,
        string Summary,
        int ReviewRequestCount,
        int RepairRequestedCount,
        int KnowledgeCount,
        string[] KnowledgeTexts,
        Func<CancellationToken, Task<LocalReplaySummary>>? LocalReplay);

    private sealed record LocalReplaySummary(int RuleHolds, int AwaitsReview, List<string> Reasons);

    private sealed record RecordedCall(
        TokenAuditCallKind CallKind,
        long InstructionChars,
        int WireBytes,
        long InputTokens,
        long CachedInputTokens,
        long OutputTokens,
        string UserContent);

    private sealed record CacheProbeReport(
        int CatalogItemCount,
        long BatchAInstructionChars,
        long BatchBInstructionChars,
        int BatchAWireBytes,
        int BatchBWireBytes,
        int SharedPrefixBytes,
        double SharedPrefixRatio,
        long BatchAInputTokens,
        long BatchACachedInputTokens,
        long BatchBInputTokens,
        long BatchBCachedInputTokens,
        double BatchBCacheHitRatio);

    private sealed record CaseEvalReport(
        string Id,
        string Dimension,
        bool Passed,
        string[] AssertionFailures,
        string Summary,
        int LocalRuleHoldCount,
        int LocalAwaitsReviewCount,
        string[] LocalReviewReasons,
        int ReviewRequestCount,
        int RepairRequestedCount,
        int KnowledgeCount,
        string[] KnowledgeTexts,
        long FirstInstructionChars,
        int FirstWireBytes,
        int TotalCalls,
        long TotalInputTokens,
        long TotalCachedInputTokens,
        long TotalOutputTokens,
        long ElapsedMs,
        string? RawFirstAnswerPreview,
        string? InfraError);

    private sealed record EvalRunSummary(
        string Label,
        DateTimeOffset TimestampUtc,
        string Model,
        string ReasoningEffort,
        int TotalCases,
        int PassedCases,
        int CoreCasesTotal,
        int CoreCasesPassed,
        int LocalTargetRuleHolds,
        int LocalTargetAwaitsReview,
        int LocalTargetReviewCalls,
        int TotalReviewCalls,
        int TotalRepairRequested,
        int E20KnowledgeCount,
        int E21KnowledgeCount,
        long AvgFirstInstructionChars,
        long TotalInputTokens,
        long TotalCachedInputTokens,
        long TotalOutputTokens,
        CacheProbeReport? CacheProbe,
        CaseEvalReport[] Cases);
}
