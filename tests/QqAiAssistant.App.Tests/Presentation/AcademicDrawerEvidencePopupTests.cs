using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicDrawerEvidencePopupTests
{
    private static readonly DateTimeOffset Sent = new(2026, 11, 22, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Day = new(2026, 11, 29);

    [Fact]
    public void A_badge_points_to_its_field_and_preserves_the_preceding_value_and_number()
    {
        var origin = Source("original", 0);
        var named = Source("title", 1);
        var update = Source("change", 2);
        var value = new AcademicCandidate("读书会报名", AcademicItemKind.Task, "请先登记姓名。",
            Date: Day, Time: new(14, 0), Location: "北厅", Details: "先登记姓名",
            ScheduleEvidence: new(origin, "29 日 14 点前报名"), DateRole: AcademicDateRole.Deadline)
        {
            SubjectEvidence = new(named, "读书会报名"),
            LocationEvidence = new(origin, "地点在北厅")
        };
        var changed = value with
        {
            Date = Day.AddDays(1), Time = new(16, 0), Location = "南厅",
            ScheduleEvidence = new(update, "截止时间延至 30 日 16 点"),
            LocationEvidence = new(update, "活动移至南厅")
            {
                LinkedMaterial = new("https://example.com/map", "路线图", true)
            }
        };
        var item = new AcademicItem("item", changed, AcademicItemStatus.Active, [origin, update], PreviousValues:
        [new(value, origin, update.SentAtUtc.AddMinutes(1))
        {
            FollowUp = new(new(origin, value.Evidence), new(update, "截止延长，活动移至南厅。"), "延期换场地", null),
            ResultValue = changed
        }]);
        var row = new AcademicDrawer.AcademicDrawerRow(item, null);

        Assert.Equal(("②", "读书会报名"), (row.TitleEvidenceBadge?.Label, Assert.Single(row.TitleEvidenceBadge!.Excerpts).Quote));
        Assert.Equal(("①", origin), (row.DetailsEvidenceBadge?.Label, Assert.Single(row.DetailsEvidenceBadge!.Excerpts).Source));
        Assert.Equal(new[] { "③", "①" }, row.UpdateTimeline.Select(entry => entry.NumberLabel));
        Assert.Collection(row.ScheduleEvidenceBadge!.Excerpts,
            current => Assert.Equal(("③", "2026-11-30 16:00", "截止时间延至 30 日 16 点", false),
                (current.NumberLabel, current.Value, current.Quote, current.IsPrevious)),
            previous => Assert.Equal(("①", "2026-11-29 14:00", "29 日 14 点前报名", true),
                (previous.NumberLabel, previous.Value, previous.Quote, previous.IsPrevious)));
        Assert.Collection(row.LocationEvidenceBadge!.Excerpts,
            current => Assert.Equal(("③", "南厅", "https://example.com/map"),
                (current.NumberLabel, current.Value, current.MaterialUri?.AbsoluteUri)),
            previous => Assert.Equal(("①", "北厅", true), (previous.NumberLabel, previous.Value, previous.IsPrevious)));
    }

    [Fact]
    public void Sessions_in_the_same_slot_keep_distinct_sources_and_only_the_moved_session_has_its_old_value()
    {
        var first = Source("first", 0);
        var second = Source("second", 1);
        var moved = Source("moved", 2);
        var left = new AcademicRegistrationSession(Day, new(14, 0), new(15, 0), "东厅", null, new(first, "甲场在东厅"))
            { Title = "甲场" };
        var right = left with { Title = "乙场", Location = "西厅", Evidence = new(second, "乙场在西厅") };
        var final = left with { Location = "南厅", LocationEvidence = new(moved, "甲场移至南厅") };
        var original = new AcademicCandidate("讲座报名", AcademicItemKind.Task, "两场讲座")
            { Registration = new("讲座") { Sessions = [left, right] } };
        var current = original with { Registration = original.Registration! with { Sessions = [final, right] } };
        var item = new AcademicItem("item", current, AcademicItemStatus.Active, [first, second, moved], PreviousValues:
        [new(original, first, moved.SentAtUtc) { FollowUp = new(null, new(moved, "甲场移至南厅"), null, null) }]);
        var row = new AcademicDrawer.AcademicDrawerRow(item, null);

        var slot = Assert.Single(row.SessionOverview!.Slots);
        var leftBadge = Assert.Single(slot.Lines, line => line.Title == "甲场").EvidenceBadge!;
        var rightBadge = Assert.Single(slot.Lines, line => line.Title == "乙场").EvidenceBadge!;
        Assert.Equal("①", leftBadge.Label);
        Assert.Equal("②", rightBadge.Label);
        Assert.Equal("③", Assert.Single(leftBadge.Excerpts, evidence => evidence.Annotation == "场次地点依据").NumberLabel);
        Assert.Contains("东厅", Assert.Single(leftBadge.Excerpts, evidence => evidence.IsPrevious).Value);
        Assert.DoesNotContain(rightBadge.Excerpts, evidence => evidence.IsPrevious);
    }

    [Fact]
    public void A_snapshot_keeps_the_whole_activitys_numbers_but_only_earlier_field_values()
    {
        var first = Source("first", 0);
        var second = Source("second", 1);
        var third = Source("third", 2);
        var original = new AcademicCandidate("讲座", AcademicItemKind.Event, "地点在东厅", Location: "东厅")
            { LocationEvidence = new(first, "地点在东厅") };
        var middle = original with { Location = "西厅", LocationEvidence = new(second, "地点改为西厅") };
        var current = original with { Location = "南厅", LocationEvidence = new(third, "地点改为南厅") };
        var owner = new AcademicItem("item", current, AcademicItemStatus.Active, [first, second, third], PreviousValues:
        [
            new(middle, second, third.SentAtUtc)
                { FollowUp = new(middle.LocationEvidence, current.LocationEvidence!, null, null), ResultValue = current },
            new(original, first, second.SentAtUtc)
                { FollowUp = new(original.LocationEvidence, middle.LocationEvidence!, null, null), ResultValue = middle }
        ]);
        var currentRow = new AcademicDrawer.AcademicDrawerRow(owner, null);
        var version = Assert.Single(currentRow.CardVersions, entry => entry.Source == second);
        var oldRow = AcademicDrawer.CreateActivityThreadVersionRow(currentRow, version)!;

        Assert.Equal("②", oldRow.LocationEvidenceBadge?.Label);
        Assert.Equal(new[] { "西厅", "东厅" }, oldRow.LocationEvidenceBadge!.Excerpts.Select(excerpt => excerpt.Value));
        Assert.Equal(new[] { "②", "①" }, oldRow.LocationEvidenceBadge.Excerpts.Select(excerpt => excerpt.NumberLabel));
    }

    [Fact]
    public void A_restricted_history_never_reintroduces_old_values_or_uses_their_group_to_number_a_badge()
    {
        var privateSource = new AcademicSource("private", "private-group", "private group", Sent);
        var visible = Source("visible", 1);
        var privateValue = new AcademicCandidate("活动", AcademicItemKind.Event, "仅限群内", Location: "私群地点")
            { LocationEvidence = new(privateSource, "私群地点") };
        var current = new AcademicCandidate("活动", AcademicItemKind.Event, "新地址是西厅", Location: "西厅")
            { LocationEvidence = new(visible, "新地址是西厅") };
        var restricted = new AcademicItem("item", current, AcademicItemStatus.Active, [visible], PreviousValues:
        [new(privateValue, privateSource, visible.SentAtUtc) { FollowUp = new(null, current.LocationEvidence!, null, null) }])
            { IsUpdateHistoryRestricted = true };
        var row = new AcademicDrawer.AcademicDrawerRow(restricted, null);

        var visibleEvidence = Assert.Single(row.LocationEvidenceBadge!.Excerpts);
        Assert.Equal(("①", visible), (visibleEvidence.NumberLabel, visibleEvidence.Source));
        Assert.Null(row.EvidenceNumbers.NumberFor(privateSource));
        Assert.All(row.RelatedEvidenceBadge!.Excerpts, excerpt => Assert.NotEqual(privateSource, excerpt.Source));
    }

    private static AcademicSource Source(string id, int days) => new(id, "group", "工作坊群", Sent.AddDays(days));
}
