using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Synthetic posts and scripted fake model replies only; no storage, network or real archive.</summary>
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
    public async Task An_image_reading_without_the_image_sent_is_not_reviewed_and_stays_a_suggestion()
    {
        var notice = new AcademicNotice(Source, "H 引〕 ework 3\n截 二 时 间 ] 1 一 《 4 21 : 23") { IsImageText = true };
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new { title = "Homework 3", kind = "task", evidence = "Homework 3 截止时间 11-22 21:23",
                change = "create", date_role = "deadline", date = "2026-11-22", time = "21:23" } } }
        });
        var client = new ScriptedClient(Reply(reply));

        var candidate = Assert.Single((await Extractor(client).ExtractAsync([notice]))["m-post"]);

        Assert.Single(client.Requests);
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

        var candidate = Assert.Single((await Extractor(new ScriptedClient(Reply(reply), Reply(verdict)))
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
    [InlineData("11月20日交实验报告可能需要打印。", true)]
    [InlineData("实验报告初定11月20日交。", false)]
    public async Task A_doubt_word_beside_the_date_is_settled_by_the_review(string post, bool dateIsFirm)
    {
        var reply = JsonSerializer.Serialize(new[]
        {
            new { source = "m1", items = new[] { new { title = "实验报告", kind = "task", evidence = post, change = "create",
                date = "2026-11-20", date_quote = "11月20日" } } }
        });
        Assert.Equal(AcademicNoticeExtractor.TentativeScheduleReviewReason, Assert.Single((await new AcademicNoticeExtractor(
            new ScriptedClient(Reply(reply))).ExtractAsync([new AcademicNotice(Source, post)]))["m-post"]).ReviewReason);
        var verdict = dateIsFirm ? """[{"id":"r1","consistent":true}]""" : """[{"id":"r1","consistent":false,"reason":"日期只是初定。"}]""";

        var candidate = Assert.Single((await Extractor(new ScriptedClient(Reply(reply), Reply(verdict)))
            .ExtractAsync([new AcademicNotice(Source, post)]))["m-post"]);

        Assert.Equal(!dateIsFirm, candidate.NeedsReview);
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
