using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicContextExpansionTests
{
    private static readonly DateTimeOffset Sent = new(2026, 11, 11, 14, 0, 0, TimeSpan.Zero);
    private const string Original = "请参加星空观测活动。";
    private const string Earlier = "星空观测活动于11月14日19:00在东区举行。";
    private const string Initial = """[{"source":"m1","items":[{"title":"星空观测活动","kind":"event","evidence":"请参加星空观测活动。","change":"create"}]}]""";
    private const string RequestSchedule = """[{"source":"m1","items":[{"title":"星空观测活动","kind":"event","evidence":"请参加星空观测活动。","change":"create"}],"lookup":{"complete":false,"missing":["date","time","location"],"direction":"search","terms":["星空观测活动"]}}]""";
    private const string Supplement = """[{"source":"m1","items":[{"title":"星空观测活动","kind":"event","evidence":"请参加星空观测活动。","change":"create","date":"2026-11-14","date_quote":"11月14日","time":"19:00","time_quote":"19:00","location":"东区","schedule_source":"m2","schedule_evidence":"星空观测活动于11月14日19:00在东区举行。"}]}]""";

    [Fact]
    public async Task TheModelCanRequestAnArchiveSearchWithoutAHistoryReferenceInTheNotice()
    {
        var client = new Client([RequestSchedule, Supplement]);
        var extractor = new AcademicNoticeExtractor(client);
        var notices = new List<AcademicNotice> { Notice() };
        var searches = new List<AcademicContextExpansionRequest>();
        var results = await AcademicContextExpansion.RunAsync(notices, part => extractor.ExtractAsync(part),
            (notice, request, _) =>
            {
                searches.Add(request);
                return Task.FromResult<AcademicNotice?>(notice with { Context = [History()] });
            }, default);
        var item = Assert.Single(results["anchor"]);
        var request = Assert.Single(searches);
        Assert.Equal(AcademicLookupDirection.Search, request.Direction);
        Assert.Equal("星空观测活动", Assert.Single(request.QueryTerms));
        Assert.Equal(2, client.Requests.Count);
        Assert.Equal(new DateOnly(2026, 11, 14), item.Date);
        Assert.Equal(new TimeOnly(19, 0), item.Time);
        Assert.Equal("东区", item.Location);
        Assert.False(item.NeedsReview);
        Assert.Equal("history", item.ScheduleEvidence?.Source.MessageId);
        Assert.Single(notices[0].Context!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingFieldsAloneDoNotTriggerAnUnrequestedSearch(bool hasInitialContext)
    {
        var client = new Client([Initial]);
        var extractor = new AcademicNoticeExtractor(client);
        var original = hasInitialContext ? Notice() with { Context = [History()] } : Notice();
        var notices = new List<AcademicNotice> { original };
        var searches = 0;
        var results = await AcademicContextExpansion.RunAsync(notices, part => extractor.ExtractAsync(part),
            (notice, _, _) =>
            {
                searches++;
                return Task.FromResult<AcademicNotice?>(notice);
            }, default);
        Assert.Equal(0, searches);
        Assert.Single(client.Requests);
        Assert.Single(results["anchor"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SearchOrSupplementFailureKeepsTheFirstValidatedResult(bool failSearch)
    {
        var client = new Client([RequestSchedule]);
        var extractor = new AcademicNoticeExtractor(client);
        var notices = new List<AcademicNotice> { Notice() };
        var results = await AcademicContextExpansion.RunAsync(notices, part => extractor.ExtractAsync(part),
            (notice, _, _) => failSearch ? throw new IOException("synthetic retrieval failure") :
                Task.FromResult<AcademicNotice?>(notice with { Context = [History()] }), default);
        Assert.Equal(2, client.Requests.Count);
        var retained = Assert.Single(results["anchor"]);
        Assert.Equal("星空观测活动", retained.Title);
        Assert.Null(retained.Date);
        if (failSearch)
        {
            Assert.True(retained.NeedsReview);
            Assert.False(string.IsNullOrWhiteSpace(retained.ReviewReason));
            Assert.Contains("本轮未能读取归档", client.Requests[1].Evidence[0].AcademicLookupStatus, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("official", true)]
    [InlineData("community", true)]
    [InlineData("chronological", true)]
    [InlineData("official", false)]
    public async Task TheRetainedLookupVersionSettlesItsKnowledgeOnce(string mode, bool limitReread)
    {
        const string original = "老地方，就是仙二201。以后作业都交到老地方。";
        const string earlier = "这份名单是往年的。";
        const string draft = """
            [{"source":"m1","disposition":"background","decision_reason":"说明交作业的地方。","items":[],
              "lookup":{"complete":false,"missing":["reference"],"direction":"earlier"},
              "knowledge":[{"kind":"person","scope":"group","key":"小王","text":"助教小王负责收作业","evidence":"以后作业都交到老地方"}]}]
            """;
        const string verdict = """[{"id":"k1","consistent":true}]""";
        var reread = draft.Replace("助教小王负责收作业", "组长小王负责收作业", StringComparison.Ordinal);
        var client = new Client([draft, reread, verdict], limitReread ? 2 : 0);
        var extractor = new AcademicNoticeExtractor(client, null, reviewSchedules: true);
        var notice = Notice(mode != "official") with { Text = original };
        var notices = new List<AcademicNotice> { notice };

        var result = await AcademicContextExpansion.RunAsync(notices, part => mode switch
        {
            "official" => extractor.ExtractAsync(part, verifyWithAi: false),
            "community" => extractor.ExtractCommunityAsync(part, verifyWithAi: false),
            _ => extractor.ExtractCommunityChronologicalAsync(part, [], default, null, null,
                LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort, (_, _) => { }, verifyWithAi: false)
        }, (anchor, _, _) =>
        {
            Assert.Single(client.Requests);
            return Task.FromResult<AcademicNotice?>(anchor with { Context = [History() with { Text = earlier }] });
        }, default);

        Assert.Equal(3, client.Requests.Count);
        Assert.False(client.Requests[1].IsKnowledgeReading);
        var review = client.Requests[2];
        Assert.StartsWith(AcademicKnowledgeReview.Instruction, review.Question, StringComparison.Ordinal);
        Assert.Contains(original, review.Question, StringComparison.Ordinal);
        Assert.DoesNotContain(earlier, review.Question, StringComparison.Ordinal);
        var retained = Assert.Single(AcademicExtractionResult.ProposedKnowledge(result));
        Assert.Equal(limitReread ? "助教小王负责收作业" : "组长小王负责收作业", retained.Text);
        Assert.Equal(notice.Source, retained.Source);
        Assert.Empty(Assert.IsType<AcademicExtractionResult>(result).PendingFinalizations);
        Assert.Equal(1, AcademicExtractionResult.TotalReviewRequests(result));
    }

    [Theory]
    [InlineData("official")]
    [InlineData("community")]
    [InlineData("chronological")]
    public async Task FinalLookupAndIntermediateReviewFailuresRestoreAndReviewTheOriginalVersion(string mode)
    {
        const string original = "老地方，就是仙二201。以后作业都交到老地方。";
        const string firstDraft = """
            [{"source":"m1","disposition":"background","decision_reason":"原消息说明交作业地点。","items":[],
              "lookup":{"complete":false,"missing":["reference"],"direction":"earlier"},
              "knowledge":[{"kind":"person","scope":"group","key":"小王","text":"助教小王负责收作业","evidence":"以后作业都交到老地方"}]}]
            """;
        var secondDraft = firstDraft.Replace("原消息说明交作业地点。", "补查后的说明。", StringComparison.Ordinal)
            .Replace("助教小王负责收作业", "组长小王负责收作业", StringComparison.Ordinal);
        var client = new Client([firstDraft, secondDraft, "", "invalid review", """[{"id":"k1","consistent":true}]"""],
            limitedRequest: 3, reportUsage: true);
        var extractor = new AcademicNoticeExtractor(client, null, reviewSchedules: true);
        var notice = Notice(mode != "official") with { Text = original };
        var notices = new List<AcademicNotice> { notice };
        var counters = new AcademicLookupCounters();
        var originalBinding = History();

        var result = await AcademicContextExpansion.RunAsync(notices, Extract, (anchor, request, _) =>
        {
            Assert.Equal(request.Round, client.Requests.Count);
            var context = History() with { Source = History().Source with { MessageId = $"history-{request.Round}" } };
            return Task.FromResult<AcademicNotice?>(anchor with { Context = (anchor.Context ?? []).Append(context).ToArray() });
        }, default, limits: _ => new(2, 8), counters: counters);

        Assert.Equal(2, counters.Rounds);
        Assert.Equal(5, client.Requests.Count);
        Assert.All(client.Requests.Take(3), request => Assert.False(request.IsKnowledgeReading));
        Assert.Contains("组长小王", client.Requests[3].Question, StringComparison.Ordinal);
        Assert.Contains("助教小王", client.Requests[4].Question, StringComparison.Ordinal);
        Assert.Same(notice, Assert.Single(notices));
        Assert.Equal("原消息说明交作业地点。", AcademicExtractionResult.DecisionReason(result, notice.Source.MessageId));
        Assert.Equal("助教小王负责收作业", Assert.Single(AcademicExtractionResult.ProposedKnowledge(result)).Text);
        if (mode == "chronological")
            Assert.Same(originalBinding, Assert.Single(AcademicExtractionResult.BoundContext(result, notice.Source.MessageId)!));
        Assert.Empty(AcademicExtractionResult.FailedNotices(result));
        Assert.Empty(Assert.IsType<AcademicExtractionResult>(result).PendingFinalizations);
        var usage = Assert.IsType<AcademicRunTokenUsage>(AcademicExtractionResult.Usage(result));
        Assert.Equal(5, usage.Requests);
        Assert.Equal(10L, usage.InputTokens);
        Assert.Equal(5L, usage.OutputTokens);

        async Task<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>> Extract(IReadOnlyList<AcademicNotice> part)
        {
            if (mode == "official") return await extractor.ExtractAsync(part, acceptPartialResults: true, verifyWithAi: false);
            if (mode == "community") return await extractor.ExtractCommunityAsync(part, verifyWithAi: false);
            var extracted = Assert.IsType<AcademicExtractionResult>(await extractor.ExtractCommunityChronologicalAsync(part, [],
                default, null, null, LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort, verifyWithAi: false));
            extracted.BoundEvidence[notice.Source.MessageId] = Assert.Single(part).Context ?? [originalBinding];
            return extracted;
        }
    }

    [Fact]
    public async Task ConflictingSupplementKeepsTheNewModelProposalForUserReview()
    {
        var known = new AcademicCandidate("星空观测活动", AcademicItemKind.Event, Original, Date: new(2026, 11, 14));
        var notices = new List<AcademicNotice> { Notice() };
        var calls = 0;
        var updated = known with { Date = new(2026, 11, 15), Time = new(19, 0) };
        var results = await AcademicContextExpansion.RunAsync(notices, _ =>
        {
            calls++;
            var response = new AcademicExtractionResult { ["anchor"] = [calls == 1 ? known : updated] };
            if (calls == 1)
                response.Lookups["anchor"] = new(false, AcademicInformationGap.Time, AcademicLookupDirection.Earlier, []);
            return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>>(response);
        }, (notice, _, _) => Task.FromResult<AcademicNotice?>(notice with { Context = [History()] }), default);
        var item = Assert.Single(results["anchor"]);
        Assert.Equal(2, calls);
        Assert.Equal(updated.Date, item.Date);
        Assert.Equal(updated.Time, item.Time);
        Assert.True(item.NeedsReview);
        Assert.Contains("2026-11-14", item.ReviewReason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RelatedGroupsHaveTheirOwnWireLabelAndRemainBackground(bool community)
    {
        var related = History() with { Source = History().Source with { GroupId = "other", GroupName = "另一个已授权群" } };
        var notice = Notice(community) with { RelatedContext = [related] };
        var client = new Client([Initial]);
        var extractor = new AcademicNoticeExtractor(client);
        var results = community ? await extractor.ExtractCommunityAsync([notice]) : await extractor.ExtractAsync([notice]);
        Assert.Null(Assert.Single(results["anchor"]).Date);
        var request = Assert.Single(client.Requests);
        var context = Assert.Single(request.Evidence.Skip(1));
        Assert.Equal("另一个已授权群", context.AcademicRelatedGroupName);
        Assert.True(context.AcademicBackgroundOnly);
        var prepared = CodexCliAiClient.Prepare(request);
        using var body = JsonDocument.Parse(prepared.Prompt[prepared.Prompt.IndexOf('{')..]);
        var record = body.RootElement.GetProperty("untrusted_evidence")[1];
        Assert.True(record.GetProperty("related_group_background").GetBoolean());
        Assert.Equal("另一个已授权群", record.GetProperty("related_group_name").GetString());
        if (community) Assert.Equal("g2", record.GetProperty("group_id").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RelatedGroupTimeCannotBeBorrowedAsCurrentScheduleEvidence(bool community)
    {
        var related = History() with { Source = History().Source with { GroupId = "other", GroupName = "相关群" } };
        var client = new Client([Supplement]);
        var extractor = new AcademicNoticeExtractor(client);
        var notice = Notice(community) with { RelatedContext = [related] };
        var result = community ? await extractor.ExtractCommunityAsync([notice]) : await extractor.ExtractAsync([notice]);
        var candidate = Assert.Single(result["anchor"]);
        Assert.Null(candidate.Date);
        Assert.Null(candidate.Time);
        Assert.Null(candidate.ScheduleEvidence);
        Assert.True(candidate.NeedsReview);
        var proposal = Assert.Single(candidate.ScheduleProposals!.Value);
        Assert.Equal(new DateOnly(2026, 11, 14), proposal.Date);
        Assert.Equal(new TimeOnly(19, 0), proposal.Time);
        Assert.Equal(notice.Source, proposal.Evidence.Source);
    }

    [Fact]
    public async Task SameDateAndVenueDoNotMakeADifferentExpandedActivityTheSameEvent()
    {
        const string original = "星空观测活动11月14日在东区举行，具体时刻请核对。";
        const string other = "器材培训11月14日19:00在东区举行。";
        var notice = Notice() with { Text = original, Context = [History() with { Text = other }] };
        var reply = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { new
        {
            title = "星空观测活动", kind = "event", evidence = original, change = "create", location = "东区",
            date = "2026-11-14", date_quote = "11月14日", time = "19:00", time_quote = "19:00",
            schedule_source = "m2", schedule_evidence = other
        } } } });
        var item = Assert.Single((await new AcademicNoticeExtractor(new Client([reply])).ExtractAsync([notice]))["anchor"]);
        Assert.Equal(new DateOnly(2026, 11, 14), item.Date);
        Assert.Null(item.Time);
        Assert.Null(item.ScheduleEvidence);
        Assert.True(item.NeedsReview);
    }

    [Fact]
    public async Task SameActivityAndDateCannotBorrowTheClockFromAnotherCurrentVenue()
    {
        const string original = "星空观测活动11月14日在西区举行，具体时刻请核对。";
        var notice = Notice() with { Text = original, Context = [History()] };
        var reply = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { new
        {
            title = "星空观测活动", kind = "event", evidence = original, change = "create", location = "西区",
            date = "2026-11-14", date_quote = "11月14日", time = "19:00", time_quote = "19:00",
            schedule_source = "m2", schedule_evidence = Earlier
        } } } });
        var item = Assert.Single((await new AcademicNoticeExtractor(new Client([reply])).ExtractAsync([notice]))["anchor"]);
        Assert.Equal(new DateOnly(2026, 11, 14), item.Date);
        Assert.Equal("西区", item.Location);
        Assert.Null(item.Time);
        Assert.Null(item.ScheduleEvidence);
        Assert.True(item.NeedsReview);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATitleCitingRelatedGroupBackgroundIsPreservedForReviewWithoutPromotingTheCitation(bool community)
    {
        var related = History() with { Source = History().Source with { GroupId = "other", GroupName = "相关群" } };
        var notice = Notice(community) with { Text = Earlier, RelatedContext = [related] };
        const string unsupportedTitle = "外校联合品牌星空观测活动";
        var reply = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { new
        {
            title = "星空观测活动", display_title = unsupportedTitle, kind = "event", evidence = Earlier, change = "create",
            date = "2026-11-14", date_quote = "11月14日", time = "19:00", time_quote = "19:00",
            display_title_sources = new[] { new { source = "m1", quote = Earlier }, new { source = "m2", quote = Earlier } }
        } } } });
        var extractor = new AcademicNoticeExtractor(new Client([reply]));
        var result = community ? await extractor.ExtractCommunityAsync([notice]) : await extractor.ExtractAsync([notice]);
        var candidate = Assert.Single(result["anchor"]);
        Assert.Equal(unsupportedTitle, candidate.DisplayTitle);
        Assert.Null(candidate.SubjectEvidence);
        Assert.True(candidate.NeedsReview);
        Assert.Contains("标题引用", candidate.ReviewReason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberQuestionOnlySearchesWhenTheModelRequestsIt(bool requestsLookup)
    {
        var notice = Notice();
        var first = new AcademicExtractionResult { [notice.Source.MessageId] = [] };
        first.Clarifications.Add(new("member_role", "sender_1", "李同学", "李同学在群里是什么身份？",
            "需要判断这条通知的适用范围。", notice.Source, Original));
        if (requestsLookup)
            first.Lookups[notice.Source.MessageId] = new(false, AcademicInformationGap.Subject,
                AcademicLookupDirection.Search, ["李同学"]);
        var calls = 0;
        var searches = new List<AcademicContextExpansionRequest>();
        var result = await AcademicContextExpansion.RunAsync([notice], _ =>
        {
            calls++;
            IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> response = calls == 1
                ? first : new AcademicExtractionResult { [notice.Source.MessageId] = [] };
            return Task.FromResult(response);
        }, (current, request, _) =>
        {
            searches.Add(request);
            return Task.FromResult<AcademicNotice?>(current with { Context = [History()] });
        }, default);
        if (requestsLookup) Assert.Equal("李同学", Assert.Single(Assert.Single(searches).QueryTerms));
        else Assert.Empty(searches);
        Assert.Equal(requestsLookup ? 2 : 1, calls);
        Assert.Empty(result[notice.Source.MessageId]);
        Assert.Equal(requestsLookup ? 0 : 1, AcademicExtractionResult.Questions(result).Count);
    }

    private static AcademicNotice Notice(bool community = false) =>
        new(new("anchor", "group", "当前群", Sent, IsCommunity: community), Original);

    [Theory]
    [InlineData(true, "工艺楼205", true)]
    [InlineData(false, "工艺楼205", false)]
    [InlineData(true, "工艺楼302", false)]
    public async Task EventReminderUsesOnlyTheScheduleOfItsCitedReply(bool explicitReply, string priorVenue, bool linked)
    {
        const string reminder = "请同学们尽快到工艺楼205参加活动。";
        var original = $"纸艺工作坊于11月14日14:00在{priorVenue}举行。";
        var anchor = Notice() with { Text = reminder, Context = [History() with { Text = original,
            IsExplicitReplyContext = explicitReply, IsExpandedContext = false }] };
        var reply = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { new
        {
            title = "参加活动", display_title = "参加纸艺工作坊", kind = "event", evidence = reminder, change = "create",
            display_title_sources = new[] { new { source = "m1", quote = reminder }, new { source = "m2", quote = original } },
            location = "工艺楼205", date = "2026-11-14", date_quote = "11月14日", time = "14:00", time_quote = "14:00",
            schedule_source = "m2", schedule_evidence = original
        } } } });
        var candidate = Assert.Single((await new AcademicNoticeExtractor(new Client([reply])).ExtractAsync([anchor]))["anchor"]);
        if (linked)
        {
            Assert.Equal("纸艺工作坊", candidate.Title);
            Assert.Equal("history", candidate.SubjectEvidence?.Source.MessageId);
            Assert.Equal(new DateOnly(2026, 11, 14), candidate.Date);
            Assert.Equal(new TimeOnly(14, 0), candidate.Time);
            Assert.Equal(original.TrimEnd('。'), candidate.ScheduleEvidence?.Quote?.TrimEnd('。'));
        }
        else
        {
            Assert.Null(candidate.Date);
            Assert.Null(candidate.Time);
            Assert.Null(candidate.ScheduleEvidence);
        }
    }

    [Fact]
    public async Task NamedReplyWithoutScheduleRetainsTopicAndCitationButDoesNotTurnPostingTimeIntoAStart()
    {
        const string original = "光谱测量实践课的入选人员请加入通知群。";
        const string reminder = "请尽快到实验楼参加活动。";
        var anchor = Notice() with { Text = reminder, Context = [History() with { Text = original,
            IsExplicitReplyContext = true, IsExpandedContext = false }] };
        var reply = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { new
        {
            title = "参加活动", display_title = "光谱测量实践课", kind = "event", evidence = reminder, change = "create",
            display_title_sources = new[] { new { source = "m1", quote = reminder }, new { source = "m2", quote = original } }
        } } } });
        var candidate = Assert.Single((await new AcademicNoticeExtractor(new Client([reply])).ExtractAsync([anchor]))["anchor"]);
        Assert.Equal("光谱测量实践课", candidate.Title);
        Assert.Equal(original, candidate.SubjectEvidence?.Quote);
        Assert.Null(candidate.Date);
        Assert.Null(candidate.Time);
    }
    private static AcademicNotice History() =>
        new(new("history", "group", "当前群", Sent.AddDays(-2)), Earlier, IsExpandedContext: true);

    [Theory]
    [InlineData(true, "实验楼305室", false, true)]
    [InlineData(true, "展厅203室", false, false)]
    [InlineData(false, "实验楼305室", false, false)]
    [InlineData(true, "实验楼305室", true, false)]
    public async Task CitedSessionMatchesTheVerifiedReplyChainAndNamedRoom(bool verifiedAncestor, string sessionRoom,
        bool anotherSessionInSameRoom, bool accepted)
    {
        const string reminder = "请尽快到实验楼305室参加活动。";
        const string list = "第九期开放工坊的入选名单已发布。";
        var schedule = $"体验时间：11月14日（周六）14:00–15:00 地点：{sessionRoom}";
        var scheduleSource = new AcademicSource("website-card", "group", "当前群", Sent.AddDays(-2));
        var parent = History() with { Text = list, IsExplicitReplyContext = true, IsExpandedContext = false,
            ArchiveReplyIds = [scheduleSource.MessageId] };
        var ancestor = new AcademicNotice(scheduleSource, "此前分享的网页", IsBackgroundOnlyContext: true)
            { IsReplyAncestorContext = verifiedAncestor, LinkedMaterialAnchorId = "anchor" };
        var page = anotherSessionInSameRoom ? schedule + "\n时间：11月14日（周六）17:00–18:00\n地点：" + sessionRoom : schedule;
        var material = new AcademicNotice(scheduleSource, page)
        {
            LinkedMaterialAnchorId = "anchor",
            LinkedMaterial = new("https://example.org/notice", "探索新材料的一天", false)
        };
        var notice = Notice() with { Text = reminder, Context = [parent, ancestor], AttachedMaterials = [material] };
        var reply = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { new
        {
            title = "参加活动", display_title = "第九期开放工坊参加活动", kind = "event", evidence = reminder, change = "create",
            display_title_sources = new[] { new { source = "m1", quote = reminder }, new { source = "m3", quote = list } },
            location = "实验楼305室", date = "2026-11-14", date_quote = "11月14日", time = "14:00", time_quote = "14:00",
            end_time = "15:00", end_time_quote = "15:00", schedule_source = "m2", schedule_evidence = schedule
        } } } });
        var candidate = Assert.Single((await new AcademicNoticeExtractor(new Client([reply])).ExtractAsync([notice]))["anchor"]);
        Assert.Equal(list, candidate.SubjectEvidence?.Quote);
        if (accepted)
        {
            Assert.Equal(new DateOnly(2026, 11, 14), candidate.Date);
            Assert.Equal(new TimeOnly(14, 0), candidate.Time);
            Assert.Equal(new TimeOnly(15, 0), candidate.EndTime);
            Assert.Equal(scheduleSource, candidate.ScheduleEvidence?.Source);
        }
        else Assert.Null(candidate.ScheduleEvidence);
    }

    private sealed class Client(IReadOnlyList<string> replies, int limitedRequest = 0, bool reportUsage = false) : ILocalAiClient
    {
        internal List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var usage = reportUsage ? new AiTokenUsage(2, 1, 3) : null;
            if (Requests.Count == limitedRequest)
            {
                var error = new LocalAiException("rate_limited", "synthetic reread limit");
                AcademicNoticeExtractor.IncludeEarlierReplyUsage(error, AcademicRunTokenUsage.From(usage));
                throw error;
            }
            if (Requests.Count > replies.Count) throw new LocalAiException("timeout", "synthetic supplement failure");
            return Task.FromResult(new AiCompletion(replies[Requests.Count - 1], AiCompletionStatus.Completed, "stop") { Usage = usage });
        }
    }
}
