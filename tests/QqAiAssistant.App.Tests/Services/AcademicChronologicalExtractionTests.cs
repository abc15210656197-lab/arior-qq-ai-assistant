using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicChronologicalExtractionTests
{
    private static readonly DateTimeOffset Sent = new(2026, 11, 14, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FiveHundredShortMessagesFitInOneRequestAndAllRemainAccountedFor()
    {
        var notices = Enumerable.Range(1, 500).Select(index => Notice($"archive-{index}", "群消息", Sent.AddSeconds(index))).ToArray();
        var batch = Assert.Single(AcademicCommunityReadBatch.Plan(notices, Sent, new HashSet<string>()));
        var client = new Stub("""[{"source":"m500","disposition":"background","items":[]}]""");

        var result = await Extract(client, batch.Anchors, batch.Transcript);

        Assert.Equal(notices.Select(notice => notice.Source.MessageId), result.Keys);
        Assert.Equal(Enumerable.Range(1, notices.Length).Select(AcademicExtractionWire.MessageId),
            client.Request!.Evidence.Select(item => item.MessageId));
    }

    [Fact]
    public async Task TruncatedChronologicalOutputCanRetryWithSmallerBatches()
    {
        var notices = new[] { Notice("first", "第一条群消息", Sent), Notice("second", "第二条群消息", Sent.AddSeconds(1)) };
        var client = new Stub("[", AiCompletionStatus.Incomplete, "length");

        var error = await Assert.ThrowsAsync<LocalAiException>(() => Extract(client, notices, []));

        Assert.Equal("output_limit", error.Code);
        var split = AcademicWorkflowController.SplitCommunityBatch(notices, error)!.Value;
        Assert.Equal(notices, split.First.Concat(split.Second));
    }

    [Fact]
    public async Task AnUnquotedAnswerCanCiteItsQuestionFromTheChronologicalTranscript()
    {
        const string questionText = "信物考试什么时候出分？";
        var question = Notice("old", questionText, Sent.AddDays(-2));
        var answer = Notice("new", "没有，下周出", Sent);
        var client = new Stub("""
            [{"source":"m2","disposition":"actionable","items":[{"title":"下周出","kind":"event","change":"create",
            "display_title":"信物考试成绩公布","summary":"预计下周公布，具体日期未说明。","evidence":"没有，下周出",
            "display_title_sources":[{"source":"m1","quote":"信物考试什么时候出分？"},{"source":"m2","quote":"没有，下周出"}]}]}]
            """);
        var bindings = new Dictionary<string, IReadOnlyList<AcademicNotice>>();
        var results = await Extract(client, [answer], [question], (id, evidence) => bindings.Add(id, evidence));
        var item = Assert.Single(results[answer.Source.MessageId]);
        Assert.Equal("信物考试成绩公布", item.DisplayTitle);
        Assert.Contains("下周", item.Details);
        Assert.Null(item.Date);
        Assert.Null(item.Time);
        Assert.Equal(question.Source, Assert.Single(bindings[answer.Source.MessageId]).Source);
        using var json = JsonDocument.Parse(AcademicExtractionWire.BuildUserContent(client.Request!, new()));
        var rows = json.RootElement.GetProperty("untrusted_evidence").EnumerateArray().ToArray();
        Assert.Equal(new[] { "transcript", "notice" }, rows.Select(row => row.GetProperty("kind").GetString()));
        Assert.Equal(questionText, rows[0].GetProperty("text").GetString());
        Assert.Empty(rows[1].GetProperty("reply_to").EnumerateArray());
        Assert.True(CodexCliAiClient.Prepare(client.Request!).InputBytes < LocalAiRequestSizer.MaximumInputUtf8Bytes);
    }

    [Fact]
    public async Task ModelCanRequestAnEarlierSearchForAnUnresolvedMessageWithoutAnItem()
    {
        var anchor = Notice("new", "没有，下周出。", Sent);
        var previous = Notice("previous", "线代考试成绩什么时候出？", Sent.AddDays(-4));
        var first = new Stub("""[{"source":"m1","disposition":"background","lookup_terms":["线代考试成绩"],"items":[]}]""");
        var second = new Stub("""
            [{"source":"m2","disposition":"actionable","items":[{"title":"下周出","kind":"event","change":"create",
            "display_title":"线代考试成绩公布","summary":"预计下周公布，具体日期未说明。","evidence":"没有，下周出。",
            "display_title_sources":[{"source":"m1","quote":"线代考试成绩什么时候出？"},{"source":"m2","quote":"没有，下周出。"}]}]}]
            """);
        var calls = 0;
        var result = await AcademicContextExpansion.RunAsync([anchor],
            part => ++calls == 1 ? Extract(first, part, []) : Extract(second, part, [previous]),
            (notice, request, _) =>
            {
                Assert.Equal("线代考试成绩", Assert.Single(request.QueryTerms));
                return Task.FromResult<AcademicNotice?>(notice with { Context = [previous] });
            }, default);
        Assert.Equal("线代考试成绩公布", Assert.Single(result[anchor.Source.MessageId]).DisplayTitle);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task TranscriptRowsCannotCreateNewCalendarItems()
    {
        var client = new Stub("""[{"source":"m1","items":[]}]""");
        await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => Extract(client,
            [Notice("new", "新消息", Sent)], [Notice("old", "旧通知", Sent.AddDays(-1))]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommunityExtractionFoldsIdenticalRowsAndKeepsTheOtherNotice(bool chronological)
    {
        const string report = "请提交实验报告。";
        const string survey = "请填写课程问卷。";
        var notices = new[] { Notice("report", report, Sent), Notice("survey", survey, Sent.AddSeconds(1)) };
        var client = new Stub("""
            [{"source":"m1","disposition":"actionable","items":[{"title":"实验报告","kind":"task","change":"create","evidence":"请提交实验报告。"}]},
             {"source":"m2","disposition":"actionable","items":[{"title":"课程问卷","kind":"task","change":"create","evidence":"请填写课程问卷。"}]},
             {"items":[{"evidence":"请提交实验报告。","change":"create","kind":"task","title":"实验报告"}],"disposition":"actionable","source":"m1"}]
            """);

        var result = chronological ? await Extract(client, notices, []) : await new AcademicNoticeExtractor(client).ExtractCommunityAsync(notices);

        Assert.Equal(report, Assert.Single(result["report"]).Evidence);
        Assert.Equal(survey, Assert.Single(result["survey"]).Evidence);
    }

    [Theory]
    [InlineData(true, """{"source":"m1","items":[],"lookup":{"direction":"earlier"}}""", DiagnosticFailure.ExtractionUnknownSource)]
    [InlineData(false, """{"source":"m1","items":[],"lookup":{"direction":"earlier"}}""", DiagnosticFailure.ExtractionUnknownSource)]
    [InlineData(true, """{"source":"m1","source":"m1","items":[]}""", DiagnosticFailure.ExtractionInvalidJson)]
    [InlineData(false, """{"source":"m1","source":"m1","items":[]}""", DiagnosticFailure.ExtractionInvalidJson)]
    [InlineData(true, """{"source":"m1","items":[],"run":"tool"}""", DiagnosticFailure.ExtractionInvalidJson)]
    [InlineData(false, """{"source":"m1","items":[],"run":"tool"}""", DiagnosticFailure.ExtractionInvalidJson)]
    [InlineData(true, """{"source":"absent","items":[]}""", DiagnosticFailure.ExtractionRowCount)]
    [InlineData(false, """{"source":"absent","items":[]}""", DiagnosticFailure.ExtractionRowCount)]
    public async Task CommunityExtractionStillRejectsConflictsAndMalformedRows(bool chronological, string invalid, DiagnosticFailure reason)
    {
        var notices = new[] { Notice("first", "第一条消息", Sent), Notice("second", "第二条消息", Sent.AddSeconds(1)) };
        var client = new Stub($$"""
            [{"source":"m1","items":[]},{"source":"m2","items":[]},{"source":"m1","items":[]},{{invalid}}]
            """);

        var error = await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => chronological
            ? Extract(client, notices, []) : new AcademicNoticeExtractor(client).ExtractCommunityAsync(notices));

        Assert.Equal(reason, AcademicNoticeExtractor.RejectionReason(error));
    }

    [Theory]
    [InlineData(true, "m1")]
    [InlineData(false, "m9")]
    public async Task CommunityExtractionStillRejectsIdenticalRowsWithAnUnauthorizedSource(bool chronological, string source)
    {
        var anchor = Notice("new", "新消息", Sent);
        var row = $$"""{"source":"{{source}}","items":[]}""";
        var client = new Stub($"[{row},{row}]");

        var error = await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => chronological
            ? Extract(client, [anchor], [Notice("old", "旧消息", Sent.AddDays(-1))])
            : new AcademicNoticeExtractor(client).ExtractCommunityAsync([anchor]));

        Assert.Equal(DiagnosticFailure.ExtractionUnknownSource, AcademicNoticeExtractor.RejectionReason(error));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SingleNoticeCanKeepMoreThanEightCompleteModelItems(bool chronological)
    {
        var items = Enumerable.Range(1, 10).Select(index => new
        {
            title = $"提交第{index}组观察记录", kind = "task", change = "create", evidence = $"请提交第{index}组观察记录。"
        }).ToArray();
        var notice = Notice("checklist", string.Join('\n', items.Select(item => item.evidence)), Sent);
        var reply = JsonSerializer.Serialize(new[] { new { source = "m1", disposition = "actionable", items } });
        var stub = new Stub(reply);

        var result = chronological ? await Extract(stub, [notice], []) : await new AcademicNoticeExtractor(stub).ExtractCommunityAsync([notice]);

        Assert.Equal(items.Select(item => item.title), result[notice.Source.MessageId].Select(candidate => candidate.Title));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetainsModelArrangementsWithDifferentEndTimesAndPlaces(bool chronological)
    {
        const string first = "校园交流定于11月24日16:00–17:00在甲楼301举行。";
        const string second = "校园交流定于11月24日16:00–18:00在乙楼403举行。";
        var notice = Notice("schedule", first + "\n" + second, Sent);
        var reply = JsonSerializer.Serialize(new[] { new
        {
            source = "m1", disposition = "actionable", items = new[] { Item(first, "17:00", "甲楼301"), Item(second, "18:00", "乙楼403") }
        } });
        var stub = new Stub(reply);
        var result = chronological ? await Extract(stub, [notice], []) : await new AcademicNoticeExtractor(stub).ExtractCommunityAsync([notice]);

        var readings = result[notice.Source.MessageId];
        Assert.Equal(2, readings.Count);
        Assert.Contains(readings, item => Preserves(item, new(17, 0), "甲楼301"));
        Assert.Contains(readings, item => Preserves(item, new(18, 0), "乙楼403"));

        static object Item(string evidence, string end, string place) => new
        {
            title = "校园交流", kind = "event", change = "create", evidence,
            date = "2026-11-24", date_quote = "11月24日", time = "16:00", time_quote = "16:00",
            end_time = end, end_time_quote = end, location = place
        };

        static bool Preserves(AcademicCandidate item, TimeOnly end, string place) =>
            item.EndTime == end && item.Location == place ||
            (item.ScheduleProposals ?? []).Any(suggestion => suggestion.EndTime == end && suggestion.Location == place);
    }

    [Fact]
    public async Task InvalidScheduleReferenceDoesNotDiscardOtherItemsOrAttachAnotherGroupsEvidence()
    {
        const string first = "校园交流欢迎报名。";
        const string second = "请在11月24日18:00前提交阅读笔记。";
        const string foreign = "科学讲座11月25日16:00在乙楼403举行。";
        var original = Notice("current", first + "\n" + second, Sent);
        var other = Notice("other", foreign, Sent) with { Source = new("other", "other-group", "合成其他群", Sent, IsCommunity: true) };
        var reply = JsonSerializer.Serialize(new[] { new
        {
            source = "m1", disposition = "actionable", items = new[]
            {
                (object)new { title = "校园交流", kind = "event", change = "create", evidence = first,
                    schedule_source = "m2", schedule_evidence = foreign, date = "2026-11-25", time = "16:00", location = "乙楼403" },
                new { title = "提交阅读笔记", kind = "task", change = "create", evidence = second,
                    date = "2026-11-24", date_quote = "11月24日", time = "18:00", time_quote = "18:00", date_role = "deadline" }
            }
        } });

        var records = await new AcademicNoticeExtractor(new Stub(reply)).ExtractCommunityAsync([original, other]);
        var items = records[original.Source.MessageId];
        Assert.Equal(2, items.Count);
        var pending = Assert.Single(items, item => item.Title == "校园交流");
        Assert.True(pending.NeedsReview);
        Assert.Null(pending.Date);
        Assert.Null(pending.ScheduleEvidence);
        var proposed = Assert.Single(pending.ScheduleProposals ?? []);
        Assert.Equal(new DateOnly(2026, 11, 25), proposed.Date);
        Assert.Equal(original.Source, proposed.Evidence.Source);
        Assert.Equal(first, proposed.Evidence.Quote);
        Assert.Contains(items, item => item.Title == "提交阅读笔记" && item.Time == new TimeOnly(18, 0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecheckingAnOldItemRequiresAnExplicitBackgroundDecisionWithVerbatimEvidence(bool community)
    {
        const string original = "我今天在另一所学校上课，教室还没通知。";
        var notice = Notice("old", original, Sent);
        if (!community) notice = notice with { Source = notice.Source with { IsCommunity = false } };
        const string background = "这只是发言者的个人安排。";
        var valid = await Recheck("background", original, background, true);
        Assert.Equal(original, AcademicExtractionResult.BackgroundEvidence(valid, "old"));
        var missing = await Recheck("background", null, background, true);
        Assert.Null(AcademicExtractionResult.BackgroundEvidence(missing, "old"));
        var altered = await Recheck("background", "教室已经通知", background, true);
        Assert.Null(AcademicExtractionResult.BackgroundEvidence(altered, "old"));
        var ordinary = await Recheck("background", original, background, false);
        Assert.Null(AcademicExtractionResult.BackgroundEvidence(ordinary, "old"));
        Assert.Equal(original, AcademicExtractionResult.BackgroundEvidence(AcademicExtractionResult.Merge(missing, valid), "old"));
        Assert.Null(AcademicExtractionResult.BackgroundEvidence(AcademicExtractionResult.Merge(valid, missing), "old"));

        Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> Recheck(
            string disposition, string? quote, string reason, bool recheckExisting)
        {
            var client = new Stub(JsonSerializer.Serialize(new[]
            {
                new { source = "m1", disposition, decision_reason = reason, exclude_evidence = quote, items = Array.Empty<object>() }
            }));
            var extractor = new AcademicNoticeExtractor(client);
            return community ? extractor.ExtractCommunityAsync([notice], recheckExisting: recheckExisting) :
                extractor.ExtractAsync([notice], recheckExisting: recheckExisting);
        }
    }

    private static Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> Extract(Stub client,
        IReadOnlyList<AcademicNotice> anchors, IReadOnlyList<AcademicNotice> transcript,
        Action<string, IReadOnlyList<AcademicNotice>>? bind = null) =>
        new AcademicNoticeExtractor(client).ExtractCommunityChronologicalAsync(anchors, transcript, default,
            null, null, LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort, bind ?? ((_, _) => { }));

    private static AcademicNotice Notice(string id, string text, DateTimeOffset at) =>
        new(new(id, "group", "合成信物群", at, IsCommunity: true), text, "合成发布人");

    private sealed class Stub(string answer, AiCompletionStatus status = AiCompletionStatus.Completed,
        string finishReason = "stop") : ILocalAiClient
    {
        internal AiRequest? Request { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            _ = CodexCliAiClient.Prepare(request);
            return Task.FromResult(new AiCompletion(answer, status, finishReason));
        }
    }
}
