using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicDrawerProposalReviewTests
{
    [Fact]
    public void ConflictComparisonShowsBothSchedulesAndSurvivesGrouping()
    {
        var day = new DateOnly(2026, 12, 8);
        var evidence = new AcademicScheduleEvidence(new("source", "group", "通知群", DateTimeOffset.UnixEpoch), "原文");
        var proposal = new AcademicScheduleProposal(true, "宣传动员会", day, new(19, 0), new(21, 0),
            "仙林校区杜厦图书馆报告厅", evidence, "请核对");
        var conflict = new AcademicScheduleProposalConflict("saved", "宣传动员会", day, new(19, 0), new(20, 30),
            null, ["结束时间"]);
        var row = new AcademicDrawer.ProposalRow("saved", AcademicItemKind.Event, proposal, false,
            registrationTitle: proposal.Title, conflict: conflict, canOpenOriginal: true);

        Assert.Equal("新建议的结束时间与当前安排不同，请核对。", row.Reason);
        Assert.Contains("2026-12-08", row.OriginalSchedule);
        Assert.Contains("19:00–20:30 · 地点未注明", row.OriginalSchedule);
        Assert.Contains("2026-12-08", row.SuggestedSchedule);
        Assert.Contains("19:00–21:00 · 仙林校区杜厦图书馆报告厅", row.SuggestedSchedule);
        Assert.True(row.ForRegistrationGroup().CanOpenOriginal);
        Assert.Equal(row.OriginalSchedule, row.ForRegistrationGroup().Ungrouped(false).OriginalSchedule);
    }

    [Fact]
    public void ProposalsShareTheTimelineAndPreserveTheirOwnAcceptedItem()
    {
        var day = new DateOnly(2026, 11, 21);
        var published = new DateTimeOffset(2026, 11, 21, 2, 30, 0, TimeSpan.Zero);
        var evidence = new AcademicScheduleEvidence(new("source", "group", "通知群", published), "原文");
        var first = Item("first", day, new(9, 0));
        var accepted = Item("accepted", day, new(8, 0));
        var registration = Item("registration", day, new(11, 30));
        var last = Item("last", day.AddDays(1), null);
        var undated = Proposal("older", false, null, null);
        var updatedTime = Proposal("accepted", false, day, new(10, 0));
        var session = Proposal("registration", true, day, new(14, 0));

        var rows = AcademicDrawer.MergePendingTimelineRows([first, accepted, registration, last], [session, undated, updatedTime]).ToArray();

        Assert.Collection(rows,
            row =>
            {
                Assert.Same(accepted, row);
                Assert.Same(updatedTime, Assert.Single(accepted.AttachedProposals));
            },
            row => Assert.Same(first, row),
            row => Assert.Same(undated, row),
            row =>
            {
                Assert.Same(registration, row);
                Assert.Same(session, Assert.Single(registration.AttachedProposals));
            },
            row => Assert.Same(last, row));
        Assert.Contains("10:30", undated.DateLabel);
        Assert.Equal("时刻待核实", undated.TimeLabel);

        AcademicDrawer.AcademicDrawerRow Item(string id, DateOnly date, TimeOnly? time) => new(
            new AcademicItem(id, new(id, AcademicItemKind.Event, "内容", Date: date, Time: time),
                AcademicItemStatus.Active, [evidence.Source]), null);

        AcademicDrawer.ProposalRow Proposal(string id, bool isSession, DateOnly? date, TimeOnly? time) =>
            new(id, AcademicItemKind.Event, new(isSession, id, date, time, null, null, evidence, "核对时刻"), false);
    }

    [Fact]
    public void RegistrationDeadlineAndSessionsShareOneCardWithSeparateEvidenceAndActions()
    {
        var day = new DateOnly(2026, 12, 8);
        var deadlineSource = new AcademicSource("signup", "group", "通知群", DateTimeOffset.UnixEpoch);
        var sessionSource = deadlineSource with { MessageId = "session-notice" };
        var signupEvidence = new AcademicScheduleEvidence(deadlineSource, "报名于周二中午截止。");
        var sessionEvidence = new AcademicScheduleEvidence(sessionSource, "活动有周四上午场和周五下午场。");
        var registration = new AcademicDrawer.AcademicDrawerRow(
            new AcademicItem("visit", new("实验室开放日报名", AcademicItemKind.Task, signupEvidence.Quote)
            {
                Registration = new("实验室开放日")
            }, AcademicItemStatus.Review, [deadlineSource, sessionSource]), null);
        var deadline = new AcademicDrawer.ProposalRow("visit", AcademicItemKind.Task,
            new(false, "实验室开放日报名", day, new(12, 0), null, null, signupEvidence, "核对截止时刻")
            { DateRole = AcademicDateRole.Deadline }, false, "实验室开放日");
        var morning = new AcademicDrawer.ProposalRow("visit", AcademicItemKind.Event,
            new(true, "上午场", day.AddDays(2), new(9, 0), null, null, sessionEvidence, "核对活动时刻"),
            false, "实验室开放日");
        var afternoon = new AcademicDrawer.ProposalRow("visit", AcademicItemKind.Event,
            new(true, "下午场", day.AddDays(3), new(14, 0), null, null, sessionEvidence, "核对活动时刻"),
            false, "实验室开放日");
        var other = new AcademicDrawer.ProposalRow("other", AcademicItemKind.Event,
            afternoon.Proposal with { Date = day.AddDays(4) }, false, "另一开放日");

        var rows = AcademicDrawer.MergePendingTimelineRows([registration], [afternoon, morning, deadline, other]);

        Assert.Collection(rows,
            row =>
            {
                var card = Assert.IsType<AcademicDrawer.ProposalGroupRow>(row);
                Assert.Equal("实验室开放日", card.Title);
                Assert.Equal(new[] { "报名截止", "上午场", "下午场" }, card.Rows.Select(proposal => proposal.Heading));
                Assert.Equal(new[] { deadline.Key, morning.Key, afternoon.Key }, card.Rows.Select(proposal => proposal.Key));
                Assert.Equal(new[] { signupEvidence, sessionEvidence, sessionEvidence },
                    card.Rows.Select(proposal => proposal.Proposal.Evidence));
                Assert.All(card.Rows, proposal => Assert.True(proposal.CanResolve));
            },
            row => Assert.Same(other, row));
    }

    [Fact]
    public void RepeatedPosterExcerptIsShownOnceForTheSessionsItSupports()
    {
        var day = new DateOnly(2026, 11, 25);
        var source = new AcademicSource("message", "group", "通知群", DateTimeOffset.UnixEpoch.AddDays(1));
        var poster = new AcademicLinkedScheduleMaterial("https://example.org/poster.png", "活动海报", true);
        var sharedProof = new AcademicScheduleEvidence(source, "有上午与下午两场。") { LinkedMaterial = poster };
        var separateProof = sharedProof with { Quote = "晚间另有加场。" };
        var deadlineProof = sharedProof with { Quote = "报名于本周一截止。" };
        var item = new AcademicItem("registration", new("工作坊报名", AcademicItemKind.Task, "详情见活动海报。",
            ScheduleEvidence: deadlineProof)
        {
            Registration = new("工作坊") { Sessions = [
                Session("上午场", new(10, 0), sharedProof), Session("下午场", new(14, 0), sharedProof),
                Session("晚场", new(18, 0), separateProof)] }
        }, AcademicItemStatus.Active, [source]);
        var row = new AcademicDrawer.AcademicDrawerRow(item, null);

        Assert.Collection(row.LinkedScheduleEvidence,
            proof => Assert.Equal(("报名截止依据", deadlineProof.Quote), (proof.Heading, proof.Quote)),
            proof => Assert.Equal(("上午场、下午场 · 时间依据", sharedProof.Quote), (proof.Heading, proof.Quote)),
            proof => Assert.Equal(("晚场 · 时间依据", separateProof.Quote), (proof.Heading, proof.Quote)));
        Assert.Contains("10:00", row.RegistrationSessionLabel);
        Assert.Contains("14:00", row.RegistrationSessionLabel);
        Assert.Contains("18:00", row.RegistrationSessionLabel);

        AcademicRegistrationSession Session(string title, TimeOnly time, AcademicScheduleEvidence evidence) =>
            new(day, time, null, null, null, evidence) { Title = title };
    }

    [Fact]
    public void PendingAndFolderListsSortNewestMessageSendTimeFirstRegardlessOfScheduledDate()
    {
        var day = new DateOnly(2026, 11, 28);
        var oldest = new DateTimeOffset(2026, 11, 20, 1, 0, 0, TimeSpan.Zero);
        var middle = new DateTimeOffset(2026, 11, 22, 6, 0, 0, TimeSpan.Zero);
        var newer = new DateTimeOffset(2026, 11, 23, 8, 0, 0, TimeSpan.Zero);
        var newest = new DateTimeOffset(2026, 11, 24, 5, 0, 0, TimeSpan.Zero);

        var olderUndated = new AcademicItem("older-undated", new("旧无日期作业", AcademicItemKind.Task, "原文"),
            AcademicItemStatus.Review, [new("m1", "g1", "通知群", oldest)]);
        var middleDatedEarly = new AcademicItem("middle-dated", new("中早日程", AcademicItemKind.Event, "原文", Date: day.AddDays(-3)),
            AcademicItemStatus.Review, [new("m2", "g1", "通知群", middle)]);
        var newestDatedLate = new AcademicItem("newest-dated", new("最新晚日程", AcademicItemKind.Event, "原文", Date: day.AddDays(10)),
            AcademicItemStatus.Review, [new("m4", "g1", "通知群", newest)]);

        // Folder lists (挂起 / 已读 / 与我无关 / 待安排): newest message sent time first, even if dated later than older undated items.
        var folderOrder = AcademicDrawer.InLatestSentOrder([olderUndated, middleDatedEarly, newestDatedLate]).ToArray();
        Assert.Equal(new[] { "newest-dated", "middle-dated", "older-undated" }, folderOrder.Select(item => item.Id));

        // Pending list merges items, proposals, and clarifications strictly newest-sent-first.
        var proposalEvidence = new AcademicScheduleEvidence(new("m3", "g1", "通知群", newer), "核对原文");
        var proposal = new AcademicDrawer.ProposalRow("proposal-item", AcademicItemKind.Event,
            new(false, "新建议", day.AddDays(5), new(14, 0), null, null, proposalEvidence, "核对"), false);
        var clarification = new AcademicDrawer.ClarificationRow(new("clarify-1", "role", "g1", "身份", "是否参加？", "需确认",
            new("m2b", "g1", "通知群", middle.AddHours(1)), "原文", AcademicClarificationStatus.Pending, null, middle, middle));

        var merged = AcademicDrawer.MergePendingTimelineRows(
            [new(olderUndated, null), new(middleDatedEarly, null), new(newestDatedLate, null)],
            [proposal],
            [clarification]).ToArray();

        Assert.Collection(merged,
            row => Assert.Equal("newest-dated", Assert.IsType<AcademicDrawer.AcademicDrawerRow>(row).Item.Id),
            row => Assert.Same(proposal, row),
            row => Assert.Same(clarification, row),
            row => Assert.Equal("middle-dated", Assert.IsType<AcademicDrawer.AcademicDrawerRow>(row).Item.Id),
            row => Assert.Equal("older-undated", Assert.IsType<AcademicDrawer.AcademicDrawerRow>(row).Item.Id));
    }

    [Fact]
    public void CorrelatedSameNoticeRegistrationAndTentativeEventMergeIntoQuotedReferenceSubCard()
    {
        var sentAt = new DateTimeOffset(2026, 11, 26, 3, 43, 0, TimeSpan.Zero);
        var source = new AcademicSource("msg-market-1", "group-jx", "2026级健雄书院通知群", sentAt);
        var signupItem = new AcademicItem("signup-1", new(
            "“新新节”新生暖心创意集市摊位报名",
            AcademicItemKind.Task,
            "12月1日22:00前填写报名表",
            Date: new(2026, 12, 1),
            Time: new(22, 0),
            DateRole: AcademicDateRole.Deadline)
        {
            Registration = new("“新新节”新生暖心创意集市")
        }, AcademicItemStatus.Review, [source]);
        var signupRow = new AcademicDrawer.AcademicDrawerRow(signupItem, null);

        var tentativeEventProposal = new AcademicDrawer.ProposalRow(
            "separate-event-2",
            AcademicItemKind.Event,
            new(false, "“新新节”新生暖心创意集市", new(2026, 12, 11), new(12, 30), null, "鼓楼校区北大楼前草坪",
                new(source, "集市暂定12月11日12:30在鼓楼校区北大楼前草坪举办"),
                "独立复核认为与原文不符：集市举办日期和时间均为暂定，尚无正式安排。"),
            false);

        var merged = AcademicDrawer.MergePendingTimelineRows([signupRow], [tentativeEventProposal]).ToArray();

        var onlyCard = Assert.IsType<AcademicDrawer.AcademicDrawerRow>(Assert.Single(merged));
        Assert.Same(signupRow, onlyCard);
        Assert.True(onlyCard.HasAttachedProposals);
        Assert.False(onlyCard.ShowsRegistrationSummary);
        var quoted = Assert.Single(onlyCard.AttachedProposals);
        Assert.Same(tentativeEventProposal, quoted);
        Assert.Contains("12-11", quoted.QuotedScheduleLine, StringComparison.Ordinal);
        Assert.Contains("12:30", quoted.QuotedScheduleLine, StringComparison.Ordinal);
        Assert.Contains("鼓楼校区北大楼前草坪", quoted.QuotedScheduleLine, StringComparison.Ordinal);
    }
}
