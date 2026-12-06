using System.Collections.Immutable;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicWave1RegressionFixesTests : IDisposable
{
    private const string OfficialGroup = "20001";
    private const string SecondOfficialGroup = "20002";
    private const string CommunityGroup = "20003";
    private static readonly DateTimeOffset BaseTime = new(2030, 5, 1, 2, 0, 0, TimeSpan.Zero);
    private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"wave1-fixes-{Guid.NewGuid():N}.db");
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private EncryptedMessageArchive? _archive;

    [Fact]
    public void ScheduleReviewDoesNotDowngradeLocationReplacementUpdateEvenWhenVerdictMarksSupplement()
    {
        var store = OpenStore();
        store.Enable([OfficialGroup], BaseTime);
        var originalSource = Source("orig-loc", 0, OfficialGroup);
        var original = new AcademicCandidate("课程设计提交", AcademicItemKind.Task,
            "课程设计于5月10日18:00前交至旧楼101纸本收件箱。", Date: new(2030, 5, 10), Time: new(18, 0),
            Location: "旧楼101", Details: "交至旧楼101纸本收件箱。", DateRole: AcademicDateRole.Deadline)
        {
            LocationEvidence = new(originalSource, "交至旧楼101纸本收件箱。")
        };
        ApplyOfficial(store, originalSource, original);
        var saved = Assert.Single(store.Snapshot().Items);

        var updateSource = Source("upd-loc", 1, OfficialGroup);
        const string updateText = "课程设计提交地点改为新楼205，改为电子版上传，截止时间仍为5月10日18:00。";
        var notice = new AcademicNotice(updateSource, updateText)
        {
            CatalogSavedItems = [saved],
            SavedItemsForComparison = [CompareOf(saved)]
        };
        var candidate = new AcademicCandidate("课程设计提交", AcademicItemKind.Task, updateText,
            Date: new(2030, 5, 10), Time: new(18, 0), Location: "新楼205", Change: AcademicChange.Update,
            Details: "改为电子版上传，提交地点改为新楼205。", DateRole: AcademicDateRole.Deadline)
        {
            TargetItemId = saved.Id,
            LocationEvidence = new(updateSource, "课程设计提交地点改为新楼205")
        };

        var reviewed = AcademicNoticeExtractor.ApplyScheduleVerdict(candidate, notice, new()
        {
            Consistent = true,
            Supplement = true
        });

        Assert.Equal(AcademicChange.Update, reviewed.Change);
        Assert.Equal(saved.Id, reviewed.TargetItemId);
        Assert.Null(reviewed.SameSavedItemId);

        ApplyOfficial(store, updateSource, reviewed);
        var finalItem = Assert.Single(OpenStore().Snapshot().Items);
        Assert.Equal(saved.Id, finalItem.Id);
        Assert.Equal("新楼205", finalItem.Value.Location);
        Assert.Equal("改为电子版上传，提交地点改为新楼205。", finalItem.Value.Details);
    }

    [Fact]
    public void DrawerCardDetailsPrefersFreshLayeredKeyPointsWhenFollowUpReplacedLayeredTextOnly()
    {
        var first = Source("first-layer", 0, OfficialGroup);
        var later = Source("later-layer", 1, OfficialGroup);
        var oldLayered = new AcademicCardLayeredText("测验提交", ["提交纸质稿至旧楼101"], []);
        var newLayered = new AcademicCardLayeredText("测验提交", ["改为线上提交", "地点调整为新楼205"], []);
        var before = new AcademicCandidate("测验提交", AcademicItemKind.Task, "测验提交至旧楼101。",
            Details: "提交纸质稿至旧楼101。")
        {
            LayeredText = oldLayered,
            LayeredTextEvidence = new(first, "测验提交至旧楼101。")
        };
        var after = before with
        {
            LayeredText = newLayered,
            LayeredTextEvidence = new(later, "改为线上提交，地点调整为新楼205。")
        };
        var revision = new AcademicRevision(before, first, later.SentAtUtc)
        {
            ResultValue = after,
            FollowUp = new(new(first, before.Evidence), new(later, "改为线上提交，地点调整为新楼205。"),
                "改为线上提交，地点调整为新楼205。", null)
        };
        var item = new AcademicItem("stale-details", after, AcademicItemStatus.Active, [first, later])
        {
            PreviousValues = [revision]
        };

        var row = new AcademicDrawer.AcademicDrawerRow(item, null);

        Assert.Equal("改为线上提交\n地点调整为新楼205", row.CardDetails);
    }

    [Fact]
    public async Task ScheduleReviewShowsPreviousSelectedSessionsAndProposedSessionsAndBlocksDowngradeOnSessionConflict()
    {
        var store = OpenStore();
        store.Enable([OfficialGroup], BaseTime);
        var origSource = Source("reg-orig", 0, OfficialGroup);
        var s1 = Session("第1场", new(2030, 5, 9), new(14, 0), new(16, 0), "北楼101", origSource);
        var s2 = Session("第2场", new(2030, 5, 10), new(14, 0), new(16, 0), "南楼203", origSource);
        var regCard = new AcademicCandidate("合成工坊报名", AcademicItemKind.Task,
            "合成工坊开放报名，截止5月8日18:00。", Date: new(2030, 5, 8), Time: new(18, 0),
            DateRole: AcademicDateRole.Deadline)
        {
            Registration = new("合成工坊") { Sessions = [s1, s2] }
        };
        ApplyOfficial(store, origSource, regCard);
        var saved = Assert.Single(store.Snapshot().Items);
        store.SetParticipation(saved.Id, true);
        store.SetRegistrationSession(saved.Id, s2, true);
        saved = Assert.Single(store.Snapshot().Items);

        var updateSource = Source("reg-move", 1, OfficialGroup);
        const string updateText = "合成工坊调整：第2场改到5月12日14:00–16:00，地点南楼203不变，其余场次不变。";
        var notice = new AcademicNotice(updateSource, updateText)
        {
            ExistingItems = [saved],
            CatalogSavedItems = [saved],
            SavedItemsForComparison = [CompareOf(saved)]
        };
        var extractReply = JsonSerializer.Serialize(new[]
        {
            new
            {
                source = "m1",
                disposition = "actionable",
                decision_reason = "第2场改期。",
                items = new[]
                {
                    new
                    {
                        title = "合成工坊报名",
                        kind = "task",
                        change = "update",
                        target_item = saved.Id,
                        evidence = updateText,
                        date_role = "deadline",
                        date = (string?)null,
                        time = (string?)null,
                        end_time = (string?)null,
                        registration = new
                        {
                            activity_title = "合成工坊",
                            sessions = new[]
                            {
                                new
                                {
                                    title = "第2场",
                                    title_quote = "第2场",
                                    notice_topic = "合成工坊",
                                    date = "2030-05-12",
                                    date_quote = "5月12日",
                                    time = "14:00",
                                    time_quote = "14:00",
                                    end_time = "16:00",
                                    end_time_quote = "16:00",
                                    location = "南楼203",
                                    location_quote = "地点南楼203不变",
                                    schedule_evidence = "第2场改到5月12日14:00–16:00，地点南楼203不变"
                                }
                            }
                        }
                    }
                }
            }
        });
        // Even if the review mistakenly returns supplement:true, the session-conflict guard blocks downgrade.
        const string reviewReply = """[{"id":"r1","consistent":true,"supplement":true,"rescheduled_session":"s2","schedule_change_affects_plans":true,"reason":"第2场改到5月12日"}]""";
        var client = new CapturingClient(extractReply, reviewReply);
        var extractor = new AcademicNoticeExtractor(client, materials: null, reviewSchedules: true);

        var extracted = await extractor.ExtractAsync([notice], verifyWithAi: true);
        var reviewed = Assert.Single(extracted[updateSource.MessageId]);

        Assert.NotNull(client.LastReviewQuestion);
        Assert.Contains("\"selected\":true", client.LastReviewQuestion, StringComparison.Ordinal);
        Assert.Contains("\"proposed_sessions\":", client.LastReviewQuestion, StringComparison.Ordinal);
        Assert.Equal(AcademicChange.Update, reviewed.Change);
        Assert.Equal(saved.Id, reviewed.TargetItemId);
        Assert.False(reviewed.NeedsReview);

        ApplyOfficial(store, updateSource, reviewed);
        var finalItem = Assert.Single(OpenStore().Snapshot().Items);
        Assert.Equal(new DateOnly(2030, 5, 8), finalItem.Value.Date);
        Assert.Equal(new TimeOnly(18, 0), finalItem.Value.Time);
        var sessions = finalItem.GetRegistrationSessions();
        Assert.Equal(2, sessions.Count);
        var slot1 = Assert.Single(sessions, s => s.Title == "第1场");
        var slot2 = Assert.Single(sessions, s => s.Title == "第2场");
        Assert.Equal(new DateOnly(2030, 5, 9), slot1.Date);
        Assert.Equal(new DateOnly(2030, 5, 12), slot2.Date);
        Assert.True(finalItem.IsRegistrationSessionSelected(slot2));
        Assert.False(finalItem.IsRegistrationSessionSelected(slot1));

        var calendar = finalItem.GetCalendarItems().ToArray();
        Assert.Equal(2, calendar.Length);
        Assert.Contains(calendar, entry => entry.Value.Date == new DateOnly(2030, 5, 8) && entry.Value.Time == new TimeOnly(18, 0));
        Assert.Contains(calendar, entry => entry.Value.Date == new DateOnly(2030, 5, 12) && entry.Value.Time == new TimeOnly(14, 0));
    }

    [Fact]
    public void CrossGroupConfirmedSessionRescheduleReplacesSlotAndMigratesSelection()
    {
        var store = OpenStore();
        store.Enable([OfficialGroup, SecondOfficialGroup], BaseTime);
        var firstSource = Source("cg-orig", 0, OfficialGroup);
        var s1 = Session("第1场", new(2030, 5, 9), new(14, 0), new(16, 0), "北楼101", firstSource);
        var s2 = Session("第2场", new(2030, 5, 10), new(14, 0), new(16, 0), "南楼203", firstSource);
        ApplyOfficial(store, firstSource, new AcademicCandidate("合成工坊报名", AcademicItemKind.Task,
            "合成工坊开放报名，截止5月8日18:00。", Date: new(2030, 5, 8), Time: new(18, 0),
            DateRole: AcademicDateRole.Deadline)
        {
            Registration = new("合成工坊") { Sessions = [s1, s2] }
        });
        var saved = Assert.Single(store.Snapshot().Items);
        store.SetParticipation(saved.Id, true);
        store.SetRegistrationSession(saved.Id, s2, true);

        var secondSource = Source("cg-move", 2, SecondOfficialGroup);
        var movedS2 = Session("第2场", new(2030, 5, 12), new(14, 0), new(16, 0), "南楼203", secondSource);
        var incoming = new AcademicCandidate("合成工坊报名", AcademicItemKind.Task,
            "合成工坊第2场改到5月12日14:00–16:00。", Date: new(2030, 5, 8), Time: new(18, 0),
            DateRole: AcademicDateRole.Deadline)
        {
            SameSavedItemId = saved.Id,
            ConfirmedScheduleChange = true,
            Registration = new("合成工坊") { Sessions = [movedS2] }
        };

        ApplyOfficial(store, secondSource, incoming);
        var finalItem = Assert.Single(OpenStore().Snapshot().Items);
        var slot2 = Assert.Single(finalItem.GetRegistrationSessions(), s => s.Title == "第2场");
        Assert.Equal(new DateOnly(2030, 5, 12), slot2.Date);
        Assert.True(finalItem.IsRegistrationSessionSelected(slot2));
        Assert.Contains(finalItem.GetCalendarItems(), entry => entry.Value.Date == new DateOnly(2030, 5, 12));
    }

    [Fact]
    public void PathBRescheduledSelectedSessionAutoMovesCalendarUnderMoveAutomatically()
    {
        var store = OpenStore();
        store.Enable([OfficialGroup], BaseTime);
        store.SaveAdvancedOptions(AcademicAdvancedOptions.Default with
        {
            HeldItemChange = AcademicHeldItemChange.MoveAutomatically
        });
        var firstSource = Source("pb-orig", 0, OfficialGroup);
        var s1 = Session("第1场", new(2030, 5, 9), new(14, 0), new(16, 0), "北楼101", firstSource);
        var s2 = Session("第2场", new(2030, 5, 10), new(14, 0), new(16, 0), "南楼203", firstSource);
        ApplyOfficial(store, firstSource, new AcademicCandidate("合成工坊报名", AcademicItemKind.Task,
            "合成工坊开放报名，截止5月8日18:00。", Date: new(2030, 5, 8), Time: new(18, 0),
            DateRole: AcademicDateRole.Deadline)
        {
            Registration = new("合成工坊") { Sessions = [s1, s2] }
        });
        var saved = Assert.Single(store.Snapshot().Items);
        store.SetParticipation(saved.Id, true);
        store.SetRegistrationSession(saved.Id, s2, true);
        saved = Assert.Single(store.Snapshot().Items);
        var s2Id = saved.RegistrationSessionId(s2);

        var moveSource = Source("pb-move", 1, OfficialGroup);
        var eventMove = new AcademicCandidate("合成工坊第2场", AcademicItemKind.Event,
            "第2场改到5月12日14:00–16:00。", Date: new(2030, 5, 12), Time: new(14, 0), EndTime: new(16, 0),
            DateRole: AcademicDateRole.Start, ScheduleEvidence: new(moveSource, "第2场改到5月12日14:00–16:00。"))
        {
            SameSavedItemId = saved.Id,
            RescheduledRegistrationSessionId = s2Id,
            ConfirmedScheduleChange = true
        };

        ApplyOfficial(store, moveSource, eventMove);
        var finalItem = Assert.Single(OpenStore().Snapshot().Items);
        Assert.Null(finalItem.UserScheduleUpdates);
        var slot2 = Assert.Single(finalItem.GetRegistrationSessions(), s => s.Title == "第2场");
        Assert.Equal(new DateOnly(2030, 5, 12), slot2.Date);
        Assert.True(finalItem.IsRegistrationSessionSelected(slot2));
        Assert.Contains(finalItem.GetCalendarItems(), entry => entry.Value.Date == new DateOnly(2030, 5, 12) && entry.Value.Time == new TimeOnly(14, 0));
    }

    [Fact]
    public async Task RegistrationSessionUpdateFillsMissingTimeAndLocationAndBlocksSupplementDowngrade()
    {
        var store = OpenStore();
        store.Enable([OfficialGroup], BaseTime);
        var origSource = Source("dev05-orig", 0, OfficialGroup);
        var initialSession = new AcademicRegistrationSession(new(2030, 5, 7), null, null, null, "下午",
            new(origSource, "讲座暂定下周二下午开展。"))
        {
            Title = "数据与算法专题讲座"
        };
        ApplyOfficial(store, origSource, new AcademicCandidate("前沿系列讲座报名", AcademicItemKind.Task,
            "前沿系列讲座开放报名，讲座暂定下周二下午开展。", Details: "安排在下周二下午，具体时刻和地点尚未核实。",
            DateRole: AcademicDateRole.Deadline)
        {
            Registration = new("第四期前沿系列专题讲座") { Session = initialSession }
        });
        var saved = Assert.Single(store.Snapshot().Items);

        var followUpSource = new AcademicSource("dev05-upd", OfficialGroup, "书院通知群",
            new DateTimeOffset(2030, 5, 6, 4, 0, 0, TimeSpan.Zero)) { PublisherKey = new string('A', 64) };
        const string followUpText = "明天下午4点10分在新教501开展前沿系列讲座，报名同学均可参加，请按时到场。";
        var notice = new AcademicNotice(followUpSource, followUpText)
        {
            ExistingItems = [saved],
            CatalogSavedItems = [saved],
            SavedItemsForComparison = [CompareOf(saved)]
        };
        var extractReply = JsonSerializer.Serialize(new[]
        {
            new
            {
                source = "m1",
                disposition = "actionable",
                decision_reason = "补充讲座具体时刻与地点。",
                items = new[]
                {
                    new
                    {
                        title = "前沿系列讲座报名",
                        kind = "task",
                        change = "update",
                        target_item = saved.Id,
                        evidence = followUpText,
                        summary = "前沿系列讲座将于5月7日16:10在新教501开展，报名同学请按时到场。",
                        date_role = "deadline",
                        date = (string?)null,
                        time = (string?)null,
                        end_time = (string?)null,
                        registration = new
                        {
                            activity_title = "第四期前沿系列专题讲座",
                            sessions = new[]
                            {
                                new
                                {
                                    title = "数据与算法专题讲座",
                                    title_quote = "数据与算法专题讲座",
                                    notice_topic = "第四期前沿系列专题讲座",
                                    date = "2030-05-07",
                                    date_quote = "明天",
                                    time = "16:10",
                                    time_quote = "下午4点10分",
                                    end_time = (string?)null,
                                    location = "新教501",
                                    location_quote = "在新教501开展前沿系列讲座",
                                    schedule_evidence = "明天下午4点10分在新教501开展前沿系列讲座"
                                }
                            }
                        }
                    }
                }
            }
        });
        const string reviewReply = """[{"id":"r1","consistent":true,"supplement":true,"reason":"补充了开场时刻与地点"}]""";
        var extractor = new AcademicNoticeExtractor(new CapturingClient(extractReply, reviewReply), null, reviewSchedules: true);
        var extracted = await extractor.ExtractAsync([notice], verifyWithAi: true);
        var candidate = Assert.Single(extracted[followUpSource.MessageId]);

        Assert.Equal(AcademicChange.Update, candidate.Change);
        var extractedSession = Assert.Single(Assert.IsType<AcademicRegistration>(candidate.Registration).GetSessions());
        Assert.Equal(new TimeOnly(16, 10), extractedSession.Time);
        Assert.Equal("新教501", extractedSession.Location);

        ApplyOfficial(store, followUpSource, candidate);
        var finalItem = Assert.Single(OpenStore().Snapshot().Items);
        var finalSession = Assert.Single(finalItem.GetRegistrationSessions());
        Assert.Equal(new DateOnly(2030, 5, 7), finalSession.Date);
        Assert.Equal(new TimeOnly(16, 10), finalSession.Time);
        Assert.Null(finalSession.ScheduleWording);
        Assert.Equal("新教501", finalSession.Location);
        Assert.Contains("新教501", finalItem.Value.Details);
    }

    [Fact]
    public void SupplementMergeFillsMissingSessionTimeAndLocationAcrossSameAndDifferentGroups()
    {
        var store = OpenStore();
        store.Enable([OfficialGroup, SecondOfficialGroup], BaseTime);
        var origSource = Source("supp-orig", 0, OfficialGroup);
        var incomplete = new AcademicRegistrationSession(new(2030, 5, 11), null, null, null, "下午",
            new(origSource, "工作坊定于5月11日下午。"))
        {
            Title = "设计工作坊"
        };
        ApplyOfficial(store, origSource, new AcademicCandidate("设计工作坊报名", AcademicItemKind.Task,
            "设计工作坊开放报名。", DateRole: AcademicDateRole.Deadline)
        {
            Registration = new("设计工作坊") { Session = incomplete }
        });
        var saved = Assert.Single(store.Snapshot().Items);

        // Same-group supplement fills time & end_time.
        var sameGroupSource = Source("supp-time", 1, OfficialGroup);
        var timed = new AcademicRegistrationSession(new(2030, 5, 11), new(15, 0), new(17, 0), null, null,
            new(sameGroupSource, "5月11日15:00-17:00举办。"))
        {
            Title = "设计工作坊"
        };
        ApplyOfficial(store, sameGroupSource, new AcademicCandidate("设计工作坊报名", AcademicItemKind.Task,
            "5月11日15:00-17:00举办。", DateRole: AcademicDateRole.Deadline)
        {
            SameSavedItemId = saved.Id,
            Registration = new("设计工作坊") { Session = timed }
        });
        var afterTime = Assert.Single(store.Snapshot().Items);
        var afterTimeSession = Assert.Single(afterTime.GetRegistrationSessions());
        Assert.Equal(new TimeOnly(15, 0), afterTimeSession.Time);
        Assert.Equal(new TimeOnly(17, 0), afterTimeSession.EndTime);
        Assert.Null(afterTimeSession.Location);

        // Cross-group supplement fills missing location while keeping original group's timing evidence.
        var otherGroupSource = Source("supp-loc", 2, SecondOfficialGroup);
        var located = new AcademicRegistrationSession(new(2030, 5, 11), new(15, 0), new(17, 0), "逸夫楼306", null,
            new(otherGroupSource, "地点在逸夫楼306。"))
        {
            Title = "设计工作坊",
            LocationEvidence = new(otherGroupSource, "地点在逸夫楼306。")
        };
        ApplyOfficial(store, otherGroupSource, new AcademicCandidate("设计工作坊报名", AcademicItemKind.Task,
            "地点在逸夫楼306。", DateRole: AcademicDateRole.Deadline)
        {
            SameSavedItemId = saved.Id,
            Registration = new("设计工作坊") { Session = located }
        });
        var finalItem = Assert.Single(OpenStore().Snapshot().Items);
        var finalSession = Assert.Single(finalItem.GetRegistrationSessions());
        Assert.Equal(new TimeOnly(15, 0), finalSession.Time);
        Assert.Equal("逸夫楼306", finalSession.Location);
        Assert.Equal(SecondOfficialGroup, finalSession.LocationEvidence?.Source.GroupId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OfficialFormalUpdateWakesDismissedUndatedReviewCardAndClearsStaleReview(bool viaSourceMerge)
    {
        var store = OpenStore();
        store.Enable([OfficialGroup], BaseTime);
        var origSource = Source("dev06-orig", 0, OfficialGroup);
        var rough = new AcademicCandidate("通识课期末考核", AcademicItemKind.Event,
            "期末考核大概在六月底，具体日期未定。", Details: "大概在六月底，具体日期未定。",
            DateRole: AcademicDateRole.Unspecified)
            .RequireReview(AcademicNoticeExtractor.UngroundedDateReviewReason);
        ApplyOfficial(store, origSource, rough);
        var saved = Assert.Single(store.Snapshot().Items);
        Assert.Equal(AcademicItemStatus.Review, saved.Status);
        store.Dismiss(saved.Id);
        Assert.Equal(AcademicItemStatus.Dismissed, Assert.Single(store.Snapshot().Items).Status);

        var formalSource = Source("dev06-formal", 2, OfficialGroup);
        const string formalText = "期末考核题已发布，请在6月25日前完成。";
        var formal = new AcademicCandidate("通识课期末考核", AcademicItemKind.Event, formalText,
            Date: new(2030, 6, 25), DateRole: AcademicDateRole.Deadline,
            Change: viaSourceMerge ? AcademicChange.Create : AcademicChange.Update,
            Details: "期末考核题已发布，要求6月25日前完成。",
            ScheduleEvidence: new(formalSource, formalText))
        {
            SameSavedItemId = viaSourceMerge ? saved.Id : null,
            TargetItemId = viaSourceMerge ? null : saved.Id,
            ResolvedSavedReviewConcern = true
        };

        ApplyOfficial(store, formalSource, formal);
        var revived = Assert.Single(OpenStore().Snapshot().Items);
        Assert.Equal(saved.Id, revived.Id);
        Assert.Equal(AcademicItemStatus.Active, revived.Status);
        Assert.Null(revived.Disposition);
        Assert.Equal(new DateOnly(2030, 6, 25), revived.Value.Date);
        Assert.False(revived.Value.NeedsReview);
        Assert.Null(revived.Value.ReviewReason);
        Assert.Equal("期末考核题已发布，要求6月25日前完成。", revived.Value.Details);
    }

    [Fact]
    public void DismissedVerifiedDatedCardWithoutNewTimingStaysDismissedOnMinorNote()
    {
        var store = OpenStore();
        store.Enable([OfficialGroup], BaseTime);
        var origSource = Source("dis-orig", 0, OfficialGroup);
        var original = new AcademicCandidate("社团交流会", AcademicItemKind.Event,
            "社团交流会定于5月18日19:00。", Date: new(2030, 5, 18), Time: new(19, 0),
            DateRole: AcademicDateRole.Start);
        ApplyOfficial(store, origSource, original);
        var saved = Assert.Single(store.Snapshot().Items);
        store.Dismiss(saved.Id);

        var noteSource = Source("dis-note", 1, OfficialGroup);
        var reminder = new AcademicCandidate("社团交流会", AcademicItemKind.Event,
            "提醒：社团交流会5月18日19:00照常举行。", Date: new(2030, 5, 18), Time: new(19, 0),
            DateRole: AcademicDateRole.Start)
        {
            SameSavedItemId = saved.Id
        };
        ApplyOfficial(store, noteSource, reminder);

        var after = Assert.Single(OpenStore().Snapshot().Items);
        Assert.Equal(AcademicItemStatus.Dismissed, after.Status);
    }

    [Fact]
    public async Task MultiSessionRegistrationWithNumberedHeadingsAnchoredWeekAndArrivalCutoffKeepsAllFiveSessions()
    {
        // Sent on Friday 2030-04-05 (Beijing time), anchoring "下周五" = 2030-04-12.
        var fridaySource = new AcademicSource("dev02-multi", CommunityGroup, "社团交流群",
            new DateTimeOffset(2030, 4, 5, 4, 0, 0, TimeSpan.Zero))
        {
            IsCommunity = true
        };
        const string noticeText =
            "星光艺术节将于4月12日（下周五）举办，现招募以下志愿岗位：\n\n" +
            "一、前期宣传\n" +
            "（二）引导志愿者\n" +
            "地点：东门广场 或 西门广场\n" +
            "时间（二选一）：\n" +
            "周三中午 11:10–12:40\n" +
            "周四中午 11:10–12:40\n\n" +
            "二、现场保障\n" +
            "（一）布场志愿者\n" +
            "时间：周五 14:30–15:30；21:30–22:30\n\n" +
            "（二）检票志愿者\n" +
            "招募两位，需要周五18:00前到位，提前用餐。\n" +
            "报名链接：https://example.org/festival";
        var reply = JsonSerializer.Serialize(new[]
        {
            new
            {
                source = "m1",
                disposition = "actionable",
                decision_reason = "多岗位志愿招募合并为一条报名主项。",
                items = new[]
                {
                    new
                    {
                        title = "星光艺术节",
                        display_title = "星光艺术节志愿者报名",
                        kind = "task",
                        change = "create",
                        evidence = noticeText,
                        summary = "通过报名链接报名，先到先得。",
                        date_role = "deadline",
                        date = (string?)null,
                        time = (string?)null,
                        end_time = (string?)null,
                        registration = new
                        {
                            activity_title = "星光艺术节",
                            sessions = new object[]
                            {
                                new
                                {
                                    title = "引导志愿者周三场",
                                    title_quote = "（二）引导志愿者",
                                    notice_topic = "星光艺术节",
                                    date = "2030-04-10",
                                    date_quote = "周三",
                                    time = "11:10",
                                    time_quote = "11:10",
                                    end_time = "12:40",
                                    end_time_quote = "12:40",
                                    location = "东门广场 或 西门广场",
                                    location_quote = "地点：东门广场 或 西门广场",
                                    schedule_evidence = "（二）引导志愿者\n地点：东门广场 或 西门广场\n时间（二选一）：\n周三中午 11:10–12:40"
                                },
                                new
                                {
                                    title = "引导志愿者周四场",
                                    title_quote = "（二）引导志愿者",
                                    notice_topic = "星光艺术节",
                                    date = "2030-04-11",
                                    date_quote = "周四",
                                    time = "11:10",
                                    time_quote = "11:10",
                                    end_time = "12:40",
                                    end_time_quote = "12:40",
                                    location = "东门广场 或 西门广场",
                                    location_quote = "地点：东门广场 或 西门广场",
                                    schedule_evidence = "（二）引导志愿者\n地点：东门广场 或 西门广场\n时间（二选一）：\n周三中午 11:10–12:40\n周四中午 11:10–12:40"
                                },
                                new
                                {
                                    title = "布场志愿者下午场",
                                    title_quote = "（一）布场志愿者",
                                    notice_topic = "星光艺术节",
                                    date = "2030-04-12",
                                    date_quote = "周五",
                                    time = "14:30",
                                    time_quote = "14:30",
                                    end_time = "15:30",
                                    end_time_quote = "15:30",
                                    schedule_evidence = "（一）布场志愿者\n时间：周五 14:30–15:30；21:30–22:30"
                                },
                                new
                                {
                                    title = "布场志愿者晚间场",
                                    title_quote = "（一）布场志愿者",
                                    notice_topic = "星光艺术节",
                                    date = "2030-04-12",
                                    date_quote = "周五",
                                    time = "21:30",
                                    time_quote = "21:30",
                                    end_time = "22:30",
                                    end_time_quote = "22:30",
                                    schedule_evidence = "（一）布场志愿者\n时间：周五 14:30–15:30；21:30–22:30"
                                },
                                new
                                {
                                    title = "检票志愿者",
                                    title_quote = "（二）检票志愿者",
                                    notice_topic = "星光艺术节",
                                    date = "2030-04-12",
                                    date_quote = "周五",
                                    time = (string?)null,
                                    end_time = (string?)null,
                                    schedule_evidence = "（二）检票志愿者\n招募两位，需要周五18:00前到位，提前用餐。"
                                }
                            }
                        }
                    }
                }
            }
        });
        var extractor = new AcademicNoticeExtractor(new CapturingClient(reply));
        var result = await extractor.ExtractCommunityAsync([new AcademicNotice(fridaySource, noticeText)], verifyWithAi: false);
        var candidate = Assert.Single(result[fridaySource.MessageId]);

        Assert.Empty(candidate.ScheduleProposals ?? []);
        var sessions = Assert.IsType<AcademicRegistration>(candidate.Registration).GetSessions();
        Assert.Equal(5, sessions.Count);
        Assert.Contains(sessions, s => s.Title == "引导志愿者周三场" && s.Date == new DateOnly(2030, 4, 10) && s.Time == new TimeOnly(11, 10) && s.EndTime == new TimeOnly(12, 40) && s.Location == "东门广场 或 西门广场");
        Assert.Contains(sessions, s => s.Title == "引导志愿者周四场" && s.Date == new DateOnly(2030, 4, 11) && s.Time == new TimeOnly(11, 10) && s.EndTime == new TimeOnly(12, 40));
        Assert.Contains(sessions, s => s.Title == "布场志愿者下午场" && s.Date == new DateOnly(2030, 4, 12) && s.Time == new TimeOnly(14, 30) && s.EndTime == new TimeOnly(15, 30));
        Assert.Contains(sessions, s => s.Title == "布场志愿者晚间场" && s.Date == new DateOnly(2030, 4, 12) && s.Time == new TimeOnly(21, 30) && s.EndTime == new TimeOnly(22, 30));
        Assert.Contains(sessions, s => s.Title == "检票志愿者" && s.Date == new DateOnly(2030, 4, 12) && s.Time is null);
    }

    [Fact]
    public async Task HallucinatedUnrelatedSessionTitleStillRejectedByRegistrationVerification()
    {
        var source = Source("dev02-bad-title", 0, OfficialGroup);
        const string noticeText = "校园跑将于5月10日举办，开放志愿报名：\n（一）补给站岗位\n时间：5月10日 08:00–10:00";
        var reply = JsonSerializer.Serialize(new[]
        {
            new
            {
                source = "m1",
                disposition = "actionable",
                items = new[]
                {
                    new
                    {
                        title = "校园跑",
                        kind = "task",
                        change = "create",
                        evidence = noticeText,
                        date_role = "deadline",
                        date = (string?)null,
                        time = (string?)null,
                        end_time = (string?)null,
                        registration = new
                        {
                            activity_title = "校园跑",
                            sessions = new[]
                            {
                                new
                                {
                                    title = "完全虚构的岗位名",
                                    title_quote = "（一）补给站岗位",
                                    notice_topic = "校园跑",
                                    date = "2030-05-10",
                                    date_quote = "5月10日",
                                    time = "08:00",
                                    time_quote = "08:00",
                                    end_time = "10:00",
                                    end_time_quote = "10:00",
                                    schedule_evidence = "（一）补给站岗位\n时间：5月10日 08:00–10:00"
                                }
                            }
                        }
                    }
                }
            }
        });
        var extractor = new AcademicNoticeExtractor(new CapturingClient(reply));
        var result = await extractor.ExtractAsync([new AcademicNotice(source, noticeText)], verifyWithAi: false);
        var candidate = Assert.Single(result[source.MessageId]);

        Assert.Empty(Assert.IsType<AcademicRegistration>(candidate.Registration).GetSessions());
        Assert.Single(candidate.ScheduleProposals ?? []);
    }

    [Fact]
    public async Task SummaryCitingReferencedSavedItemDatePreservesModelReviewReasonWhileHallucinatedDateIsStillFlagged()
    {
        var origSource = Source("dev04-orig", 0, OfficialGroup);
        var savedSession = Session("参访主场", new(2030, 5, 15), new(9, 0), new(12, 0), "新校区", origSource);
        var savedItem = new AcademicItem("saved-visit", new AcademicCandidate("书院参访活动", AcademicItemKind.Task,
            "书院参访活动计划于5月15日举办，欢迎报名。", DateRole: AcademicDateRole.Deadline)
        {
            Registration = new("书院参访活动") { Session = savedSession }
        }, AcademicItemStatus.Active, [origSource]);

        var followUpSource = Source("dev04-upd", 2, OfficialGroup);
        const string followUpText = "以下同学成功报名书院参访活动，请尽快扫码进群并备注姓名。";
        var notice = new AcademicNotice(followUpSource, followUpText)
        {
            CatalogSavedItems = [savedItem],
            SavedItemsForComparison = [CompareOf(savedItem)]
        };

        string BuildReply(string summary) => JsonSerializer.Serialize(new[]
        {
            new
            {
                source = "m1",
                disposition = "actionable",
                items = new[]
                {
                    new
                    {
                        title = "书院参访活动",
                        kind = "task",
                        change = "create",
                        same_saved_item = savedItem.Id,
                        evidence = followUpText,
                        summary,
                        date_role = "unspecified",
                        date = (string?)null,
                        time = (string?)null,
                        end_time = (string?)null,
                        needs_review = true,
                        review_reason = "入选名单和二维码尚未提供，无法确认本人是否入选。"
                    }
                }
            }
        });

        var validSummaryReply = BuildReply("入选同学请尽快扫码进群；原报名通知计划于5月15日举办活动，本轮未附名单。");
        var validResult = await new AcademicNoticeExtractor(new CapturingClient(validSummaryReply))
            .ExtractAsync([notice], verifyWithAi: false);
        var validCandidate = Assert.Single(validResult[followUpSource.MessageId]);
        Assert.Equal("入选名单和二维码尚未提供，无法确认本人是否入选。", validCandidate.ReviewReason);
        Assert.Equal(AcademicReviewReasonOrigin.Model, validCandidate.ReviewReasonOrigin);

        var hallucinatedSummaryReply = BuildReply("入选同学请尽快扫码进群；活动改在5月28日举办。");
        var hallucinatedResult = await new AcademicNoticeExtractor(new CapturingClient(hallucinatedSummaryReply))
            .ExtractAsync([notice], verifyWithAi: false);
        var hallucinatedCandidate = Assert.Single(hallucinatedResult[followUpSource.MessageId]);
        Assert.Equal("模型摘要中的时间表述未能从引用的原文直接核实，请确认。", hallucinatedCandidate.ReviewReason);
        Assert.Equal(AcademicReviewReasonOrigin.Rule, hallucinatedCandidate.ReviewReasonOrigin);
    }

    [Fact]
    public async Task CommunityOriginalPublisherCancelsOffCalendarCommunityCardWhileCommunityRumorCannotCancelOfficialCard()
    {
        var store = OpenStore();
        store.Enable([OfficialGroup], BaseTime);
        store.SetCommunityScope([CommunityGroup], BaseTime);

        // 1. Off-calendar community card created by publisher "monitor".
        var monitorKey = new string('B', 64);
        var studentKey = new string('C', 64);
        var commOrigin = new AcademicSource("cm-1", CommunityGroup, "2班同学群", BaseTime.AddHours(1), PublisherKey: monitorKey)
        {
            IsCommunity = true
        };
        var commCard = new AcademicCandidate("班会", AcademicItemKind.Event,
            "周三（5月8日）晚8点开班会，明远楼105。", Date: new(2030, 5, 8), Time: new(20, 0), Location: "明远楼105",
            DateRole: AcademicDateRole.Start);
        ApplyCommunity(store, commOrigin, commCard);
        var savedComm = Assert.Single(store.Snapshot().Items);
        Assert.Empty(savedComm.GetCalendarItems());

        var cancelSource = new AcademicSource("cm-2", CommunityGroup, "2班同学群", BaseTime.AddDays(1), PublisherKey: monitorKey)
        {
            IsCommunity = true
        };
        const string cancelText = "通知：本周三的班会取消。";
        var cancelNotice = new AcademicNotice(cancelSource, cancelText)
        {
            CatalogSavedItems = [savedComm],
            SavedItemsForComparison = [CompareOf(savedComm)]
        };
        var cancelExtract = JsonSerializer.Serialize(new[]
        {
            new
            {
                source = "m1",
                disposition = "actionable",
                items = new[]
                {
                    new
                    {
                        title = "班会",
                        kind = "event",
                        change = "cancel",
                        same_saved_item = savedComm.Id,
                        evidence = cancelText,
                        date_role = "start",
                        date = (string?)null,
                        time = (string?)null,
                        end_time = (string?)null
                    }
                }
            }
        });
        const string cancelVerdict = """[{"id":"r1","consistent":true,"calendar_change":"cancel","cancellation_scope":"whole","calendar_change_quote":"通知：本周三的班会取消。","reason":"原发布人明确取消班会"}]""";
        var extractor = new AcademicNoticeExtractor(new CapturingClient(cancelExtract, cancelVerdict), null, reviewSchedules: true);
        var cancelResult = await extractor.ExtractCommunityAsync([cancelNotice], verifyWithAi: true);
        var cancelCandidate = Assert.Single(cancelResult[cancelSource.MessageId]);
        Assert.True(cancelCandidate.CancelsWholeSchedule);
        Assert.False(cancelCandidate.NeedsReview);

        ApplyCommunity(store, cancelSource, cancelCandidate);
        var cancelledComm = Assert.Single(store.Snapshot().Items, i => i.Id == savedComm.Id);
        Assert.Equal(AcademicItemStatus.Cancelled, cancelledComm.Status);

        // 2. Off-calendar official card: a community rumor emitting change="cancel"+same_saved_item must NOT crash or cancel it.
        var offOrigin = Source("off-1", 0, OfficialGroup);
        var offCard = new AcademicCandidate("校准实验课", AcademicItemKind.Event,
            "校准实验课排在5月20日13:50，地点蓝梭坞3室。", Date: new(2030, 5, 20), Time: new(13, 50), Location: "蓝梭坞3室",
            DateRole: AcademicDateRole.Start);
        ApplyOfficial(store, offOrigin, offCard);
        var savedOff = Assert.Single(store.Snapshot().Items, i => i.Value.Title == "校准实验课");
        Assert.Empty(savedOff.GetCalendarItems());

        var rumorSource = new AcademicSource("cm-rumor", CommunityGroup, "2班同学群", BaseTime.AddDays(2), PublisherKey: studentKey)
        {
            IsCommunity = true
        };
        const string rumorText = "听说20日那节校准实验课要停，课程群还没通知。";
        var rumorNotice = new AcademicNotice(rumorSource, rumorText)
        {
            CatalogSavedItems = [savedOff],
            SavedItemsForComparison = [CompareOf(savedOff)]
        };
        var rumorExtract = JsonSerializer.Serialize(new[]
        {
            new
            {
                source = "m1",
                disposition = "actionable",
                items = new[]
                {
                    new
                    {
                        title = "校准实验课",
                        kind = "event",
                        change = "cancel",
                        same_saved_item = savedOff.Id,
                        evidence = rumorText,
                        date_role = "start",
                        date = (string?)null,
                        time = (string?)null,
                        end_time = (string?)null
                    }
                }
            }
        });
        var rumorResult = await new AcademicNoticeExtractor(new CapturingClient(rumorExtract))
            .ExtractCommunityAsync([rumorNotice], verifyWithAi: false);
        var rumorCandidate = Assert.Single(rumorResult[rumorSource.MessageId]);
        Assert.Equal(AcademicChange.Create, rumorCandidate.Change);
        Assert.Null(rumorCandidate.SameSavedItemId);
        Assert.True(rumorCandidate.NeedsReview);

        ApplyCommunity(store, rumorSource, rumorCandidate);
        var finalOff = Assert.Single(OpenStore().Snapshot().Items, i => i.Id == savedOff.Id);
        Assert.Equal(AcademicItemStatus.Active, finalOff.Status);
    }

    [Fact]
    public async Task ScheduleReviewPassesPreviousReviewReasonAndResolvesReviewCardWhenLocationIsFilled()
    {
        var store = OpenStore();
        store.Enable([OfficialGroup], BaseTime);
        var origSource = Source("ar17-orig", 0, OfficialGroup);
        var initial = new AcademicCandidate("图层答疑", AcademicItemKind.Event,
            "图层答疑安排在5月26日11:10，借到房间后另行通知。", Date: new(2030, 5, 26), Time: new(11, 10),
            Details: "时间已定，房间待公布。", DateRole: AcademicDateRole.Start)
            .RequireModelReview("答疑房间尚未公布。");
        ApplyOfficial(store, origSource, initial);
        var saved = Assert.Single(store.Snapshot().Items);
        Assert.Equal(AcademicItemStatus.Review, saved.Status);

        var replySource = Source("ar17-loc", 1, OfficialGroup);
        const string replyText = "房间借好了，苇镜格7室。";
        var notice = new AcademicNotice(replySource, replyText)
        {
            Context = [new AcademicNotice(origSource, initial.Evidence) { IsExplicitReplyContext = true }],
            ExistingItems = [saved],
            CatalogSavedItems = [saved],
            SavedItemsForComparison = [CompareOf(saved)]
        };
        var extractReply = JsonSerializer.Serialize(new[]
        {
            new
            {
                source = "m1",
                disposition = "actionable",
                items = new[]
                {
                    new
                    {
                        title = "图层答疑",
                        kind = "event",
                        change = "create",
                        same_saved_item = saved.Id,
                        evidence = replyText,
                        summary = "图层答疑地点已确定为苇镜格7室。",
                        location = "苇镜格7室",
                        location_quote = "苇镜格7室",
                        date_role = "start",
                        date = (string?)null,
                        time = (string?)null,
                        end_time = (string?)null
                    }
                }
            }
        });
        const string reviewReply = """[{"id":"r1","consistent":true,"supplement":true,"model_concern_resolved":true,"reason":"已补齐此前待定的答疑房间。"}]""";
        var client = new CapturingClient(extractReply, reviewReply);
        var extractor = new AcademicNoticeExtractor(client, null, reviewSchedules: true);

        var extracted = await extractor.ExtractAsync([notice], verifyWithAi: true);
        var candidate = Assert.Single(extracted[replySource.MessageId]);

        Assert.NotNull(client.LastReviewQuestion);
        Assert.Contains("\"review_reason\":\"答疑房间尚未公布。\"", client.LastReviewQuestion, StringComparison.Ordinal);
        Assert.True(candidate.ResolvedSavedReviewConcern);

        ApplyOfficial(store, replySource, candidate);
        var resolved = Assert.Single(OpenStore().Snapshot().Items);
        Assert.Equal(saved.Id, resolved.Id);
        Assert.Equal(AcademicItemStatus.Active, resolved.Status);
        Assert.Equal("苇镜格7室", resolved.Value.Location);
        Assert.False(resolved.Value.NeedsReview);
        Assert.Null(resolved.Value.ReviewReason);
        Assert.Equal("图层答疑地点已确定为苇镜格7室。", resolved.Value.Details);
    }

    [Fact]
    public async Task ContextClaimedDeadlineOnSessionRescheduleUpdateDoesNotAdoptSessionDateFromCurrentMessage()
    {
        var origSource = Source("ctx-orig", 0, OfficialGroup);
        var s1 = Session("第1场", new(2030, 5, 9), new(14, 0), new(16, 0), "北楼101", origSource);
        var s2 = Session("第2场", new(2030, 5, 10), new(14, 0), new(16, 0), "南楼203", origSource);
        var saved = new AcademicItem("saved-ctx", new AcademicCandidate("合成工坊报名", AcademicItemKind.Task,
            "合成工坊开放报名，报名截止5月8日18:00。", Date: new(2030, 5, 8), Time: new(18, 0),
            DateRole: AcademicDateRole.Deadline)
        {
            Registration = new("合成工坊") { Sessions = [s1, s2] }
        }, AcademicItemStatus.Active, [origSource]);

        var updateSource = Source("ctx-upd", 1, OfficialGroup);
        const string updateText = "合成工坊调整：第2场改到5月12日14:00–16:00，地点南楼203不变，其余场次不变。";
        var notice = new AcademicNotice(updateSource, updateText)
        {
            Context = [new AcademicNotice(origSource, "合成工坊开放报名，报名截止5月8日18:00。") { IsExplicitReplyContext = true }],
            ExistingItems = [saved],
            CatalogSavedItems = [saved],
            SavedItemsForComparison = [CompareOf(saved)]
        };
        var extractReply = JsonSerializer.Serialize(new[]
        {
            new
            {
                source = "m1",
                disposition = "actionable",
                items = new[]
                {
                    new
                    {
                        title = "合成工坊报名",
                        kind = "task",
                        change = "update",
                        target_item = saved.Id,
                        evidence = updateText,
                        date_role = "deadline",
                        date = "2030-05-08",
                        date_quote = "5月8日",
                        time = "18:00",
                        time_quote = "18:00",
                        end_time = (string?)null,
                        schedule_source = "m2",
                        schedule_evidence = "合成工坊开放报名，报名截止5月8日18:00。",
                        registration = new
                        {
                            activity_title = "合成工坊",
                            sessions = new[]
                            {
                                new
                                {
                                    title = "第2场",
                                    title_quote = "第2场",
                                    notice_topic = "合成工坊",
                                    date = "2030-05-12",
                                    date_quote = "5月12日",
                                    time = "14:00",
                                    time_quote = "14:00",
                                    end_time = "16:00",
                                    end_time_quote = "16:00",
                                    location = "南楼203",
                                    location_quote = "地点南楼203不变",
                                    schedule_evidence = "第2场改到5月12日14:00–16:00，地点南楼203不变"
                                }
                            }
                        }
                    }
                }
            }
        });
        // Without ScheduleReview (simulating Round 1 before lookup), primary Date must NOT erroneously become 2030-05-12!
        var result = await new AcademicNoticeExtractor(new CapturingClient(extractReply))
            .ExtractAsync([notice], verifyWithAi: false);
        var candidate = Assert.Single(result[updateSource.MessageId]);
        Assert.NotEqual(new DateOnly(2030, 5, 12), candidate.Date);
        Assert.Null(candidate.Date);
        Assert.Single(Assert.IsType<AcademicRegistration>(candidate.Registration).GetSessions(), s => s.Date == new DateOnly(2030, 5, 12));
    }

    [Fact]
    public void PromptIncludesWave1ClarificationsForMissingLocationUnreachableLinkAndMandatoryDeadlines()
    {
        Assert.Contains("仅地点/教室暂未公布或待补", AcademicExtractionPrompt.OfficialQuestion, StringComparison.Ordinal);
        Assert.Contains("外链/附件未读到（material_read=false）导致场次暂缺时", AcademicExtractionPrompt.OfficialQuestion, StringComparison.Ordinal);
        Assert.Contains("仅因外链未读到而缺报名场次时", AcademicExtractionPrompt.LinkedMaterialRules, StringComparison.Ordinal);
        Assert.Contains("课程/行政必办截止", AcademicExtractionPrompt.RelevanceRuleModule, StringComparison.Ordinal);
        Assert.DoesNotContain("考勤、正式截止、", AcademicExtractionPrompt.RelevanceRuleModule, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        _archive?.Dispose();
        if (File.Exists(_path)) File.Delete(_path);
        var wal = _path + "-wal";
        var shm = _path + "-shm";
        if (File.Exists(wal)) File.Delete(wal);
        if (File.Exists(shm)) File.Delete(shm);
    }

    private AcademicWorkflowStore OpenStore()
    {
        _archive?.Dispose();
        _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
        _archive.BindAccount("10001");
        return new AcademicWorkflowStore(_archive, "10001");
    }

    private static AcademicSource Source(string id, int daysAfter, string groupId) =>
        new(id, groupId, "测试群", BaseTime.AddDays(daysAfter)) { PublisherKey = new string('A', 64) };

    private static AcademicRegistrationSession Session(string title, DateOnly date, TimeOnly start, TimeOnly end,
        string location, AcademicSource source) =>
        new(date, start, end, location, null, new(source, $"{title} {date:MM-dd} {start:HH:mm}–{end:HH:mm} {location}"))
        {
            Title = title,
            LocationEvidence = new(source, location)
        };

    private static AcademicSavedItemComparison CompareOf(AcademicItem item) =>
        new(item.Value.DisplayTitle ?? item.Value.Title, item.Value.Kind, item.Value.Course, item.Value.Audience,
            item.Value.DateRole, item.Value.Date, item.Value.Time, item.Value.EndTime, item.Value.Location,
            item.Value.ScheduleWording, item.Value.Registration?.ActivityTitle, null,
            item.Sources.Any(s => !s.IsCommunity), item.IsCompleted)
        {
            ItemId = item.Id,
            IsReview = item.Status == AcademicItemStatus.Review || item.Value.NeedsReview,
            HasSessions = item.GetRegistrationSessions().Count > 0
        };

    private static void ApplyOfficial(AcademicWorkflowStore store, AcademicSource source, params AcademicCandidate[] candidates)
    {
        Assert.True(store.Enqueue(source));
        var job = Assert.Single(store.GetDueJobs(source.SentAtUtc, 8), j => j.Source.MessageId == source.MessageId);
        var captured = store.GetModelContextItems(job, new HashSet<string>(), 16);
        var context = new Dictionary<string, IReadOnlyList<AcademicItem>> { [job.Source.MessageId] = captured };
        Assert.Single(store.ApplyBatch([(job, candidates)], source.SentAtUtc, context));
    }

    private static void ApplyCommunity(AcademicWorkflowStore store, AcademicSource source, params AcademicCandidate[] candidates)
    {
        var snapshot = store.Snapshot();
        var from = snapshot.CommunityThroughUtc ?? BaseTime;
        var through = source.SentAtUtc.AddMinutes(1);
        Assert.True(store.TryApplyCommunityBatch(snapshot.CommunityAuthorizationVersion, from, through,
            [(source, candidates)]));
    }

    private sealed class CapturingClient(string extractionReply, string? reviewReply = null) : ILocalAiClient
    {
        public string? LastReviewQuestion { get; private set; }

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Question.StartsWith(AcademicNoticeExtractor.ScheduleReviewQuestion, StringComparison.Ordinal))
            {
                LastReviewQuestion = request.Question;
                return Task.FromResult(new AiCompletion(reviewReply ?? "[]", AiCompletionStatus.Completed, "stop"));
            }
            return Task.FromResult(new AiCompletion(extractionReply, AiCompletionStatus.Completed, "stop"));
        }
    }
}
