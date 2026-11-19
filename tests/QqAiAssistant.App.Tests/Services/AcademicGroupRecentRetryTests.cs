using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicGroupRecentRetryTests
{
    private const string Account = "10001";
    private const string Succeeded = "20001";
    private const string Failed = "20002";
    private const string Hidden = "20003";
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
    private static HashSet<string> Visible(params string[] ids) => ids.ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void RecentRetrySelectsOnlyVisibleFailuresAndLeavesSuccessfulGroupUntouched()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var full = store.BeginOrResumeGroupBackgroundRun([Succeeded, Failed, Hidden], Now.AddDays(-1),
            "codex-cli", "gpt-6-astra", "xhigh", true);
        Finish(store, full, Succeeded, 2);
        store.SaveGroupBackgroundFailure(Failed, full, "模型请求超时");
        store.SaveGroupBackgroundFailure(Hidden, full, "模型结果未通过校验");
        // A stale failure on a subsequently successful group is not retryable.
        store.SaveGroupBackgroundFailure(Succeeded, full, "旧失败");
        store.SaveGroupBackgroundNote(Succeeded, "保留这条用户校准");
        var originalSummary = fixture.Archive!.ReadGroupBackgroundDocument(Account, Succeeded, "summary");
        var originalProgress = store.ReadGroupBackgroundProgress(Succeeded);

        var targets = store.ReadFailedGroupMemoryRetryTargets(Visible(Succeeded, Failed));
        var recent = store.BeginOrResumeRecentWeekMemoryRetry(targets, Now, "codex-cli", "gpt-6-astra", "xhigh");
        Finish(store, recent, Failed, 2);

        Assert.Equal(new[] { Failed }, targets);
        Assert.Equal(new[] { Failed }, recent.GroupIds);
        Assert.Equal(Now.AddDays(-7), recent.StartUtc);
        Assert.False(recent.GenerateQuestions);
        Assert.True(recent.IsRecentFailureRetry);
        Assert.False(recent.IsInitialization);
        Assert.Equal("gpt-6-astra", recent.ModelId);
        Assert.Equal("xhigh", recent.ReasoningEffort);
        Assert.Equal(originalSummary, fixture.Archive.ReadGroupBackgroundDocument(Account, Succeeded, "summary"));
        Assert.Equal(originalProgress, store.ReadGroupBackgroundProgress(Succeeded));
        Assert.Equal("保留这条用户校准", store.ReadGroupBackgroundNotes(Visible(Succeeded))[Succeeded]);
        Assert.Empty(store.ReadFailedGroupMemoryRetryTargets(Visible(Succeeded, Failed)));
    }

    [Fact]
    public void RecentRetryContinuesItsFrozenSevenDaysAndDoesNotRereadCompletedTargets()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var first = store.BeginOrResumeRecentWeekMemoryRetry([Failed, Hidden], Now, "codex-cli", "gpt-6-astra", "xhigh");
        Finish(store, first, Failed, 2);
        var start = Start(store, first, Hidden, 2);
        store.SaveGroupBackgroundNote(Hidden, "继续时保留补充");
        store = fixture.Open();

        var targets = store.ReadFailedGroupMemoryRetryTargets(Visible(Succeeded, Failed, Hidden));
        var resumed = store.BeginOrResumeRecentWeekMemoryRetry(targets, Now.AddHours(2), "codex-cli", "gpt-6-astra", "xhigh");

        Assert.True(store.HasPendingRecentWeekMemoryRetry());
        Assert.Equal(first.RunId, resumed.RunId);
        Assert.Equal(first.GroupIds, resumed.GroupIds);
        Assert.True(resumed.IsRecentFailureRetry);
        Assert.False(resumed.GenerateQuestions);
        Assert.Equal(Now.AddDays(-7), resumed.StartUtc);
        Assert.Equal(Now, resumed.CutoffUtc);
        Assert.True(store.IsGroupBackgroundComplete(Failed, resumed));
        Assert.False(store.IsGroupBackgroundComplete(Hidden, resumed));
        Assert.Equal(start, store.ReadGroupBackgroundProgress(Hidden));
        Assert.Equal("继续时保留补充", store.ReadGroupBackgroundNotes(Visible(Hidden))[Hidden]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void WindowCompletionIsNeverClaimedAsFullArchiveCompletion(int count)
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        var recent = store.BeginOrResumeRecentWeekMemoryRetry([Failed], Now, "codex-cli", "gpt-6-astra", "xhigh");

        Finish(store, recent, Failed, count);

        var result = Assert.Single(store.ReadGroupBackgrounds(Visible(Failed)));
        Assert.True(result.IsComplete);
        Assert.False(result.IsFullArchiveComplete);
        Assert.Equal(Now.AddDays(-7), result.CoverageStartUtc);
        Assert.Equal(Now, result.CoverageEndUtc);
        Assert.True(store.IsGroupBackgroundComplete(Failed, recent));
        var full = recent with { StartUtc = null, IsRecentFailureRetry = false, GenerateQuestions = true };
        Assert.False(store.IsGroupBackgroundComplete(Failed, full));
        Assert.False(store.HasPendingRecentWeekMemoryRetry());
    }

    [Fact]
    public void ScopeMismatchCannotSaveWindowAsAllHistoryAndNoArbitraryPendingGroupIsSelected()
    {
        using var fixture = new Fixture();
        var store = fixture.Open();
        store.BeginOrResumeGroupBackgroundRun([Failed], Now, "codex-cli", "gpt-6-astra", "xhigh", true);
        Assert.Empty(store.ReadFailedGroupMemoryRetryTargets(Visible(Failed)));
        var recent = store.BeginOrResumeRecentWeekMemoryRetry([Failed], Now, "codex-cli", "gpt-6-astra", "xhigh");
        var progress = new AcademicGroupBackgroundProgress(Guid.NewGuid().ToString("N"), 0, 0, 0, true,
            recent.RunId, recent.CutoffUtc, recent.StartUtc);
        var wrongSummary = Background(Failed, recent, 0, 0, true) with { CoverageStartUtc = null };

        Assert.Throws<InvalidDataException>(() => store.SaveGroupBackgroundProgress(Failed, null, progress, wrongSummary));
        var scope = LiveDesktopSession.RecentWeekGroupBackgroundScope(Failed, Now);
        Assert.Equal(Now.AddDays(-7), scope.StartUtcInclusive);
        Assert.Equal(Now, scope.EndUtcExclusive);
        Assert.Equal(new[] { Failed }, scope.GroupIds);
    }

    [Fact]
    public async Task NoQuestionModeFiltersProviderQuestionsInReadingAndSynthesisAndUsesSeparateCheckpoints()
    {
        var client = new QuestionClient();
        var readCheckpoint = new ReadCheckpoint();
        var mergeCheckpoint = new MergeCheckpoint();
        AcademicNotice[] messages = [new(new("m1", Failed, "合成群", Now), "课程通知")];
        var normal = new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh", Now);
        var older = await normal.ReadBatchAsync(Failed, messages, null, default, readCheckpoint);
        Assert.Single(older.Questions);
        await normal.SynthesizeAsync(Failed, "合成群", [older], null, checkpoint: mergeCheckpoint);
        var recent = new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh", Now, generateQuestions: false);

        var batch = await recent.ReadBatchAsync(Failed, messages, null, default, readCheckpoint);
        var combined = await recent.SynthesizeAsync(Failed, "合成群", [older], null, checkpoint: mergeCheckpoint);

        Assert.Empty(batch.Questions);
        Assert.Empty(batch.Clarifications);
        Assert.Empty(combined.Questions);
        Assert.Empty(combined.Clarifications);
        Assert.Contains("课程背景", combined.Summary, StringComparison.Ordinal);
        Assert.Equal(4, client.Requests.Count);
        Assert.All(client.Requests.Skip(2), request => Assert.Contains("本轮用户明确要求不新增问题", request.Question, StringComparison.Ordinal));
    }

    [Fact]
    public async Task FullPersonalDocumentAndGroupRevisionUseSeparateUntruncatedMemoryInputs()
    {
        var client = new QuestionClient();
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh", Now, generateQuestions: false);
        var personal = "个人资料：" + new string('甲', 5300);
        var revision = "本群已确认背景：" + new string('乙', 5300);
        var clarification = "[{\"entry_id\":\"entry-1\",\"question_id\":\"question-1\",\"user_confirmed_answer\":\"已经报名\"}]";
        var profile = JsonSerializer.Serialize(new
        {
            user_memory_document = personal,
            user_confirmed_clarifications = clarification,
            user_group_note = "亲自补充的群说明",
            user_group_memory_revision = new { Markdown = revision },
            reading_scope = "recent_window",
            coverage_start = Now.AddDays(-7), coverage_end = Now,
            generate_questions = false
        }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        AcademicNotice[] messages = [new(new("m1", Failed, "合成群", Now), "课程通知")];

        var batch = await reader.ReadBatchAsync(Failed, messages, profile);
        await reader.SynthesizeAsync(Failed, "合成群", [batch], profile);

        Assert.Equal(2, client.Requests.Count);
        Assert.All(client.Requests, request =>
        {
            Assert.Equal(personal, request.WorkspaceMemory);
            using var context = JsonDocument.Parse(request.DynamicContextMemory!);
            Assert.False(context.RootElement.TryGetProperty("user_memory_document", out _));
            Assert.Equal(revision, context.RootElement.GetProperty("user_group_memory_revision").GetProperty("Markdown").GetString());
            Assert.Equal(clarification, context.RootElement.GetProperty("user_confirmed_clarifications").GetString());
            Assert.Equal("亲自补充的群说明", context.RootElement.GetProperty("user_group_note").GetString());
            Assert.Equal("recent_window", context.RootElement.GetProperty("reading_scope").GetString());
            Assert.False(context.RootElement.GetProperty("generate_questions").GetBoolean());
        });
    }

    [Fact]
    public async Task DefaultModeKeepsExistingCheckpointShapeAndReusesUnchangedInputs()
    {
        var client = new QuestionClient();
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6-astra", "xhigh", Now);
        var read = new ReadCheckpoint();
        var merge = new MergeCheckpoint();
        var options = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
        };
        var profile = "{\"user_memory_document\":\"用户正文\",\"user_confirmed_clarifications\":null,\"user_group_note\":null}";
        AcademicNotice[] messages = [new(new("m1", Failed, "合成群", Now), "课程通知")];
        var batch = await reader.ReadBatchAsync(Failed, messages, profile, default, read);
        var combined = await reader.SynthesizeAsync(Failed, "合成群", [batch], profile, checkpoint: merge);
        var question = client.Requests[0].Question;
        var outputRulesStart = question.IndexOf("输出时逐项检查：", StringComparison.Ordinal);
        Assert.True(outputRulesStart > 0);
        var legacyReadKey = Hash(new { version = 1, prompt = question[..outputRulesStart].TrimEnd('\r', '\n'), model = "gpt-6-astra",
            effort = "xhigh", profile, summary_as_of = (DateTimeOffset?)Now, messages });
        var legacyMergeKey = Hash(new { version = 3, groupId = Failed, groupName = "合成群", model = "gpt-6-astra",
            effort = "xhigh", profile, referenceTime = (DateTimeOffset?)Now, summary_as_of = (DateTimeOffset?)Now,
            batches = new[] { batch } });

        // ReadBatchAsync assembles arrays from the validated ReadCore checkpoint's lists.
        // Record equality would compare those collection instances instead of their contents.
        var savedRead = Assert.IsType<AcademicGroupBackgroundBatch>(Assert.IsType<AcademicGroupBackgroundReadCheckpoint>(read.Read(legacyReadKey)).Batch);
        var savedMerge = Assert.IsType<AcademicGroupBackgroundBatch>(merge.Read(legacyMergeKey));
        Assert.Equal(JsonSerializer.Serialize(batch, options), JsonSerializer.Serialize(savedRead, options));
        Assert.Equal(JsonSerializer.Serialize(combined, options), JsonSerializer.Serialize(savedMerge, options));
        await reader.ReadBatchAsync(Failed, messages, profile, default, read);
        await reader.SynthesizeAsync(Failed, "合成群", [batch], profile, checkpoint: merge);
        Assert.Equal(2, client.Requests.Count);

        string Hash(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, options)));
    }

    private static AcademicGroupBackgroundProgress Start(AcademicWorkflowStore store, AcademicGroupBackgroundRun run,
        string group, int total)
    {
        var progress = new AcademicGroupBackgroundProgress(Guid.NewGuid().ToString("N"), 0, 0, 0, total == 0,
            run.RunId, run.CutoffUtc, run.StartUtc);
        store.SaveGroupBackgroundProgress(group, store.ReadGroupBackgroundProgress(group), progress,
            Background(group, run, total, 0, false));
        return progress;
    }

    private static void Finish(AcademicWorkflowStore store, AcademicGroupBackgroundRun run, string group, int total)
    {
        var start = Start(store, run, group, total);
        var done = start with { ReadMessages = total, AfterSequence = total, BatchCount = total == 0 ? 0 : 1, FinishedReading = true };
        store.SaveGroupBackgroundProgress(group, start, done, Background(group, run, total, total, true),
            total == 0 ? null : new("已读本轮范围", [], [], total));
    }

    private static AcademicGroupBackground Background(string group, AcademicGroupBackgroundRun run, int total, int read, bool complete) =>
        new(group, "合成群", "已读取指定范围", [], [], total, read, Now.AddHours(-1), Now, Now, complete)
        { RunId = run.RunId, CoverageStartUtc = run.StartUtc, CoverageEndUtc = run.CutoffUtc };

    private sealed class ReadCheckpoint : IAcademicGroupBackgroundReadCheckpoint
    {
        private readonly Dictionary<string, AcademicGroupBackgroundReadCheckpoint> _nodes = new(StringComparer.Ordinal);
        public AcademicGroupBackgroundReadCheckpoint? Read(string key) => _nodes.GetValueOrDefault(key);
        public void Save(string key, AcademicGroupBackgroundReadCheckpoint checkpoint) => _nodes[key] = checkpoint;
    }

    private sealed class MergeCheckpoint : IAcademicGroupBackgroundSynthesisCheckpoint
    {
        private readonly Dictionary<string, AcademicGroupBackgroundBatch> _nodes = new(StringComparer.Ordinal);
        public AcademicGroupBackgroundBatch? Read(string key) => _nodes.GetValueOrDefault(key);
        public void Save(string key, AcademicGroupBackgroundBatch batch) => _nodes[key] = batch;
    }

    private sealed class QuestionClient : ILocalAiClient
    {
        internal List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6-astra")]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            const string answer = """
                [{"topic":"用途","summary":"课程背景","kind":"context","citations":[{"record_id":"r1","quote":"课程通知"}],"replaces":null},
                {"topic":"待确认问题","summary":"你修读这门课程吗？","kind":"tentative","citations":[{"record_id":"r1","quote":"课程通知"}],"replaces":null,
                "clarification":{"topic":"my_relation","subject":"self","reason":"是否修读决定任务适用性。"}}]
                """;
            return Task.FromResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop"));
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "recent-memory-test-" + Guid.NewGuid().ToString("N") + ".db");
        internal EncryptedMessageArchive? Archive;
        internal AcademicWorkflowStore Open()
        {
            Archive?.Dispose();
            Archive = EncryptedMessageArchive.OpenForTests(_path, _key);
            Archive.BindAccount(Account);
            return new(Archive, Account);
        }
        public void Dispose()
        {
            Archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" }) File.Delete(_path + suffix);
        }
    }
}
