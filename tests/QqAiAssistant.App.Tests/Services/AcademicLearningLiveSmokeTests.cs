using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using Xunit.Abstractions;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicLearningLiveSmokeFactAttribute : FactAttribute
{
    public AcademicLearningLiveSmokeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_RUN_ACADEMIC_LEARNING_LIVE_SMOKE") != "1")
            Skip = "Explicit Codex validation using only screenshot transcriptions and synthetic fixtures; no QQ archive access.";
    }
}

/// <summary>
/// At most two real model turns per invocation. Does not construct a workflow controller/store,
/// read QQ data, change preferences, or import the returned items. Artifacts contain fixtures only.
/// QQAI_LEARNING_VALIDATION_PHASE selects all (default), extraction, or learning; unknown values fail before a request.
/// </summary>
public sealed class AcademicLearningLiveSmokeTests(ITestOutputHelper output)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private const string GroupId = "synthetic-learning-validation";
    private const string GroupName = "受控验证材料（虚构测试组，非真实 QQ 群）";
    private const string Memory = """
        以下全部是受控验证材料，不是实际用户任务。前 3 条为用户提供的截图原话或明确标注的摘要转写。
        日期、身份、老师和学生之间的引用关系均为测试构造，不是补充的 QQ 历史记录。
        测试学生学习悦读平台课程；未说明他上次是否使用 AI，须保留条件分支，不猜其身份。
        使用待提取原文与指定上下文判断事项，不将背景说明本身编造为需要填写或提交的任务。
        """;

    [AcademicLearningLiveSmokeFact]
    public async Task RealExtractionAndLearningKeepConditionalTasksSeparateFromReviewRules()
    {
        var phase = (Environment.GetEnvironmentVariable("QQAI_LEARNING_VALIDATION_PHASE") ?? "all").Trim().ToLowerInvariant();
        Assert.Contains(phase, new[] { "all", "extraction", "learning" });
        var runExtraction = phase is "all" or "extraction";
        var runLearning = phase is "all" or "learning";
        var root = Environment.GetEnvironmentVariable("QQAI_LEARNING_VALIDATION_OUTPUT");
        Assert.False(string.IsNullOrWhiteSpace(root), "Set QQAI_LEARNING_VALIDATION_OUTPUT to a review artifact directory.");
        var directory = Path.Combine(Path.GetFullPath(root!), DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        var notices = Fixtures();
        await WriteJsonAsync(directory, "00-fixtures.json", new
        {
            SelectedPhase = phase,
            Purpose = "Only screenshot transcriptions and explicitly synthetic test material; no production records read or written.",
            Provenance = new[]
            {
                "background-replacement: 用户截图原话转写；时间/发言者为测试构造。",
                "background-exit and background-entry: 用户截图中的摘要转写，不是 QQ 逐字原文。",
                "form-fixture: 完全虚构的明确任务，用于验证日期时间。",
                "teacher-used-ai, teacher-no-ai, teacher-photo: 用户提供的老师原话；主题介绍、学生问题、引用关系和时间为明确标注的测试构造。",
                "review-accepted-one and review-accepted-two: 完全虚构的不同待确认事项采用记录，操作和说明均为测试构造。"
            },
            WorkspaceMemory = Memory,
            Notices = notices
        });
        var checks = new List<ValidationCheck>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>? extracted = null;
        IReadOnlyList<AcademicLearnedMemory>? learned = null;
        var extractionClient = new RecordingClient(directory, "01-terra-extraction", output);
        if (runExtraction)
        {
            try
            {
                extracted = await new AcademicNoticeExtractor(extractionClient).ExtractAsync(notices, timeout.Token,
                    workspaceMemory: Memory, modelId: "gpt-6.1-terra", reasoningEffort: "medium");
                await WriteJsonAsync(directory, "02-extraction-parsed.json", extracted);
                foreach (var id in new[] { "background-replacement", "background-exit", "background-entry" })
                    checks.Add(new(id + " does not create a task", extracted[id].Count == 0));
                var form = extracted["form-fixture"];
                checks.Add(new("Explicit synthetic form task and exact deadline survive", form.Count == 1 &&
                    form[0].Kind == AcademicItemKind.Task && form[0].Date == new DateOnly(2026, 11, 12) &&
                    form[0].Time == new TimeOnly(18, 30)));
                var used = extracted["teacher-used-ai"];
                var unused = extracted["teacher-no-ai"];
                checks.Add(new("Used-AI branch remains a questionnaire task", used.Any(item => DisplayText(item).Contains("问卷", StringComparison.Ordinal))));
                checks.Add(new("Used-AI branch retains conditional blank-photo substitution", used.Any(item =>
                    DisplayText(item).Contains("空白照片", StringComparison.Ordinal) &&
                    DisplayText(item).Contains("找不到", StringComparison.Ordinal))));
                checks.Add(new("No-AI branch preserves the internal-link action", unused.Any(item =>
                    DisplayText(item).Contains("内部链接", StringComparison.Ordinal))));
                checks.Add(new("No-AI branch does not inherit the blank-photo condition", unused.All(item =>
                    !DisplayText(item).Contains("空白照片", StringComparison.Ordinal))));
                checks.Add(new("Both branches retain their distinct structured audiences", used.Any(item => AudienceMatches(item, usedAi: true)) &&
                    unused.Any(item => AudienceMatches(item, usedAi: false)),
                    "The application uses audience for relevance; mentioning the branch only in summary is insufficient."));
                checks.Add(new("Both displayed titles retain the course and chapter from their bound context",
                    used.Any(HasCourseAndChapterTitle) && unused.Any(HasCourseAndChapterTitle),
                    "This fixture explicitly binds the constructed 悦读平台第五章 context to both anchors; course/chapter must survive parsing into the displayed title."));
                checks.Add(new("Unknown same-deadline wording does not fabricate a timestamp", used.Concat(unused)
                    .All(item => item.Date is null && item.Time is null)));
                checks.Add(new("Unknown deadline retains its deadline role without a false role-conflict warning", used.Count > 0 && used.All(item =>
                    item.DateRole == AcademicDateRole.Deadline &&
                    !(item.ReviewReason ?? "").Contains("时间用途与原文不符", StringComparison.Ordinal)),
                    "截止日期一样 identifies a deadline relationship, but the date and time remain unknown."));
                checks.Add(new("Blank photo is not its own task", extracted.SelectMany(pair => pair.Value).All(item =>
                    item.Title is not ("空白照片" or "上传空白照片" or "提交空白照片"))));
            }
            catch (Exception exception)
            {
                checks.Add(new("Terra extraction completed and parsed", false, exception.GetType().Name + ": " + exception.Message));
            }
        }

        var learningClient = new RecordingClient(directory, "04-astra-learning", output);
        if (runLearning)
        {
            var batch = LearningFixture(notices);
            await WriteJsonAsync(directory, "03-learning-fixtures.json", batch);
            try
            {
                learned = await new AcademicMemoryLearner(learningClient).LearnAsync(batch, Memory, timeout.Token);
                await WriteJsonAsync(directory, "05-learning-parsed.json", learned);
                checks.Add(new("Repeated explicit moves yield inspectable relevance suggestions", learned.Count > 0));
                checks.Add(new("Only concise relevance rules are learned", learned.All(item =>
                    item.Kind == "relevance_rule" && item.Topic.Length <= 40 && item.Summary.Length <= 100)));
                var feedbackIds = new HashSet<string>(StringComparer.Ordinal) { "marked-unrelated-one", "marked-unrelated-two" };
                checks.Add(new("Every rule cites both independent current actions and no background or single ignore", learned.All(item =>
                    item.Citations.Select(citation => citation.RecordId).ToHashSet(StringComparer.Ordinal).SetEquals(feedbackIds))));
                checks.Add(new("Personal memory is not sent to the relevance learner", learningClient.LastRequest is { WorkspaceMemory: null }));
                checks.Add(new("Only the eligible feedback pair reaches the model", learningClient.LastRequest?.Evidence.Count == 2));
            }
            catch (Exception exception)
            {
                checks.Add(new("Astra learning completed and parsed", false, exception.GetType().Name + ": " + exception.Message));
            }
        }
        await WriteJsonAsync(directory, "06-validation-report.json", new
        {
            SelectedPhase = phase,
            RequestCount = extractionClient.Calls + learningClient.Calls,
            Phases = new[]
            {
                new { Phase = "extraction", Selected = runExtraction, Requests = extractionClient.Calls,
                    Model = "gpt-6.1-terra", Effort = "medium", Parsed = extracted is not null },
                new { Phase = "learning", Selected = runLearning, Requests = learningClient.Calls,
                    Model = "gpt-6-astra", Effort = "high", Parsed = learned is not null }
            },
            ProductionDataRead = false, ProductionStateWritten = false,
            Checks = checks,
            HumanReview = "Check extraction audience fidelity and that relevance rules state a specific condition for filing newly extracted items, without identity/event details or automatic acceptance/ignoring. Structural checks do not prove semantic quality.",
            ExtractedItemCount = extracted?.Sum(pair => pair.Value.Count), LearnedEntryCount = learned?.Count
        });
        output.WriteLine("Review artifacts: " + directory);
        Assert.True(checks.All(check => check.Passed), string.Join(Environment.NewLine,
            checks.Where(check => !check.Passed).Select(check => check.Name + ": " + check.Detail)));
    }

    private static AcademicNotice[] Fixtures()
    {
        var topic = Notice("topic-fixture", "【构造的测试上下文】老师正在说明悦读平台第五章练习，按上一次是否使用 AI 分别办理；此前截止日期不在本批材料中。", 0);
        var used = Notice("teacher-used-ai", "上一次练习使用过ai的同学在问卷里做，我现在发布了，截止日期一样", 1);
        var unused = Notice("teacher-no-ai", "写没用AI的再去第五章做一下内部链接", 2);
        var question = Notice("student-question-fixture", "【构造的引用问答】回复老师的“使用过ai的同学在问卷里做”：我上次用了 AI，问卷需要上传原照片，但找不到了，该怎么办？", 3, "student-fixture")
            with { IsExplicitReplyContext = true };
        var photo = Notice("teacher-photo", "找不到原照片就上传空白照片", 4) with { IsExplicitReplyContext = true };
        return
        [
            Notice("background-replacement", "二层次的层次比人文数学更高，所以它直接替换人文数学，如果你要转的话", -10, "community-fixture", true),
            Notice("background-exit", "【截图摘要转写，非 QQ 逐字原文】群友称跨专业准出不能把原专业课程全部退掉。", -9, "community-fixture", true),
            Notice("background-entry", "【截图摘要转写，非 QQ 逐字原文】群友称，理论上不挂科并修完四门准入课就有转专业资格；具体专业和课程未在消息中说明。", -8, "community-fixture", true),
            Notice("form-fixture", "【完全虚构的测试任务】请所有验证组同学于2026年11月12日18:30前填写验证调查表。", -7),
            used with { Context = [topic, unused, question, photo] },
            unused with { Context = [topic, used, question, photo] }
        ];
    }

    private static AcademicNotice Notice(string id, string text, int minute, string publisher = "teacher-fixture", bool community = false) =>
        new(new(id, GroupId, GroupName, new DateTimeOffset(2026, 11, 9, 10, 0, 0, TimeSpan.FromHours(8)).AddMinutes(minute),
            publisher, community), text, publisher);

    private static AcademicLearningBatch LearningFixture(AcademicNotice[] notices)
    {
        var recorded = new DateTimeOffset(2026, 11, 9, 10, 10, 0, TimeSpan.FromHours(8));
        var records = notices.Take(3).Select(notice => new AcademicLearningRecord("record-" + notice.Source.MessageId,
            "summary", recorded, [notice.Source], "【虚构测试整理记录】仅为背景讨论，没有本次需要执行的任务。")
            { EvidenceText = notice.Text }).ToList();
        var used = notices.Single(notice => notice.Source.MessageId == "teacher-used-ai");
        var unused = notices.Single(notice => notice.Source.MessageId == "teacher-no-ai");
        records.Add(new("record-branches", "summary", recorded, [used.Source, unused.Source],
            "【构造的测试摘要】悦读第五章按使用 AI 与否分流；空白照片是使用 AI 分支问卷附件的有条件替代，不能独立生成待办。")
        {
            EvidenceText = "【上下文关系为测试构造】老师说明悦读平台第五章练习。\n老师：" + used.Text +
                "\n老师：" + unused.Text + "\n【构造的学生问题，明确回复使用 AI 分支】我上次用了 AI，问卷要上传原照片，找不到了怎么办？\n老师：找不到原照片就上传空白照片"
        });
        var form = notices.Single(notice => notice.Source.MessageId == "form-fixture");
        records.Add(new("record-single-ignore", "feedback", recorded, [form.Source],
            "【完全虚构的反馈记录】这是本批唯一一次忽略，只涉及一件事项。未提供忽略理由，也没有改动群聊的读取授权。")
        {
            EvidenceText = "用户操作：忽略了「【虚构测试】填写验证调查表」；未填写原因。",
            FeedbackItemId = "fixture-single-ignore", ReviewAction = AcademicFeedbackAction.Ignored
        });
        foreach (var (suffix, topic) in new[] { ("one", "城市艺术馆线上展"), ("two", "市博物馆器物展") })
        {
            records.Add(new("marked-unrelated-" + suffix, "feedback", recorded,
                [form.Source with { MessageId = "marked-source-" + suffix }],
                "【完全虚构的测试反馈】用户把与课程无关的自愿参观活动转发移到与我无关。")
            {
                EvidenceText = $"用户操作：移到与我无关\n原文依据：转发校外展览「{topic}」，仅供浏览，有兴趣可自愿参观，与课程任务无关。",
                FeedbackItemId = "fixture-relevance-item-" + suffix, ReviewAction = AcademicFeedbackAction.Ignored, MarkedUnrelated = true
            });
        }
        return new(1, 1, 1, new(ModelId: "gpt-6-astra", ReasoningEffort: "high"), records, []);
    }

    private static string DisplayText(AcademicCandidate item) => string.Join(" ", item.Title, item.DisplayTitle, item.Details, item.Audience);
    private static bool HasCourseAndChapterTitle(AcademicCandidate item)
    {
        var title = item.DisplayTitle ?? item.Title;
        return title.Contains("悦读", StringComparison.Ordinal) && title.Contains("第五章", StringComparison.Ordinal);
    }
    private static bool AudienceMatches(AcademicCandidate item, bool usedAi)
    {
        var audience = (item.Audience ?? "").Replace(" ", "", StringComparison.Ordinal);
        if (!audience.Contains("AI", StringComparison.OrdinalIgnoreCase) || !audience.Contains('用')) return false;
        var negative = audience.Contains('未') || audience.Contains('没');
        return usedAi ? !negative : negative;
    }
    private sealed record ValidationCheck(string Name, bool Passed, string? Detail = null);
    private static Task WriteJsonAsync(string directory, string name, object value) =>
        File.WriteAllTextAsync(Path.Combine(directory, name), JsonSerializer.Serialize(value, JsonOptions));

    private sealed class RecordingClient(string directory, string prefix, ITestOutputHelper output) : ILocalAiClient
    {
        private readonly CodexCliAiClient _client = new();
        public int Calls { get; private set; }
        public AiRequest? LastRequest { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            _client.GetModelsAsync(cancellationToken);
        public async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            if (++Calls != 1) throw new InvalidOperationException("The fixture permits one request per stage, with no automatic retries.");
            LastRequest = request;
            await WriteJsonAsync(directory, prefix + "-request.json", request);
            await File.WriteAllTextAsync(Path.Combine(directory, prefix + "-wire.txt"), CodexCliAiClient.Prepare(request).Prompt);
            var watch = Stopwatch.StartNew();
            var completion = await _client.CompleteAsync(request, cancellationToken);
            await WriteJsonAsync(directory, prefix + "-response.json", new { ElapsedSeconds = watch.Elapsed.TotalSeconds, Completion = completion });
            await File.WriteAllTextAsync(Path.Combine(directory, prefix + "-answer.json"), completion.Answer);
            output.WriteLine($"{prefix}: {completion.Status}, {watch.Elapsed.TotalSeconds:F1}s");
            return completion;
        }
    }
}
