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
            ReviewSchedules: true, directory);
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
            var wrong = testCase with { ExpectFinal = testCase.ExpectFinal! with { Cards = [testCase.ExpectFinal.Cards![0] with { Date = "2026-12-09" }] } };
            var failing = await new AcademicPromptRegressionRunner(
                () => new ScriptedClient([firstReply.Replace("\r", "").Replace("\n", ""), """[{"source":"m1","items":[]}]"""]), options)
                .RunCaseAsync(wrong, default);
            Assert.Equal("fail", failing.Verdict);
            Assert.Contains(failing.FinalChecks, check => check.Field == "date" && check.Verdict == "fail" && check.Actual == "2026-12-08");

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
            return Task.FromResult(new AiCompletion(reply, AiCompletionStatus.Completed, "stop"));
        }
    }
}
