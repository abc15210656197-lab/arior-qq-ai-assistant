using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicPublicationTimeTests
{
    [Fact]
    public void Undated_notice_shows_actual_publication_time_and_stays_out_of_week_calendar()
    {
        var source = new AcademicSource("message", "official", "课程通知群", DateTimeOffset.Parse("2026-11-09T05:42:00Z"));
        var candidate = new AcademicCandidate("提交课程作业", AcademicItemKind.Task, "请完成本次作业");
        var item = new AcademicItem("item", candidate, AcademicItemStatus.Review, [source]);

        Assert.Equal("消息发布于 11-09 13:42", AcademicDrawer.ScheduleDateLabel(item));
        Assert.Equal("未设截止", AcademicDrawer.ScheduleTimeLabel(item.Value));
        Assert.Empty(AcademicDrawer.WeekCalendarItems([item], new(2026, 11, 9), new(2026, 11, 15)));
        Assert.Null(item.Value.Date);
        Assert.Null(item.Value.Time);
        Assert.Null(item.Value.DateRole);
    }

    [Fact]
    public void Merged_notice_prefers_primary_official_source_over_a_later_community_forward()
    {
        var community = new AcademicSource("forward", "chat", "同学群", DateTimeOffset.Parse("2026-11-10T01:00:00Z"), IsCommunity: true);
        var official = new AcademicSource("notice", "official", "课程通知群", DateTimeOffset.Parse("2026-11-09T05:42:00Z"));
        var previous = official with { MessageId = "previous", SentAtUtc = official.SentAtUtc.AddHours(-2) };
        var item = new AcademicItem("item", new("课程作业", AcademicItemKind.Task, "请提交作业"),
            AcademicItemStatus.Review, [community, official, previous]);

        Assert.Same(official, AcademicDrawer.PublicationSource(item));
        Assert.Equal("消息发布于 11-09 13:42", AcademicDrawer.ScheduleDateLabel(item));
        var communityOnly = item with { Sources = [community] };
        Assert.Equal("消息发布于 11-10 09:00", AcademicDrawer.ScheduleDateLabel(communityOnly));
    }

    [Fact]
    public void A_known_schedule_or_possible_dates_take_precedence_over_publication_time()
    {
        var source = new AcademicSource("message", "official", "通知群", DateTimeOffset.Parse("2026-11-09T05:42:00Z"));
        var item = new AcademicItem("item", new("讲座", AcademicItemKind.Event, "11月11日中午举行",
            Date: new(2026, 11, 11)) { ScheduleWording = "中午" }, AcademicItemStatus.Active, [source]);

        Assert.Equal("2026-11-11 周三", AcademicDrawer.ScheduleDateLabel(item));
        Assert.Equal("中午", AcademicDrawer.ScheduleTimeLabel(item.Value));
        Assert.Equal("11月11日、11月12日", AcademicDrawer.ScheduleDateLabel(item with
        {
            Value = item.Value with { Date = null, DateOptions = [new(2026, 11, 11), new(2026, 11, 12)] }
        }));
    }

    [Fact]
    public void Manual_or_legacy_item_without_a_valid_source_never_gets_an_invented_timestamp()
    {
        var item = new AcademicItem("manual", new("整理笔记", AcademicItemKind.Task, ""), AcademicItemStatus.Active, [], IsManual: true);
        Assert.Equal("未定日期", AcademicDrawer.ScheduleDateLabel(item));
        Assert.Null(AcademicDrawer.PublicationSource(item));
        var legacy = item with { Sources = [new("old", "group", "旧群", default)] };
        Assert.Equal("未定日期", AcademicDrawer.ScheduleDateLabel(legacy));
        Assert.Empty(AcademicDrawer.WeekCalendarItems([legacy], new(2026, 11, 9), new(2026, 11, 15)));
    }
}
