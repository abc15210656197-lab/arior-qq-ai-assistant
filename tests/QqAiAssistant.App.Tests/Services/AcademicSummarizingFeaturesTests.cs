using System.IO;
using System.Security.Cryptography;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicSummarizingFeaturesTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 21, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ScreenshotImportKeepsTheCitedClockWhenTheDateIsUncertain()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable(["group-1"], BaseTime.AddHours(-1));
        const string reply = """
            {"reply":"展览导览预览","proposals":[{"action":"create","kind":"event","title":"展览导览",
            "date":null,"time":null,"evidence":"时间：本周日上午8:45集合"}]}
            """;
        var proposal = Assert.Single(AcademicChatImportService.ParseModelReply(reply, "", []).Proposals);
        Assert.Null(proposal.Date);
        Assert.Equal(new TimeOnly(8, 45), proposal.Time);
        var saved = store.ApplyChatImportProposal(proposal, AcademicItemDisposition.Held, BaseTime);
        Assert.Equal(new TimeOnly(8, 45), saved.Value.UndatedTime);
        Assert.Null(saved.GetCalendarItem());
        var restored = Assert.Single(store.Snapshot().Items);
        var row = new AcademicDrawer.AcademicDrawerRow(restored, null);
        Assert.Equal("08:45", row.TimeLabel);
        Assert.Equal("导入原文", row.EvidenceHeading);
        Assert.Equal(AcademicCardTone.Official, row.CardTone);
        var legacy = new AcademicDrawer.AcademicDrawerRow(restored with { Value = restored.Value with { UndatedTime = null } }, null);
        Assert.Equal("08:45", legacy.TimeLabel);
    }

    [Fact]
    public void ScreenshotImportResolvesRelativeWeekdayAgainstSubmissionDateAndPreservesTentativeNull()
    {
        // Thursday 2026-11-26 -> "本周六" must resolve to Saturday 2026-11-28, not remain undated.
        var thursday = new DateOnly(2026, 11, 26);
        const string saturdayReply = """
            {"reply":"请确认新新节体魄强健活动：本周六上午9:30在莫愁湖公园北门集合，参加龙舟体验。",
             "proposals":[{"action":"create","kind":"event","title":"新新节体魄强健活动：龙舟体验",
             "date":null,"time":"09:30","location":"莫愁湖公园北门集合","evidence":"时间：本周六 上午9:30"}]}
            """;
        var resolved = Assert.Single(AcademicChatImportService.ParseModelReply(saturdayReply, "", [], thursday).Proposals);
        Assert.Equal(new DateOnly(2026, 11, 28), resolved.Date);
        Assert.Equal(new TimeOnly(9, 30), resolved.Time);

        const string tentativeReply = """
            {"reply":"活动时间待定",
             "proposals":[{"action":"create","kind":"event","title":"创意集市",
             "date":null,"time":null,"evidence":"时间：本周六（暂定）上午9:30"}]}
            """;
        var tentative = Assert.Single(AcademicChatImportService.ParseModelReply(tentativeReply, "", [], thursday).Proposals);
        Assert.Null(tentative.Date);
        Assert.Equal(new TimeOnly(9, 30), tentative.Time);
    }

    [Fact]
    public async Task PureInformationalNoticeExtractsWithoutSpuriousReviewAndFlowsThroughReadRestore()
    {
        var source = new AcademicSource("notice-info-1", "20001", "线性代数课程群", BaseTime);
        var notice = new AcademicNotice(source, "期中考试成绩已上传至教学立方，同学们可自行登录查看。", "任课老师");
        var reply = """
            [{
              "source": "m1",
              "disposition": "actionable",
              "decision_reason": "课程成绩已公布，属于值得知晓的重要纯通知。",
              "items": [{
                "title": "期中考试成绩已上传",
                "display_title": "线性代数期中考试成绩已公布",
                "display_title_sources": [{"source": "m1", "quote": "期中考试成绩已上传至教学立方"}],
                "kind": "notice",
                "summary": "成绩已传教学立方，可自行查看。",
                "evidence": "期中考试成绩已上传至教学立方，同学们可自行登录查看。",
                "change": "create",
                "target_item": null,
                "needs_review": false,
                "review_reason": null,
                "course": null,
                "group_course": "线性代数",
                "audience": null,
                "relevance": "uncertain",
                "audience_quote": null,
                "memory_quote": null,
                "relevance_reason": null,
                "location": null,
                "details": null,
                "date_role": "unspecified",
                "date_options": null,
                "date": null,
                "date_quote": null,
                "time": null,
                "time_quote": null,
                "end_time": null,
                "end_time_quote": null,
                "schedule_source": null,
                "schedule_evidence": null
              }]
            }]
            """;
        var extractor = new AcademicNoticeExtractor(new StubAiClient(reply));
        var extracted = await extractor.ExtractAsync([notice]);
        var candidate = Assert.Single(extracted[source.MessageId]);
        Assert.Equal(AcademicItemKind.Notice, candidate.Kind);
        Assert.False(candidate.NeedsReview);
        Assert.Null(candidate.Date);
        Assert.Equal("课程成绩已公布，属于值得知晓的重要纯通知。", AcademicExtractionResult.DecisionReason(extracted, source.MessageId));
        Assert.Equal("知晓通知", AcademicDrawer.ScheduleTimeLabel(candidate));

        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable([source.GroupId], BaseTime.AddMinutes(-10));
        Assert.True(store.Enqueue(source));
        var job = Assert.Single(store.GetDueJobs(BaseTime, 4));
        store.Apply(job, [candidate], BaseTime);

        var saved = Assert.Single(store.Snapshot(false).Items);
        Assert.Equal(AcademicItemKind.Notice, saved.Value.Kind);
        Assert.Equal(AcademicItemDisposition.Pending, saved.GetDisposition());

        store.SetItemDisposition(saved.Id, AcademicItemDisposition.Read);
        var readItem = Assert.Single(store.Snapshot(false).Items);
        Assert.Equal(AcademicItemDisposition.Read, readItem.GetDisposition());

        store.RestoreReadItem(saved.Id);
        var restored = Assert.Single(store.Snapshot(false).Items);
        Assert.Equal(AcademicItemDisposition.Pending, restored.GetDisposition());
    }

    [Fact]
    public void PerGroupQuietWindowDebouncesActiveGroupWithoutBlockingQuietGroups()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        Assert.Equal(AcademicLearningSettings.DefaultOfficialGroupQuietWindowMinutes,
            store.ReadLearningSnapshot().Settings.OfficialGroupQuietWindowMinutes);

        store.Enable(["group-a", "group-b"], BaseTime.AddHours(-1));
        store.EnqueueBatch([
            new AcademicSource("a1", "group-a", "群A", BaseTime),
            new AcademicSource("a2", "group-a", "群A", BaseTime.AddMinutes(2)),
            new AcademicSource("b1", "group-b", "群B", BaseTime)
        ]);

        // At t+4min: group-b has been quiet 4 min (>= 3 min) so it is ready;
        // group-a's latest message was at t+2min (only 2 min quiet), so it waits until t+5min.
        var at4 = store.GetDueJobsWithQuietWindow(BaseTime.AddMinutes(4), 12, null,
            TimeSpan.FromMinutes(3), bypassQuietWindow: false, out var nextWake, out var waitingCount);
        Assert.Equal(["b1"], at4.Select(j => j.Source.MessageId).ToArray());
        Assert.Equal(2, waitingCount);
        Assert.Equal(BaseTime.AddMinutes(5), nextWake);

        // At t+5min: group-a becomes quiet for 3 minutes and both messages release together.
        var at5 = store.GetDueJobsWithQuietWindow(BaseTime.AddMinutes(5), 12, null,
            TimeSpan.FromMinutes(3), bypassQuietWindow: false, out nextWake, out waitingCount);
        Assert.Equal(["a1", "b1", "a2"], at5.Select(j => j.Source.MessageId).ToArray());
        Assert.Equal(0, waitingCount);
        Assert.Null(nextWake);

        // Manual refresh bypasses the quiet window immediately.
        var forced = store.GetDueJobsWithQuietWindow(BaseTime.AddMinutes(2.5), 12, null,
            TimeSpan.FromMinutes(3), bypassQuietWindow: true, out nextWake, out waitingCount);
        Assert.Equal(3, forced.Count);
        Assert.Equal(0, waitingCount);
    }

    [Fact]
    public async Task ManualRejectRulesPersistInjectIntoPromptAndRecordInLedger()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable(["20001"], BaseTime.AddHours(-1));

        var rule = store.AddManualRejectRule("拼多多砍一刀助力链接不要", BaseTime);
        Assert.Throws<InvalidOperationException>(() => store.AddManualRejectRule("拼多多砍一刀助力链接不要", BaseTime));

        // Clearing auto-learned memories must preserve explicit manual reject rules.
        store.ClearLearnedMemory();
        var reopened = fixture.Open();
        var savedRule = Assert.Single(reopened.ReadManualRejectRules());
        Assert.Equal(rule.Id, savedRule.Id);

        var source = new AcademicSource("spam-1", "20001", "班级大群", BaseTime);
        var notice = new AcademicNotice(source, "帮我拼多多砍一刀还差0.01元", "某同学");
        var dynamicPrompt = reopened.BuildDynamicMemoryPrompt(new HashSet<string> { "20001" }, [notice]);
        Assert.NotNull(dynamicPrompt);
        Assert.Contains("manual_reject_rule", dynamicPrompt);
        Assert.Contains(rule.Id, dynamicPrompt);
        Assert.Contains("拼多多砍一刀助力链接不要", dynamicPrompt);

        var reply = $$"""
            [{
              "source": "m1",
              "disposition": "background",
              "decision_reason": "命中手动拒收规则：拼多多砍一刀助力链接不要",
              "rejected_rule_id": "{{rule.Id}}",
              "items": []
            }]
            """;
        var extractor = new AcademicNoticeExtractor(new StubAiClient(reply));
        var extracted = await extractor.ExtractAsync([notice]);
        Assert.Empty(extracted[source.MessageId]);
        Assert.Equal(rule.Id, AcademicExtractionResult.RejectedRuleId(extracted, source.MessageId));

        var run = AcademicProcessingLedgerBuilder.BuildSucceeded(
            AcademicProcessingRunMode.Official, BaseTime, BaseTime.AddSeconds(2),
            source.GroupId, source.GroupName, "gpt-6.1-terra", [notice], extracted,
            new Dictionary<string, string> { [rule.Id] = rule.Text });
        reopened.RecordProcessingRun(run);

        var ledgerRun = Assert.Single(fixture.Open().ReadProcessingLedger());
        Assert.Equal(1, ledgerRun.SkippedCount);
        var entry = Assert.Single(ledgerRun.Entries);
        Assert.Equal(AcademicProcessingEntryOutcome.RejectedByRule, entry.Outcome);
        Assert.Equal(rule.Id, entry.RejectedRuleId);

        Assert.True(reopened.RemoveManualRejectRule(rule.Id));
        Assert.Empty(fixture.Open().ReadManualRejectRules());
    }

    [Fact]
    public void LedgerRetryReenqueuesProcessedOfficialMessages()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable(["group-1"], BaseTime.AddHours(-1));
        var source = new AcademicSource("msg-retry-1", "group-1", "通知群", BaseTime);
        store.Enqueue(source);
        var job = Assert.Single(store.GetDueJobs(BaseTime, 4));
        store.Apply(job, [], BaseTime);
        Assert.Empty(store.GetDueJobs(BaseTime.AddMinutes(1), 4));

        var queued = store.ReenqueueOfficialMessagesForRetry("group-1", "通知群",
            [(source.MessageId, source.SentAtUtc)], BaseTime.AddMinutes(2));
        Assert.Equal(1, queued);
        var due = Assert.Single(store.GetDueJobs(BaseTime.AddMinutes(2), 4));
        Assert.Equal(source.MessageId, due.Source.MessageId);
        Assert.Equal(0, due.Attempts);
    }

    [Fact]
    public void ChatImportParsesCreateAndUpdateProposalsAndAppliesWithRevisionHistoryAndLedger()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable(["group-1"], BaseTime.AddHours(-1));

        // 1. Parse and commit a newly created Notice & Task from WeChat pasted text.
        var createJson = """
            ```json
            {
              "reply": "识别到 1 条作业待办和 1 条调课纯通知。",
              "proposals": [
                {
                  "action": "create",
                  "target_item_id": null,
                  "kind": "task",
                  "title": "提交大物实验报告",
                  "course": "大学物理实验",
                  "date": "2026-11-28",
                  "time": "24:00",
                  "end_time": null,
                  "location": "教学立方",
                  "details": "PDF 格式上传",
                  "evidence": "微信群通知：本周六24:00前在教学立方提交大物实验报告PDF",
                  "change_summary": null
                },
                {
                  "action": "create",
                  "target_item_id": null,
                  "kind": "notice",
                  "title": "大物课件已更新",
                  "course": "大学物理",
                  "date": null,
                  "time": null,
                  "end_time": null,
                  "location": null,
                  "details": "第7章PPT已发微信群",
                  "evidence": "第7章PPT已发微信群",
                  "change_summary": null
                }
              ]
            }
            ```
            """;
        var parsedCreate = AcademicChatImportService.ParseModelReply(createJson, "微信群通知", []);
        Assert.Equal(2, parsedCreate.Proposals.Count);

        var createdTask = store.ApplyChatImportProposal(parsedCreate.Proposals[0], AcademicItemDisposition.Held, BaseTime, "gpt-6.1-terra");
        var createdNotice = store.ApplyChatImportProposal(parsedCreate.Proposals[1], AcademicItemDisposition.Pending, BaseTime.AddSeconds(1), "gpt-6.1-terra");
        Assert.Equal(AcademicItemDisposition.Held, createdTask.GetDisposition());
        Assert.NotNull(createdTask.GetCalendarItem());
        Assert.Equal(AcademicItemDisposition.Pending, createdNotice.GetDisposition());
        Assert.Equal(AcademicItemKind.Notice, createdNotice.Value.Kind);

        // 2. Mention existing item with @ and parse an update proposal.
        var mentionBlock = AcademicChatImportService.BuildMentionContextBlock([createdTask]);
        Assert.Contains(createdTask.Id, mentionBlock);
        Assert.Contains("提交大物实验报告", mentionBlock);

        var updateJson = $$"""
            {
              "reply": "已识别到截止时间顺延。",
              "proposals": [{
                "action": "update",
                "target_item_id": "{{createdTask.Id}}",
                "kind": "task",
                "title": "提交大物实验报告",
                "course": "大学物理实验",
                "date": "2026-11-30",
                "time": "18:00",
                "end_time": null,
                "location": "教学立方",
                "details": "老师口头同意顺延到周一傍晚",
                "evidence": "老师刚口头说实验报告改到11月30日18:00交",
                "change_summary": "日期：2026-11-28 24:00 → 2026-11-30 18:00"
              }]
            }
            """;
        var parsedUpdate = AcademicChatImportService.ParseModelReply(updateJson, "老师口头通知", [createdTask]);
        var updateProposal = Assert.Single(parsedUpdate.Proposals);
        Assert.Equal(AcademicChatProposalAction.Update, updateProposal.Action);
        Assert.Equal(createdTask.Id, updateProposal.TargetItemId);

        var updated = store.ApplyChatImportProposal(updateProposal, AcademicItemDisposition.Pending, BaseTime.AddMinutes(5), "gpt-6.1-terra");
        Assert.Equal(new DateOnly(2026, 11, 30), updated.Value.Date);
        Assert.Equal(new TimeOnly(18, 0), updated.Value.Time);
        Assert.NotNull(updated.PreviousValues);
        Assert.Single(updated.PreviousValues!);
        Assert.Equal(new DateOnly(2026, 11, 28), updated.PreviousValues![0].Value.Date);

        var ledger = fixture.Open().ReadProcessingLedger();
        Assert.Equal(3, ledger.Count);
        Assert.All(ledger, run => Assert.Equal(AcademicProcessingRunMode.ChatImport, run.Mode));
    }

    [Fact]
    public void ChatImport_UpdateAndMountToWeekCalendarReplacesDetailsAndPlacesOnCalendar()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();

        var initialJson = """
            {
              "reply": "已整理英语预习待办。",
              "proposals": [{
                "action": "create",
                "target_item_id": null,
                "kind": "task",
                "title": "基础学术英语听说：预习Session 2.3并完成听力练习",
                "course": "基础学术英语听说",
                "date": null,
                "time": null,
                "end_time": null,
                "location": null,
                "details": "预习 Session 2.3 的 Part 1 和 Part 2，并完成教材中的相关听力练习。",
                "evidence": "预习Session 2.3并完成听力练习",
                "change_summary": null
              }]
            }
            """;
        var created = store.ApplyChatImportProposal(
            Assert.Single(AcademicChatImportService.ParseModelReply(initialJson, "英语课通知", []).Proposals),
            AcademicItemDisposition.Pending, BaseTime, "gpt-6.1-terra");
        Assert.Equal(AcademicItemDisposition.Pending, created.GetDisposition());
        Assert.Null(created.GetCalendarItem());

        var userInstruction = "@基础学术英语听说：预习Session 2.3并完成听力练习 帮我把这个改成session2.2并挂载到周日下午一点";
        var updateJson = $$"""
            {
              "reply": "已按你的要求改为 Session 2.2，并准备挂载到周日 13:00 周历。[message_id:chat-input]",
              "proposals": [{
                "action": "update",
                "target_item_id": "{{created.Id}}",
                "kind": "task",
                "title": "基础学术英语听说：预习 Session 2.2 并完成听力练习",
                "course": "基础学术英语听说",
                "date": "2026-11-29",
                "time": "13:00",
                "end_time": null,
                "location": null,
                "details": "预习 Session 2.2 的 Part 1 和 Part 2，并完成教材中的相关听力练习。",
                "evidence": "{{userInstruction}}",
                "change_summary": "标题：Session 2.3 → Session 2.2；挂载周历：2026-11-29 13:00",
                "disposition": "held",
                "place_on_calendar": true,
                "calendar_date": "2026-11-29",
                "calendar_time": "13:00"
              }]
            }
            """;
        var parsedUpdate = AcademicChatImportService.ParseModelReply(
            updateJson, userInstruction, [created], new DateOnly(2026, 11, 26));
        Assert.DoesNotContain("[message_id:", parsedUpdate.Reply, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("已按你的要求改为 Session 2.2，并准备挂载到周日 13:00 周历。", parsedUpdate.Reply);
        var proposal = Assert.Single(parsedUpdate.Proposals);
        Assert.Equal(AcademicChatProposalAction.Update, proposal.Action);
        Assert.True(proposal.PlaceOnCalendar);
        Assert.Equal(AcademicItemDisposition.Held, proposal.TargetDisposition);
        Assert.Equal(new DateOnly(2026, 11, 29), proposal.CalendarDate);
        Assert.Equal(new TimeOnly(13, 0), proposal.CalendarTime);

        var updated = store.ApplyChatImportProposal(proposal, AcademicItemDisposition.Held, BaseTime.AddMinutes(2), "gpt-6.1-terra");
        Assert.Equal("基础学术英语听说：预习 Session 2.2 并完成听力练习", updated.Value.Title);
        Assert.DoesNotContain("2.3", updated.Value.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("Session 2.2", updated.Value.Details ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(AcademicItemDisposition.Held, updated.GetDisposition());
        Assert.Equal(AcademicItemStatus.Active, updated.Status);
        var calendarCard = updated.GetCalendarItem();
        Assert.NotNull(calendarCard);
        Assert.Equal(new DateOnly(2026, 11, 29), calendarCard!.Value.Date);
        Assert.Equal(new TimeOnly(13, 0), calendarCard.Value.Time);

        // Reopen from encrypted store to confirm ValidItemDisposition and persistence pass cleanly.
        var reopened = Assert.Single(fixture.Open().Snapshot().Items);
        Assert.Equal(AcademicItemDisposition.Held, reopened.GetDisposition());
        Assert.Equal(new DateOnly(2026, 11, 29), reopened.GetCalendarItem()!.Value.Date);
        Assert.Equal(new TimeOnly(13, 0), reopened.GetCalendarItem()!.Value.Time);
    }

    [Fact]
    public void ChatImport_PreservesFullPriorSummaryBeyondFiveHundredCharacters()
    {
        var longSummary = new string('甲', 700) + "【末尾关键活动：周六 09:30 莫愁湖龙舟体验】";
        var selected = AcademicChatImportService.SelectContextTurns(
            [new AcademicChatContextTurn("user", "总结一下这周群里的通知"), new AcademicChatContextTurn("assistant", longSummary)]);
        Assert.Equal(2, selected.Count);
        Assert.Contains("莫愁湖龙舟体验", selected[1].Content, StringComparison.Ordinal);
        Assert.Equal(longSummary, selected[1].Content);
    }

    [Fact]
    public async Task NoticeDeadlineRedlineAndManualRejectClarificationSuppressionHold()
    {
        // 1. Notice with deadline violates Summarizing structural fence: date_role forced unspecified, 24:00 stripped, flagged for review.
        var source = new AcademicSource("notice-bad-ddl", "20001", "软件工程群", BaseTime);
        var notice = new AcademicNotice(source, "请于11月25日24:00前提交作业", "助教");
        var badNoticeReply = """
            [{
              "source": "m1",
              "disposition": "actionable",
              "decision_reason": "测试结构红线。",
              "items": [{
                "title": "提交作业",
                "display_title": "软件工程提交作业",
                "display_title_sources": [{"source": "m1", "quote": "提交作业"}],
                "kind": "notice",
                "summary": "11月25日24:00前提交",
                "evidence": "请于11月25日24:00前提交作业",
                "change": "create",
                "target_item": null,
                "needs_review": false,
                "review_reason": null,
                "course": null,
                "group_course": "软件工程",
                "audience": null,
                "relevance": "uncertain",
                "audience_quote": null,
                "memory_quote": null,
                "relevance_reason": null,
                "location": null,
                "details": null,
                "date_role": "deadline",
                "date_options": null,
                "date": "2026-11-25",
                "date_quote": "11月25日",
                "time": "24:00",
                "time_quote": "24:00",
                "end_time": null,
                "end_time_quote": null,
                "schedule_source": null,
                "schedule_evidence": null
              }]
            }]
            """;
        var extracted = await new AcademicNoticeExtractor(new StubAiClient(badNoticeReply)).ExtractAsync([notice]);
        var candidate = Assert.Single(extracted[source.MessageId]);
        Assert.Equal(AcademicItemKind.Notice, candidate.Kind);
        Assert.Equal(AcademicDateRole.Unspecified, candidate.DateRole);
        Assert.Null(candidate.Time);
        Assert.True(candidate.NeedsReview);
        Assert.Contains("截止时间", candidate.ReviewReason);
        Assert.NotNull(AcademicExtractionResult.RawOutput(extracted));

        // 2. Store-level structural fence refuses saving Notice with DateRole.Deadline directly.
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable(["20001"], BaseTime.AddHours(-1));
        store.Enqueue(source);
        var job = Assert.Single(store.GetDueJobs(BaseTime, 4));
        Assert.Throws<ArgumentException>(() => store.Apply(job, [candidate with { DateRole = AcademicDateRole.Deadline }], BaseTime));

        // 3. D-107: Manual reject rule hit suppresses stray questions & prompt states anti-over-generalization.
        var rule = store.AddManualRejectRule("拼多多砍一刀", BaseTime);
        var dynamicPrompt = store.BuildDynamicMemoryPrompt(new HashSet<string> { "20001" }, [notice]);
        Assert.Contains("绝不外推", dynamicPrompt);
        Assert.Contains("也不新增提问/待确认", dynamicPrompt);

        var rejectWithQuestionReply = $$"""
            [{
              "source": "m1",
              "disposition": "background",
              "decision_reason": "命中手动拒收规则：拼多多砍一刀",
              "rejected_rule_id": "{{rule.Id}}",
              "items": [],
              "questions": [{
                "topic": "preference",
                "subject": "拼多多",
                "question": "要不要关注？",
                "reason": "不应生成的问题",
                "evidence": "请于11月25日24:00前提交作业"
              }]
            }]
            """;
        var rejectedExtracted = await new AcademicNoticeExtractor(new StubAiClient(rejectWithQuestionReply)).ExtractAsync([notice]);
        Assert.Empty(rejectedExtracted[source.MessageId]);
        Assert.Empty(AcademicExtractionResult.Questions(rejectedExtracted));
    }

    [Fact]
    public async Task QuietWindowArrivalAnchorMaxAgeGateAndRawOutputOnFailureWorkAsDesigned()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable(["20001"], BaseTime.AddHours(-2));

        // Reconnect backlog: messages sent 20 minutes ago but arrived locally at BaseTime (10s apart).
        // Quiet gate must measure local arrival (ReceivedAtUtc), not stale SentAtUtc.
        var arrivedAt = BaseTime;
        store.EnqueueBatch([
            new AcademicSource("old-1", "20001", "通知群", BaseTime.AddMinutes(-20)),
            new AcademicSource("old-2", "20001", "通知群", BaseTime.AddMinutes(-19))
        ], receivedAtUtc: arrivedAt);

        var at1Min = store.GetDueJobsWithQuietWindow(arrivedAt.AddMinutes(1), 12, null,
            TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(10), bypassQuietWindow: false,
            out var nextWake, out var waitingCount, out var waitingGroups);
        Assert.Empty(at1Min);
        Assert.Equal(2, waitingCount);
        Assert.Equal(arrivedAt.AddMinutes(3), nextWake);
        var waitingGroup = Assert.Single(waitingGroups);
        Assert.Equal("通知群", waitingGroup.GroupName);
        Assert.Equal(2, waitingGroup.MessageCount);

        // Busy group keeps receiving messages every 2 min -> quiet gate keeps resetting,
        // but maxAgeWindow (5 min) forces sealing cleanly!
        store.EnqueueBatch([new AcademicSource("old-3", "20001", "通知群", BaseTime.AddMinutes(-18))],
            receivedAtUtc: arrivedAt.AddMinutes(2));
        store.EnqueueBatch([new AcademicSource("old-4", "20001", "通知群", BaseTime.AddMinutes(-17))],
            receivedAtUtc: arrivedAt.AddMinutes(4));

        var at5Min = store.GetDueJobsWithQuietWindow(arrivedAt.AddMinutes(5), 12, null,
            TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(5), bypassQuietWindow: false,
            out nextWake, out waitingCount, out waitingGroups);
        Assert.Equal(4, at5Min.Count);
        Assert.Equal(0, waitingCount);
        Assert.Empty(waitingGroups);

        // Rejected model reply captures literal raw output for ledger inspection (and truncates >4000 chars explicitly).
        var badJson = "not-valid-json-output-from-model";
        var notice = new AcademicNotice(new AcademicSource("bad-1", "20001", "通知群", BaseTime), "测试原文");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new AcademicNoticeExtractor(new StubAiClient(badJson)).ExtractAsync([notice]));
        Assert.Equal(badJson, AcademicNoticeExtractor.RawRejectedOutput(error));
        var failedRun = AcademicProcessingLedgerBuilder.BuildFailed(AcademicProcessingRunMode.Official,
            BaseTime, BaseTime.AddSeconds(3), "20001", "通知群", "gpt-6.1-terra", [notice], error);
        Assert.Equal(AcademicProcessingRunStatus.Rejected, failedRun.Status);
        Assert.Equal(badJson, failedRun.RawModelOutput);

        var mediumRaw = new string('x', 4500);
        Assert.Equal(mediumRaw, AcademicProcessingLedgerBuilder.TruncateRawOutput(mediumRaw));

        var longRaw = new string('x', AcademicProcessingLedgerBuilder.MaximumRawOutputLength + 500);
        var truncated = AcademicProcessingLedgerBuilder.TruncateRawOutput(longRaw);
        Assert.NotNull(truncated);
        Assert.Contains($"原文共 {longRaw.Length} 字，此处截断", truncated);
    }

    [Fact]
    public async Task ChatImportIncludesRecentConversationContextAndRecordsRawOutputAndContextInLedger()
    {
        var capturingClient = new CapturingStubAiClient("""
            {
              "reply": "已根据前文整理出修改建议。",
              "proposals": [{
                "action": "create",
                "target_item_id": null,
                "kind": "notice",
                "title": "线代课件已更新",
                "course": "线性代数",
                "date": null,
                "time": null,
                "end_time": null,
                "location": null,
                "details": "链接 https://example.edu/slides",
                "evidence": "课件传在 https://example.edu/slides 了",
                "change_summary": null
              }]
            }
            """);
        var recentTurns = new[]
        {
            new AcademicChatContextTurn("user", "刚才老师在群里发的那个线代课件在哪？", BaseTime.AddMinutes(-2)),
            new AcademicChatContextTurn("assistant", "目前还没看到课件链接。", BaseTime.AddMinutes(-1))
        };
        var parsed = await AcademicChatImportService.ParseAsync(
            capturingClient, "gpt-6.1-terra", "medium",
            "课件传在 https://example.edu/slides 了",
            [], [], [], null, CancellationToken.None, recentTurns);

        Assert.NotNull(capturingClient.LastRequest);
        Assert.Contains("提交前的最近对话上下文", capturingClient.LastRequest!.Question);
        Assert.Contains("刚才老师在群里发的那个线代课件在哪", capturingClient.LastRequest.Question);
        Assert.NotNull(parsed.RawModelOutput);
        Assert.NotNull(parsed.ContextSummary);

        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable(["20001"], BaseTime.AddHours(-1));
        store.ApplyChatImportProposal(Assert.Single(parsed.Proposals), AcademicItemDisposition.Pending,
            BaseTime, "gpt-6.1-terra", parsed.RawModelOutput, parsed.ContextSummary);
        var ledgerRun = Assert.Single(fixture.Open().ReadProcessingLedger());
        Assert.Contains("example.edu/slides", ledgerRun.RawModelOutput);
        Assert.Contains("线代课件", ledgerRun.ContextSummary);
    }

    [Fact]
    public void SoloShortLowUrgencyOfficialMessageExtendsQuietWindowUntilSecondMessageArrives()
    {
        using var fixture = new TestArchive();
        var store = fixture.Open();
        store.Enable(["group-short", "group-urgent"], BaseTime.AddHours(-1));
        store.EnqueueBatch([
            new AcademicSource("s1", "group-short", "课程群A", BaseTime),
            new AcademicSource("u1", "group-urgent", "课程群B", BaseTime)
        ], receivedAtUtc: BaseTime);

        bool IsShortLowUrgency(AcademicJob job) => job.Source.MessageId == "s1";

        // At t+15min: the urgent message releases at the standard 15-min quiet window,
        // while the solo short low-urgency message waits up to 2x (30 min) so follow-ups can batch together.
        var at15 = store.GetDueJobsWithQuietWindow(BaseTime.AddMinutes(15), 12, null,
            TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(20), bypassQuietWindow: false,
            out var nextWake, out var waitingCount, out var waitingGroups, IsShortLowUrgency);
        Assert.Equal(["u1"], at15.Select(job => job.Source.MessageId).ToArray());
        Assert.Equal(1, waitingCount);
        Assert.Equal(BaseTime.AddMinutes(30), nextWake);
        var waitingGroup = Assert.Single(waitingGroups);
        Assert.Equal("group-short", waitingGroup.GroupId);
        Assert.Equal(BaseTime.AddMinutes(30), waitingGroup.ReadyAtUtc);

        // Manual flush bypasses the extended window immediately.
        var flushed = store.GetDueJobsWithQuietWindow(BaseTime.AddMinutes(16), 12, null,
            TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(20), bypassQuietWindow: true,
            out _, out var flushedWaiting, out _, IsShortLowUrgency);
        Assert.Equal(["s1", "u1"], flushed.Select(job => job.Source.MessageId).ToArray());
        Assert.Equal(0, flushedWaiting);

        // Without a 2nd message, the solo short message still releases cleanly at t+30min (never dropped).
        var at30 = store.GetDueJobsWithQuietWindow(BaseTime.AddMinutes(30), 12, null,
            TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(20), bypassQuietWindow: false,
            out nextWake, out waitingCount, out _, IsShortLowUrgency);
        Assert.Equal(["s1", "u1"], at30.Select(job => job.Source.MessageId).ToArray());
        Assert.Equal(0, waitingCount);
        Assert.Null(nextWake);

        // When a 2nd message arrives at t+20min, group-short immediately drops back to the standard 20-min max-age
        // and both messages release together right away instead of waiting until t+30min.
        store.EnqueueBatch([new AcademicSource("s2", "group-short", "课程群A", BaseTime.AddMinutes(20))],
            receivedAtUtc: BaseTime.AddMinutes(20));
        var at20WithSecond = store.GetDueJobsWithQuietWindow(BaseTime.AddMinutes(20), 12, null,
            TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(20), bypassQuietWindow: false,
            out _, out waitingCount, out _, IsShortLowUrgency);
        Assert.Equal(["s1", "u1", "s2"], at20WithSecond.Select(job => job.Source.MessageId).ToArray());
        Assert.Equal(0, waitingCount);
    }

    [Fact]
    public void ShortLowUrgencyClassifierRespectsLengthMediaLinksClockTimesAndUrgentKeywords()
    {
        Assert.True(AcademicWorkflowController.IsShortLowUrgencyOfficialMessage("收到，谢谢老师！", hasMedia: false, hasLinks: false));
        Assert.True(AcademicWorkflowController.IsShortLowUrgencyOfficialMessage("课件已经上传群文件，有空可以看下。", hasMedia: false, hasLinks: false));

        Assert.False(AcademicWorkflowController.IsShortLowUrgencyOfficialMessage("收到", hasMedia: true, hasLinks: false));
        Assert.False(AcademicWorkflowController.IsShortLowUrgencyOfficialMessage("链接在这里", hasMedia: false, hasLinks: true));
        Assert.False(AcademicWorkflowController.IsShortLowUrgencyOfficialMessage(new string('通', 121), hasMedia: false, hasLinks: false));
        Assert.False(AcademicWorkflowController.IsShortLowUrgencyOfficialMessage("请 18:30 前确认分组", hasMedia: false, hasLinks: false));
        Assert.False(AcademicWorkflowController.IsShortLowUrgencyOfficialMessage("下午 14：00 开会", hasMedia: false, hasLinks: false));
        Assert.False(AcademicWorkflowController.IsShortLowUrgencyOfficialMessage("明天调课通知", hasMedia: false, hasLinks: false));
        Assert.False(AcademicWorkflowController.IsShortLowUrgencyOfficialMessage("DDL 提醒一下", hasMedia: false, hasLinks: false));
        Assert.False(AcademicWorkflowController.IsShortLowUrgencyOfficialMessage("请尽快提交作业", hasMedia: false, hasLinks: false));
        Assert.False(AcademicWorkflowController.IsShortLowUrgencyOfficialMessage("期中考试安排见群公告", hasMedia: false, hasLinks: false));
    }

    [Fact]
    public async Task ManualImageOnlyImportUsesTheNormalCodexVisualRequest()
    {
        var id = new string('a', 64);
        using var image = new HarnessImageAsset(id, $"attachment_{id}_1", "image/png",
            new byte[] { 1, 2, 3 }, 100, null);
        var client = new CapturingStubAiClient($$"""
            {"reply":"已读取附件","proposals":[{"title":"地图馆藏研习[message_id:{{image.SourceEvidenceId}}]","kind":"event","date":"2026-11-28"}]}
            """);
        var parsed = await AcademicChatImportService.ParseAsync(client, CodexCliAiClient.ModelId, "medium",
            "", [], [image], [], null, default);

        Assert.Equal("地图馆藏研习", Assert.Single(parsed.Proposals).Title);
        var request = Assert.IsType<AiRequest>(client.LastRequest);
        Assert.Empty(request.AcademicImages);
        Assert.Equal(image.SourceEvidenceId, Assert.Single(request.Evidence).MessageId);
        Assert.Contains("用户附加的图片", Assert.Single(request.Evidence).Text);
        var direct = new CodexCliAiClient().WithImages([image]);
        Assert.True(direct.GetInputUtf8ByteUpperBound(request) > new CodexCliAiClient().GetInputUtf8ByteUpperBound(request));
    }

    [Fact]
    public void ClearPendingQueueCancelsRefreshAndResummaryMarksPendingHandledAndPreservesSavedItems()
    {
        using var archive = new TestArchive();
        var store = archive.Open();
        var now = DateTimeOffset.Parse("2026-11-26T10:00:00Z");
        store.Enable(["10001"], now);
        store.SaveManual(null, new AcademicCandidate("保留的已有作业", AcademicItemKind.Task, "手动备注", "微积分",
            new DateOnly(2026, 11, 28), new TimeOnly(20, 0)));
        var savedId = Assert.Single(store.Snapshot().Items).Id;
        var m1 = new AcademicSource("m1", "10001", "官方群", now.AddMinutes(1));
        var m2 = new AcademicSource("m2", "10001", "官方群", now.AddMinutes(2));
        Assert.True(store.Enqueue(m1));
        Assert.True(store.Enqueue(m2));
        var authVersion = store.Snapshot().AuthorizationVersion;
        store.StartArchiveRefresh(authVersion, now.AddMinutes(4));
        store.StartResummary(authVersion, force: true);

        Assert.Equal(2, store.Snapshot().Pending);
        Assert.NotNull(store.ReadArchiveRefreshProgress(authVersion));

        var cleared = store.ClearPendingQueue();

        Assert.Equal(2, cleared);
        var after = store.Snapshot();
        Assert.Equal(0, after.Pending);
        Assert.Null(store.ReadArchiveRefreshProgress(authVersion));
        Assert.Empty(store.GetResummaryBatch(new HashSet<string>(["10001"], StringComparer.Ordinal), authVersion, 10).Targets);
        Assert.Contains(after.Items, item => item.Id == savedId);

        // Cleared messages are marked handled so resuming auto-organize will not re-enqueue them.
        Assert.False(store.Enqueue(m1));
        Assert.False(store.Enqueue(m2));
        Assert.Equal(0, store.Snapshot().Pending);
        // Brand new messages arriving afterwards still enqueue normally.
        Assert.True(store.Enqueue(new AcademicSource("m3", "10001", "官方群", now.AddMinutes(6))));
        Assert.Equal(1, store.Snapshot().Pending);
    }

    [Fact]
    public void MentionRecencyOrdersNewestFirstAndPublicUrlDetectorRecognizesActivityLinks()
    {
        var older = new AcademicItem("old",
            new AcademicCandidate("旧通知", AcademicItemKind.Event, "旧原文", Date: new DateOnly(2026, 11, 3)),
            AcademicItemStatus.Review,
            [new AcademicSource("m-old", "10001", "官方群", DateTimeOffset.Parse("2026-11-03T04:00:00Z"))]);
        var newer = new AcademicItem("new",
            new AcademicCandidate("新通知", AcademicItemKind.Event, "新原文", Date: new DateOnly(2026, 11, 28)),
            AcademicItemStatus.Review,
            [new AcademicSource("m-new", "10001", "官方群", DateTimeOffset.Parse("2026-11-26T04:00:00Z"))]);
        Assert.True(AcademicWorkflowController.MentionRecencyUtc(newer) > AcademicWorkflowController.MentionRecencyUtc(older));
        Assert.True(AcademicNoticeMaterialReader.ContainsPublicUrl("请查看活动详情 https://mp.weixin.qq.com/s/example123 报名"));
        Assert.False(AcademicNoticeMaterialReader.ContainsPublicUrl("本周六上午9:30在莫愁湖公园集合"));
        Assert.False(AcademicNoticeMaterialReader.ContainsPublicUrl("本机地址 http://127.0.0.1:8080/test"));
    }

    private sealed class CapturingStubAiClient(string answer) : ILocalAiClient
    {
        public AiRequest? LastRequest { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6.1-terra")]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop"));
        }
    }

    private sealed class StubAiClient(string answer) : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new("gpt-6.1-terra")]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AiCompletion(answer, AiCompletionStatus.Completed, "stop"));
    }

    private sealed class TestArchive : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"arior-sum-features-{Guid.NewGuid():N}.db");
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private EncryptedMessageArchive? _archive;

        internal AcademicWorkflowStore Open()
        {
            _archive ??= EncryptedMessageArchive.OpenForTests(_path, _key);
            _archive.BindAccount("10001");
            return new AcademicWorkflowStore(_archive, "10001");
        }

        public void Dispose()
        {
            _archive?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
                if (File.Exists(_path + suffix)) File.Delete(_path + suffix);
        }
    }
}
