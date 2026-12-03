using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicReviewLiveFactAttribute : FactAttribute
{
    public AcademicReviewLiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_RUN_BLIND_SCHEDULE_REVIEW") != "1")
            Skip = "Explicit opt-in for an independent review of synthetic posts with the configured CLI.";
    }
}

/// <summary>Synthetic notices only. The live independent-review experiment is opt-in.</summary>
public sealed class AcademicScheduleReviewTests
{
    // Wednesday 2026-11-18 10:00 Beijing time.
    private static readonly AcademicSource Source = new("m-post", "30001", "合成社团群", new DateTimeOffset(2026, 11, 18, 2, 0, 0, TimeSpan.Zero));
    // "周天，22号" is a cutoff wording the local reader does not parse; the model cites it verbatim.
    private const string Post = "音乐会中场表演报名，请联系总监，周天，22号前回复。";
    private static readonly string Extraction = JsonSerializer.Serialize(new[]
    {
        new { source = "m1", disposition = "actionable", decision_reason = "报名截止。", items = new object[]
        {
            new Dictionary<string, object?>
            {
                ["title"] = "音乐会中场表演报名", ["kind"] = "task", ["evidence"] = Post, ["change"] = "create",
                ["date_role"] = "deadline", ["date"] = "2026-11-22", ["date_quote"] = "周天，22号"
            }
        } }
    });

    [Fact]
    public async Task A_cited_wording_the_local_reader_cannot_parse_passes_when_the_independent_review_agrees()
    {
        var client = new ScriptedClient(Reply(Extraction, 1_000, 100), Reply("""[{"id":"r1","consistent":true,"reason":""}]""", 300, 10));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([new AcademicNotice(Source, Post)]))["m-post"]);

        Assert.Equal(new DateOnly(2026, 11, 22), candidate.Date);
        // A date resting on its citation alone carries no clock.
        Assert.Null(candidate.Time);
        Assert.Equal(AcademicDateRole.Deadline, candidate.DateRole);
        Assert.False(candidate.NeedsReview);
        Assert.False(candidate.AwaitsScheduleReview);

        var review = client.Requests[1];
        Assert.StartsWith(AcademicNoticeExtractor.ScheduleReviewQuestion, review.Question, StringComparison.Ordinal);
        Assert.Contains("\"date\":\"2026-11-22\"", review.Question, StringComparison.Ordinal);
        Assert.Equal(Post, Assert.Single(review.Evidence).Text);
        Assert.True(review.IsAcademicExtraction);
    }

    [Fact]
    public async Task Without_the_review_the_same_claim_is_held_for_a_person_instead_of_passing()
    {
        var candidate = Assert.Single((await new AcademicNoticeExtractor(new ScriptedClient(Reply(Extraction)))
            .ExtractAsync([new AcademicNotice(Source, Post)]))["m-post"]);

        Assert.Equal(new DateOnly(2026, 11, 22), candidate.Date);
        Assert.Equal(AcademicNoticeExtractor.PendingScheduleReviewReason, candidate.ReviewReason);
    }

    [Fact]
    public async Task A_disagreeing_review_turns_the_claim_into_a_suggestion_beside_the_original_with_its_reason()
    {
        var client = new ScriptedClient(Reply(Extraction), Reply("""[{"id":"r1","consistent":false,"reason":"原文说的是周天中午，但没有写22号以外的日期。"}]"""));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([new AcademicNotice(Source, Post)]))["m-post"]);

        Assert.Null(candidate.Date);
        Assert.True(candidate.NeedsReview);
        Assert.StartsWith(AcademicNoticeExtractor.ScheduleReviewDisagreementPrefix, candidate.ReviewReason, StringComparison.Ordinal);
        var suggestion = Assert.Single(candidate.ScheduleProposals ?? []);
        Assert.Equal(new DateOnly(2026, 11, 22), suggestion.Date);
        Assert.Equal(candidate.ReviewReason, suggestion.Reason);
    }

    [Fact]
    public async Task A_locally_verified_date_skips_the_second_ai_review_when_program_verification_is_enabled()
    {
        const string verified = "请于11月22日前提交表演报名表。";
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new { title = "提交表演报名表", kind = "task", evidence = verified, change = "create",
                date_role = "deadline", date = "2026-11-22", date_quote = "11月22日" } } }
        });
        var client = new ScriptedClient(Reply(reply));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([new AcademicNotice(Source, verified)]))["m-post"]);

        Assert.Single(client.Requests);
        Assert.Equal(new DateOnly(2026, 11, 22), candidate.Date);
        Assert.False(candidate.NeedsReview);
        Assert.Null(candidate.ReviewReason);
    }

    [Fact]
    public async Task When_program_verification_is_off_ai_review_independently_checks_dated_items()
    {
        const string verified = "请于11月22日前提交表演报名表。";
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new { title = "提交表演报名表", kind = "task", evidence = verified, change = "create",
                date_role = "deadline", date = "2026-11-22", date_quote = "11月22日" } } }
        });
        var client = new ScriptedClient(Reply(reply), Reply("""[{"id":"r1","consistent":false,"reason":"另一处写的是11月28日。"}]"""));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([new AcademicNotice(Source, verified)],
            verifyWithProgram: false, verifyWithAi: true))["m-post"]);

        Assert.Equal(2, client.Requests.Count);
        Assert.Equal(new DateOnly(2026, 11, 22), candidate.Date);
        Assert.Equal(AcademicNoticeExtractor.ScheduleReviewDisagreementPrefix + "另一处写的是11月28日。", candidate.ReviewReason);
    }

    [Fact]
    public async Task A_program_disputed_time_proposal_triggers_ai_review_and_can_be_settled()
    {
        const string post = "讲座于11月22日14:15开始。";
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new { title = "专题讲座", kind = "event", evidence = post, change = "create",
                date = "2026-11-22", date_quote = "11月22日", time = "14:45", time_quote = "14:45" } } }
        });
        var client = new ScriptedClient(Reply(reply), Reply("""[{"id":"r1","consistent":false,"reason":"原文写的是14:15，不是14:45。"}]"""));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([new AcademicNotice(Source, post)]))["m-post"]);

        Assert.Equal(2, client.Requests.Count);
        Assert.True(candidate.NeedsReview);
        Assert.Equal(AcademicNoticeExtractor.ScheduleReviewDisagreementPrefix + "原文写的是14:15，不是14:45。", candidate.ReviewReason);
    }

    [Fact]
    public async Task Schedule_review_receives_supporting_reply_context_and_linked_materials()
    {
        const string replyPost = "详见上面通知和网页，周天，22号前回复。";
        const string parentPost = "音乐会中场表演报名开启。";
        const string webpageText = "活动网页说明：请在11月22日前提交中场表演报名。";
        var parentSource = Source with { MessageId = "m-parent", SentAtUtc = Source.SentAtUtc.AddMinutes(-5) };
        var parent = new AcademicNotice(parentSource, parentPost) { IsExplicitReplyContext = true };
        var material = new AcademicNotice(Source, webpageText)
        {
            LinkedMaterial = new("https://example.org/concert", "音乐会通知页", false),
            LinkedMaterialAnchorId = Source.MessageId
        };
        var notice = new AcademicNotice(Source, replyPost) { Context = [parent], AttachedMaterials = [material] };
        var extractionReply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new { title = "音乐会中场表演报名", kind = "task", evidence = replyPost, change = "create",
                date_role = "deadline", date = "2026-11-22", date_quote = "周天，22号" } } }
        });
        var client = new ScriptedClient(Reply(extractionReply), Reply("""[{"id":"r1","consistent":true}]"""));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([notice]))["m-post"]);

        Assert.Equal(2, client.Requests.Count);
        var review = client.Requests[1];
        Assert.True(AcademicExtractionWire.IsValid(review, review.Evidence, review.AcademicExistingItems, review.AcademicSavedItemComparisons));
        Assert.Contains(review.Evidence, item => item.Text == replyPost);
        Assert.Contains(review.Evidence, item => item.Text == parentPost);
        Assert.Contains(review.Evidence, item => item.Text == webpageText);
        Assert.False(candidate.NeedsReview);
        Assert.Equal(new DateOnly(2026, 11, 22), candidate.Date);
    }

    [Theory]
    [InlineData("rate")]
    [InlineData("""[{"id":"r9","consistent":true}]""")]
    [InlineData("不是 JSON")]
    public async Task A_review_that_cannot_be_completed_is_never_taken_as_a_pass(string reviewReply)
    {
        object review = reviewReply == "rate" ? new LocalAiException("rate_limited", "合成限流") : Reply(reviewReply, 50, 5);

        var partial = await Extractor(new ScriptedClient(Reply(Extraction, 1_000, 100), review))
            .ExtractAsync([new AcademicNotice(Source, Post)], acceptPartialResults: true);
        Assert.Empty(partial["m-post"]);
        Assert.Equal(DiagnosticFailure.ScheduleReviewUnavailable, AcademicExtractionResult.FailedNotices(partial)["m-post"]);

        await Assert.ThrowsAnyAsync<Exception>(() => Extractor(new ScriptedClient(Reply(Extraction), review))
            .ExtractAsync([new AcademicNotice(Source, Post)]));
    }

    [Fact]
    public async Task A_conflicting_verdict_stays_unavailable_in_partial_mode_when_the_first_verdict_repeats()
    {
        AcademicNotice[] notices =
        [
            new(Source, Post),
            new(Source with { MessageId = "m-second", SentAtUtc = Source.SentAtUtc.AddMinutes(1) },
                "海报设计投稿请在周天，22号前回复。")
        ];
        var extraction = JsonSerializer.Serialize(notices.Select((notice, index) => new
        {
            source = $"m{index + 1}", disposition = "actionable", decision_reason = "通知包含截止日期。",
            items = new[] { new { title = index == 0 ? "音乐会中场表演报名" : "海报设计投稿", kind = "task",
                evidence = notice.Text, change = "create", date_role = "deadline", date = "2026-11-22", date_quote = "周天，22号" } }
        }));
        const string review = """
            [{"id":"r1","consistent":true},{"id":"r1","consistent":false},{"id":"r1","consistent":true},{"id":"r2","consistent":true}]
            """;
        var client = new ScriptedClient(Reply(extraction), Reply(review));

        var result = await Extractor(client).ExtractAsync(notices, acceptPartialResults: true);

        Assert.Empty(result[Source.MessageId]);
        Assert.Equal(DiagnosticFailure.ScheduleReviewUnavailable, AcademicExtractionResult.FailedNotices(result)[Source.MessageId]);
        var second = Assert.Single(result["m-second"]);
        Assert.Equal(new DateOnly(2026, 11, 22), second.Date);
        Assert.False(second.NeedsReview);
    }

    [Fact]
    public async Task The_review_cost_is_added_to_the_run()
    {
        var client = new ScriptedClient(Reply(Extraction, 1_000, 100), Reply("""[{"id":"r1","consistent":true}]""", 300, 10));

        var result = await Extractor(client).ExtractAsync([new AcademicNotice(Source, Post)]);

        Assert.Equal(new AcademicRunTokenUsage(2, 1_300, 110, 0, 0), AcademicExtractionResult.Usage(result));
    }

    [Fact]
    public async Task An_image_reading_the_review_confirms_against_the_same_image_becomes_the_items_schedule()
    {
        const string misread = "H 引〕 ework 3\n截 二 时 间 ] 1 一 《 4 21 : 23";
        var id = new string('b', 64);
        using var image = new HarnessImageAsset(id, $"attachment_{id}_1", "image/jpeg", new byte[] { 1, 2, 3 }, 100);
        var notice = new AcademicNotice(Source, misread) { IsImageText = true, VisualImages = [image] };
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new { title = "Homework 3", kind = "task", evidence = "Homework 3 截止时间 11-22 21:23",
                change = "create", date_role = "deadline", date = "2026-11-22", time = "21:23" } } }
        });
        var client = new ScriptedClient(Reply(reply), Reply("""[{"id":"r1","consistent":true}]"""));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([notice]))["m-post"]);

        Assert.Equal(new DateOnly(2026, 11, 22), candidate.Date);
        Assert.Equal(new TimeOnly(21, 23), candidate.Time);
        Assert.False(candidate.NeedsReview);
        Assert.Null(candidate.ScheduleProposals);
        Assert.Single(client.Requests[1].AcademicImages);
    }

    [Fact]
    public async Task Missing_image_is_still_reviewed_with_the_available_text_and_can_remain_a_suggestion()
    {
        var notice = new AcademicNotice(Source, "H 引〕 ework 3\n截 二 时 间 ] 1 一 《 4 21 : 23") { IsImageText = true };
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new { title = "Homework 3", kind = "task", evidence = "Homework 3 截止时间 11-22 21:23",
                change = "create", date_role = "deadline", date = "2026-11-22", time = "21:23" } } }
        });
        var client = new ScriptedClient(Reply(reply), Reply("""[{"id":"r1","consistent":false,"reason":"收到的文字无法确认截止时间。"}]"""));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([notice]))["m-post"]);

        Assert.Equal(2, client.Requests.Count);
        Assert.Empty(client.Requests[1].AcademicImages);
        Assert.Null(candidate.Date);
        Assert.Single(candidate.ScheduleProposals ?? []);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_title_the_model_worded_itself_is_settled_by_the_review(bool agrees)
    {
        const string post = "11月22日前请把中场表演的曲目报给总监。";
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new { title = "音乐会表演报名", kind = "task", evidence = post, change = "create",
                date_role = "deadline", date = "2026-11-22", date_quote = "11月22日" } } }
        });
        // Without the review, the local title check alone cannot decide and holds the item.
        Assert.Equal(AcademicNoticeExtractor.UngroundedTitleReviewReason, Assert.Single((await new AcademicNoticeExtractor(
            new ScriptedClient(Reply(reply))).ExtractAsync([new AcademicNotice(Source, post)]))["m-post"]).ReviewReason);
        var verdict = agrees ? """[{"id":"r1","consistent":true}]""" : """[{"id":"r1","consistent":false,"reason":"原文是报曲目，不是报名。"}]""";
        var client = new ScriptedClient(Reply(reply), Reply(verdict));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([new AcademicNotice(Source, post)]))["m-post"]);

        Assert.Contains("音乐会表演报名", client.Requests[1].Question, StringComparison.Ordinal);
        Assert.Equal(new DateOnly(2026, 11, 22), candidate.Date);
        if (agrees)
        {
            Assert.False(candidate.NeedsReview);
            Assert.Null(candidate.ScheduleProposals);
        }
        else Assert.Equal(AcademicNoticeExtractor.ScheduleReviewDisagreementPrefix + "原文是报曲目，不是报名。", candidate.ReviewReason);
    }

    [Fact]
    public async Task A_time_cited_from_an_attached_picture_is_checked_by_the_review_against_that_picture()
    {
        const string post = "本周作业要求见图。";
        const string pictureReading = "Homework 3 截止时间 11月22日 21:23";
        var id = new string('c', 64);
        using var picture = new HarnessImageAsset(id, $"attachment_{id}_1", "image/jpeg", new byte[] { 1, 2, 3 }, 100);
        var material = new AcademicNotice(Source, "H 引〕 ework 3\n截 二 时 间 ] 1 一 《 4 21 : 23")
        {
            LinkedMaterial = new(AcademicLinkedScheduleMaterial.QqMediaKey(Source, 1), "群聊图片", true) { Origin = AcademicMaterialOrigin.QqImage },
            LinkedMaterialAnchorId = Source.MessageId,
            VisualImages = [picture]
        };
        var notice = new AcademicNotice(Source, post) { AttachedMaterials = [material] };
        var client = new FuncClient(request => request.Question.StartsWith(AcademicNoticeExtractor.ScheduleReviewQuestion, StringComparison.Ordinal)
            ? Reply("""[{"id":"r1","consistent":true}]""")
            : Reply(JsonSerializer.Serialize(new[]
            {
                new { source = "m1", items = new[] { new { title = "Homework 3", kind = "task", evidence = post, change = "create",
                    date_role = "deadline", date = "2026-11-22", time = "21:23",
                    schedule_source = request.Evidence.First(item => item.AcademicLinkedMaterial is not null).MessageId,
                    schedule_evidence = pictureReading } } }
            })));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([notice]))["m-post"]);

        Assert.Equal(2, client.Requests.Count);
        Assert.Single(client.Requests[1].AcademicImages);
        Assert.Equal(new DateOnly(2026, 11, 22), candidate.Date);
        Assert.Equal(new TimeOnly(21, 23), candidate.Time);
        Assert.False(candidate.NeedsReview);
    }

    [Theory]
    [InlineData("请于11月22日7pm前提交报告。", "7pm", "19:00")]
    [InlineData("请于11月22日7:30 p.m.前提交报告。", "7:30 p.m.", "19:30")]
    [InlineData("请于11月22日19点一刻前提交报告。", "19点一刻", "19:15")]
    [InlineData("请于11月22日晚间8点前提交报告。", "晚间8点", "20:00")]
    public async Task More_clock_wordings_are_read_locally_and_need_no_review(string post, string quote, string clock)
    {
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new { title = "提交报告", kind = "task", evidence = post, change = "create",
                date_role = "deadline", date = "2026-11-22", date_quote = "11月22日", time = clock, time_quote = quote } } }
        });

        var candidate = Assert.Single((await new AcademicNoticeExtractor(new ScriptedClient(Reply(reply)))
            .ExtractAsync([new AcademicNotice(Source, post)]))["m-post"]);

        Assert.Equal(TimeOnly.Parse(clock), candidate.Time);
        Assert.False(candidate.AwaitsScheduleReview);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_clock_the_local_reader_cannot_read_comes_from_the_model_and_is_settled_by_the_review(bool agrees)
    {
        const string post = "请于11月22日晚7点前提交报告。";
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new { title = "提交报告", kind = "task", evidence = post, change = "create",
                date_role = "deadline", date = "2026-11-22", date_quote = "11月22日", time = "19:00", time_quote = "晚7点" } } }
        });
        var verdict = agrees ? """[{"id":"r1","consistent":true}]""" : """[{"id":"r1","consistent":false,"reason":"原文是早7点。"}]""";

        var extractor = Extractor(new ScriptedClient(Reply(reply), Reply(verdict)));
        extractor.Options = AcademicAdvancedOptions.Default with { EveningClock = AcademicEveningClock.Review };
        var candidate = Assert.Single((await extractor
            .ExtractAsync([new AcademicNotice(Source, post)]))["m-post"]);

        Assert.Equal(!agrees, candidate.NeedsReview);
        if (agrees) Assert.Equal(new TimeOnly(19, 0), candidate.Time);
        else
        {
            // A disputed reading is set aside as a suggestion beside the original, not scheduled.
            Assert.Null(candidate.Time);
            Assert.Equal(new TimeOnly(19, 0), Assert.Single(candidate.ScheduleProposals ?? []).Time);
        }
    }

    [Theory]
    [InlineData("11月20日交实验报告可能需要打印。")]
    [InlineData("实验报告初定11月20日交。")]
    [InlineData("11月20日前提交实验报告（如果已提交请忽略）。")]
    public async Task Doubt_words_no_longer_hold_a_card_only_the_models_own_flag_does(string post)
    {
        string Answer(bool flagged) => JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new { title = "实验报告", kind = "task", evidence = post, change = "create",
                date = "2026-11-20", date_quote = "11月20日", needs_review = flagged, review_reason = flagged ? "日期只是初定。" : null } } }
        });

        // Where the local reader cannot read the date, the cited date goes to the independent review, not to a doubt-word hold.
        var plain = Assert.Single((await Extractor(new ScriptedClient(Reply(Answer(false)), Reply("""[{"id":"r1","consistent":true}]""")))
            .ExtractAsync([new AcademicNotice(Source, post)]))["m-post"]);
        Assert.Equal(new DateOnly(2026, 11, 20), plain.Date);
        Assert.Null(plain.ReviewReason);
        Assert.False(plain.NeedsReview);

        var flagged = Assert.Single((await new AcademicNoticeExtractor(new ScriptedClient(Reply(Answer(true))))
            .ExtractAsync([new AcademicNotice(Source, post)]))["m-post"]);
        Assert.True(flagged.NeedsReview);
        Assert.Equal("日期只是初定。", flagged.ReviewReason);
    }

    [Fact]
    public async Task A_date_before_the_message_no_longer_forces_a_review()
    {
        const string post = "请于11月10日前提交报告。";
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new { title = "提交报告", kind = "task", evidence = post, change = "create",
                date_role = "deadline", date = "2026-11-10", date_quote = "11月10日" } } }
        });
        // The local reader does not read dates before the message, so the cited date goes to the independent review like
        // any date it cannot read; the program itself no longer holds it for being early.
        var candidate = Assert.Single((await Extractor(new ScriptedClient(Reply(reply), Reply("""[{"id":"r1","consistent":true}]""")))
            .ExtractAsync([new AcademicNotice(Source, post)]))["m-post"]);

        Assert.Equal(new DateOnly(2026, 11, 10), candidate.Date);
        Assert.False(candidate.NeedsReview);
        var unreviewed = Assert.Single((await new AcademicNoticeExtractor(new ScriptedClient(Reply(reply)))
            .ExtractAsync([new AcademicNotice(Source, post)]))["m-post"]);
        Assert.DoesNotContain("早于", unreviewed.ReviewReason ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_models_start_or_cutoff_is_used_instead_of_the_wording_rules()
    {
        const string post = "11月22日到教101集合。";
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new { title = "到教101集合", kind = "task", evidence = post, change = "create",
                date_role = "start", date = "2026-11-22", date_quote = "11月22日" } } }
        });
        var candidate = Assert.Single((await Extractor(new ScriptedClient(Reply(reply), Reply("""[{"id":"r1","consistent":true}]""")))
            .ExtractAsync([new AcademicNotice(Source, post)]))["m-post"]);

        Assert.Equal(AcademicDateRole.Start, candidate.DateRole);
        Assert.Null(candidate.ReviewReason);
        Assert.False(candidate.NeedsReview);
    }

    // The local reader takes the submission date; the model cites the other date in the same sentence.
    private const string ConflictPost = "请于11月20日前提交实验报告，11月22日课上讲评。";
    private static readonly string ConflictExtraction = JsonSerializer.Serialize(new[]
    {
        new { source = "m1", items = new[] { new { title = "实验报告", kind = "task", evidence = ConflictPost, change = "create",
            date_role = "deadline", date = "2026-11-22", date_quote = "11月22日" } } }
    });

    [Theory]
    [InlineData("读法二", 22)]
    [InlineData("读法一", 20)]
    public async Task A_date_read_differently_by_the_model_and_the_local_reader_is_settled_by_the_review_shown_both(
        string reading, int day)
    {
        var client = new ScriptedClient(Reply(ConflictExtraction),
            Reply($$"""[{"id":"r1","consistent":true,"reading":"{{reading}}"}]"""));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([new AcademicNotice(Source, ConflictPost)]))["m-post"]);

        Assert.Equal(new DateOnly(2026, 11, day), candidate.Date);
        Assert.False(candidate.NeedsReview);
        Assert.Null(candidate.ReviewReason);
        Assert.Null(candidate.ScheduleProposals);
        var question = client.Requests[1].Question;
        // Earlier reading first; neither is named as the extraction's own, and the item carries no date of its own.
        Assert.Contains("\"readings\":[{\"reading\":\"读法一\",\"date\":\"2026-11-20\"", question, StringComparison.Ordinal);
        Assert.Contains("{\"reading\":\"读法二\",\"date\":\"2026-11-22\",\"date_quote\":\"11月22日\"}", question, StringComparison.Ordinal);
        Assert.DoesNotContain("\"date\":\"2026-11-22\",\"evidence\"", question, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""[{"id":"r1","consistent":false,"reason":"两个日期分别是提交和讲评，无法确定事项指哪一个。"}]""")]
    [InlineData("""[{"id":"r1","consistent":true}]""")]
    [InlineData("""[{"id":"r1","consistent":true,"reading":"读法三"}]""")]
    public async Task A_review_that_settles_neither_reading_leaves_the_date_conflict_for_the_user(string verdict)
    {
        var client = new ScriptedClient(Reply(ConflictExtraction), Reply(verdict));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([new AcademicNotice(Source, ConflictPost)]))["m-post"]);

        Assert.Null(candidate.Date);
        Assert.True(candidate.NeedsReview);
        Assert.Equal(new DateOnly(2026, 11, 22), Assert.Single(candidate.ScheduleProposals ?? []).Date);
    }

    [Fact]
    public async Task Without_the_review_a_date_conflict_is_held_as_before()
    {
        var candidate = Assert.Single((await new AcademicNoticeExtractor(new ScriptedClient(Reply(ConflictExtraction)))
            .ExtractAsync([new AcademicNotice(Source, ConflictPost)]))["m-post"]);

        Assert.Null(candidate.Date);
        Assert.Equal("模型给出的日期或可选日期无法在原文中核实。", candidate.ReviewReason);
        Assert.Equal(new DateOnly(2026, 11, 22), Assert.Single(candidate.ScheduleProposals ?? []).Date);
        Assert.Null(candidate.ScheduleReadings);
    }

    [Fact]
    public async Task A_conflicting_model_date_that_is_not_cited_verbatim_gets_no_second_reading()
    {
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new { title = "实验报告", kind = "task", evidence = ConflictPost, change = "create",
                date_role = "deadline", date = "2026-11-22", date_quote = "22号" } } }
        });
        var client = new ScriptedClient(Reply(reply), Reply("""[{"id":"r1","consistent":false,"reason":"无法核实。"}]"""));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([new AcademicNotice(Source, ConflictPost)]))["m-post"]);

        Assert.Null(candidate.Date);
        Assert.True(candidate.NeedsReview);
        Assert.All(client.Requests.Skip(1), request => Assert.DoesNotContain("\"readings\"", request.Question, StringComparison.Ordinal));
    }

    // The local reader reads "下午2点" as 14:00; the model cites "2点" as 02:00.
    private const string ClockPost = "讲座11月22日下午2点开始。";
    private static readonly string ClockExtraction = JsonSerializer.Serialize(new[]
    {
        new { source = "m1", items = new[] { new { title = "讲座", kind = "event", evidence = ClockPost, change = "create",
            date_role = "start", date = "2026-11-22", date_quote = "11月22日", time = "02:00", time_quote = "2点" } } }
    });

    [Theory]
    [InlineData("""[{"id":"r1","consistent":true,"reading":"读法一"}]""", "02:00")]
    [InlineData("""[{"id":"r1","consistent":true,"reading":"读法二"}]""", "14:00")]
    [InlineData("""[{"id":"r1","consistent":false,"reason":"无法确定是上午还是下午。"}]""", null)]
    public async Task A_clock_read_differently_by_the_model_and_the_local_reader_is_settled_by_the_review(string verdict, string? clock)
    {
        var client = new ScriptedClient(Reply(ClockExtraction), Reply(verdict));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([new AcademicNotice(Source, ClockPost)]))["m-post"]);

        Assert.Equal(new DateOnly(2026, 11, 22), candidate.Date);
        Assert.Contains("\"readings\":[{\"reading\":\"读法一\",\"date\":\"2026-11-22\",\"time\":\"02:00\"", client.Requests[1].Question,
            StringComparison.Ordinal);
        if (clock is null)
        {
            Assert.Null(candidate.Time);
            Assert.True(candidate.NeedsReview);
            Assert.Equal(new TimeOnly(2, 0), Assert.Single(candidate.ScheduleProposals ?? []).Time);
        }
        else
        {
            Assert.Equal(TimeOnly.Parse(clock), candidate.Time);
            Assert.False(candidate.NeedsReview);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_date_for_a_saved_item_is_a_change_without_any_change_word_once_the_review_agrees(bool agrees)
    {
        var sentAt = new DateTimeOffset(2026, 11, 18, 2, 0, 0, TimeSpan.Zero);
        var earlier = new AcademicNotice(new("m-old", "30001", "合成课程群", sentAt.AddDays(-2)) { PublisherKey = "teacher" },
            "请于11月20日前提交第五章练习。") { IsExplicitReplyContext = true };
        var saved = new AcademicItem("saved-item", new("第五章练习", AcademicItemKind.Task, earlier.Text, Date: new DateOnly(2026, 11, 20),
            DateRole: AcademicDateRole.Deadline), AcademicItemStatus.Active, [earlier.Source]);
        const string post = "第五章练习11月22日前交就行。";
        var notice = new AcademicNotice(new("m-new", "30001", "合成课程群", sentAt) { PublisherKey = "teacher" }, post)
            { Context = [earlier], ExistingItems = [saved] };
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new { title = "第五章练习", kind = "task", evidence = post, change = "update",
                target_item = "t1", date_role = "deadline", date = "2026-11-22", date_quote = "11月22日" } } }
        });
        var verdict = agrees ? """[{"id":"r1","consistent":true}]""" : """[{"id":"r1","consistent":false,"reason":"说的是另一份练习。"}]""";
        var client = new ScriptedClient(Reply(reply), Reply(verdict));

        var change = Assert.Single((await Extractor(client).ExtractAsync([notice]))["m-new"]);

        Assert.Equal(AcademicChange.Update, change.Change);
        Assert.Equal("saved-item", change.TargetItemId);
        Assert.Equal(new DateOnly(2026, 11, 22), change.Date);
        Assert.Equal(!agrees, change.NeedsReview);
        Assert.Contains("\"previous\":{\"title\":\"第五章练习\",\"date\":\"2026-11-20\"", client.Requests[1].Question, StringComparison.Ordinal);
        Assert.Contains(earlier.Text, client.Requests[1].Question, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReviewConfirmedSupplementUsesTheSavedItemCitationPath()
    {
        const string earlier = "观星活动11月21日上午10:00开始。";
        const string post = "观星活动11月21日上午10:00开始，请在9:40前完成登记，带证件。";
        var oldSource = Source with { MessageId = "previous", SentAtUtc = Source.SentAtUtc.AddDays(-1) };
        var saved = new AcademicItem("saved-observation", new("观星活动", AcademicItemKind.Event, earlier,
            Date: new(2026, 11, 21), Time: new(10, 0), DateRole: AcademicDateRole.Start),
            AcademicItemStatus.Active, [oldSource]);
        var extraction = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new { title = "观星活动", kind = "event", evidence = post,
                change = "update", target_item = "saved-observation", date_role = "start", date = "2026-11-21",
                date_quote = "11月21日", time = "10:00", time_quote = "10:00" } } }
        });
        var client = new ScriptedClient(Reply(extraction), Reply("""[{"id":"r1","consistent":true,"supplement":true}]"""));
        var notice = new AcademicNotice(Source, post)
        {
            CatalogSavedItems = [saved],
            SavedItemsForComparison = [new("观星活动", AcademicItemKind.Event, null, null, AcademicDateRole.Start,
                saved.Value.Date, saved.Value.Time, EndTime: null, Location: null, TimeWording: null,
                ActivityTitle: null, Session: null, IsOfficial: true, IsCompleted: false) { ItemId = saved.Id }]
        };

        var citation = Assert.Single((await Extractor(client).ExtractAsync([notice], verifyWithProgram: false,
            verifyWithAi: true))[Source.MessageId]);
        Assert.Equal(AcademicChange.Create, citation.Change);
        Assert.Equal(saved.Id, citation.SameSavedItemId);
        Assert.Null(citation.TargetItemId);
        Assert.Equal(new TimeOnly(10, 0), citation.Time);
        Assert.Contains(earlier, client.Requests[1].Question, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Independent_review_adopts_both_registration_deadline_and_session_proposals_in_one_pass(bool sessionAgrees)
    {
        // Sent 2026-11-18: local reader disputes BOTH the signup deadline (sees "11月20日", model picks "19号" = 2026-11-19)
        // AND the registration session (sees "11月22日", model picks "21号" = 2026-11-21), producing 2 proposals on one item.
        const string sessionExcerpt = "星海学术讲座于21号下午四点在大礼堂举行（11月22日发布回顾）";
        const string noticeText = sessionExcerpt + "；请于19号下午四点前完成报名（11月20日公示名单）。";
        var extraction = JsonSerializer.Serialize(new[]
        {
            new
            {
                source = "m1",
                items = new[]
                {
                    new
                    {
                        title = "星海学术讲座",
                        kind = "task",
                        change = "create",
                        evidence = noticeText,
                        date_role = "deadline",
                        date = "2026-11-19",
                        date_quote = "19号",
                        time = "16:00",
                        time_quote = "下午四点",
                        registration = new
                        {
                            activity_title = "星海学术讲座",
                            session = new
                            {
                                title = "星海学术讲座",
                                date = "2026-11-21",
                                date_quote = "21号",
                                time = "16:00",
                                time_quote = "下午四点",
                                location = "大礼堂",
                                location_quote = "大礼堂",
                                schedule_evidence = sessionExcerpt
                            }
                        }
                    }
                }
            }
        });
        var verdicts = sessionAgrees
            ? """[{"id":"r1","consistent":true,"reason":""},{"id":"r2","consistent":true,"reason":""}]"""
            : """[{"id":"r1","consistent":true,"reason":""},{"id":"r2","consistent":false,"reason":"周六时间尚未最终敲定。"}]""";
        var client = new ScriptedClient(Reply(extraction, 1_000, 100), Reply(verdicts, 400, 30));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([new AcademicNotice(Source, noticeText)]))["m-post"]);

        // Both the deadline proposal and the registration-session proposal were reviewed in ONE AI review pass.
        Assert.Equal(2, client.Requests.Count);
        Assert.Contains("\"id\":\"r1\"", client.Requests[1].Question, StringComparison.Ordinal);
        Assert.Contains("\"id\":\"r2\"", client.Requests[1].Question, StringComparison.Ordinal);
        Assert.False(candidate.NeedsReview);
        Assert.Equal(new DateOnly(2026, 11, 19), candidate.Date);
        Assert.Equal(new TimeOnly(16, 0), candidate.Time);

        if (sessionAgrees)
        {
            Assert.Empty(candidate.ScheduleProposals ?? []);
            var session = Assert.Single(Assert.IsType<AcademicRegistration>(candidate.Registration).GetSessions());
            Assert.Equal(new DateOnly(2026, 11, 21), session.Date);
            Assert.Equal(new TimeOnly(16, 0), session.Time);
            Assert.Equal("大礼堂", session.Location);
        }
        else
        {
            Assert.Empty(Assert.IsType<AcademicRegistration>(candidate.Registration).GetSessions());
            var remaining = Assert.Single(candidate.ScheduleProposals ?? []);
            Assert.True(remaining.IsRegistrationSession);
            Assert.StartsWith(AcademicNoticeExtractor.ScheduleReviewDisagreementPrefix, remaining.Reason, StringComparison.Ordinal);
            Assert.Contains("周六时间尚未最终敲定", remaining.Reason, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_local_hold_can_be_corrected_with_cited_fields_regardless_of_routine_review(bool routine, bool community)
    {
        const string post = "室内音乐会请在11月22日14:15到西楼签到。";
        var reply = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { new {
            title = "室内音乐会", kind = "event", change = "create", evidence = post, date = "2026-11-22",
            date_quote = "11月22日", time = "14:45", time_quote = "14:45" } } } });
        const string verdict = """[{"id":"r1","consistent":true,"schedule":{"source":"m1","quote":"11月22日14:15","date":"2026-11-22","time":"14:15","date_role":"start"},"fields":{"source":"m1","quote":"到西楼签到","location":"西楼"}}]""";
        var client = new ScriptedClient(Reply(reply), Reply(verdict));
        var extractor = Extractor(client);
        var notice = new AcademicNotice(Source with { IsCommunity = community }, post);
        var result = community ? await extractor.ExtractCommunityAsync([notice], verifyWithAi: routine)
            : await extractor.ExtractAsync([notice], verifyWithAi: routine);
        var candidate = Assert.Single(result["m-post"]);
        Assert.Equal(2, client.Requests.Count);
        Assert.Contains("\"original\"", client.Requests[1].Question, StringComparison.Ordinal);
        Assert.Equal(new TimeOnly(14, 15), candidate.Time);
        Assert.Equal("11月22日14:15", candidate.ScheduleEvidence?.Quote);
        Assert.Equal("西楼", candidate.Location);
        Assert.Equal("到西楼签到", candidate.LocationEvidence?.Quote);
        Assert.False(candidate.NeedsReview);
    }

    [Fact]
    public void Every_session_gets_a_verdict_even_if_one_notice_spans_multiple_review_requests()
    {
        var rows = Enumerable.Range(0, AcademicNoticeExtractor.MaximumReviewItemsPerCall + 9)
            .Select(index => new AcademicNoticeExtractor.ReviewTarget("one-notice", 0, $"session-{index}")).ToList();
        rows.Add(new("another-notice", 0));
        var batches = AcademicNoticeExtractor.ReviewChunks(rows).ToArray();
        Assert.Equal(rows, batches.SelectMany(batch => batch));
        Assert.All(batches, batch => Assert.InRange(batch.Count, 1, AcademicNoticeExtractor.MaximumReviewItemsPerCall));
    }

    private const string GardenActivity = "花箱种植与花园布置";
    private const string GardenNotice = GardenActivity + "开始报名，活动详情见文章。";
    private const string Planting = "第一场｜花箱种植日：[12.3 周四 上午9:30-11:30]";
    private const string Arranging = "第二场｜花园布置日：[12.4 周五 下午15:00-16:00]";
    private const string GardenAudience = "活动对象：全体在校学生";
    private const string GardenArticle = GardenActivity + "\n" + Planting + "\n" + Arranging + "\n" + GardenAudience;
    private const string GardenUrl = "https://example.org/garden";
    private const string GardenRuleRequest = """{"source":"m1","request_rule_modules":["linked_material"]}""";

    [Theory]
    [InlineData("verdicts")]
    [InlineData("module_request")]
    [InlineData("session_fields")]
    [InlineData("duplicate_session")]
    public async Task Garden_registration_review_keeps_both_article_sessions_and_leaves_deadline_unknown(string replyShape)
    {
        var review = replyShape switch
        {
            "module_request" => """[{"id":"r1","consistent":true},{"id":"r2","consistent":true},""" + GardenRuleRequest + "]",
            "session_fields" => """
                [{"id":"r1","consistent":true,"fields":{"audience":"全体在校学生","source":"m2","quote":"活动对象：全体在校学生"}},
                 {"id":"r2","consistent":true,"fields":{"audience":"全体在校学生","source":"m2","quote":"活动对象：全体在校学生"}}]
                """,
            "duplicate_session" => """
                [{"id":"r1","consistent":true},{"id":"r2","consistent":true},{"consistent":true,"id":"r1"}]
                """,
            _ => """[{"id":"r1","consistent":true},{"id":"r2","consistent":true}]"""
        };
        var client = new ScriptedClient(Reply(GardenExtraction()), Reply(review));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([GardenSignup()]))[Source.MessageId]);

        Assert.Equal(2, client.Requests.Count);
        var reviewRequest = client.Requests[1];
        Assert.StartsWith(AcademicNoticeExtractor.ScheduleReviewQuestion, reviewRequest.Question, StringComparison.Ordinal);
        Assert.Contains("\"id\":\"r1\"", reviewRequest.Question, StringComparison.Ordinal);
        Assert.Contains("\"id\":\"r2\"", reviewRequest.Question, StringComparison.Ordinal);
        Assert.Equal(GardenArticle, Assert.Single(reviewRequest.Evidence, row => row.MessageId == "m2").Text);
        Assert.Null(candidate.Date);
        Assert.Null(candidate.Time);
        Assert.Null(candidate.EndTime);
        Assert.Null(candidate.Audience);
        Assert.False(candidate.NeedsReview);
        Assert.Empty(candidate.ScheduleProposals ?? []);
        var registration = Assert.IsType<AcademicRegistration>(candidate.Registration);
        Assert.Equal(GardenActivity, registration.ActivityTitle);
        Assert.Collection(registration.GetSessions().OrderBy(session => session.Date),
            session => AssertGardenSession(session, "花箱种植日", new(2026, 12, 3), new(9, 30), new(11, 30), Planting),
            session => AssertGardenSession(session, "花园布置日", new(2026, 12, 4), new(15, 0), new(16, 0), Arranging));
    }

    [Theory]
    [InlineData("[" + GardenRuleRequest + "]")]
    [InlineData("""[{"id":"r1","consistent":true},""" + GardenRuleRequest + "]")]
    [InlineData("""[{"id":"r1","consistent":true},{"id":"r1","consistent":true},""" + GardenRuleRequest + "]")]
    [InlineData("""
        [{"id":"r1","consistent":true},{"id":"r1","consistent":false},{"id":"r1","consistent":true},{"id":"r2","consistent":true}]
        """)]
    [InlineData("""
        [{"id":"r1","consistent":true},{"id":"r1","consistent":true,"reason":"另一处写的是不同时间。"},{"id":"r2","consistent":true}]
        """)]
    [InlineData("""[{"id":"r1","consistent":true},{"id":"r3","consistent":true},""" + GardenRuleRequest + "]")]
    [InlineData("""[{"id":"r1","consistent":true},{"id":"r2","consistent":true},{"id":"r3","consistent":true}]""")]
    [InlineData("""[{"id":"r1","consistent":true},{"id":"r2","consistent":true},{"source":"m1"}]""")]
    public async Task Garden_registration_rejects_incomplete_or_invalid_review_mappings(string review)
    {
        var client = new ScriptedClient(Reply(GardenExtraction()), Reply(review));

        var result = await Extractor(client).ExtractAsync([GardenSignup()], acceptPartialResults: true);

        Assert.Equal(2, client.Requests.Count);
        Assert.Empty(result[Source.MessageId]);
        Assert.Equal(DiagnosticFailure.ScheduleReviewUnavailable, AcademicExtractionResult.FailedNotices(result)[Source.MessageId]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Garden_registration_does_not_promote_a_session_with_an_unverifiable_schedule_correction(bool repeated)
    {
        const string approved = """{"id":"r1","consistent":true}""";
        const string invalidCorrection = """
            {"id":"r2","consistent":true,"schedule":{"date":"2026-12-09","time":"15:00","date_role":"start",
              "source":"m2","quote":"12.9 周三 下午15:00"}}
            """;
        var review = repeated ? $"[{approved},{invalidCorrection},{invalidCorrection}]" : $"[{approved},{invalidCorrection}]";
        var client = new ScriptedClient(Reply(GardenExtraction()), Reply(review));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([GardenSignup()]))[Source.MessageId]);

        Assert.Equal(2, client.Requests.Count);
        Assert.Null(candidate.Date);
        var registration = Assert.IsType<AcademicRegistration>(candidate.Registration);
        AssertGardenSession(Assert.Single(registration.GetSessions()), "花箱种植日", new(2026, 12, 3), new(9, 30), new(11, 30), Planting);
        var pending = Assert.Single(candidate.ScheduleProposals ?? []);
        Assert.True(pending.IsRegistrationSession);
        Assert.Equal("花园布置日", pending.Title);
        Assert.Equal(new DateOnly(2026, 12, 4), pending.Date);
        Assert.Equal(Arranging, pending.Evidence.Quote);
        Assert.False(string.IsNullOrWhiteSpace(pending.Reason));
    }

    private static AcademicNotice GardenSignup()
    {
        var article = new AcademicNotice(Source, GardenArticle)
        {
            LinkedMaterial = new(GardenUrl, GardenActivity, false),
            LinkedMaterialAnchorId = Source.MessageId
        };
        return new AcademicNotice(Source, GardenNotice) { AttachedMaterials = [article] };
    }

    private static string GardenExtraction() => JsonSerializer.Serialize(new[]
    {
        new { source = "m1", items = new[] { new { title = GardenActivity, kind = "task", change = "create",
            evidence = GardenNotice, date_role = "deadline", date = (string?)null, registration = new
            {
                activity_title = GardenActivity,
                // Clocks with no separate verbatim clock quotes stay in proposals until the review confirms them.
                sessions = new[]
                {
                    new { title = "花箱种植日", date = "2026-12-03", date_quote = "12.3", time = "09:30",
                        end_time = "11:30", schedule_source = "m2", schedule_evidence = Planting },
                    new { title = "花园布置日", date = "2026-12-04", date_quote = "12.4", time = "15:00",
                        end_time = "16:00", schedule_source = "m2", schedule_evidence = Arranging }
                }
            } } } }
    });

    private static void AssertGardenSession(AcademicRegistrationSession session, string title, DateOnly date, TimeOnly start,
        TimeOnly end, string quote)
    {
        Assert.Equal(title, session.Title);
        Assert.Equal(date, session.Date);
        Assert.Equal(start, session.Time);
        Assert.Equal(end, session.EndTime);
        Assert.Equal(quote, session.Evidence.Quote);
        Assert.Equal(GardenUrl, session.Evidence.LinkedMaterial?.Url);
    }

    [Theory]
    [InlineData(true, false, "通知未说明哪个班需要参加。")]
    [InlineData(true, true, null)]
    [InlineData(false, false, "独立复核认为与原文不符：原文中的时间是签到截止。")]
    public async Task A_model_explanation_survives_local_disagreement_and_can_be_superseded_by_review(
        bool agrees, bool resolvesConcern, string? expected)
    {
        const string post = "室内音乐会请在11月22日14:15前到西楼签到。";
        var reply = JsonSerializer.Serialize(new[] { new { source = "m1", items = new[] { new {
            title = "室内音乐会", kind = "event", change = "create", evidence = post, date = "2026-11-22",
            date_quote = "11月22日", time = "14:45", time_quote = "14:45",
            needs_review = true, review_reason = "通知未说明哪个班需要参加。" } } } });
        var verdict = agrees
            ? """[{"id":"r1","consistent":true,"schedule":{"source":"m1","quote":"11月22日14:15","date":"2026-11-22","time":"14:15","date_role":"start"}}]"""
            : """[{"id":"r1","consistent":false,"reason":"原文中的时间是签到截止。"}]""";
        if (resolvesConcern) verdict = verdict.Replace("\"consistent\":true", "\"consistent\":true,\"model_concern_resolved\":true", StringComparison.Ordinal);
        var client = new ScriptedClient(Reply(reply), Reply(verdict));
        var candidate = Assert.Single((await Extractor(client).ExtractAsync([new AcademicNotice(Source, post)]))["m-post"]);

        Assert.Equal(expected, candidate.ReviewReason);
        Assert.Equal(expected is not null, candidate.NeedsReview);
        Assert.Equal(expected is null ? (AcademicReviewReasonOrigin?)null : AcademicReviewReasonOrigin.Model, candidate.ReviewReasonOrigin);
        Assert.Contains("通知未说明哪个班需要参加。", client.Requests[1].Question, StringComparison.Ordinal);
        if (!agrees)
            Assert.Equal(expected, Assert.Single(candidate.ScheduleProposals ?? []).Reason);
    }

    [AcademicReviewLiveFact]
    public async Task Independent_model_reads_the_same_unlabelled_sources_as_the_control()
    {
        var source = new AcademicNotice(Source, "木刻作品交流在11月22日15:35开始，地点是展厅。");
        var second = new AcademicNotice(Source with { MessageId = "m-second" }, "歌会拟在11月23日或24日举办，具体几点和最终日期另行通知。");
        var draft = JsonSerializer.Serialize(new[] {
            new { source = "m1", items = new[] { new { title = "木刻作品交流", evidence = source.Text, kind = "event", change = "create",
                date = "2026-11-22", date_quote = "11月22日", time = "16:35", time_quote = "16:35" } } },
            new { source = "m2", items = new[] { new { title = "歌会", evidence = second.Text, kind = "event", change = "create",
                date = "2026-11-23", date_quote = "11月23日", time = "10:00", time_quote = "10:00" } } }
        });
        AcademicNotice[] notices = [source, second];
        var control = await new AcademicNoticeExtractor(new ScriptedClient(Reply(draft))).ExtractAsync(notices);
        var client = new LiveReviewClient(draft);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var reviewed = await Extractor(client).ExtractAsync(notices, timeout.Token,
            modelId: "gpt-6.1-terra", reasoningEffort: "medium", verifyWithAi: false);
        Assert.Equal(1, client.Reviews);
        Assert.True(Assert.Single(control["m-post"]).NeedsReview);
        var first = Assert.Single(reviewed["m-post"]);
        Assert.False(first.NeedsReview);
        Assert.Equal(new TimeOnly(15, 35), first.Time);
        Assert.Equal(new DateOnly(2026, 11, 22), first.Date);
        Assert.True(Assert.Single(reviewed["m-second"]).NeedsReview);
    }

    private sealed class LiveReviewClient(string draft) : ILocalAiClient
    {
        private readonly CodexCliAiClient _client = new();
        public int Reviews { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken token = default) => _client.GetModelsAsync(token);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken token = default)
        {
            if (!request.Question.StartsWith(AcademicNoticeExtractor.ScheduleReviewQuestion, StringComparison.Ordinal))
                return Task.FromResult(Reply(draft));
            Reviews++;
            return _client.CompleteAsync(request, token);
        }
    }

    private static AcademicNoticeExtractor Extractor(ILocalAiClient client) => new(client, null, reviewSchedules: true);

    private sealed class FuncClient(Func<AiRequest, AiCompletion> answer) : ILocalAiClient
    {
        public List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private static AiCompletion Reply(string text, long input = 0, long output = 0) =>
        new(text, AiCompletionStatus.Completed, "stop") { Usage = input == 0 ? null : new AiTokenUsage(input, output, input + output) };

    private sealed class ScriptedClient(params object[] replies) : ILocalAiClient
    {
        public List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return replies[Requests.Count - 1] switch
            {
                AiCompletion completion => Task.FromResult(completion),
                Exception error => Task.FromException<AiCompletion>(error),
                _ => throw new InvalidOperationException()
            };
        }
    }
}
