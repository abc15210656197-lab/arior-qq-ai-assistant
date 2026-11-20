using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class AcademicForwardedSessionTests
{
    [Fact]
    public void CalendarCombinesConfirmedForwardsAndPreservesOtherRoomsAndIndependentNotices()
    {
        const string url = "https://example.org/program";
        var items = new[]
        {
            Registered("a", "年度讲习班", "教室甲", url),
            Registered("b", "讲习班第二讲", "教室甲", url),
            Registered("c", "并行沙龙", "教室乙", url),
            Registered("d", "另一通知", "教室甲", "https://example.org/other"),
            Registered("e", "无网页的安排", "教室甲", null)
        };
        AcademicDrawerSnapshot snapshot = new(new(true, DateTimeOffset.UnixEpoch, [], items, 0, 0, true, true, null, 1),
            [], "测试", false);
        var projected = AcademicDrawer.PlacedCalendarItems(snapshot).Where(item => item.RegistrationItemId is not null).ToArray();
        Assert.Equal(4, projected.Length);
        var shared = Assert.Single(projected, item => item.Sources.Count == 2);
        Assert.Equal(new[] { "a", "b" }, shared.Sources.Select(source => source.GroupId).Order());
    }

    private static AcademicItem Registered(string id, string title, string room, string? url)
    {
        var date = new DateOnly(2026, 5, 18);
        var source = new AcademicSource(id, id, id, DateTimeOffset.UnixEpoch);
        var evidence = new AcademicScheduleEvidence(source, $"时间 11:00–12:00，地点 {room}")
        {
            LinkedMaterial = url is null ? null : new(url, "活动安排", false)
        };
        var session = new AcademicRegistrationSession(date, new(11, 0), new(12, 0), room, null, evidence) { Title = title };
        var candidate = new AcademicCandidate(title, AcademicItemKind.Task, "报名", Date: date.AddDays(-1),
            DateRole: AcademicDateRole.Deadline) { Registration = new(title, session) };
        var item = new AcademicItem(id, candidate, AcademicItemStatus.Active, [source])
        {
            Disposition = AcademicItemDisposition.Held, Participation = AcademicParticipationDecision.Participating
        };
        return item with { ConfirmedRegistrationSessionIds = [item.RegistrationSessionId(session)] };
    }
}
