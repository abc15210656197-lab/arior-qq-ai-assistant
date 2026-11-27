using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>
/// Deterministic offline unit tests for the 4 Harness upgrades:
/// 1) Prompt deduplication/compression (~8,000–9,500 chars) + Knowledge elevation + zero redline loss
/// 2) 7 deterministic on-demand progressive-disclosure modules placed in batch_extra_rules after the cache prefix
/// 3) Relaxed local date/clock verification (Unicode hyphens, full-width colon+spaces, colloquial weekdays/times/deadlines)
///    while preserving all tentative/multi-day/multi-option/fuzzy-time redlines
/// 4) Strict cross-group byte-identical prompt-cache prefix through saved_items_for_comparison
/// </summary>
public sealed class AcademicHarnessUpgradeTests : IDisposable
{
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private static readonly JsonSerializerOptions WireJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly List<string> _tempDbPaths = [];

    public void Dispose()
    {
        foreach (var path in _tempDbPaths)
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                try { if (File.Exists(path + suffix)) File.Delete(path + suffix); } catch { }
    }

    [Fact]
    public void StaticBasePromptsAreCompressedToTargetBudgetWhilePreservingEveryBusinessRedline()
    {
        // All three static bases are deduplicated from ~19,980 chars down to the ~7,000–9,500 char target band.
        foreach (var prompt in new[]
        {
            AcademicExtractionPrompt.OfficialQuestion,
            AcademicExtractionPrompt.CommunityQuestion,
            AcademicExtractionPrompt.CommunityChronologicalQuestion
        })
        {
            Assert.InRange(prompt.Length, 5_500, 9_500);
            // Core redlines MUST remain in the static base (never keyword-gated):
            Assert.Contains("24:00", prompt, StringComparison.Ordinal);
            Assert.Contains("23:59", prompt, StringComparison.Ordinal);
            Assert.Contains("半年", prompt, StringComparison.Ordinal);
            Assert.Contains("date_options", prompt, StringComparison.Ordinal);
            Assert.Contains("registration", prompt, StringComparison.Ordinal);
            Assert.Contains("sessions", prompt, StringComparison.Ordinal);
            Assert.Contains("notice", prompt, StringComparison.Ordinal);
            Assert.Contains("manual_reject_rule", prompt, StringComparison.Ordinal);
            Assert.Contains("source_only", prompt, StringComparison.Ordinal);
            Assert.Contains("group_code", prompt, StringComparison.Ordinal);
            // Elevated Section 10 Knowledge + Demo 1 knowledge example
            Assert.Contains("10. 留下稳定知识", prompt, StringComparison.Ordinal);
            Assert.Contains("\"knowledge\":[{", prompt, StringComparison.Ordinal);
            // Detailed progressive modules must NOT bloat the static base
            Assert.DoesNotContain("【专项细则·网页/海报/群图片/群文件】", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("【专项细则·已学习相关性规则", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("【专项细则·解决待确认问题", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("【专项细则·补全旧碎片", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("【专项细则·原卡重新核对与撤卡】", prompt, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SevenDeterministicModulesToggleStrictlyOnStructuralInputsWithoutMutatingCachePrefix()
    {
        var sent = Bj(2026, 12, 7, 10, 0);
        var src = new AcademicSource("m-1", "91001", "2026级通知群", sent);
        var bgId = AcademicExtractionWire.BackgroundGroupId("91001");
        const string okReply = """[{"source":"m1","disposition":"background","decision_reason":"测试","items":[]}]""";

        // 0) Plain text-only batch -> ZERO extra modules attached; Question is pure static base
        var plainClient = new CaptureClient(okReply);
        await new AcademicNoticeExtractor(plainClient).ExtractAsync([new AcademicNotice(src, "普通文本通知")]);
        Assert.Equal(AcademicExtractionPrompt.OfficialQuestion, plainClient.LastRequest!.Question);
        Assert.Null(plainClient.LastRequest.AcademicBatchExtraRules);
        var plainWire = AcademicExtractionWire.BuildUserContent(plainClient.LastRequest, WireJson);
        Assert.DoesNotContain("\"batch_extra_rules\"", plainWire, StringComparison.Ordinal);

        // 1) Linked material / IsImageText -> triggers LinkedMaterialRules ONLY
        var imgClient = new CaptureClient(okReply);
        await new AcademicNoticeExtractor(imgClient).ExtractAsync([new AcademicNotice(src, "[图片文字识别] 海报") { IsImageText = true }]);
        Assert.Contains("【专项细则·网页/海报/群图片/群文件】", imgClient.LastRequest!.AcademicBatchExtraRules!, StringComparison.Ordinal);
        Assert.DoesNotContain("【专项细则·已学习相关性规则", imgClient.LastRequest.AcademicBatchExtraRules!, StringComparison.Ordinal);

        // 2) relevance_rule in dynamic memory -> triggers RelevanceRuleModule ONLY
        var relDyn = JsonSerializer.Serialize(new { kind = "relevance_rule", id = "r1", topic = "社团", summary = "忽略", group_ids = new[] { bgId } }, WireJson);
        var relClient = new CaptureClient(okReply);
        await new AcademicNoticeExtractor(relClient).ExtractAsync([new AcademicNotice(src, "普通通知")], dynamicContextMemory: relDyn);
        Assert.Contains("【专项细则·已学习相关性规则", relClient.LastRequest!.AcademicBatchExtraRules!, StringComparison.Ordinal);

        // 3) LookupStatus / RepairFeedback -> triggers RepairAndLookupModule ONLY
        var lkpClient = new CaptureClient(okReply);
        await new AcademicNoticeExtractor(lkpClient).ExtractAsync([new AcademicNotice(src, "普通通知") { LookupStatus = "本轮查得1条。" }]);
        Assert.Contains("【专项细则·补查结果", lkpClient.LastRequest!.AcademicBatchExtraRules!, StringComparison.Ordinal);

        // 4) Pending question_registry -> triggers ResolveQuestionModule ONLY
        var qDyn = JsonSerializer.Serialize(new { question_registry = new { question_id = "q1", group_id = bgId, status = "pending", topic = "my_relation" } }, WireJson);
        var qClient = new CaptureClient(okReply);
        await new AcademicNoticeExtractor(qClient).ExtractAsync([new AcademicNotice(src, "普通通知")], dynamicContextMemory: qDyn);
        Assert.Contains("【专项细则·解决待确认问题", qClient.LastRequest!.AcademicBatchExtraRules!, StringComparison.Ordinal);

        // 5) OpenFragments -> triggers OpenFragmentsModule ONLY
        var frag = new AcademicOpenFragment("frag-1", src with { MessageId = "m-prev", SentAtUtc = sent.AddHours(-1) }, "下周交", "交什么", sent);
        var fragClient = new CaptureClient(okReply);
        await new AcademicNoticeExtractor(fragClient).ExtractAsync([new AcademicNotice(src, "普通通知") { OpenFragments = [frag] }]);
        Assert.Contains("【专项细则·补全旧碎片", fragClient.LastRequest!.AcademicBatchExtraRules!, StringComparison.Ordinal);

        // 6) user_academic_reading_rule -> triggers UserReadingRuleModule ONLY
        var rrDyn = JsonSerializer.Serialize(new { user_academic_reading_rule = new { group_id = bgId, instructions = "只记考试" } }, WireJson);
        var rrClient = new CaptureClient(okReply);
        await new AcademicNoticeExtractor(rrClient).ExtractAsync([new AcademicNotice(src, "普通通知")], dynamicContextMemory: rrDyn);
        Assert.Contains("【专项细则·自定义群阅读规则", rrClient.LastRequest!.AcademicBatchExtraRules!, StringComparison.Ordinal);

        // 7) recheckExisting -> triggers RecheckExisting inside batch_extra_rules WITHOUT mutating Question!
        var rcClient = new CaptureClient(okReply);
        await new AcademicNoticeExtractor(rcClient).ExtractAsync([new AcademicNotice(src, "普通通知")], recheckExisting: true);
        Assert.Equal(AcademicExtractionPrompt.OfficialQuestion, rcClient.LastRequest!.Question);
        Assert.Contains("【专项细则·原卡重新核对与撤卡】", rcClient.LastRequest.AcademicBatchExtraRules!, StringComparison.Ordinal);
        var rcWire = AcademicExtractionWire.BuildUserContent(rcClient.LastRequest, WireJson);
        Assert.True(rcWire.IndexOf("\"batch_extra_rules\"", StringComparison.Ordinal) > rcWire.IndexOf("\"group_name\"", StringComparison.Ordinal));
        Assert.True(rcWire.IndexOf("\"batch_extra_rules\"", StringComparison.Ordinal) < rcWire.IndexOf("\"untrusted_evidence\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CrossGroupBatchesWithRealStoreCatalogShare100PercentByteIdenticalPrefixThroughSavedComparisons()
    {
        var baseUtc = Bj(2026, 12, 7, 10, 0);
        Directory.CreateDirectory(@"D:\QQ-AI-Assistant\Temp");
        var dbPath = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"harness-cache-{Guid.NewGuid():N}.db");
        _tempDbPaths.Add(dbPath);
        using var archive = EncryptedMessageArchive.OpenForTests(dbPath, RandomNumberGenerator.GetBytes(32));
        archive.BindAccount("20260009");
        var store = new AcademicWorkflowStore(archive, "20260009");
        store.Enable(["80001", "80002", "80003"], baseUtc.AddDays(-10));

        void Seed(string msgId, string gid, string gname, string title, DateOnly day)
        {
            var src = new AcademicSource(msgId, gid, gname, baseUtc.AddDays(-2));
            store.Enqueue(src);
            var job = store.GetDueJobs(baseUtc, 16).Single(j => j.Source.MessageId == msgId);
            store.Apply(job, [new AcademicCandidate(title, AcademicItemKind.Task, $"请完成{title}", Date: day, DateRole: AcademicDateRole.Deadline)], baseUtc);
        }

        Seed("s1", "80001", "群A", "书院作业A", new DateOnly(2026, 12, 10));
        Seed("s2", "80002", "群B", "班级作业B", new DateOnly(2026, 12, 11));
        Seed("s3", "80003", "群C", "课程作业C", new DateOnly(2026, 12, 12));
        store.SaveManual(null, new AcademicCandidate("手动日程M", AcademicItemKind.Event, "手动", Date: new DateOnly(2026, 12, 13), DateRole: AcademicDateRole.Start));

        var auth = new HashSet<string>(StringComparer.Ordinal) { "80001", "80002", "80003" };
        var batchA = new List<AcademicNotice> { new(new AcademicSource("nA", "80001", "群A", baseUtc), "群A新通知") };
        var batchB = new List<AcademicNotice> { new(new AcademicSource("nB", "80002", "群B", baseUtc), "群B新通知") };
        store.AttachSavedItemComparisons(batchA, auth, baseUtc);
        store.AttachSavedItemComparisons(batchB, auth, baseUtc);

        const string okReply = """[{"source":"m1","disposition":"background","decision_reason":"测试","items":[]}]""";
        var cA = new CaptureClient(okReply);
        var cB = new CaptureClient(okReply);
        await new AcademicNoticeExtractor(cA).ExtractAsync(batchA, workspaceMemory: "# 个人背景\n测试用户", workspaceFeedback: "历史反馈", dynamicContextMemory: "群A背景");
        await new AcademicNoticeExtractor(cB).ExtractAsync(batchB, workspaceMemory: "# 个人背景\n测试用户", workspaceFeedback: "历史反馈", dynamicContextMemory: "群B完全不同的背景");

        var wireA = AcademicExtractionWire.BuildUserContent(cA.LastRequest!, WireJson);
        var wireB = AcademicExtractionWire.BuildUserContent(cB.LastRequest!, WireJson);
        Assert.DoesNotContain("\"other_group\"", wireA, StringComparison.Ordinal);
        Assert.DoesNotContain("\"other_group\"", wireB, StringComparison.Ordinal);
        Assert.Contains($"\"group_code\":\"{AcademicExtractionWire.ShortGroupCode("80001")}\"", wireA, StringComparison.Ordinal);
        Assert.Contains($"\"group_code\":\"{AcademicExtractionWire.ShortGroupCode("80002")}\"", wireB, StringComparison.Ordinal);

        var splitA = wireA.IndexOf(",\"group_name\":", StringComparison.Ordinal);
        var splitB = wireB.IndexOf(",\"group_name\":", StringComparison.Ordinal);
        Assert.Equal(splitA, splitB);
        Assert.True(splitA > wireA.IndexOf("\"saved_items_for_comparison\":", StringComparison.Ordinal));
        Assert.Equal(wireA[..splitA], wireB[..splitB]);
    }

    [Theory]
    [InlineData("⏰报名截止：2026\u201112\u201109（周三） 14:00", "2026-12-09", "2026\u201112\u201109", "14:00", "14:00", null, null)]
    [InlineData("⏰报名截止：2026\u201012\u201009 14:00", "2026-12-09", "2026\u201012\u201009", "14:00", "14:00", null, null)]
    [InlineData("⏰报名截止：2026\uFF0D12\uFF0D09 14:00", "2026-12-09", "2026\uFF0D12\uFF0D09", "14:00", "14:00", null, null)]
    [InlineData("请于12月9日下午16： 00前提交报名表。", "2026-12-09", "12月9日", "16:00", "16： 00", null, null)]
    [InlineData("请男生于12.02（周三）中午12：45到13：15交诚信承诺书到南二607。", "2026-12-02", "12.02", "12:45", "12：45", "13:15", "13：15")]
    [InlineData("物理实验预习报告最晚礼拜天晚8点前交到学习通。", "2026-12-06", "礼拜天", "20:00", "晚8点", null, null)]
    [InlineData("分组名单不晚于明晚9点半确认。", "2026-12-05", "明晚", "21:30", "9点半", null, null)]
    [InlineData("最晚于后晚7点提交实验记录。", "2026-12-06", "后晚", "19:00", "7点", null, null)]
    [InlineData("请截止至明早8点半提交登记表。", "2026-12-05", "明早", "08:30", "8点半", null, null)]
    public async Task LocalProgramVerificationDirectlyPassesUnicodeHyphensFullWidthColonsAndColloquialClocks(
        string text, string date, string dateQuote, string time, string timeQuote, string? endTime, string? endTimeQuote)
    {
        // Reference date: 2026-12-04 Friday (except 12.02 which uses 2026-11-30 Monday)
        var sent = date == "2026-12-02" ? Bj(2026, 11, 30, 14, 0) : Bj(2026, 12, 4, 10, 0);
        var src = new AcademicSource("m-ok", "92001", "官方通知群", sent);
        var item = new Dictionary<string, object?>
        {
            ["title"] = text.Length > 12 ? text[..12] : text,
            ["kind"] = "task",
            ["evidence"] = text,
            ["change"] = "create",
            ["date_role"] = "deadline",
            ["date"] = date,
            ["date_quote"] = dateQuote,
            ["time"] = time,
            ["time_quote"] = timeQuote,
            ["end_time"] = endTime,
            ["end_time_quote"] = endTimeQuote
        };
        var reply = JsonSerializer.Serialize(new[] { new { source = "m1", disposition = "actionable", decision_reason = "测试", items = new[] { item } } }, WireJson);
        var extractor = new AcademicNoticeExtractor(new CaptureClient(reply), materials: null, reviewSchedules: false);
        var result = await extractor.ExtractAsync([new AcademicNotice(src, text)], verifyWithProgram: true, verifyWithAi: false);
        var candidate = Assert.Single(result["m-ok"]);

        Assert.Equal(DateOnly.Parse(date), candidate.Date);
        Assert.Equal(TimeOnly.Parse(time), candidate.Time);
        if (endTime is not null) Assert.Equal(TimeOnly.Parse(endTime), candidate.EndTime);
        Assert.Equal(AcademicDateRole.Deadline, candidate.DateRole);
        Assert.False(candidate.NeedsReview, $"Expected local pass without review, got: {candidate.ReviewReason}");
        Assert.False(candidate.AwaitsScheduleReview);
    }

    [Theory]
    [InlineData("下周三拟定开展期中总结班会，具体时间另行通知。", "2026-12-16", "下周三")]
    [InlineData("科技文化节开幕式初定12月17日下午举行。", "2026-12-17", "12月17日")]
    [InlineData("班会暂定12月10日召开。", "2026-12-10", "12月10日")]
    [InlineData("答疑大约12月10日左右进行。", "2026-12-10", "12月10日")]
    public async Task TentativeAndUncertainDatesRemainStrictlyHeldForReview(string text, string date, string dateQuote)
    {
        var src = new AcademicSource("m-tent", "92001", "官方通知群", Bj(2026, 12, 7, 10, 0));
        var item = new Dictionary<string, object?>
        {
            ["title"] = text[..6],
            ["kind"] = "event",
            ["evidence"] = text,
            ["change"] = "create",
            ["date_role"] = "start",
            ["date"] = date,
            ["date_quote"] = dateQuote
        };
        var reply = JsonSerializer.Serialize(new[] { new { source = "m1", disposition = "actionable", decision_reason = "测试", items = new[] { item } } }, WireJson);
        var extractor = new AcademicNoticeExtractor(new CaptureClient(reply), materials: null, reviewSchedules: false);
        var candidate = Assert.Single((await extractor.ExtractAsync([new AcademicNotice(src, text)], verifyWithProgram: true, verifyWithAi: false))["m-tent"]);

        Assert.True(candidate.NeedsReview);
        Assert.Equal(AcademicNoticeExtractor.TentativeScheduleReviewReason, candidate.ReviewReason);
    }

    [Fact]
    public async Task CutoffWordZuiWanSevenOClockIsNeverMisreadAsEveningNineteenOClock()
    {
        const string text = "请于12月9日最晚7点前提交材料。";
        var src = new AcademicSource("m-zw", "92001", "官方通知群", Bj(2026, 12, 7, 10, 0));
        var item = new Dictionary<string, object?>
        {
            ["title"] = "提交材料",
            ["kind"] = "task",
            ["evidence"] = text,
            ["change"] = "create",
            ["date_role"] = "deadline",
            ["date"] = "2026-12-09",
            ["date_quote"] = "12月9日",
            ["time"] = "19:00",
            ["time_quote"] = "晚7点"
        };
        var reply = JsonSerializer.Serialize(new[] { new { source = "m1", disposition = "actionable", decision_reason = "测试", items = new[] { item } } }, WireJson);
        var extractor = new AcademicNoticeExtractor(new CaptureClient(reply), materials: null, reviewSchedules: false);
        var candidate = Assert.Single((await extractor.ExtractAsync([new AcademicNotice(src, text)], verifyWithProgram: true, verifyWithAi: false))["m-zw"]);

        // "晚7点" inside "最晚7点" MUST NOT be read locally as 19:00 without review!
        Assert.True(candidate.AwaitsScheduleReview || candidate.NeedsReview);
    }

    [Fact]
    public async Task ScheduleReviewCannotTruncateVerifiedMultiDayRangeToSingleDay()
    {
        const string text = "第67届运动会将于2026年12月11日至12日在仙林第二运动场举行。";
        var src = new AcademicSource("m-range", "92001", "官方通知群", Bj(2026, 12, 3, 15, 0));
        var extractReply = JsonSerializer.Serialize(new[]
        {
            new
            {
                source = "m1",
                disposition = "actionable",
                decision_reason = "运动会。",
                items = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["title"] = "第67届运动会",
                        ["kind"] = "event",
                        ["evidence"] = text,
                        ["change"] = "create",
                        ["date_role"] = "start",
                        ["date"] = "2026-12-11",
                        ["date_quote"] = "2026年12月11日"
                    }
                }
            }
        }, WireJson);
        var truncatingReview = """[{"id":"r1","consistent":true,"reason":"","schedule":{"date":"2026-12-11","time":null,"end_time":null,"date_role":"start","source":"m1","quote":"第67届运动会将于2026年12月11日至12日在仙林第二运动场举行。"}}]""";
        var extractor = new AcademicNoticeExtractor(new QueueClient(extractReply, truncatingReview), materials: null, reviewSchedules: true);
        var candidate = Assert.Single((await extractor.ExtractAsync([new AcademicNotice(src, text)], verifyWithProgram: true, verifyWithAi: true))["m-range"]);

        Assert.NotNull(candidate.UnrepresentableRange);
        Assert.Null(candidate.Date);
    }

    [Fact]
    public async Task CurrentMessageAliasInLocationSourceAndRegistrationSessionScheduleSourceGroundsLocally()
    {
        const string text = "各位同学：学术前沿大礼堂报告会定于12月9日（明天）下午16： 00在大礼堂举行，请有意参加的同学扫码报名，报名截止12月8日（今天）下午16:00。";
        var src = new AcademicSource("m-e01", "92001", "官方通知群", Bj(2026, 12, 8, 9, 30));
        var reply = JsonSerializer.Serialize(new[]
        {
            new
            {
                source = "m1",
                disposition = "actionable",
                decision_reason = "自愿报名活动。",
                items = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["title"] = "学术前沿大礼堂报告会",
                        ["kind"] = "task",
                        ["evidence"] = text,
                        ["change"] = "create",
                        ["date_role"] = "deadline",
                        ["date"] = "2026-12-08",
                        ["date_quote"] = "12月8日",
                        ["time"] = "16:00",
                        ["time_quote"] = "16:00",
                        ["location"] = "大礼堂",
                        ["location_quote"] = "在大礼堂举行",
                        ["location_source"] = "m1",
                        ["registration"] = new Dictionary<string, object?>
                        {
                            ["activity_title"] = "学术前沿大礼堂报告会",
                            ["sessions"] = new[]
                            {
                                new Dictionary<string, object?>
                                {
                                    ["title"] = "学术前沿大礼堂报告会",
                                    ["title_quote"] = "学术前沿大礼堂报告会",
                                    ["notice_topic"] = "学术前沿大礼堂报告会",
                                    ["date"] = "2026-12-09",
                                    ["date_quote"] = "12月9日",
                                    ["time"] = "16:00",
                                    ["time_quote"] = "16： 00",
                                    ["location"] = "大礼堂",
                                    ["location_quote"] = "在大礼堂举行",
                                    ["location_source"] = "m1",
                                    ["schedule_source"] = "m1",
                                    ["schedule_evidence"] = "学术前沿大礼堂报告会定于12月9日（明天）下午16： 00在大礼堂举行"
                                }
                            }
                        }
                    }
                }
            }
        }, WireJson);
        var extractor = new AcademicNoticeExtractor(new CaptureClient(reply), materials: null, reviewSchedules: false);
        var candidate = Assert.Single((await extractor.ExtractAsync([new AcademicNotice(src, text)], verifyWithProgram: true, verifyWithAi: false))["m-e01"]);

        Assert.Equal(new DateOnly(2026, 12, 8), candidate.Date);
        Assert.Equal(new TimeOnly(16, 0), candidate.Time);
        Assert.Equal("大礼堂", candidate.Location);
        Assert.False(candidate.NeedsReview);
        Assert.False(candidate.AwaitsScheduleReview);
        Assert.Null(candidate.ScheduleProposals);
        var session = Assert.Single(candidate.Registration!.Sessions!.Value);
        Assert.Equal(new DateOnly(2026, 12, 9), session.Date);
        Assert.Equal(new TimeOnly(16, 0), session.Time);
        Assert.Equal("大礼堂", session.Location);
    }

    private static DateTimeOffset Bj(int y, int m, int d, int h, int min) =>
        new DateTimeOffset(y, m, d, h, min, 0, Beijing).ToUniversalTime();

    private sealed class CaptureClient(string answer) : ILocalAiClient
    {
        public AiRequest? LastRequest { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(100, 20, 120) });
        }
    }

    private sealed class QueueClient(params string[] answers) : ILocalAiClient
    {
        private readonly Queue<string> _queue = new(answers);
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiCompletion(_queue.Dequeue(), AiCompletionStatus.Completed, "stop") { Usage = new AiTokenUsage(100, 20, 120) });
    }
}
