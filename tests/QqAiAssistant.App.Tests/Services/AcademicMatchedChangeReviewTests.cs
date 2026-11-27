using System.Text.Json;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed partial class AcademicSavedSourceIntegrationTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task MatchedChangeWithoutASpecificOldSlotStaysOnTheSignupCard(bool visibleMatch, bool sameActivity)
    {
        using var fixture = new Fixture();
        const string title = "天然染色示范";
        const string signup = "天然染色示范报名截止11月23日，11月24日有13:00和17:00两场。";
        var source = new AcademicSource("dye-signup", FirstGroup, "工坊班群", Start);
        var evidence = new AcademicScheduleEvidence(source, signup);
        var first = new AcademicRegistrationSession(Day, new(13, 0), null, null, null, evidence) { Title = "日间场" };
        var second = first with { Title = "晚间场", Time = new(17, 0) };
        fixture.Receive(new(source, signup), new(title + "报名", AcademicItemKind.Task, signup,
            Date: Day.AddDays(-1), DateRole: AcademicDateRole.Deadline)
        {
            Registration = new(title) { Sessions = [first, second] }
        });
        var original = Assert.Single(fixture.Store.Snapshot().Items);
        fixture.Store.SetParticipation(original.Id, true);
        fixture.Store.SetRegistrationSession(original.Id, first, true);

        var announced = sameActivity ? title : "绘本装帧示范";
        var followUp = $"{announced}改到11月25日15:00，地点在水洗间。";
        var incoming = new AcademicSource("dye-change", NextGroup, "工坊公告群", Start.AddMinutes(3));
        var notices = new List<AcademicNotice> { new(incoming, followUp) };
        fixture.Store.AttachSavedItemComparisons(notices, visibleMatch ? Visible : new HashSet<string> { NextGroup });
        var alias = visibleMatch ? Assert.Single(notices[0].SavedItemsForComparison).WireId : original.Id;
        var reply = JsonSerializer.Serialize(new[] { new { source = "m1", disposition = "actionable", items = new[]
        {
            new { title = announced, kind = "event", change = "create", same_saved_item = alias, evidence = followUp,
                date = "2026-11-25", date_quote = "11月25日", time = "15:00", time_quote = "15:00",
                date_role = "start", location = "水洗间", location_quote = "地点在水洗间" }
        } } });
        var extractor = new AcademicNoticeExtractor(new Model(_ => reply));
        var extracted = await extractor.ExtractAsync(notices, verifyWithAi: false);
        var candidate = Assert.Single(extracted[incoming.MessageId]);
        Assert.True(candidate.HasUnresolvedScheduleChange);
        Assert.Equal(visibleMatch ? original.Id : null, candidate.SameSavedItemId);
        fixture.Receive(notices[0], candidate);

        var after = fixture.Reopen().Snapshot().Items;
        var parent = Assert.Single(after, item => item.Id == original.Id);
        Assert.Equal(new[] { first, second }, parent.GetRegistrationSessions());
        Assert.True(parent.IsRegistrationSessionSelected(first));
        Assert.False(parent.IsRegistrationSessionSelected(second));
        Assert.Equal(Day.AddDays(-1), parent.Value.Date);
        Assert.Empty(parent.UserScheduleUpdates ?? []);
        Assert.Empty(parent.PendingScheduleProposals);
        if (!visibleMatch || !sameActivity)
        {
            Assert.DoesNotContain(incoming, parent.Sources);
            Assert.Equal(AcademicItemStatus.Review, Assert.Single(after, item => item.Id != original.Id).Status);
            return;
        }

        Assert.Single(after);
        var related = Assert.Single(new AcademicDrawer.AcademicDrawerRow(parent, null).LinkedScheduleEvidence,
            citation => citation.Heading == "本次更新");
        Assert.Equal(incoming, related.Source);
        Assert.Equal(followUp, related.Quote);
        Assert.Contains("原场次", related.Annotation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReviewedVenueOnlyChangeStaysActionableOnTheManualCardWithoutMovingItsTime()
    {
        using var fixture = new Fixture();
        const string title = "显微镜维护演示";
        var clock = new TimeOnly(10, 0);
        fixture.Store.SaveManual(null, new(title, AcademicItemKind.Event, "", Date: Day, Time: clock,
            Location: "仪器大厅", DateRole: AcademicDateRole.Start));
        var original = Assert.Single(fixture.Store.Snapshot().Items);
        const string text = "显微镜维护演示仍于11月24日10:00开始，地点从仪器大厅改到标本准备室。";
        var notice = fixture.Notice(text);
        var alias = Assert.Single(notice.SavedItemsForComparison).WireId;
        var first = JsonSerializer.Serialize(new[] { new { source = "m1", disposition = "actionable", items = new[]
        {
            new { title, kind = "event", change = "create", same_saved_item = alias, evidence = text,
                date = "2026-11-24", date_quote = "11月24日", time = "10:00", time_quote = "10:00", date_role = "start",
                location = "标本准备室", location_quote = "地点从仪器大厅改到标本准备室", conflicting_saved_location = "仪器大厅" }
        } } });
        var calls = 0;
        var extractor = new AcademicNoticeExtractor(new Model(_ => ++calls == 1 ? first : """
            [{"id":"r1","consistent":true,"supplement":false,"schedule_change_affects_plans":true,"reason":""}]
            """));
        var result = await extractor.ExtractAsync([notice], verifyWithAi: true);
        var candidate = Assert.Single(result[notice.Source.MessageId]);
        Assert.Equal(2, calls);
        Assert.Equal(original.Id, candidate.SameSavedItemId);
        Assert.False(candidate.NeedsReview);
        Assert.True(candidate.ConfirmedScheduleChange);
        Assert.True(candidate.ScheduleChangeAffectsPlans);
        fixture.Receive(notice, candidate);

        var saved = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal(original.Id, saved.Id);
        Assert.Equal("仪器大厅", saved.Value.Location);
        Assert.Equal(clock, saved.Value.Time);
        var proposal = Assert.Single(saved.PendingScheduleProposals);
        Assert.Equal("标本准备室", proposal.Location);
        Assert.Equal(notice.Source, proposal.LocationEvidence?.Source);
        Assert.Empty(saved.UserScheduleUpdates ?? []);
        fixture.Store.ResolveScheduleProposal(saved.Id, proposal.Id, accept: true, Visible);
        var accepted = Assert.Single(fixture.Reopen().Snapshot().Items);
        Assert.Equal("标本准备室", accepted.Value.Location);
        Assert.Equal(clock, accepted.Value.Time);
        Assert.Equal(original.Id, accepted.Id);
    }
}
