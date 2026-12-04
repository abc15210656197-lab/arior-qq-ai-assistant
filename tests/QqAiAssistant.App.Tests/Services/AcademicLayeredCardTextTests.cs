using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed partial class AcademicSavedSourceIntegrationTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task LayeredTextKeepsExactMilestoneEvidenceInOfficialAndCommunityExtraction(bool community, bool verifyWithProgram)
    {
        using var fixture = new Fixture(community);
        const string quote = "课程助教报名请在课程平台登记。明天公布入选名单。";
        var source = new AcademicSource("layered", community ? NextGroup : FirstGroup, "课程", Start.AddHours(16), IsCommunity: community);
        var notice = new AcademicNotice(source, quote);
        var extractor = new AcademicNoticeExtractor(new Model(request =>
        {
            Assert.Contains("报名·多场次", request.Question);
            Assert.Contains("item.card_text", request.Question);
            return LayeredReply(quote, """
                {"headline":"课程助教报名","key_points":["请在课程平台登记"],"key_dates":[
                    {"label":"入选公布","date":"2026-11-24","quote":"明天公布入选名单"}]}
                """);
        }));

        var items = community
            ? await extractor.ExtractCommunityAsync([notice], verifyWithProgram: verifyWithProgram)
            : await extractor.ExtractAsync([notice], verifyWithProgram: verifyWithProgram);
        var candidate = Assert.Single(items[source.MessageId]);
        var text = Assert.IsType<AcademicCardLayeredText>(candidate.LayeredText);
        Assert.Equal("课程助教报名", text.Headline);
        Assert.Equal("请在课程平台登记", Assert.Single(text.KeyPoints));
        var milestone = Assert.Single(text.KeyDates);
        Assert.Equal(new DateOnly(2026, 11, 24), milestone.Date); // The message is already 11/23 in Beijing.
        Assert.Equal(new AcademicScheduleEvidence(source, "明天公布入选名单"), milestone.Evidence);
        Assert.Equal("课程平台登记，公布后可查询入选名单。", candidate.Details);
        Assert.Null(candidate.OriginalDetails);

        fixture.Receive(notice, candidate);
        var saved = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(text, saved.Value.LayeredText);
        Assert.Equal(new AcademicScheduleEvidence(source, quote), saved.Value.LayeredTextEvidence);
    }

    [Fact]
    public async Task LengthAndNumberOfLinesAreLeftToThePrompt()
    {
        const string quote = "课程助教报名请在课程平台登记。11/20公布名单。登记窗口19:00开放。";
        var notice = new AcademicNotice(new("layered", FirstGroup, "课程", Start), quote);
        var requests = 0;
        var extractor = new AcademicNoticeExtractor(new Model(_ =>
        {
            requests++;
            return LayeredReply(quote, """
                {"headline":"这是一句超过十六个汉字长度限制的课程助教报名标题","key_points":["一","二","三","请在课程平台登记，名单在11/20公布，登记窗口19:00开放"]}
                """);
        }));

        var candidate = Assert.Single((await extractor.ExtractAsync([notice]))[notice.Source.MessageId]);

        var text = Assert.IsType<AcademicCardLayeredText>(candidate.LayeredText);
        Assert.Equal("这是一句超过十六个汉字长度限制的课程助教报名标题", text.Headline);
        Assert.Equal(4, text.KeyPoints.Length);
        Assert.Null(candidate.OriginalDetails);
        Assert.Equal(1, requests);
    }

    [Fact]
    public void EquivalentNumericFormattingKeepsTheWholeCardText()
    {
        var notice = new AcademicNotice(new("layered", FirstGroup, "课程", Start),
            "Preview Session 2 ． 4. Final presentation （6 · 8 min）。说明会从19：00开始。");
        var text = AcademicNoticeExtractor.ValidateLayeredText(new("Session 2.4 预习与演讲稿",
            ["最终展示 6–8 分钟", "说明会 19:00 开始"], null, null), [notice]);

        Assert.NotNull(text);
        Assert.Equal("Session 2.4 预习与演讲稿", text.Headline);
        Assert.Equal(["最终展示 6–8 分钟", "说明会 19:00 开始"], text.KeyPoints.ToArray());
    }

    [Theory]
    [InlineData("习题3.4练习")]
    [InlineData("复习第 4.5 节")]
    [InlineData("参考章节 8．2")]
    [InlineData("重做例题第 7.2 题")]
    public void DottedReferencesInProseDoNotRequireDateEvidence(string headline)
    {
        var notice = new AcademicNotice(new("dotted-reference", FirstGroup, "课程", Start), AcademicMediaText.VisualOnlyStatus)
        {
            IsImageText = true
        };
        var text = AcademicNoticeExtractor.ValidateLayeredText(new(headline, ["做第2题和第6题"], null, null), [notice]);

        Assert.NotNull(text);
        Assert.Equal(headline, text.Headline);
        Assert.Equal("做第2题和第6题", Assert.Single(text.KeyPoints));
    }

    [Theory]
    [InlineData("练习 3.4 截止")]
    [InlineData("练习 2026.3.4")]
    [InlineData("提交在 3.4 之前")]
    [InlineData("3.4 集合")]
    public void DottedDatesInProseStillRequireIndependentDateText(string dateClaim)
    {
        var source = new AcademicSource("dotted-date", FirstGroup, "课程", Start);
        var reference = new AcademicNotice(source, "请完成习题3.4的第1题。");
        var reply = new AcademicLayeredReply(dateClaim, null, null, null);

        Assert.Null(AcademicNoticeExtractor.ValidateLayeredText(reply, [reference]));
        Assert.NotNull(AcademicNoticeExtractor.ValidateLayeredText(reply, [reference with { Text = dateClaim }]));
    }

    [Fact]
    public void AChapterNumberCannotServeAsTheVerbatimQuoteForACalendarDate()
    {
        var source = new AcademicSource("date-evidence", FirstGroup, "课程", Start.AddMonths(-9));
        var notice = new AcademicNotice(source, "请完成章节 3.4 的练习。");
        var reply = new AcademicLayeredReply("课堂练习", null, [new("练习截止", "2026-03-04", "3.4")], null);

        Assert.Null(AcademicNoticeExtractor.ValidateLayeredText(reply, [notice]));
        var actualDateNotice = notice with { Text = "请于 3.4 之前完成练习。" };
        Assert.Equal("3.4", Assert.Single(Assert.IsType<AcademicCardLayeredText>(
            AcademicNoticeExtractor.ValidateLayeredText(reply, [actualDateNotice])).KeyDates).Evidence.Quote);
    }

    [Fact]
    public async Task RejectedTextIsSentBackOnceWithItsReasonsAndAPassingRewriteIsKept()
    {
        const string quote = "课程助教报名请在课程平台登记。11/20公布名单。";
        var notice = new AcademicNotice(new("layered", FirstGroup, "课程", Start), quote);
        var rewrites = new List<AiRequest>();
        var extractor = new AcademicNoticeExtractor(new Model(request =>
        {
            if (!request.IsKnowledgeReading)
                return LayeredReply(quote, """{"headline":"助教报名","key_points":["11月20日公布名单"]}""");
            rewrites.Add(request);
            return """{"card_text":{"headline":"助教报名","key_points":["课程平台登记","11/20公布名单"]}}""";
        }));

        var result = await extractor.ExtractAsync([notice]);

        var candidate = Assert.Single(result[notice.Source.MessageId]);
        var rewrite = Assert.Single(rewrites);
        Assert.Contains("「11月20日」在原文里找不到", rewrite.Question);
        Assert.Contains("rejected_card_text", rewrite.Question);
        Assert.Contains(quote, rewrite.Question);
        var text = Assert.IsType<AcademicCardLayeredText>(candidate.LayeredText);
        Assert.Equal(["课程平台登记", "11/20公布名单"], text.KeyPoints.ToArray());
        Assert.Null(candidate.OriginalDetails);
        Assert.Null(candidate.PendingLayeredRewrite);
        Assert.Contains("重写后通过", AcademicExtractionResult.CardTextNote(result, notice.Source.MessageId));
    }

    [Fact]
    public async Task ARewriteThatStillFailsLeavesTheExcerptAndIsNotRetriedAgain()
    {
        const string quote = "课程助教报名请在课程平台登记。11/20公布名单。";
        var notice = new AcademicNotice(new("layered", FirstGroup, "课程", Start), quote);
        var rewrites = 0;
        var extractor = new AcademicNoticeExtractor(new Model(request =>
        {
            if (!request.IsKnowledgeReading)
                return LayeredReply(quote, """{"headline":"助教报名","key_points":["11月20日公布名单"]}""");
            rewrites++;
            return """{"card_text":{"headline":"助教报名","key_points":["12月1日公布名单"]}}""";
        }));

        var result = await extractor.ExtractAsync([notice]);

        var candidate = Assert.Single(result[notice.Source.MessageId]);
        Assert.Equal(1, rewrites);
        Assert.Null(candidate.LayeredText);
        Assert.Equal(quote, candidate.OriginalDetails);
        Assert.Null(candidate.PendingLayeredRewrite);
        var note = AcademicExtractionResult.CardTextNote(result, notice.Source.MessageId);
        Assert.Contains("重写后仍未通过核对", note);
        Assert.Contains("12月1日", note);
        Assert.Contains("卡片显示原文摘录", note);
    }

    [Fact]
    public async Task RewritesUseAtMostThreeTurnsAndCommitOutOfOrderRepliesBySource()
    {
        var quotes = Enumerable.Range(1, 4).Select(index => $"课程助教报名请在登记点{index}办理。11/20公布名单。").ToArray();
        var notices = quotes.Select((quote, index) =>
            new AcademicNotice(new($"layered-{index}", FirstGroup, "课程", Start.AddMinutes(index)), quote)).ToArray();
        var client = new ConcurrentRewriteClient(quotes);
        var extraction = new AcademicNoticeExtractor(client).ExtractAsync(notices, modelId: "gpt-6.2-sol", reasoningEffort: "high");
        try
        {
            await Task.WhenAll(client.Started.Take(3).Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(client.Started[3].Task.IsCompleted);
            client.Release[1].SetResult();
            await client.Started[3].Task.WaitAsync(TimeSpan.FromSeconds(5));
            client.Release[3].SetResult();
            client.Release[2].SetResult();
            Assert.False(extraction.IsCompleted);
        }
        finally
        {
            foreach (var signal in client.Release) signal.TrySetResult();
        }

        var result = await extraction;
        Assert.Equal(notices.Select(notice => notice.Source.MessageId), result.Keys);
        for (var index = 0; index < notices.Length; index++)
        {
            var id = notices[index].Source.MessageId;
            var candidate = Assert.Single(result[id]);
            Assert.Equal($"登记点{index + 1}办理", Assert.Single(Assert.IsType<AcademicCardLayeredText>(candidate.LayeredText).KeyPoints));
            Assert.Null(candidate.PendingLayeredRewrite);
            var rewrite = await client.Started[index].Task;
            Assert.Equal("low", rewrite.ReasoningEffort);
        }
        Assert.Equal(1 + quotes.Length, AcademicExtractionResult.InputComposition(result)?.Calls);
        Assert.Equal(4L, AcademicExtractionResult.Usage(result)?.OutputTokens);
    }

    private sealed class ConcurrentRewriteClient(string[] quotes) : ILocalAiClient, IConcurrentLocalAiClient
    {
        public int MaxConcurrentTurns => 8;
        internal TaskCompletionSource<AiRequest>[] Started { get; } = quotes.Select(_ =>
            new TaskCompletionSource<AiRequest>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        internal TaskCompletionSource[] Release { get; } = quotes.Select(_ =>
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public async Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            if (!request.IsKnowledgeReading)
            {
                var rows = quotes.Select((quote, index) => LayeredReply(quote,
                    """{"headline":"助教报名","key_points":["11月20日公布名单"]}""", $"m{index + 1}").Trim()[1..^1]);
                return new("[" + string.Join(",", rows) + "]", AiCompletionStatus.Completed, "stop");
            }
            var position = Array.FindIndex(quotes, quote => request.Question.Contains(quote, StringComparison.Ordinal));
            Assert.InRange(position, 0, quotes.Length - 1);
            Started[position].SetResult(request);
            await Release[position].Task.WaitAsync(cancellationToken);
            var reply = new { card_text = new { headline = "助教报名", key_points = new[] { $"登记点{position + 1}办理" } } };
            return new(JsonSerializer.Serialize(reply), AiCompletionStatus.Completed, "stop") { Usage = new(2, 1, 3) };
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnImageWithoutOcrUsesItsFirstSummaryWhenCardTextFailsValidation(bool hasSummary)
    {
        const string transcription = "完成练习 7(b) 和 11(a)。";
        const string summary = "练习 7(b)、11(a)。";
        var id = new string('c', 64);
        using var attachment = new HarnessImageAsset(id, $"attachment_{id}_1", "image/jpeg", new byte[] { 1, 2, 3 }, 1024);
        var notice = new AcademicNotice(new("photo-assignment", FirstGroup, "课程", Start), AcademicMediaText.VisualOnlyStatus)
        {
            IsImageText = true,
            VisualImages = [attachment]
        };
        var model = new Model(request =>
        {
            Assert.False(request.IsKnowledgeReading);
            return JsonSerializer.Serialize(new[] { new
            {
                source = "m1",
                items = new[] { new
                {
                    title = "练习",
                    kind = "task",
                    change = "create",
                    evidence = transcription,
                    summary = hasSummary ? summary : null,
                    date = "2026-11-22",
                    time = "09:30",
                    card_text = new { key_points = new[] { "9:30交作业" } }
                } }
            } });
        });

        var result = await new AcademicNoticeExtractor(model).ExtractAsync([notice]);
        var candidate = Assert.Single(result[notice.Source.MessageId]);

        Assert.Equal(hasSummary ? summary : transcription, candidate.Details);
        Assert.Equal(transcription, candidate.Evidence);
        Assert.True(candidate.NeedsReview);
        Assert.True(candidate.EvidenceUnverified);
        Assert.Null(candidate.OriginalDetails);
        Assert.Null(candidate.LayeredTextEvidence);
        Assert.Null(candidate.PendingLayeredRewrite);
        Assert.Null(candidate.Date);
        Assert.Null(candidate.Time);
        Assert.Contains("原图暂无可核对文字", AcademicExtractionResult.CardTextNote(result, notice.Source.MessageId));
        Assert.Contains("卡片显示已有摘要", AcademicExtractionResult.CardTextNote(result, notice.Source.MessageId));
    }

    [Fact]
    public void AnUpdateWhoseTextFailedTheCheckKeepsTheCardsOwnText()
    {
        using var fixture = new Fixture();
        var first = new AcademicSource("layered-first", FirstGroup, "课程", Start.AddMinutes(1));
        var before = new AcademicCardLayeredText("课程助教报名", ["填写纸质表", "附上课表"], []);
        const string original = "课程助教报名请填写纸质表，并附上课表。";
        fixture.Receive(new(first, original), new("课程助教报名", AcademicItemKind.Task, original, Details: original)
        {
            LayeredText = before, LayeredTextEvidence = new(first, original)
        });
        var card = Assert.Single(fixture.Store.Snapshot().Items);
        var later = first with { MessageId = "layered-later", SentAtUtc = first.SentAtUtc.AddMinutes(10) };
        const string update = "课程助教报名地点改到仙Ⅱ-201。";
        fixture.Receive(new(later, update), new("课程助教报名", AcademicItemKind.Task, update, Details: update)
        {
            SameSavedItemId = card.Id, OriginalDetails = update, LayeredTextEvidence = new(later, update)
        });

        var saved = Assert.Single(fixture.Reopen().Snapshot().Items);

        Assert.Equal(card.Id, saved.Id);
        Assert.Equal(before, saved.Value.LayeredText);
        Assert.Null(saved.Value.OriginalDetails);
        Assert.Equal(new AcademicScheduleEvidence(first, original), saved.Value.LayeredTextEvidence);
        var revision = Assert.Single(saved.PreviousValues!);
        Assert.Equal(update, revision.FollowUp!.Summary);
    }

    [Theory]
    [InlineData("""{"headline":"助教报名","key_points":["11/2公布名单"]}""")]
    [InlineData("""{"headline":"助教报名","key_points":["9:00公布名单"]}""")]
    [InlineData("""{"headline":"助教报名","key_dates":[{"label":"入选公布","date":"2026-11-02","quote":"11/2"}]}""")]
    [InlineData("""{"headline":"助教报名","key_dates":[{"label":"入选公布","date":"2026-11-20","quote":"11月20日公布名单"}]}""")]
    [InlineData("""{"headline":"助教报名","key_dates":[{"label":"入选公布","date":"2026-11-20","quote":"11/20公布名单","source_message_id":"unbound"}]}""")]
    [InlineData("""{"headline":"助教报名","key_points":"怎么做"}""")]
    public async Task InvalidLayerFallsBackToVerbatimWithoutDiscardingTheItemOrItsDetails(string proposed)
    {
        const string quote = "课程助教报名请在课程平台登记。11/20公布名单。登记窗口19:00开放。";
        var notice = new AcademicNotice(new("layered", FirstGroup, "课程", Start), quote);
        var extractor = new AcademicNoticeExtractor(new Model(_ => LayeredReply(quote, proposed)));

        var candidate = Assert.Single((await extractor.ExtractAsync([notice]))[notice.Source.MessageId]);

        Assert.Equal("课程助教报名", candidate.Title);
        Assert.Null(candidate.LayeredText);
        Assert.Equal(quote, candidate.OriginalDetails);
        Assert.Equal("课程平台登记，公布后可查询入选名单。", candidate.Details);
    }

    [Fact]
    public async Task CommunityChronologyCanCiteAnEarlierBoundMilestone()
    {
        const string quote = "课程助教报名请在课程平台登记。";
        var earlier = new AcademicNotice(new("earlier", NextGroup, "课程", Start, IsCommunity: true), "入选名单11月25日公布。");
        var current = new AcademicNotice(earlier.Source with { MessageId = "current", SentAtUtc = Start.AddMinutes(1) }, quote);
        var extractor = new AcademicNoticeExtractor(new Model(_ => LayeredReply(quote, """
            {"headline":"课程助教报名","key_dates":[{"label":"入选公布","date":"2026-11-25",
                "quote":"入选名单11月25日公布","source_message_id":"m1"}]}
            """, "m2")));
        IReadOnlyList<AcademicNotice> bound = [];

        var result = await extractor.ExtractCommunityChronologicalAsync([current], [earlier], default, null, null,
            "test", "low", (_, sources) => bound = sources);

        var layer = Assert.IsType<AcademicCardLayeredText>(Assert.Single(result[current.Source.MessageId]).LayeredText);
        Assert.Equal(earlier.Source, Assert.Single(layer.KeyDates).Evidence.Source);
        Assert.Equal(earlier.Source, Assert.Single(bound).Source);
    }

    [Fact]
    public void ModelFollowUpReplacesTheWholeLayerAndPersistsItsVersionAndOriginalDetail()
    {
        using var fixture = new Fixture();
        var first = new AcademicSource("layered-first", FirstGroup, "课程", Start.AddMinutes(1));
        var before = new AcademicCardLayeredText("课程助教报名", ["填写纸质表"], []);
        const string original = "课程助教报名请填写纸质表。";
        fixture.Receive(new(first, original), new("课程助教报名", AcademicItemKind.Task, original, Details: original)
        {
            LayeredText = before, LayeredTextEvidence = new(first, original)
        });
        var card = Assert.Single(fixture.Store.Snapshot().Items);
        var later = first with { MessageId = "layered-later", SentAtUtc = first.SentAtUtc.AddMinutes(10) };
        const string update = "课程助教报名改用在线表单，需附上课表。";
        var after = new AcademicCardLayeredText("课程助教报名", ["改用在线表单", "附上课表"], []);
        fixture.Receive(new(later, update), new("课程助教报名", AcademicItemKind.Task, update, Details: "请提交电子材料。")
        {
            SameSavedItemId = card.Id, LayeredText = after, LayeredTextEvidence = new(later, update),
            ChangeDescription = "改用在线表单并附课表"
        });

        var saved = Assert.Single(fixture.Reopen().Snapshot().Items);

        Assert.Equal(card.Id, saved.Id);
        Assert.Equal(after, saved.Value.LayeredText);
        Assert.Equal(new AcademicScheduleEvidence(later, update), saved.Value.LayeredTextEvidence);
        Assert.Equal(original, saved.Value.Details);
        var revision = Assert.Single(saved.PreviousValues!);
        Assert.Equal("改用在线表单并附课表", revision.ChangeDescription);
        Assert.Equal(before, revision.Value.LayeredText);
        Assert.Equal(after, revision.ResultValue!.LayeredText);
    }

    private static string LayeredReply(string quote, string card, string alias = "m1") => $$"""
        [{"source":"{{alias}}","items":[{"title":"课程助教报名","kind":"task","change":"create",
          "evidence":{{JsonSerializer.Serialize(quote)}},"summary":"课程平台登记，公布后可查询入选名单。",
          "date":null,"time":null,"end_time":null,"card_text":{{card}}}]}]
        """;
}
