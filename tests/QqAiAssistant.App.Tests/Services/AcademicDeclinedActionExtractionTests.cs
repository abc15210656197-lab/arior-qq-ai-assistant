using System.Text.Json;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed partial class AcademicSavedSourceIntegrationTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task DeclinedSignupKeepsItsOwnScheduleAndCreatesOnlyAnIndependentlyRequiredAction(bool community, bool verified)
    {
        using var fixture = new Fixture(community);
        var first = new AcademicSource("activity", FirstGroup, "学院通知", Start);
        const string signup = "选修讲座报名截止11月24日17:00。";
        var parentTime = new TimeOnly(17, 0);
        fixture.Receive(new(first, signup), new("选修讲座报名", AcademicItemKind.Task, signup,
            Date: Day, Time: parentTime, DateRole: AcademicDateRole.Deadline, ScheduleEvidence: new(first, signup))
            { Registration = new("选修讲座") });
        var parentId = Assert.Single(fixture.Store.Snapshot().Items).Id;
        fixture.Store.SetParticipation(parentId, false);

        const string action = "全体学生（含未报名者）须在11月26日20:00前提交情况表。";
        var notice = fixture.Notice(action);
        var extractor = new AcademicNoticeExtractor(new Model(request =>
        {
            Assert.Contains("required_after_decline_quote", request.AcademicBatchExtraRules, StringComparison.Ordinal);
            var saved = Assert.Single(request.AcademicSavedItemComparisons);
            Assert.Equal(parentId, saved.ItemId);
            return JsonSerializer.Serialize(new[] { new { source = "m1", disposition = "actionable", items = new[]
            {
                new { title = "提交情况表", kind = "task", change = "create", evidence = action,
                    same_saved_item = saved.WireId ?? saved.ItemId, required_after_decline_quote = verified ? action : "明年须填写问卷",
                    date_role = "deadline", date = "2026-11-26", date_quote = "11月26日", time = "20:00", time_quote = "20:00" }
            } } });
        }));
        var result = community ? await extractor.ExtractCommunityAsync([notice]) : await extractor.ExtractAsync([notice]);
        var candidate = Assert.Single(result[notice.Source.MessageId]);
        Assert.Equal(verified, candidate.RequiredAfterDecline);
        fixture.Receive(notice, candidate);

        var items = fixture.Reopen().Snapshot().Items;
        var parent = Assert.Single(items, item => item.Id == parentId);
        Assert.Equal(AcademicItemDisposition.Unrelated, parent.GetDisposition());
        Assert.Equal(AcademicParticipationDecision.Declined, parent.Participation);
        Assert.Equal((Day, parentTime), (parent.Value.Date, parent.Value.Time));
        Assert.Contains(notice.Source, parent.Sources);
        Assert.Empty(parent.GetCalendarItems());
        if (!verified)
        {
            Assert.Single(items);
            return;
        }

        var child = Assert.Single(items, item => item.Id != parentId);
        Assert.Equal(AcademicItemDisposition.Pending, child.GetDisposition());
        Assert.Equal(AcademicItemKind.Task, child.Value.Kind);
        Assert.Null(child.Value.Registration);
        Assert.Equal(Day.AddDays(2), child.Value.Date);
        Assert.Equal(new TimeOnly(20, 0), child.Value.Time);
        var links = AcademicHistoricalItemLinks.Build(items, []);
        Assert.Equal(parentId, links[child.Id]);
        var related = AcademicDrawer.BuildRelatedIndex(items, [], [], Visible, links).Items;
        Assert.Equal(parentId, Assert.Single(related[child.Id].RelatedCards).Id);
        Assert.Equal(child.Id, Assert.Single(related[parentId].RelatedCards).Id);
        Assert.Empty(AcademicHistoricalItemLinks.Build([child], []));
    }
}
