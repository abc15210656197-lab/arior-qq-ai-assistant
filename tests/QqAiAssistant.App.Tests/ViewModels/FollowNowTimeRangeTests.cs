using QqAiAssistant.App.ViewModels;

namespace QqAiAssistant.App.Tests.ViewModels;

public sealed class FollowNowTimeRangeTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");

    [Fact]
    public void ExistingRangesAreFixedUntilLiveBootstrapExplicitlyEnablesFollowNow()
    {
        var clock = new Clock(Start.AddDays(8).AddHours(3));
        var range = Create(clock);
        range.LastSevenDaysCommand.Execute(null);
        Assert.False(range.FollowNow);
        Assert.Equal(Start.AddDays(9), range.EndUtcExclusive);
        range.FollowNow = true;
        Assert.Equal(clock.Now, range.EndUtcExclusive);
    }

    [Fact]
    public void FollowNowFreezesBetweenExplicitActionsAndReresolvesCalendarStartAfterMidnight()
    {
        var clock = new Clock(Start.AddDays(8).AddHours(23));
        var range = Create(clock);
        range.TodayCommand.Execute(null);
        range.FollowNow = true;
        clock.Now = clock.Now.AddHours(2).AddSeconds(23);
        Assert.Equal(Start.AddDays(8).AddHours(23), range.EndUtcExclusive);
        range.RefreshFollowingNow();
        Assert.Equal(Start.AddDays(9), range.StartUtcInclusive);
        Assert.Equal(clock.Now, range.EndUtcExclusive);
    }

    [Fact]
    public void ManualEndDisablesFollowingButChangingTheStartRetainsIt()
    {
        var clock = new Clock(Start.AddDays(8).AddHours(3));
        var range = Create(clock);
        range.FollowNow = true;
        range.StartLocalText = "2026-10-13 00:00";
        Assert.True(range.FollowNow);
        range.EndLocalText = "2026-10-19 12:00";
        Assert.False(range.FollowNow);
        clock.Now = clock.Now.AddHours(2);
        range.RefreshFollowingNow();
        Assert.Equal(DateTimeOffset.Parse("2026-10-19T12:00:00Z"), range.EndUtcExclusive);
    }

    [Fact]
    public void ExplicitSetRangeDisablesFollowNowAndPreservesTheUserBoundary()
    {
        var range = Create(new Clock(Start.AddDays(8)));
        range.FollowNow = true;
        range.SetRange(Start.AddDays(1), Start.AddDays(2));
        range.RefreshFollowingNow();
        Assert.False(range.FollowNow);
        Assert.Equal(Start.AddDays(2), range.EndUtcExclusive);
    }

    [Fact]
    public void FollowingNowCannotSilentlyRepairAnInvalidCustomStartUsingOldBoundary()
    {
        var range = Create(new Clock(Start.AddDays(8)));
        range.FollowNow = true;
        range.StartLocalText = "无效起点";
        range.RefreshFollowingNow();
        Assert.Equal("无效起点", range.StartLocalText);
        Assert.False(range.IsValid);
    }

    private static TimeRangeViewModel Create(Clock clock) => new(Start, Start.AddDays(30),
        Start.AddDays(1), Start.AddDays(2), TimeZoneInfo.Utc, clock, allowSampleFallback: false);
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
