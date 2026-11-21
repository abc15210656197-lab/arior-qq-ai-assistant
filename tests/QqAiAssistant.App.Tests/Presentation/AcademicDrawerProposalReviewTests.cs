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
}
