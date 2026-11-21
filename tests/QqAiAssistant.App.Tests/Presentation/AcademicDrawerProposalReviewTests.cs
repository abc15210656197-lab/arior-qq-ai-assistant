using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicDrawerProposalReviewTests
{
    [Fact]
    public void ProposalsShareTheTimelineWithOrdinaryRowsAndOnlyReplaceTheirOwnMainItem()
    {
        var day = new DateOnly(2026, 11, 21);
        var published = new DateTimeOffset(2026, 11, 21, 2, 30, 0, TimeSpan.Zero);
        var evidence = new AcademicScheduleEvidence(new("source", "group", "通知群", published), "原文");
        var first = Item("first", day, new(9, 0));
        var replaced = Item("replaced", day, new(8, 0));
        var registration = Item("registration", day, new(11, 30));
        var last = Item("last", day.AddDays(1), null);
        var undated = Proposal("older", false, null, null);
        var updatedTime = Proposal("replaced", false, day, new(10, 0));
        var session = Proposal("registration", true, day, new(14, 0));

        var rows = AcademicDrawer.MergePendingTimelineRows([first, replaced, registration, last], [session, undated, updatedTime]);

        Assert.Collection(rows,
            row => Assert.Same(first, row),
            row => Assert.Same(updatedTime, row),
            row => Assert.Same(undated, row),
            row => Assert.Same(registration, row),
            row => Assert.Same(session, row),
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
}
