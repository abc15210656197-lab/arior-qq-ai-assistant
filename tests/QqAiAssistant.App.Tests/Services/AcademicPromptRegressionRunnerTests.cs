using System.IO;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using Xunit.Abstractions;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicPromptRegressionFactAttribute : FactAttribute
{
    public AcademicPromptRegressionFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_RUN_ACADEMIC_REGRESSION") != "1")
            Skip = "The live academic prompt regression set calls a model and requires explicit opt-in (QQAI_RUN_ACADEMIC_REGRESSION=1).";
    }
}

/// <summary>
/// Synthetic academic regression cases (JSON Lines). The live run is opt-in and calls the configured model; the local test
/// checks the runner itself with fixed replies and never calls a model or the network.
/// </summary>
public sealed class AcademicPromptRegressionRunnerTests(ITestOutputHelper output)
{
    [AcademicPromptRegressionFact]
    public async Task RunTheRegressionSetAgainstTheConfiguredModel()
    {
        var inputs = (Environment.GetEnvironmentVariable("QQAI_ACADEMIC_REGRESSION_INPUT") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.NotEmpty(inputs);
        var filter = (Environment.GetEnvironmentVariable("QQAI_ACADEMIC_REGRESSION_FILTER") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var directory = Environment.GetEnvironmentVariable("QQAI_ACADEMIC_REGRESSION_OUTPUT") is { Length: > 0 } configured
            ? configured
            : Path.Combine(@"D:\QQ-AI-Assistant\Audit\academic-prompt-regression", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        // Same provider path as AcademicPromptHarnessEvalTests: the local Codex CLI client and its own sign-in.
        var options = new RegressionRunOptions(
            Environment.GetEnvironmentVariable("QQAI_ACADEMIC_REGRESSION_MODEL") is { Length: > 0 } model ? model : "gpt-6.1-terra",
            Environment.GetEnvironmentVariable("QQAI_ACADEMIC_REGRESSION_EFFORT") is { Length: > 0 } effort ? effort : "medium",
            ReviewSchedules: true, directory, UseOfficialClock: Environment.GetEnvironmentVariable("QQAI_REGRESSION_OFFICIAL_CLOCK") == "1");
        var cases = inputs.SelectMany(path => RegressionCaseReader.ReadLines(File.ReadAllText(path, Encoding.UTF8)))
            .Where(testCase => filter.Count == 0 || filter.Contains(testCase.Id)).ToArray();
        Assert.NotEmpty(cases);

        using var cts = new CancellationTokenSource(TimeSpan.FromHours(2));
        var runner = new AcademicPromptRegressionRunner(() => new CodexCliAiClient(), options);
        var results = new List<RegressionCaseResult>();
        foreach (var testCase in cases)
        {
            var result = await runner.RunCaseAsync(testCase, cts.Token);
            results.Add(result);
            output.WriteLine($"{result.Id}: {result.Verdict}{(result.InfraError is { } error ? " " + error : "")}");
        }
        await AcademicPromptRegressionRunner.WriteReportAsync(directory, results, options, cts.Token);
        output.WriteLine($"Report: {Path.Combine(directory, "report.md")}");
    }

    [Fact]
    public void A_regression_file_given_in_the_environment_parses_and_follows_the_format()
    {
        // Local and model-free: checks the files named in QQAI_ACADEMIC_REGRESSION_INPUT, or nothing when it is unset.
        var inputs = (Environment.GetEnvironmentVariable("QQAI_ACADEMIC_REGRESSION_INPUT") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var path in inputs)
        {
            var cases = RegressionCaseReader.ReadLines(File.ReadAllText(path, Encoding.UTF8));
            var problems = RegressionCaseReader.Validate(cases);
            output.WriteLine($"{path}: {cases.Count} 题，{problems.Count} 个格式问题");
            foreach (var problem in problems) output.WriteLine(problem);
            Assert.Empty(problems);
        }
    }

    [Fact]
    public async Task The_runner_reads_a_case_advances_batches_runs_actions_and_scores_the_cards()
    {
        const string line = """
            {"id":"AR-T01","category":"registration","origin":"合成自检题","profile":{"cohort":"2026级","college":"合成书院","gender":"男","class":"合成1班","courses":["合成课"]},
             "batches":[
              {"at":"2026-12-06T21:00:00+08:00",
               "messages":[{"id":"m1","group":"合成通知群","group_kind":"official","sender":"合成老师","sender_id":"t","at":"2026-12-06T20:00:00+08:00",
                 "text":"合成讲座报名截止12月8日16:00，上午场12月9日9:00，下午场12月9日14:00，详情见 https://example.edu/syn",
                 "links":[{"url":"https://example.edu/syn","title":"合成讲座","text":"合成讲座页面正文：每场九十分钟。","reachable":true}]}],
               "actions":[{"type":"participate","ref":"合成讲座"},{"type":"choose_session","ref":"合成讲座","session":"下午场"},{"type":"place_on_calendar","ref":"合成讲座"}],
               "expect":{"cards":[{"ref":"合成讲座","disposition":"card","change":"create","kind":"task","date":"2026-12-08","time":"16:00","date_role":"deadline",
                 "sessions":[{"name":"上午场","date":"2026-12-09","time":"09:00"},{"name":"下午场","date":"2026-12-09","time":"14:00"}]}],
                 "calendar":[{"ref":"合成讲座","session":"下午场","date":"2026-12-09","time":"14:00"}]}},
              {"at":"2026-12-07T21:00:00+08:00",
               "messages":[{"id":"m2","group":"合成通知群","group_kind":"official","sender":"同学","sender_id":"s","at":"2026-12-07T20:00:00+08:00","text":"收到"}],
               "expect":{"cards":[{"ref":"合成讲座","change":"none"},{"ref":"收到","disposition":"background"}],"must_not":["新建第二张讲座卡片"]}}],
             "expect_final":{"cards":[{"ref":"合成讲座","date":"2026-12-08","history_count":0,"session_count":2}]},
             "grading":"一张报名主项，两场，选下午场后周历只有下午场。"}
            """;
        const string firstReply = """
            [{"source":"m1","disposition":"actionable","decision_reason":"自愿报名活动。","items":[{"title":"合成讲座报名","kind":"task",
              "evidence":"合成讲座报名截止12月8日16:00","change":"create","date_role":"deadline","date":"2026-12-08","date_quote":"12月8日",
              "time":"16:00","time_quote":"16:00","end_time":null,
              "registration":{"activity_title":"合成讲座","sessions":[
                {"title":"上午场","title_quote":"上午场","notice_topic":"合成讲座","date":"2026-12-09","date_quote":"12月9日","time":"09:00","time_quote":"9:00",
                 "end_time":null,"end_time_quote":null,"location":null,"schedule_source":null,"schedule_evidence":"上午场12月9日9:00"},
                {"title":"下午场","title_quote":"下午场","notice_topic":"合成讲座","date":"2026-12-09","date_quote":"12月9日","time":"14:00","time_quote":"14:00",
                 "end_time":null,"end_time_quote":null,"location":null,"schedule_source":null,"schedule_evidence":"下午场12月9日14:00"}]}}]}]
            """;
        var testCase = Assert.Single(RegressionCaseReader.ReadLines(line.Replace("\r", "").Replace("\n", " ")));
        Assert.Equal(2, testCase.Batches.Length);
        Assert.Equal("https://example.edu/syn", testCase.Batches[0].Messages[0].Links![0].Url);

        var directory = Path.Combine(@"D:\QQ-AI-Assistant\Audit\academic-prompt-regression", "selftest-" + Guid.NewGuid().ToString("N"));
        var client = new ScriptedClient([firstReply.Replace("\r", "").Replace("\n", ""), """[{"source":"m1","items":[]}]"""]);
        var options = new RegressionRunOptions("synthetic-model", "low", ReviewSchedules: false, directory);
        try
        {
            var result = await new AcademicPromptRegressionRunner(() => client, options).RunCaseAsync(testCase, default);

            Assert.Null(result.InfraError);
            if (!client.SawPageText) output.WriteLine(string.Join("\n----\n", client.Contents));
            Assert.True(client.SawPageText, "The linked page should reach the extraction request through the material reader.");
            Assert.Equal(2, result.Batches.Length);
            var first = result.Batches[0];
            Assert.Contains(first.ActionNotes, note => note.Contains("SetParticipation", StringComparison.Ordinal));
            Assert.Contains(first.ActionNotes, note => note.Contains("SetRegistrationSession", StringComparison.Ordinal));
            Assert.Contains(first.ActionNotes, note => note.Contains("加入周历", StringComparison.Ordinal));
            Assert.All(first.Checks.Where(check => check.Field != "must_not"), check => Assert.Equal("pass", check.Verdict));
            Assert.Contains(first.Checks, check => check.Field == "calendar 下午场" && check.Verdict == "pass");
            Assert.Contains(first.Checks, check => check.Field == "calendar 多余条目" && check.Verdict == "pass");
            Assert.NotEmpty(first.RawReplyPaths);
            Assert.True(File.Exists(first.RawReplyPaths[0]));

            var second = result.Batches[1];
            Assert.Contains(second.Checks, check => check.Ref == "合成讲座" && check.Field == "change" && check.Verdict == "pass");
            Assert.Contains(second.Checks, check => check.Ref == "收到" && check.Field == "disposition" && check.Verdict == "pass");
            Assert.Contains(second.Checks, check => check.Field == "must_not" && check.Verdict == "manual");
            Assert.All(result.FinalChecks.Where(check => check.Verdict != "manual"), check => Assert.Equal("pass", check.Verdict));
            // Every automatic check passed; the must_not item still needs a person, so the case is "manual", not "pass".
            Assert.Equal("manual", result.Verdict);

            // A wrong expectation is reported as a failure rather than thrown.
            var wrong = testCase with { ExpectFinal = testCase.ExpectFinal! with { Cards = [testCase.ExpectFinal.Cards![0] with { Date = "2026-12-09", Title = "已结束的讲座", EndTime = "12:00" }] } };
            var failing = await new AcademicPromptRegressionRunner(
                () => new ScriptedClient([firstReply.Replace("\r", "").Replace("\n", ""), """[{"source":"m1","items":[]}]"""]), options)
                .RunCaseAsync(wrong, default);
            Assert.Equal("fail", failing.Verdict);
            Assert.Contains(failing.FinalChecks, check => check.Field == "date" && check.Verdict == "fail" && check.Actual == "2026-12-08");

            Assert.Contains(failing.FinalChecks, check => check.Field == "title" && check.Verdict == "fail");
            Assert.Contains(failing.FinalChecks, check => check.Field == "end_time" && check.Verdict == "fail");

            await AcademicPromptRegressionRunner.WriteReportAsync(directory, [result, failing], options, default);
            var report = await File.ReadAllTextAsync(Path.Combine(directory, "report.md"));
            Assert.Contains("| AR-T01 | registration | 待人工 |", report, StringComparison.Ordinal);
            Assert.Contains("| AR-T01 | registration | 失败 |", report, StringComparison.Ordinal);
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "result.json")));
            Assert.Equal(2, json.RootElement.GetProperty("total").GetInt32());
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task The_runner_reattaches_community_bound_context_and_expands_requested_saved_items()
    {
        const string line = """
            {"id":"AR-T02","category":"cancel","origin":"合成普通群自检题","profile":{"cohort":"2026级","college":"合成书院","gender":"男","class":"合成1班","courses":["合成课"]},
             "batches":[
              {"at":"2026-12-06T21:00:00+08:00",
               "messages":[{"id":"m1","group":"合成同学群","group_kind":"community","sender":"班长","sender_id":"mon","at":"2026-12-06T20:00:00+08:00",
                 "text":"周三（12月9日）晚8点开班会，明远楼105。"}],
               "expect":{"cards":[{"ref":"班会","disposition":"card","change":"create","kind":"event","date":"2026-12-09","time":"20:00","location":"明远楼105"}]}},
              {"at":"2026-12-07T21:00:00+08:00",
               "messages":[{"id":"m2","group":"合成同学群","group_kind":"community","sender":"同学乙","sender_id":"s2","at":"2026-12-07T20:00:00+08:00",
                 "text":"听说周三班会取消了？"}],
               "expect":{"cards":[{"ref":"班会","date":"2026-12-09","time":"20:00"}]}}]}
            """;
        const string firstReply = """
            [{"source":"m1","disposition":"actionable","decision_reason":"班会通知。","items":[{"title":"班会","kind":"event",
              "evidence":"周三（12月9日）晚8点开班会，明远楼105。","change":"create","date_role":"start","date":"2026-12-09","date_quote":"12月9日",
              "time":"20:00","time_quote":"晚8点","end_time":null,"location":"明远楼105","location_quote":"明远楼105"}]}]
            """;
        var testCase = Assert.Single(RegressionCaseReader.ReadLines(line.Replace("\r", "").Replace("\n", " ")));
        var directory = Path.Combine(@"D:\QQ-AI-Assistant\Audit\academic-prompt-regression", "selftest-" + Guid.NewGuid().ToString("N"));
        var client = new ExpandingCommunityClient(firstReply.Replace("\r", "").Replace("\n", ""));
        var options = new RegressionRunOptions("synthetic-model", "low", ReviewSchedules: false, directory);
        try
        {
            var result = await new AcademicPromptRegressionRunner(() => client, options).RunCaseAsync(testCase, default);

            Assert.Null(result.InfraError);
            Assert.All(result.Batches, batch => Assert.Empty(batch.ExtractionFailures));
            Assert.True(client.SawExpandedSavedItems, "Round 2 should include expanded_saved_items after lookup.expand_items.");
            Assert.Equal("pass", result.Verdict);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }


    [Fact]
    public async Task Clock_mode_extracts_two_official_groups_in_one_request_and_persists_the_real_result()
    {
        const string line = """
            {"id":"AR-C","origin":"合成跨群缓冲","batches":[
             {"at":"2026-12-07T10:00:00+08:00","messages":[{"id":"m1","group":"甲通知群","group_kind":"official","sender":"甲老师",
                "sender_id":"1","at":"2026-12-07T10:00:00+08:00","text":"周三（12月9日）晚8点开班会，明远楼105。"}]},
             {"at":"2026-12-07T10:09:30+08:00","messages":[{"id":"m2","group":"乙通知群","group_kind":"official","sender":"乙老师",
                "sender_id":"2","at":"2026-12-07T10:09:30+08:00","text":"谢谢配合。"}],
              "expect":{"cards":[{"ref":"班会","date":"2026-12-09","time":"20:00","location":"明远楼105"},{"ref":"回应","disposition":"background"}]}}]}
            """;
        const string reply = """
            [{"source":"m1","disposition":"actionable","decision_reason":"班会通知。","items":[{"title":"班会","kind":"event",
              "evidence":"周三（12月9日）晚8点开班会，明远楼105。","change":"create","date_role":"start","date":"2026-12-09","date_quote":"12月9日",
              "time":"20:00","time_quote":"晚8点","end_time":null,"location":"明远楼105","location_quote":"明远楼105"}]},
             {"source":"m2","items":[]}]
            """;
        var sample = Assert.Single(RegressionCaseReader.ReadLines(line.ReplaceLineEndings(" ")));
        var directory = Path.Combine(@"D:\QQ-AI-Assistant\Build\test-results", "clock-" + Guid.NewGuid().ToString("N"));
        var client = new ScriptedClient([reply.ReplaceLineEndings("")]);
        var options = new RegressionRunOptions("synthetic", "low", false, directory, UseOfficialClock: true);
        try
        {
            var result = await new AcademicPromptRegressionRunner(() => client, options).RunCaseAsync(sample, default);
            Assert.Null(result.InfraError);
            var actual = Assert.Single(result.Batches);
            Assert.Equal(sample.Batches[1].At.AddMinutes(1), actual.At);
            Assert.Equal("pass", result.Verdict);
            Assert.Equal("明远楼105", Assert.Single(actual.Cards).Location);
            var request = Assert.Single(client.Contents);
            Assert.Contains("开班会", request, StringComparison.Ordinal);
            Assert.Contains("谢谢配合", request, StringComparison.Ordinal);

            var duplicateBoundaries = sample.Batches.ToArray();
            duplicateBoundaries[0] = duplicateBoundaries[0] with { Expect = duplicateBoundaries[1].Expect };
            Assert.Throws<InvalidDataException>(() => LocalPromptReplayClock.Rebatch(duplicateBoundaries,
                new Dictionary<string, string> { ["甲通知群"] = "10001", ["乙通知群"] = "10002" }));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_calendar_must_match_the_selected_topic_and_exclude_unexpected_sessions(bool expectEmpty)
    {
        const string line = """
            {"id":"AR-P","category":"registration","origin":"合成",
             "batches":[{"at":"2026-12-06T21:00:00+08:00","messages":[
               {"id":"m1","group":"通知群","group_kind":"official","sender":"老师","sender_id":"t","at":"2026-12-06T20:00:00+08:00",
               "text":"合成讲座报名截止12月8日16:00，青组12月9日14:00，蓝组12月9日14:00。"}],
              "actions":[{"type":"participate","ref":"讲座"},{"type":"choose_session","ref":"讲座","session":"蓝组"}],
              "expect":{"cards":[{"ref":"讲座","kind":"task","sessions":[
               {"name":"蓝组","date":"2026-12-09","time":"14:00"},{"name":"青组","date":"2026-12-09","time":"14:00"}]}],
               "calendar":[{"ref":"讲座","session":"蓝组","date":"2026-12-09","time":"14:00"}]}}],
             "expect_final":{"cards":[{"ref":"讲座","no_date":true}],"calendar":[
               {"ref":"讲座","session":"青组","date":"2026-12-09","time":"14:00"}]}}
            """;
        const string reply = """
            [{"source":"m1","disposition":"actionable","decision_reason":"自愿报名活动。","items":[{"title":"合成讲座报名","kind":"task",
              "evidence":"合成讲座报名截止12月8日16:00","change":"create","date_role":"deadline","date":"2026-12-08","date_quote":"12月8日",
              "time":"16:00","time_quote":"16:00","end_time":null,"registration":{"activity_title":"合成讲座","sessions":[
                {"title":"青组","title_quote":"青组","notice_topic":"合成讲座","date":"2026-12-09","date_quote":"12月9日","time":"14:00","time_quote":"14:00",
                 "end_time":null,"end_time_quote":null,"location":null,"schedule_source":null,"schedule_evidence":"青组12月9日14:00"},
                {"title":"蓝组","title_quote":"蓝组","notice_topic":"合成讲座","date":"2026-12-09","date_quote":"12月9日","time":"14:00","time_quote":"14:00",
                 "end_time":null,"end_time_quote":null,"location":null,"schedule_source":null,"schedule_evidence":"蓝组12月9日14:00"}]}}]}]
            """;
        var testCase = Assert.Single(RegressionCaseReader.ReadLines(line.ReplaceLineEndings(" ")));
        if (expectEmpty) testCase = testCase with { ExpectFinal = testCase.ExpectFinal! with { Calendar = [] } };
        var directory = Path.Combine(@"D:\QQ-AI-Assistant\Build\test-results", "slots-" + Guid.NewGuid().ToString("N"));
        var options = new RegressionRunOptions("synthetic", "low", false, directory);
        try
        {
            var result = await new AcademicPromptRegressionRunner(() => new ScriptedClient([reply.ReplaceLineEndings("")]), options)
                .RunCaseAsync(testCase, default);
            Assert.Null(result.InfraError);
            var batch = Assert.Single(result.Batches);
            Assert.Contains(batch.Checks, check => check.Field == "calendar 蓝组" && check.Verdict == "pass");
            Assert.All(batch.Checks, check => Assert.Equal("pass", check.Verdict));
            Assert.Contains(result.FinalChecks, check => check.Field == (expectEmpty ? "calendar 场次数" : "calendar 青组") && check.Verdict == "fail");
            Assert.Contains(result.FinalChecks, check => check.Field == "no_date" && check.Verdict == "fail");
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    // These run without a provider. A failed extraction must never look like a correct absence of cards.
    [Theory]
    [InlineData("offline", "error")]
    [InlineData("unresolved-action", "manual")]
    [InlineData("empty", "manual")]
    [InlineData("final-absence", "manual")]
    [InlineData("negative", "pass")]
    public async Task An_unprocessed_or_unchecked_input_cannot_pass(string mode, string expected)
    {
        const string line = """
            {"id":"AR-N","category":"notice","origin":"合成","batches":[{"at":"2026-12-07T12:00:00+08:00",
            "messages":[{"id":"m1","group":"通知","sender":"老师","at":"2026-12-07T11:45:00+08:00","text":"收到"}],
            "expect":{"cards":[{"ref":"致谢","disposition":"background"}]}}]}
            """;
        var testCase = Assert.Single(RegressionCaseReader.ReadLines(line.ReplaceLineEndings(" ")));
        var batch = testCase.Batches[0];
        if (mode == "unresolved-action") batch = batch with { Actions = [new("participate", "不存在", null)] };
        if (mode == "final-absence") testCase = testCase with { ExpectFinal = batch.Expect };
        if (mode is "empty" or "final-absence") batch = batch with { Expect = null };
        var directory = Path.Combine(@"D:\QQ-AI-Assistant\Build\test-results", "offline-" + Guid.NewGuid().ToString("N"));
        var options = new RegressionRunOptions("synthetic", "low", false, directory);
        var client = new ScriptedClient([mode == "offline" ? "offline" : """[{"source":"m1","items":[]}]"""]);
        try
        {
            var result = await new AcademicPromptRegressionRunner(() => client, options)
                .RunCaseAsync(testCase with { Batches = [batch] }, default);
            Assert.Equal(expected, result.Verdict);
            if (mode == "offline") Assert.NotEmpty(Assert.Single(result.Batches).ExtractionFailures);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class ExpandingCommunityClient(string firstReply) : ILocalAiClient
    {
        internal bool SawExpandedSavedItems { get; private set; }
        private int _batch2Calls;

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            if (!request.IsAcademicExtraction)
                return Task.FromResult(new AiCompletion("{}", AiCompletionStatus.Completed, "stop"));
            var content = AcademicExtractionWire.BuildUserContent(request,
                new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            if (!content.Contains("听说周三班会取消了", StringComparison.Ordinal))
                return Task.FromResult(new AiCompletion(firstReply, AiCompletionStatus.Completed, "stop"));

            if (content.Contains("\"expanded_saved_items\"", StringComparison.Ordinal)) SawExpandedSavedItems = true;
            var saved = request.AcademicSavedItemComparisons.Single(item => item.Title == "班会");
            var savedId = saved.WireId ?? saved.ItemId!;
            var targetMessageId = request.Evidence.Single(e => e.Text.Contains("听说周三班会取消了", StringComparison.Ordinal)).MessageId;
            var transcriptSource = request.Evidence.Single(e => e.Text.Contains("明远楼105", StringComparison.Ordinal)).MessageId;
            if (++_batch2Calls == 1)
            {
                var round1 = $$$"""
                    [{"source":"{{{targetMessageId}}}","disposition":"background","decision_reason":"需展开旧卡核对。","items":[],
                      "lookup":{"complete":false,"missing":["reference"],"direction":"saved_items","terms":["班会"],"expand_items":["{{{savedId}}}"]}}]
                    """;
                return Task.FromResult(new AiCompletion(round1, AiCompletionStatus.Completed, "stop"));
            }
            var round2 = $$$"""
                [{"source":"{{{targetMessageId}}}","disposition":"actionable","decision_reason":"传闻待核实。","items":[{"title":"班会","kind":"event",
                  "change":"create","same_saved_item":"{{{savedId}}}","evidence":"听说周三班会取消了？","needs_review":true,
                  "review_reason":"仅为传闻。","date_role":"start","date":"2026-12-09","date_quote":"12月9日","time":"20:00",
                  "time_quote":"晚8点","schedule_source":"{{{transcriptSource}}}","schedule_evidence":"周三（12月9日）晚8点开班会，明远楼105。",
                  "location":"明远楼105","location_quote":"明远楼105","location_source":"{{{transcriptSource}}}"}]}]
                """;
            return Task.FromResult(new AiCompletion(round2, AiCompletionStatus.Completed, "stop"));
        }
    }

    /// <summary>Answers extraction requests from a fixed list in order; every other request (such as a card-text rewrite) gets "{}".</summary>
    private sealed class ScriptedClient(IReadOnlyList<string> extractionReplies) : ILocalAiClient
    {
        private int _next;
        internal bool SawPageText { get; private set; }
        internal List<string> Contents { get; } = [];

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            if (!request.IsAcademicExtraction)
                return Task.FromResult(new AiCompletion("{}", AiCompletionStatus.Completed, "stop"));
            var content = AcademicExtractionWire.BuildUserContent(request,
                new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            if (content.Contains("每场九十分钟", StringComparison.Ordinal)) SawPageText = true;
            Contents.Add(content);
            var reply = extractionReplies[Math.Min(_next, extractionReplies.Count - 1)];
            if (!content.Contains("合成讲座报名截止", StringComparison.Ordinal) || content.Contains("\"收到\"", StringComparison.Ordinal))
                reply = extractionReplies[^1];
            _next++;
            if (reply == "offline") throw new LocalAiException("unavailable", "Synthetic provider unavailable");
            return Task.FromResult(new AiCompletion(reply, AiCompletionStatus.Completed, "stop"));
        }
    }
}
