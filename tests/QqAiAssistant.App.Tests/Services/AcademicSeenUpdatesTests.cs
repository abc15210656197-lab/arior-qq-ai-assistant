namespace QqAiAssistant.App.Tests.Services;

public sealed partial class AcademicSavedSourceIntegrationTests
{
    [Fact]
    public void Marking_updates_seen_is_saved_and_never_moves_back()
    {
        using var fixture = new Fixture();
        var item = fixture.AddFirst();
        var seen = DateTimeOffset.Parse("2026-11-28T08:00:00Z");

        fixture.Store.MarkUpdatesSeen(item.Id, seen);
        fixture.Store.MarkUpdatesSeen(item.Id, seen.AddHours(-1));

        Assert.Equal(seen, Assert.Single(fixture.Reopen().Snapshot().Items).UpdatesSeenAtUtc);
    }
}
