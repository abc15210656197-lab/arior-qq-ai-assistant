using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>
/// Full compact catalog + unified target/dedup validation + Round 2 on-demand saved-item detail expansion.
/// </summary>
public sealed class AcademicCatalogExpansionTests : IDisposable
{
    private const string Account = "200001";
    private const string GroupA = "40001";
    private const string GroupB = "40002";
    private const string HiddenGroup = "40003";
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 24, 2, 0, 0, TimeSpan.Zero); // 2026-11-24 10:00 Beijing
    private static readonly DateOnly Today = new(2026, 11, 24);
    private static readonly JsonSerializerOptions WireJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string _path = Path.Combine(@"D:\QQ-AI-Assistant\Temp", $"academic-catalog-{Guid.NewGuid():N}.db");
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private EncryptedMessageArchive? _archive;

    [Fact]
    public void FullCompactCatalogIncludesOverSixItemsUndatedAndRecentExpiredWhileFilteringTimetableOldExpiredAndUnauthorized()
    {
        var store = Open();
        store.Enable([GroupA, GroupB, HiddenGroup], BaseTime.AddDays(-60));

        // 10 upcoming items in GroupA (well beyond the old Top-6 cap)
        for (var i = 1; i <= 10; i++)
        {
            Seed(store, $"upcoming-{i}", BaseTime.AddDays(-2).AddMinutes(i),
                new AcademicCandidate($"力学实验第{i}次", AcademicItemKind.Task, $"请完成力学实验第{i}次。",
                    Course: "大学物理", Audience: "本科生", Date: Today.AddDays(i), Time: new(18, 0),
                    Location: $"物理楼{i}01", DateRole: AcademicDateRole.Deadline));
        }

        // 1 undated pure notice
        Seed(store, "undated-notice", BaseTime.AddDays(-5),
            new AcademicCandidate("期中成绩复核入口说明", AcademicItemKind.Notice, "期中成绩复核入口已开放，见教务网。"));

        // 1 recently expired item (15 days ago — inside 30-day window)
        Seed(store, "recent-expired", BaseTime.AddDays(-20),
            new AcademicCandidate("线性代数阶段测验", AcademicItemKind.Event, "线性代数阶段测验11月9日举行。",
                Date: Today.AddDays(-15), Time: new(14, 0), DateRole: AcademicDateRole.Start));

        // 1 registration whose deadline expired 45 days ago, but whose session is upcoming (must stay in catalog)
        var regSource = new AcademicSource("reg-old-dl", GroupA, "学院通知", BaseTime.AddDays(-50));
        var futureSession = new AcademicRegistrationSession(Today.AddDays(5), new(15, 0), new(17, 0), "大礼堂", null,
            new AcademicScheduleEvidence(regSource, "11月29日15:00在大礼堂举行。"))
        { Title = "学术大师面对面" };
        Seed(store, regSource.MessageId, regSource.SentAtUtc,
            new AcademicCandidate("大师讲坛报名", AcademicItemKind.Task, "大师讲坛报名截止10月10日。",
                Date: Today.AddDays(-45), DateRole: AcademicDateRole.Deadline)
            { Registration = new AcademicRegistration("大师讲坛") { Sessions = [futureSession] } });

        // 1 cross-group authorized item in GroupB
        Seed(store, "group-b-item", BaseTime.AddDays(-1),
            new AcademicCandidate("书院读书会", AcademicItemKind.Event, "书院读书会11月26日举行。",
                Date: Today.AddDays(2), DateRole: AcademicDateRole.Start), GroupB);

        // Excluded: stale expired item (45 days ago, no future sessions)
        Seed(store, "stale-expired", BaseTime.AddDays(-50),
            new AcademicCandidate("国庆前旧作业", AcademicItemKind.Task, "10月10日前交作业。",
                Date: Today.AddDays(-45), DateRole: AcademicDateRole.Deadline));

        // Excluded: routine timetable course
        store.ReplaceTimetable("2026-1", "2026秋", "https://ehallapp.nju.edu.cn/timetable",
        [
            new AcademicCourseOccurrence("微积分", Today.AddDays(1), new(8, 0), new(9, 50), "仙二101")
        ], BaseTime.AddDays(-30));

        // Excluded: dismissed item
        var dismissed = Seed(store, "dismissed-msg", BaseTime.AddDays(-1),
            new AcademicCandidate("已关闭事项", AcademicItemKind.Task, "已关闭事项说明。", Date: Today.AddDays(3)));
        store.Dismiss(dismissed.Id);

        // Excluded: hidden/unauthorized group item
        Seed(store, "hidden-msg", BaseTime.AddDays(-1),
            new AcademicCandidate("隐藏群保密安排", AcademicItemKind.Event, "隐藏群保密安排11月25日举行。",
                Date: Today.AddDays(1), DateRole: AcademicDateRole.Start), HiddenGroup);

        // Included: manual item (so follow-up notices can recognize and link to manually entered schedules)
        store.SaveManual(null, new AcademicCandidate("手动私人待办", AcademicItemKind.Task, "手动", Date: Today.AddDays(1)));

        // Notice with zero 4-gram overlap against any saved item title
        var notices = new List<AcademicNotice>
        {
            new(new AcademicSource("paraphrased", GroupA, "学院通知", BaseTime), "那件事的时间改到明天下午了。")
        };
        store.AttachSavedItemComparisons(notices, new HashSet<string>(StringComparer.Ordinal) { GroupA, GroupB }, BaseTime);

        var catalog = notices[0].SavedItemsForComparison;
        // Expected: 10 upcoming + 1 undated + 1 recent expired + 1 registration with future session + 1 GroupB + 1 manual = 15 items
        Assert.Equal(15, catalog.Count);
        Assert.Equal(15, notices[0].CatalogSavedItems.Count);
        // Sorted stably by ItemId (Ordinal)
        Assert.Equal(catalog.Select(c => c.ItemId).OrderBy(id => id, StringComparer.Ordinal), catalog.Select(c => c.ItemId));

        var titles = catalog.Select(c => c.Title).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("力学实验第1次", titles);
        Assert.Contains("力学实验第10次", titles);
        Assert.Contains("期中成绩复核入口说明", titles);
        Assert.Contains("线性代数阶段测验", titles);
        Assert.Contains("大师讲坛报名", titles);
        Assert.Contains("书院读书会", titles);
        Assert.Contains("手动私人待办", titles);

        // Strict exclusions
        Assert.DoesNotContain("国庆前旧作业", titles);
        Assert.DoesNotContain("微积分", titles);
        Assert.DoesNotContain("已关闭事项", titles);
        Assert.DoesNotContain("隐藏群保密安排", titles);

        // Batch-independent short group codes keep saved_items_for_comparison byte-identical across groups
        Assert.Equal(AcademicExtractionWire.ShortGroupCode(GroupB), catalog.Single(c => c.Title == "书院读书会").GroupCode);
        Assert.Equal(AcademicExtractionWire.ShortGroupCode(GroupA), catalog.Single(c => c.Title == "力学实验第1次").GroupCode);
        Assert.Equal("manual", catalog.Single(c => c.Title == "手动私人待办").GroupCode);
        Assert.True(catalog.Single(c => c.Title == "手动私人待办").IsOfficial);
        Assert.True(catalog.Single(c => c.Title == "大师讲坛报名").HasSessions);

        // Keep each known primary venue available for comparison; full sessions and background stay on demand.
        Assert.All(catalog, entry =>
        {
            Assert.Null(entry.Course);
            Assert.Null(entry.Audience);
            if (entry.Title == "力学实验第1次") Assert.Equal("物理楼101", entry.Location);
            Assert.Empty(entry.ScheduledSessions);
            Assert.NotNull(entry.WireId);
            Assert.Equal(8, entry.WireId!.Length);
        });

        // Verify compact wire size per item (~70-105 B typical, far smaller than legacy ~300+ B)
        var req = new AiRequest(LocalAiDefaults.PreferredModelId, AcademicExtractionPrompt.OfficialQuestion,
            [new("m1", notices[0].Text)])
        {
            IsAcademicExtraction = true,
            AcademicGroupName = "学院通知",
            AcademicSavedItemComparisons = AcademicExtractionWire.SelectSavedItemComparisons(notices)
        };
        var wireRowsJson = JsonSerializer.Serialize(AcademicExtractionWire.ComparisonRows(req), WireJson);
        var avgBytes = Encoding.UTF8.GetByteCount(wireRowsJson) / (double)catalog.Count;
        Assert.True(avgBytes < 140, $"Expected compact catalog rows < 140 B/item on average, got {avgBytes:F1} B/item: {wireRowsJson}");
        Assert.Contains("物理楼101", wireRowsJson, StringComparison.Ordinal);
        Assert.DoesNotContain("本科生", wireRowsJson, StringComparison.Ordinal);
        Assert.DoesNotContain("隐藏群保密安排", wireRowsJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Round1DirectUpdateAndCancelTargetCatalogItemBeyondTopSixAndEnforceSameGroupAndEditSafety()
    {
        var store = Open();
        store.Enable([GroupA, GroupB], BaseTime.AddDays(-30));
        var visible = new HashSet<string>(StringComparer.Ordinal) { GroupA, GroupB };

        var seeded = new List<AcademicItem>();
        for (var i = 1; i <= 10; i++)
        {
            var title = i == 9 ? "第五章练习" : $"常规任务第{i}号";
            var displayTitle = i == 9 ? "大学物理第五章练习" : null;
            seeded.Add(Seed(store, $"item-msg-{i}", BaseTime.AddDays(-3).AddMinutes(i),
                new AcademicCandidate(title, AcademicItemKind.Task, $"请完成{title}。",
                    Date: Today.AddDays(3), DateRole: AcademicDateRole.Deadline, DisplayTitle: displayTitle)));
        }
        var crossGroup = Seed(store, "group-b-msg", BaseTime.AddDays(-2),
            new AcademicCandidate("书院辩论赛", AcademicItemKind.Event, "书院辩论赛11月27日举行。",
                Date: Today.AddDays(3), DateRole: AcademicDateRole.Start), GroupB);

        var targetUpdate = seeded[8]; // #9 with DisplayTitle != Title
        var targetCancel = seeded[9]; // #10

        // 1) Round 1 direct update via catalog WireId (no ExistingItems, no Context)
        var updateSource = new AcademicSource("upd-msg", GroupA, "学院通知", BaseTime);
        var updateNotices = new List<AcademicNotice>
        {
            new(updateSource, "大学物理第五章练习改到11月29日22:00前提交。")
        };
        store.AttachSavedItemComparisons(updateNotices, visible, BaseTime);
        Assert.Null(updateNotices[0].ExistingItems);

        var updateWireId = updateNotices[0].SavedItemsForComparison.Single(c => c.ItemId == targetUpdate.Id).WireId!;
        var client = new ScriptedClient(request =>
        {
            Assert.Empty(request.AcademicExistingItems);
            Assert.True(AcademicExtractionWire.IsValid(request, request.Evidence, request.AcademicExistingItems,
                request.AcademicSavedItemComparisons, request.AcademicExpandedSavedItems));
            return JsonSerializer.Serialize(new[]
            {
                new
                {
                    source = "m1",
                    disposition = "actionable",
                    decision_reason = "明确改期本群第五章练习",
                    items = new[]
                    {
                        new
                        {
                            title = "大学物理第五章练习", // matches DisplayTitle shown in compact catalog!
                            kind = "task",
                            evidence = "大学物理第五章练习改到11月29日22:00前提交。",
                            change = "update",
                            target_item = updateWireId,
                            date_role = "deadline",
                            date = "2026-11-29",
                            date_quote = "11月29日",
                            time = "22:00",
                            time_quote = "22:00"
                        }
                    }
                }
            });
        });

        var extracted = await new AcademicNoticeExtractor(client).ExtractAsync(updateNotices);
        Assert.Equal(1, client.Calls);
        var candidate = Assert.Single(extracted[updateSource.MessageId]);
        Assert.Equal(AcademicChange.Update, candidate.Change);
        Assert.Equal(targetUpdate.Id, candidate.TargetItemId);
        Assert.Equal(new DateOnly(2026, 11, 29), candidate.Date);
        Assert.Equal(new TimeOnly(22, 0), candidate.Time);
        Assert.False(candidate.NeedsReview);

        // Apply through store with unified CatalogSavedItems snapshot
        Assert.True(store.Enqueue(updateSource));
        var job = Assert.Single(store.GetDueJobs(BaseTime, 1));
        store.ApplyBatch([(job, [candidate])], BaseTime,
            modelContextItems: new Dictionary<string, IReadOnlyList<AcademicItem>>(StringComparer.Ordinal)
            {
                [updateSource.MessageId] = updateNotices[0].CatalogSavedItems
            });
        var updatedInStore = Assert.Single(store.Snapshot().Items, i => i.Id == targetUpdate.Id);
        Assert.Equal(new DateOnly(2026, 11, 29), updatedInStore.Value.Date);
        Assert.Equal(new TimeOnly(22, 0), updatedInStore.Value.Time);
        Assert.Equal("第五章练习", updatedInStore.Value.Title);

        // 2) Round 1 direct cancel via catalog WireId
        var cancelSource = new AcademicSource("cancel-msg", GroupA, "学院通知", BaseTime.AddMinutes(1));
        var cancelNotices = new List<AcademicNotice> { new(cancelSource, "常规任务第10号已取消。") };
        store.AttachSavedItemComparisons(cancelNotices, visible, BaseTime.AddMinutes(1));
        var cancelWireId = cancelNotices[0].SavedItemsForComparison.Single(c => c.ItemId == targetCancel.Id).WireId!;
        var cancelClient = new ScriptedClient(_ => JsonSerializer.Serialize(new[]
        {
            new
            {
                source = "m1",
                disposition = "actionable",
                items = new[]
                {
                    new
                    {
                        title = "常规任务第10号",
                        kind = "task",
                        evidence = "常规任务第10号已取消。",
                        change = "cancel",
                        target_item = cancelWireId
                    }
                }
            }
        }));
        var cancelExtracted = await new AcademicNoticeExtractor(cancelClient).ExtractAsync(cancelNotices);
        Assert.Equal(1, cancelClient.Calls);
        var cancelCandidate = Assert.Single(cancelExtracted[cancelSource.MessageId]);
        Assert.Equal(AcademicChange.Cancel, cancelCandidate.Change);
        Assert.Equal(targetCancel.Id, cancelCandidate.TargetItemId);
        Assert.False(cancelCandidate.NeedsReview);

        // 3) Cross-group catalog item MUST be rejected for target_item
        var crossWireId = cancelNotices[0].SavedItemsForComparison.Single(c => c.ItemId == crossGroup.Id).WireId!;
        var crossClient = new ScriptedClient(_ => JsonSerializer.Serialize(new[]
        {
            new
            {
                source = "m1",
                disposition = "actionable",
                items = new[]
                {
                    new
                    {
                        title = "书院辩论赛",
                        kind = "event",
                        evidence = "常规任务第10号已取消。",
                        change = "cancel",
                        target_item = crossWireId
                    }
                }
            }
        }));
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => new AcademicNoticeExtractor(crossClient).ExtractAsync(cancelNotices));
        Assert.Equal(DiagnosticFailure.ExtractionTargetItem, AcademicNoticeExtractor.RejectionReason(ex));

        // 4) Concurrent user edit safety: editing target after catalog capture blocks silent overwrite
        var editRaceSource = new AcademicSource("race-msg", GroupA, "学院通知", BaseTime.AddMinutes(2));
        var raceNotices = new List<AcademicNotice> { new(editRaceSource, "大学物理第五章练习改到11月30日提交。") };
        store.AttachSavedItemComparisons(raceNotices, visible, BaseTime.AddMinutes(2));
        store.SaveManual(targetUpdate.Id, updatedInStore.Value with { Location = "用户手动修改" });
        Assert.True(store.Enqueue(editRaceSource));
        var raceJob = Assert.Single(store.GetDueJobs(BaseTime.AddMinutes(2), 1));
        var raceCandidate = new AcademicCandidate("第五章练习", AcademicItemKind.Task, "大学物理第五章练习改到11月30日提交。",
            Date: new DateOnly(2026, 11, 30), Change: AcademicChange.Update)
        { TargetItemId = targetUpdate.Id };
        store.ApplyBatch([(raceJob, [raceCandidate])], BaseTime.AddMinutes(2),
            modelContextItems: new Dictionary<string, IReadOnlyList<AcademicItem>>(StringComparer.Ordinal)
            {
                [editRaceSource.MessageId] = raceNotices[0].CatalogSavedItems
            });
        Assert.Equal(new DateOnly(2026, 11, 29), store.Snapshot().Items.Single(i => i.Id == targetUpdate.Id).Value.Date);
    }

    [Fact]
    public async Task Round2ExpandItemsReRunsOnlyAmbiguousNoticePreservesCachePrefixAndBlocksUnauthorizedItems()
    {
        var store = Open();
        store.Enable([GroupA, HiddenGroup], BaseTime.AddDays(-30));
        var visible = new HashSet<string>(StringComparer.Ordinal) { GroupA };

        var hw = Seed(store, "hw-orig", BaseTime.AddDays(-2),
            new AcademicCandidate("微积分第三章作业", AcademicItemKind.Task, "微积分第三章作业11月27日前提交。",
                Course: "微积分", Date: Today.AddDays(3), DateRole: AcademicDateRole.Deadline));
        var talk = Seed(store, "talk-orig", BaseTime.AddDays(-3),
            new AcademicCandidate("青年学者论坛", AcademicItemKind.Event, "青年学者论坛定于11月26日15:00在仙二201举行，面向大一新生。",
                Course: "新生导学", Audience: "大一新生", Date: Today.AddDays(2), Time: new(15, 0),
                Location: "仙二201", DateRole: AcademicDateRole.Start));
        var hidden = Seed(store, "hidden-orig", BaseTime.AddDays(-1),
            new AcademicCandidate("秘密内部会议", AcademicItemKind.Event, "秘密内部会议明天在行政楼举行。",
                Location: "行政楼", Date: Today.AddDays(1), DateRole: AcademicDateRole.Start), HiddenGroup);

        var noticeA = new AcademicNotice(new AcademicSource("n-clear", GroupA, "学院通知", BaseTime),
            "提醒：微积分第三章作业11月27日前提交。");
        var noticeB = new AcademicNotice(new AcademicSource("n-ambig", GroupA, "学院通知", BaseTime.AddSeconds(10)),
            "仙二201那场面向大一新生的论坛改到11月28日16:00举行。");
        var notices = new List<AcademicNotice> { noticeA, noticeB };
        store.AttachSavedItemComparisons(notices, visible, BaseTime.AddSeconds(10));

        var hwWireId = notices[0].SavedItemsForComparison.Single(c => c.ItemId == hw.Id).WireId!;
        var talkWireId = notices[0].SavedItemsForComparison.Single(c => c.ItemId == talk.Id).WireId!;
        var capturedRequests = new List<AiRequest>();
        var round = 0;
        var client = new ScriptedClient(request =>
        {
            capturedRequests.Add(request);
            _ = CodexCliAiClient.Prepare(request); // Full policy + wire validation
            round++;
            if (round == 1)
            {
                // Round 1: Notice A settled directly; Notice B requests expand_items for talk + unauthorized hidden ID
                return JsonSerializer.Serialize(new object[]
                {
                    new
                    {
                        source = "m1",
                        disposition = "actionable",
                        items = new[]
                        {
                            new
                            {
                                title = "微积分第三章作业",
                                kind = "task",
                                evidence = noticeA.Text,
                                change = "create",
                                same_saved_item = hwWireId,
                                date_role = "deadline",
                                date = "2026-11-27",
                                date_quote = "11月27日"
                            }
                        }
                    },
                    new
                    {
                        source = "m2",
                        disposition = "background",
                        decision_reason = "需要核对论坛的原地点与受众后再确认变更目标。",
                        items = Array.Empty<object>(),
                        lookup = new
                        {
                            complete = false,
                            expand_items = new[] { talkWireId, hidden.Id }
                        }
                    }
                });
            }

            // Round 2: ONLY Notice B is re-run, with expanded details for talk (and NEVER hidden)
            return JsonSerializer.Serialize(new object[]
            {
                new
                {
                    source = "m1",
                    disposition = "actionable",
                    decision_reason = "已对照原地点仙二201与受众大一新生，确认改期目标。",
                    items = new[]
                    {
                        new
                        {
                            title = "青年学者论坛",
                            kind = "event",
                            evidence = noticeB.Text,
                            change = "update",
                            target_item = talkWireId,
                            date_role = "start",
                            date = "2026-11-28",
                            date_quote = "11月28日",
                            time = "16:00",
                            time_quote = "16:00"
                        }
                    },
                    lookup = new { complete = true }
                }
            });
        });

        var extractor = new AcademicNoticeExtractor(client);
        // Zero message budget (MaxTotalMessages = 0) verifies expand_items does NOT require chat-message quota
        var result = await AcademicContextExpansion.RunAsync(
            notices,
            part => extractor.ExtractAsync(part),
            (notice, expansionRequest, _) =>
            {
                Assert.False(expansionRequest.HasMessageLookup);
                Assert.Equal(2, expansionRequest.RequestedExpandItemIds.Count);
                var details = store.ResolveSavedItemDetails(notice, expansionRequest.RequestedExpandItemIds, visible, out var rejected);
                Assert.Equal(1, rejected);
                var single = Assert.Single(details);
                Assert.Equal(talk.Id, single.ItemId);
                return Task.FromResult<AcademicNotice?>(notice with
                {
                    ExpandedSavedItems = details,
                    LookupStatus = "本轮已展开 1 项已存事项的完整详情（见 expanded_saved_items）。另有 1 个请求的事项编号未在当前授权目录中找到。"
                });
            },
            CancellationToken.None,
            limits: _ => new AcademicLookupLimits(2, 0));

        Assert.Equal(2, capturedRequests.Count);
        // Round 1 had 2 notices; Round 2 had ONLY the ambiguous Notice B
        Assert.Equal(2, capturedRequests[0].Evidence.Count);
        Assert.Single(capturedRequests[1].Evidence);
        Assert.Equal(noticeB.Text, capturedRequests[1].Evidence[0].Text);

        // Prompt Cache prefix through saved_items_for_comparison + group identity MUST be byte-identical between Round 1 and Round 2
        // (Round 2 appends deterministic lookup guidance in batch_extra_rules right before untrusted_evidence).
        var wire1 = AcademicExtractionWire.BuildUserContent(capturedRequests[0], WireJson);
        var wire2 = AcademicExtractionWire.BuildUserContent(capturedRequests[1], WireJson);
        var idx1 = wire1.IndexOf(",\"untrusted_evidence\":", StringComparison.Ordinal);
        var idx2 = wire2.IndexOf(",\"batch_extra_rules\":", StringComparison.Ordinal);
        Assert.True(idx1 > 0 && idx1 == idx2);
        Assert.True(idx1 > wire1.IndexOf("\"saved_items_for_comparison\":", StringComparison.Ordinal));
        Assert.Equal(wire1[..idx1], wire2[..idx2]);

        // Round 1 has no expanded details; Round 2 expands ONLY talk with full fields and NEVER leaks hidden item
        Assert.DoesNotContain("\"expanded_saved_items\"", wire1, StringComparison.Ordinal);
        Assert.Contains("\"expanded_saved_items\"", wire2, StringComparison.Ordinal);
        Assert.Contains("仙二201", wire2, StringComparison.Ordinal);
        Assert.Contains("大一新生", wire2, StringComparison.Ordinal);
        Assert.Contains("\"can_update_target\":true", wire2, StringComparison.Ordinal);
        Assert.DoesNotContain("秘密内部会议", wire2, StringComparison.Ordinal);
        Assert.DoesNotContain("行政楼", wire2, StringComparison.Ordinal);

        // TokenAudit classifies Round 2 as AcademicOfficialLookup and reports compact ComparisonBytes
        Assert.Equal(TokenAuditCallKind.AcademicOfficial, TokenAuditEvents.Classify(capturedRequests[0]));
        Assert.Equal(TokenAuditCallKind.AcademicOfficialLookup, TokenAuditEvents.Classify(capturedRequests[1]));
        var audit1 = TokenAuditEvents.Measure(capturedRequests[0], Encoding.UTF8.GetByteCount(wire1));
        var audit2 = TokenAuditEvents.Measure(capturedRequests[1], Encoding.UTF8.GetByteCount(wire2));
        Assert.Equal(2, audit1.ComparisonCount);
        Assert.Equal(3, audit2.ComparisonCount); // 2 catalog + 1 expanded
        Assert.True(audit2.ComparisonBytes > audit1.ComparisonBytes);

        // Merged results: Notice A kept Round 1 dedup match; Notice B got Round 2 update target
        var resA = Assert.Single(result[noticeA.Source.MessageId]);
        Assert.Equal(hw.Id, resA.SameSavedItemId);
        var resB = Assert.Single(result[noticeB.Source.MessageId]);
        Assert.Equal(AcademicChange.Update, resB.Change);
        Assert.Equal(talk.Id, resB.TargetItemId);
        Assert.Equal(new DateOnly(2026, 11, 28), resB.Date);
        Assert.Equal(new TimeOnly(16, 0), resB.Time);
    }

    [Fact]
    public async Task CommunityChronologicalModeSupportsExpandItemsWhileKeepingTargetItemForbidden()
    {
        var store = Open();
        store.Enable([GroupA], BaseTime.AddDays(-30));
        store.SetCommunityScope([GroupB], BaseTime.AddDays(-30));
        var visible = new HashSet<string>(StringComparer.Ordinal) { GroupA, GroupB };

        var saved = Seed(store, "official-event", BaseTime.AddDays(-2),
            new AcademicCandidate("星空观测夜", AcademicItemKind.Event, "星空观测夜11月26日19:00在南操场举行。",
                Location: "南操场", Date: Today.AddDays(2), Time: new(19, 0), DateRole: AcademicDateRole.Start), GroupA);

        var communityNotice = new AcademicNotice(
            new AcademicSource("comm-1", GroupB, "天文社水群", BaseTime, IsCommunity: true),
            "听说南操场那个活动明天晚上七点开始。");
        var notices = new List<AcademicNotice> { communityNotice };
        store.AttachSavedItemComparisons(notices, visible, BaseTime);
        var wireId = notices[0].SavedItemsForComparison.Single(c => c.ItemId == saved.Id).WireId!;

        var detail = Assert.Single(store.ResolveSavedItemDetails(notices[0], [wireId], visible, out var rejected));
        Assert.Equal(0, rejected);
        Assert.False(detail.CanUpdateTarget); // Community notice cannot update official item via target_item
        notices[0] = notices[0] with { ExpandedSavedItems = [detail] };

        AiRequest? observed = null;
        var client = new ScriptedClient(request =>
        {
            observed = request;
            _ = CodexCliAiClient.Prepare(request);
            return JsonSerializer.Serialize(new[]
            {
                new
                {
                    source = "m1",
                    disposition = "background",
                    items = Array.Empty<object>(),
                    lookup = new { complete = false, expand_items = new[] { wireId } }
                }
            });
        });

        var result = await new AcademicNoticeExtractor(client).ExtractCommunityChronologicalAsync(
            notices, [], CancellationToken.None, null, null,
            LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort, (_, _) => { });

        Assert.NotNull(observed);
        Assert.Single(observed!.AcademicExpandedSavedItems);
        var lookup = AcademicExtractionResult.RequestedLookup(result, communityNotice.Source.MessageId);
        Assert.NotNull(lookup);
        Assert.Equal([saved.Id], lookup!.RequestedExpandItems);
        Assert.Equal(TokenAuditCallKind.AcademicCommunityLookup, TokenAuditEvents.Classify(observed));
    }

    private AcademicWorkflowStore Open()
    {
        _archive?.Dispose();
        _archive = EncryptedMessageArchive.OpenForTests(_path, _key);
        _archive.BindAccount(Account);
        return new AcademicWorkflowStore(_archive, Account);
    }

    private static AcademicItem Seed(AcademicWorkflowStore store, string messageId, DateTimeOffset sentAt,
        AcademicCandidate candidate, string groupId = GroupA)
    {
        var source = new AcademicSource(messageId, groupId, groupId == GroupA ? "学院通知" : "书院群", sentAt);
        Assert.True(store.Enqueue(source));
        var job = store.GetDueJobs(sentAt, 64).Single(j => j.Source.MessageId == messageId);
        store.Apply(job, [candidate], sentAt);
        return store.Snapshot().Items.Single(item => item.Sources.Any(s => s.MessageId == messageId));
    }

    public void Dispose()
    {
        _archive?.Dispose();
        CryptographicOperations.ZeroMemory(_key);
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            if (File.Exists(_path + suffix)) File.Delete(_path + suffix);
    }

    private sealed class ScriptedClient(Func<AiRequest, string> handler) : ILocalAiClient
    {
        internal int Calls { get; private set; }

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new AiCompletion(handler(request), AiCompletionStatus.Completed, "stop"));
        }
    }
}
