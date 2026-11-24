using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicNoticeLinkedMaterialsTests
{
    private const string Title = "校园无障碍讲座";
    private const string NoticeQuote = Title + "报名开放，请于11月17日17:00前提交报名表。";
    private const string PosterQuote = "讲座时间：2026年11月20日18:30–20:00";
    private const string ArticleUrl = "https://example.com/notice";
    private const string PosterUrl = "https://static.example.com/poster.png";
    private static readonly DateTimeOffset Sent = new(2026, 11, 16, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task WebReaderFollowsOnlyAnEnabledVerifiedReplyChain(bool enabled, bool hasChain, bool expected)
    {
        var handler = new Fixture();
        using var http = new HttpClient(handler);
        var reader = new AcademicNoticeMaterialReader(new PublicWebService(http), (_, _) => Task.FromResult<string?>(PosterQuote));
        var parent = new AcademicNotice(new("parent", "group", "通知群", Sent.AddDays(-1)), "入选名单见附件。",
            IsExplicitReplyContext: true) { ArchiveReplyIds = hasChain ? ["original"] : ["other"] };
        var ancestor = new AcademicNotice(new("original", "group", "通知群", Sent.AddDays(-2)), "网页卡片",
            IsBackgroundOnlyContext: true)
        { LinkedUrls = [ArticleUrl], IsReplyAncestorContext = true, LinkedMaterialAnchorId = "reminder" };
        var reminder = new AcademicNotice(new("reminder", "group", "通知群", Sent), "请准时到场。", Context: [parent, ancestor])
        { ReadsWebLinks = enabled };

        var result = await reader.ReadBatchAsync([reminder], default);
        if (expected)
        {
            Assert.Contains(ArticleUrl, handler.Calls);
            Assert.All(result["reminder"], material => Assert.Equal(ancestor.Source, material.Source));
        }
        else
        {
            Assert.Empty(handler.Calls);
            Assert.Empty(result);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SavedComparisonReachesEveryAcademicModeWithoutGrantingUpdateAuthority(int mode)
    {
        var notice = new AcademicNotice(new("notice", "group", "校园通知", Sent, IsCommunity: mode != 0), NoticeQuote)
        {
            SavedItemsForComparison = [new(Title, AcademicItemKind.Task, null, "本科生", AcademicDateRole.Deadline,
                new(2026, 11, 17), new(17, 0), null, null, null, Title,
                new(new(2026, 11, 20), new(18, 30), new(20, 0), null), true, false)]
        };
        var model = new Model(request =>
        {
            using var json = JsonDocument.Parse(AcademicExtractionWire.BuildUserContent(request, new()));
            var row = Assert.Single(json.RootElement.GetProperty("saved_items_for_comparison").EnumerateArray());
            Assert.Equal(Title, row.GetProperty("title").GetString());
            Assert.Equal("task", row.GetProperty("kind").GetString());
            Assert.Equal("2026-11-17", row.GetProperty("date").GetString());
            Assert.Equal("17:00", row.GetProperty("time").GetString());
            Assert.True(row.GetProperty("has_sessions").GetBoolean());
            Assert.False(row.TryGetProperty("audience", out _));
            Assert.False(row.TryGetProperty("session", out _));
            Assert.False(row.TryGetProperty("source_message_id", out _));
            Assert.False(row.TryGetProperty("target_item", out _));
            Assert.Empty(request.AcademicExistingItems);
            return """[{"source":"m1","items":[]}]""";
        });
        var extractor = new AcademicNoticeExtractor(model);
        var result = mode switch
        {
            0 => await extractor.ExtractAsync([notice]),
            1 => await extractor.ExtractCommunityAsync([notice]),
            _ => await extractor.ExtractCommunityChronologicalAsync([notice], [], default, null, null,
                LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort, (_, _) => { })
        };
        Assert.Empty(result[notice.Source.MessageId]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TheSameNoticeOnlyGetsItsSessionTimeWhenThePosterIsRead(bool chronological, bool followUp)
    {
        var text = followUp ? NoticeQuote + "活动详情请参考推送。" : NoticeQuote;
        var share = new AcademicNotice(new("share", "group", "校园通知", Sent.AddSeconds(16), "publisher", chronological), Title)
        {
            LinkedMaterialAnchorId = "notice", IsMaterialOnlyMessage = true, LinkedUrls = [ArticleUrl]
        };
        var notice = new AcademicNotice(new("notice", "group", "校园通知", Sent, "publisher", chronological), text,
            Context: followUp && !chronological ? [share] : null)
        {
            LinkedUrls = followUp ? [] : [ArticleUrl]
        };
        using var network = new Fixture();
        using var client = new HttpClient(network);
        var model = new Model(request =>
        {
            using var json = JsonDocument.Parse(AcademicExtractionWire.BuildUserContent(request, new()));
            var evidence = json.RootElement.GetProperty("untrusted_evidence").EnumerateArray().ToArray();
            Assert.Equal(text, evidence[0].GetProperty("text").GetString());
            var poster = evidence.SingleOrDefault(item => item.TryGetProperty("material_type", out var type) &&
                type.GetString() == "web_image_ocr" && item.GetProperty("material_read").GetBoolean());
            if (poster.ValueKind != JsonValueKind.Undefined)
            {
                Assert.Equal("m1", poster.GetProperty("notice_message_id").GetString());
                Assert.Equal("linked_material", poster.GetProperty("kind").GetString());
                Assert.Equal(PosterQuote, poster.GetProperty("text").GetString());
            }
            var item = new Dictionary<string, object?>
            {
                ["title"] = Title, ["kind"] = "event", ["change"] = "create", ["evidence"] = NoticeQuote
            };
            if (poster.ValueKind != JsonValueKind.Undefined)
            {
                item["schedule_source"] = poster.GetProperty("message_id").GetString();
                item["schedule_evidence"] = PosterQuote;
                item["date"] = "2026-11-20";
                item["date_quote"] = "2026年11月20日";
                item["time"] = "18:30";
                item["end_time"] = "20:00";
            }
            return JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { item } } });
        });
        var baseline = await Extract(new AcademicNoticeExtractor(model), (_, _) => { });
        Assert.Null(baseline.ScheduleEvidence);
        Assert.Null(baseline.Time);

        var materialReader = new AcademicNoticeMaterialReader(new PublicWebService(client), (bytes, _) =>
        {
            Assert.Equal(new byte[] { 1, 8, 3, 0 }, bytes);
            return Task.FromResult<string?>("讲 座 时 间：2026 年 11 月 20 日 18 : 30–20 : 00");
        });
        var bindings = new List<AcademicNotice>();
        var enriched = await Extract(new AcademicNoticeExtractor(model, materialReader), (_, bound) => bindings.AddRange(bound));
        Assert.Equal(NoticeQuote, enriched.Evidence);
        Assert.Equal(new DateOnly(2026, 11, 20), enriched.Date);
        Assert.Equal(new TimeOnly(18, 30), enriched.Time);
        Assert.Equal(new TimeOnly(20, 0), enriched.EndTime);
        Assert.Equal(PosterQuote, enriched.ScheduleEvidence?.Quote);
        Assert.Equal(followUp ? share.Source : notice.Source, enriched.ScheduleEvidence?.Source);
        Assert.Equal(new AcademicLinkedScheduleMaterial(PosterUrl, Title + " · 官方详情", true),
            enriched.ScheduleEvidence?.LinkedMaterial);
        if (chronological) Assert.Contains(bindings, material => material.LinkedMaterial?.IsImage == true);
        Assert.Equal(new[] { ArticleUrl, PosterUrl }, network.Calls);

        async Task<AcademicCandidate> Extract(AcademicNoticeExtractor extractor, Action<string, IReadOnlyList<AcademicNotice>> attach)
        {
            var result = chronological
                ? await extractor.ExtractCommunityChronologicalAsync([notice], followUp ? [share] : [], default, null, null,
                    LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort, attach)
                : await extractor.ExtractAsync([notice]);
            return Assert.Single(result["notice"]);
        }
    }

    [Fact]
    public async Task AnUnreadPosterIsExplicitAndCannotBecomeScheduleEvidence()
    {
        using var network = new Fixture { DenyPoster = true };
        using var client = new HttpClient(network);
        var materialReader = new AcademicNoticeMaterialReader(new PublicWebService(client),
            (_, _) => throw new InvalidOperationException("OCR should only run on downloaded pictures."));
        var notice = new AcademicNotice(new("notice", "group", "校园通知", Sent), NoticeQuote + " 原文 " + ArticleUrl);
        var model = new Model(request =>
        {
            using var json = JsonDocument.Parse(AcademicExtractionWire.BuildUserContent(request, new()));
            var poster = json.RootElement.GetProperty("untrusted_evidence").EnumerateArray().Single(item =>
                item.TryGetProperty("material_type", out var type) && type.GetString() == "web_image_ocr");
            Assert.False(poster.GetProperty("material_read").GetBoolean());
            return JsonSerializer.Serialize(new[] { new { source = "m1", items = new[]
            {
                new { title = Title, kind = "event", change = "create", evidence = NoticeQuote,
                    schedule_source = poster.GetProperty("message_id").GetString(), schedule_evidence = PosterQuote,
                    date = "2026-11-20", time = "18:30" }
            } } });
        });

        var results = await new AcademicNoticeExtractor(model, materialReader).ExtractAsync([notice]);
        var candidate = Assert.Single(results["notice"]);
        Assert.Null(candidate.Time);
        Assert.Null(candidate.ScheduleEvidence);
        Assert.True(candidate.NeedsReview);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RegistrationKeepsTheDeadlineAndOnlyAProvenSession(bool chronological, bool inventTime)
    {
        using var network = new Fixture();
        using var client = new HttpClient(network);
        var reader = new AcademicNoticeMaterialReader(new PublicWebService(client),
            (_, _) => Task.FromResult<string?>(PosterQuote));
        var notice = new AcademicNotice(new("notice", "group", "校园通知", Sent, IsCommunity: chronological), NoticeQuote)
        {
            LinkedUrls = [ArticleUrl]
        };
        var model = new Model(request =>
        {
            using var json = JsonDocument.Parse(AcademicExtractionWire.BuildUserContent(request, new()));
            var poster = json.RootElement.GetProperty("untrusted_evidence").EnumerateArray().Single(item =>
                item.TryGetProperty("material_type", out var material) && material.GetString() == "web_image_ocr");
            return JsonSerializer.Serialize(new[] { new { source = "m1", items = new[]
            {
                new { title = Title, kind = "task", change = "create", evidence = NoticeQuote,
                    date_role = "deadline", date = "2026-11-17", date_quote = "11月17日", time = "17:00", time_quote = "17:00",
                    registration = new { activity_title = Title, session = new
                    {
                        date = "2026-11-20", date_quote = "2026年11月20日", time = inventTime ? "18:00" : "18:30", time_quote = "18:30",
                        end_time = "20:00", end_time_quote = "20:00", schedule_source = poster.GetProperty("message_id").GetString(),
                        schedule_evidence = PosterQuote
                    } }
                }
            }, questions = new[] { new { topic = "participation", subject = Title, question = "你准备参加吗？",
                reason = "决定是否报名。", evidence = NoticeQuote } } } });
        });
        var extractor = new AcademicNoticeExtractor(model, reader);
        var result = chronological
            ? await extractor.ExtractCommunityChronologicalAsync([notice], [], default, null, null,
                LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort, (_, _) => { })
            : await extractor.ExtractAsync([notice]);

        var candidate = Assert.Single(result[notice.Source.MessageId]);
        Assert.Equal(AcademicDateRole.Deadline, candidate.DateRole);
        Assert.Equal(new DateOnly(2026, 11, 17), candidate.Date);
        Assert.Equal(new TimeOnly(17, 0), candidate.Time);
        Assert.Empty(AcademicExtractionResult.Questions(result));
        var registration = Assert.IsType<AcademicRegistration>(candidate.Registration);
        Assert.Equal(Title, registration.ActivityTitle);
        if (inventTime) Assert.Null(registration.Session);
        else
        {
            var session = Assert.IsType<AcademicRegistrationSession>(registration.Session);
            Assert.Equal(new DateOnly(2026, 11, 20), session.Date);
            Assert.Equal(new TimeOnly(18, 30), session.Time);
            Assert.Equal(new TimeOnly(20, 0), session.EndTime);
            Assert.Equal(PosterUrl, session.Evidence.LinkedMaterial?.Url);
        }
    }

    [Fact]
    public async Task OneSignupRetainsTwoSessionsCorroboratedByTheirOwnArticles()
    {
        const string first = "校园星图工坊";
        const string second = "声音档案讲座";
        const string combined = first + "和" + second;
        const string noticeText = combined + "统一报名，感兴趣的同学请于11月17日17:00前提交报名表。";
        const string firstTime = "校园星图工坊活动时间：2026年11月19日16:10–17:30，地点：教学楼301。";
        const string secondTime = "声音档案讲座活动时间：2026年11月19日17:30–18:30，地点：科学楼211。";
        using var client = new HttpClient(new RelatedArticles(firstTime, secondTime));
        var reader = new AcademicNoticeMaterialReader(new PublicWebService(client), (_, _) => Task.FromResult<string?>(null));
        var notice = new AcademicNotice(new("notice", "group", "校园通知", Sent), noticeText)
        {
            LinkedUrls = ["https://example.com/first", "https://example.com/second"]
        };
        var model = new Model(request =>
        {
            var evidence = request.Evidence.Where(source => source.AcademicLinkedMaterial is not null).ToArray();
            Assert.Equal(2, evidence.Length);
            return JsonSerializer.Serialize(new[] { new { source = "m1", items = new[]
            {
                new { title = combined, kind = "task", change = "create", evidence = noticeText,
                    date_role = "deadline", date = "2026-11-17", date_quote = "11月17日", time = "17:00", time_quote = "17:00",
                    registration = new { activity_title = combined, sessions = new[]
                    {
                        Session(first, firstTime, "16:10", "17:30", "教学楼301"),
                        Session(second, secondTime, "17:30", "18:30", "科学楼211")
                    } }
                }
            } } });

            object Session(string title, string quote, string time, string end, string location) => new
            {
                title, notice_topic = title, date = "2026-11-19", date_quote = "2026年11月19日", time, time_quote = time,
                end_time = end, end_time_quote = end, location,
                schedule_source = evidence.Single(item => item.Text.Contains(quote, StringComparison.Ordinal)).MessageId,
                schedule_evidence = quote
            };
        });
        var results = await new AcademicNoticeExtractor(model, reader).ExtractAsync([notice]);
        var item = Assert.Single(results[notice.Source.MessageId]);
        Assert.Equal(new TimeOnly(17, 0), item.Time);
        var sessions = Assert.IsType<AcademicRegistration>(item.Registration).GetSessions();
        Assert.Collection(sessions,
            session => { Assert.Equal(first, session.Title); Assert.Equal(new TimeOnly(16, 10), session.Time); Assert.Equal("教学楼301", session.Location); },
            session => { Assert.Equal(second, session.Title); Assert.Equal(new TimeOnly(17, 30), session.Time); Assert.Equal("科学楼211", session.Location); });
    }

    private sealed class RelatedArticles(string first, string second) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<div id='js_content'>" +
                    (request.RequestUri!.AbsolutePath == "/first" ? first : second) + "</div>", Encoding.UTF8, "text/html")
            });
    }

    private sealed class Model(Func<AiRequest, string> response) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            CodexCliAiClient.Prepare(request);
            return Task.FromResult(new AiCompletion(response(request), AiCompletionStatus.Completed, "stop"));
        }
    }

    private sealed class Fixture : HttpMessageHandler
    {
        internal bool DenyPoster { get; init; }
        internal ConcurrentQueue<string> Calls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Calls.Enqueue(url);
            if (url == ArticleUrl)
            {
                var content = new StringContent($$"""
                    <head><title>{{Title}} · 官方详情</title></head><body>
                    <img src="https://side.example.com/unrelated.png">
                    <div id="js_content"><p>活动详情请见海报</p><div>
                    <img src="data:image/png;base64,AAAA" data-src="//static.example.com/poster.png">
                    <img src="http://127.0.0.1/private.png">
                    </div></div><img src="https://side.example.com/avatar.png"></body>
                    """, Encoding.UTF8, "text/html");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
            Assert.Equal(PosterUrl, url);
            if (DenyPoster)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("http://127.0.0.1/private.png");
                return Task.FromResult(redirect);
            }
            var image = new ByteArrayContent([1, 8, 3, 0]);
            image.Headers.ContentType = new("image/png");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = image });
        }
    }
}
