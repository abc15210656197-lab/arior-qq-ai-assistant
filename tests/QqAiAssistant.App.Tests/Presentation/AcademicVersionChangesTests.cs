using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicVersionChangesTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-11-20T10:00:00Z");
    private static readonly DateOnly Day25 = new(2026, 11, 25);

    private static AcademicSource Source(string id, int days) => new(id, "workshop", "AI 技能提升工作坊", Start.AddDays(days));

    private static AcademicRegistrationSession Session(int hour, string room, string title) =>
        new(new DateOnly(2026, 11, 28), new TimeOnly(hour, 0), new TimeOnly(hour + 1, 0), room, null, new(Source("s", 0), title)) { Title = title };

    private static AcademicCandidate Workshop(params AcademicRegistrationSession[] sessions) =>
        new("工作坊报名", AcademicItemKind.Task, "原文", Date: Day25, Time: AcademicClockTime.EndOfDay)
        {
            Registration = new("工作坊") { Sessions = [.. sessions] }
        };

    [Fact]
    public void A_moved_deadline_reads_as_old_to_new()
    {
        var before = Workshop();
        var after = before with { Date = Day25.AddDays(1), Time = new TimeOnly(17, 0) };

        var change = Assert.Single(AcademicVersionChanges.Between(before, after, "截止延长"));

        Assert.Equal(AcademicChangeKind.Reschedule, change.Kind);
        Assert.Equal("改期", change.Label);
        Assert.Equal("截止 11-25 24:00 → 11-26 17:00", change.Text);
    }

    [Fact]
    public void Sessions_are_matched_by_title_and_each_difference_is_listed()
    {
        var before = Workshop(Session(11, "新教-201", "收藏夹"), Session(11, "新教-202", "PPT"), Session(9, "新教-203", "旧讲题"));
        var after = Workshop(Session(11, "新教-204", "收藏夹"), Session(11, "新教-202", "PPT"), Session(14, "新教-202", "注意力"));

        var changes = AcademicVersionChanges.Between(before, after, null);

        Assert.Equal(new[] { "“收藏夹” 新教-201 → 新教-204", "新增 1 场：注意力（新教-202）", "取消 1 场：旧讲题（新教-203）" },
            changes.Select(change => change.Text));
        Assert.Equal(new[] { AcademicChangeKind.Relocate, AcademicChangeKind.SessionsAdded, AcademicChangeKind.SessionsRemoved },
            changes.Select(change => change.Kind));
    }

    [Fact]
    public void A_change_confined_to_the_wording_uses_the_first_line_of_the_update_summary()
    {
        var before = Workshop() with { Details = "自愿报名。" };
        var after = before with { Details = "自愿报名。下午场需完成阿里云学生认证。" };

        var change = Assert.Single(AcademicVersionChanges.Between(before, after, "下午场需完成阿里云学生认证\n其余不变"));

        Assert.Equal(AcademicChangeKind.Supplement, change.Kind);
        Assert.Equal("下午场需完成阿里云学生认证", change.Text);
    }

    [Fact]
    public void Equal_visible_fields_without_a_summary_are_a_repeat_even_with_new_evidence()
    {
        var value = Workshop(Session(11, "新教-202", "PPT"));

        var change = Assert.Single(AcademicVersionChanges.Between(value, value with { Evidence = "转发的原文" }, null));

        Assert.Equal(AcademicChangeKind.Repeat, change.Kind);
        Assert.Equal("内容无变化", change.Text);
    }

    [Fact]
    public void News_held_only_by_the_summary_stays_visible()
    {
        var value = Workshop(Session(11, "新教-202", "PPT"));

        var change = Assert.Single(AcademicVersionChanges.Between(value, value, "下午场需完成阿里云学生认证"));

        Assert.Equal(AcademicChangeKind.Supplement, change.Kind);
        Assert.Equal("下午场需完成阿里云学生认证", change.Text);
    }

    [Fact]
    public void A_cancellation_is_named_first()
    {
        var before = Workshop();

        var changes = AcademicVersionChanges.Between(before, before with { Change = AcademicChange.Cancel }, null);

        Assert.Equal(AcademicChangeKind.Cancelled, changes[0].Kind);
        Assert.Equal("通知取消了这项安排", changes[0].Text);
    }

    [Fact]
    public void The_timeline_orders_messages_by_publication_and_folds_repeats()
    {
        var versions = AcademicCardUpdates.VersionsFor(ThreeUpdates());

        var (updates, repeats) = AcademicDrawer.AcademicDrawerRow.BuildTimeline(versions, Start.AddDays(5));

        Assert.Equal(new[] { "requirement", "deadline", "original" }, updates.Select(entry => entry.OriginalSource?.MessageId));
        Assert.Equal(new[] { "补充", "改期", "首次通知" }, updates.Select(entry => entry.KindLabel));
        Assert.Equal("截止 11-25 24:00 → 11-26 17:00", Assert.Single(updates[1].ChangeLines));
        var repeat = Assert.Single(repeats);
        Assert.Equal("repeat", repeat.OriginalSource?.MessageId);
        Assert.Equal($"与 {Assert.Single(updates[0].OriginalEvidenceBadge.Excerpts).Heading} 的消息内容相同", repeat.RepeatOf);
        Assert.All(updates, entry => Assert.False(entry.IsUnseen));
        Assert.DoesNotContain(updates, entry => entry.ShowsSeenDivider);
    }

    [Fact]
    public void Updates_applied_after_the_last_look_are_new_and_the_divider_sits_above_the_newest_seen_one()
    {
        var versions = AcademicCardUpdates.VersionsFor(ThreeUpdates());

        var (updates, _) = AcademicDrawer.AcademicDrawerRow.BuildTimeline(versions, Start.AddDays(1).AddHours(1));

        Assert.Equal(new[] { true, false, false }, updates.Select(entry => entry.IsUnseen));
        Assert.Equal(new[] { false, true, false }, updates.Select(entry => entry.ShowsSeenDivider));
    }

    // Original notice, deadline moved, requirement added, same requirement forwarded. Applied on publication.
    private static AcademicItem ThreeUpdates()
    {
        var (original, first, second, third) = (Source("original", 0), Source("deadline", 1), Source("requirement", 2), Source("repeat", 3));
        var v0 = Workshop() with { Details = "自愿报名。" };
        var v1 = v0 with { Date = Day25.AddDays(1), Time = new TimeOnly(17, 0) };
        var v2 = v1 with { Details = "自愿报名。下午场需完成阿里云学生认证。" };
        var v3 = v2 with { Evidence = "转发" };
        return new AcademicItem("workshop", v3, AcademicItemStatus.Active, [original, first, second, third], PreviousValues:
        [
            new AcademicRevision(v2, second, third.SentAtUtc) { FollowUp = new(new(second, "要求"), new(third, "转发"), null, null) },
            new AcademicRevision(v1, first, second.SentAtUtc) { FollowUp = new(new(first, "截止"), new(second, "要求"), "下午场需完成阿里云学生认证", null) },
            new AcademicRevision(v0, original, first.SentAtUtc) { FollowUp = new(new(original, "原文"), new(first, "截止"), "截止延长", null) }
        ]);
    }
}
