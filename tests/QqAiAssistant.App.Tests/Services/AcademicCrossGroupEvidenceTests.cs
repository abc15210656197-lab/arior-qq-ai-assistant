using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Services;

public sealed partial class AcademicSavedSourceIntegrationTests
{
    [Fact]
    public void HidingTheGroupThatAnnouncedCancellationKeepsTheUsersPlacementAndRemoval()
    {
        using var fixture = new Fixture();
        var original = fixture.AddFirst();
        var date = Day.AddDays(1);
        var clock = new TimeOnly(15, 45);
        fixture.Store.SetItemDisposition(original.Id, AcademicItemDisposition.Held);
        fixture.Store.PlaceHeldItem(original.Id, date, clock);
        var notice = fixture.Notice("低碳建筑讲座取消，取消仅见于第二个群。");
        fixture.Receive(notice, new(original.Value.Title, AcademicItemKind.Event, notice.Text, Change: AcademicChange.Cancel)
        {
            CalendarCancellationTargetId = original.Id, CancelsWholeSchedule = true
        });
        var firstOnly = new HashSet<string>(StringComparer.Ordinal) { FirstGroup };
        var before = Assert.Single(fixture.Store.Snapshot(availableGroupIds: firstOnly).Items);
        Assert.Null(before.CalendarCancellations);
        Assert.True(before.UserSetPlacementTime);
        var placement = Assert.Single(before.GetCalendarItems()).Value;
        Assert.Equal((date, clock), (placement.Date, placement.Time));

        var pending = Assert.Single(Assert.Single(fixture.Store.Snapshot().Items).CalendarCancellations!.Value);
        fixture.Store.RemoveCancelledCalendarItem(original.Id, pending.Key, Visible);
        var visible = Assert.Single(fixture.Reopen().Snapshot(availableGroupIds: firstOnly).Items);
        Assert.Equal(original.Id, visible.Id);
        Assert.Equal(AcademicItemDisposition.Held, visible.GetDisposition());
        Assert.Equal(original.Sources, visible.Sources);
        Assert.Null(visible.CalendarCancellations);
        Assert.Empty(visible.GetCalendarItems());
        Assert.DoesNotContain(notice.Source.MessageId, JsonSerializer.Serialize(visible), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    public void ACommunityCancelFromAnotherSenderIsRecordedOnlyOnceTheReviewJudgedItAuthoritative(bool reviewed, bool ownPublisher,
        bool recorded)
    {
        using var fixture = new Fixture(community: true);
        var original = fixture.AddFirst(communitySource: true);
        // A cancellation is recorded against the calendar entry the user placed.
        fixture.Store.SetItemDisposition(original.Id, AcademicItemDisposition.Held);
        fixture.Store.PlaceHeldItem(original.Id, Day, new TimeOnly(18, 30));
        var notice = fixture.Notice("班长转达：低碳建筑讲座取消。", publisher: ownPublisher ? Publisher : OtherPublisher);
        fixture.Receive(notice, new(original.Value.Title, AcademicItemKind.Event, notice.Text, Change: AcademicChange.Cancel)
        {
            CalendarCancellationTargetId = original.Id, CancelsWholeSchedule = true, ReviewedCommunityAuthority = reviewed
        });

        var item = Assert.Single(fixture.Store.Snapshot().Items, entry => entry.Id == original.Id);
        Assert.Equal(recorded, item.CalendarCancellations is { IsDefaultOrEmpty: false });
    }

    [Fact]
    public void ACommunityCancelNeverRecordsOnACardWithAnOfficialSource()
    {
        using var fixture = new Fixture(community: true);
        var original = fixture.AddFirst();
        fixture.Store.SetItemDisposition(original.Id, AcademicItemDisposition.Held);
        fixture.Store.PlaceHeldItem(original.Id, Day, new TimeOnly(18, 30));
        var notice = fixture.Notice("低碳建筑讲座取消。", publisher: OtherPublisher);
        fixture.Receive(notice, new(original.Value.Title, AcademicItemKind.Event, notice.Text, Change: AcademicChange.Cancel)
        {
            CalendarCancellationTargetId = original.Id, CancelsWholeSchedule = true, ReviewedCommunityAuthority = true
        });

        Assert.Null(Assert.Single(fixture.Store.Snapshot().Items, entry => entry.Id == original.Id).CalendarCancellations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddedMediaKeepsItsOwnGroupAndRevokingEitherGroupScopesBothListAndCatalog(bool community)
    {
        using var fixture = new Fixture(community);
        var original = fixture.AddFirst("只在首群公布的三楼东门");
        fixture.Store.SetItemDisposition(original.Id, AcademicItemDisposition.Read);
        var image = fixture.Notice("[图片]") with { IsImageText = true };
        var followUp = new AcademicCandidate(original.Value.Title, original.Value.Kind, "附件", Details: "第二群的咨询二维码")
        {
            SameSavedItemId = original.Id, SourceOnly = true, EvidenceUnverified = true
        };
        fixture.Receive(image, followUp);
        var store = fixture.Reopen();
        var full = Assert.Single(store.Snapshot(availableGroupIds: Visible).Items);
        Assert.Equal(original.Id, full.Id);
        Assert.Equal(AcademicItemDisposition.Read, full.GetDisposition());
        Assert.Equal(image.Source, Assert.Single(full.PreviousValues!).FollowUp!.Current.Source);

        HashSet<string> onlyFirst = [FirstGroup];
        var first = Assert.Single(store.Snapshot(availableGroupIds: onlyFirst).Items);
        Assert.Equal(original.Value, first.Value);
        Assert.Equal(original.Sources, first.Sources);
        Assert.Empty(first.PreviousValues!);
        Assert.DoesNotContain("第二群的咨询二维码", JsonSerializer.Serialize(first, new JsonSerializerOptions
            { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

        HashSet<string> onlyNext = [NextGroup];
        var second = Assert.Single(store.Snapshot(availableGroupIds: onlyNext).Items);
        Assert.Equal([image.Source], second.Sources);
        Assert.Equal(AcademicItemDisposition.Read, second.GetDisposition());
        Assert.Null(second.Value.Location);
        Assert.Null(second.Value.Time);
        Assert.Null(Assert.Single(second.PreviousValues!).FollowUp!.Previous);
        Assert.Equal(image.Source, Assert.Single(second.PreviousValues!).FollowUp!.Current.Source);
        var notices = new List<AcademicNotice> { image };
        store.AttachSavedItemComparisons(notices, onlyNext);
        var saved = Assert.Single(notices[0].CatalogSavedItems);
        Assert.Equal(second.Id, saved.Id);
        Assert.Equal(second.Value.Title, saved.Value.Title);
        var expanded = Assert.Single(store.ResolveSavedItemDetails(notices[0], [saved.Id], onlyNext, out var rejected));
        Assert.Equal(0, rejected);
        Assert.Null(expanded.Location);
        Assert.Null(expanded.Time);
        Assert.Null(expanded.Details);
        Assert.Empty(store.Snapshot(availableGroupIds: new HashSet<string>()).Items);
    }
}
