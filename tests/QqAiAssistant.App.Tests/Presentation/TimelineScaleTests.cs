using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class TimelineScaleTests
{
    private const double Day = 1440;
    private const double Month = 30 * Day;

    [Theory]
    [InlineData(0)] [InlineData(20)] [InlineData(1440)] [InlineData(4000)] [InlineData(10080)] [InlineData(43200)]
    public void TimeEndpointsRoundTripWithoutDroppingRange(double minutes)
    {
        var fraction = TimelineScale.ToFraction(minutes, Month);
        Assert.Equal(minutes, TimelineScale.FromFraction(fraction, Month), 6);
    }

    [Fact]
    public void ScaleIsMonotonicAndClamped()
    {
        Assert.Equal(1, TimelineScale.ToFraction(-10, Month));
        Assert.Equal(0, TimelineScale.ToFraction(999999, Month));
        var previous = 1d;
        for (var age = 0; age <= Month; age += 100)
        {
            var current = TimelineScale.ToFraction(age, Month);
            Assert.True(current < previous || age == 0);
            previous = current;
        }
    }

    [Theory]
    [InlineData(43200)]
    [InlineData(129600)]
    public void TheCurveIsSmoothWithNoCornerAtTheDayOrTheWeek(double maximumMinutes)
    {
        // Equal one-hour steps on each side of a former segment boundary: the widths change gradually.
        foreach (var age in new[] { Day, 7 * Day })
        {
            var before = TimelineScale.ToFraction(age - 60, maximumMinutes) - TimelineScale.ToFraction(age, maximumMinutes);
            var after = TimelineScale.ToFraction(age, maximumMinutes) - TimelineScale.ToFraction(age + 60, maximumMinutes);
            Assert.InRange(before / after, 1, 1.1);
        }
        // Width per hour shrinks continuously with age: every hour is narrower than the one after it (towards now).
        var previousWidth = double.MaxValue;
        for (var age = 0d; age + 60 <= maximumMinutes; age += 360)
        {
            var width = TimelineScale.ToFraction(age, maximumMinutes) - TimelineScale.ToFraction(age + 60, maximumMinutes);
            Assert.True(width < previousWidth);
            previousWidth = width;
        }
    }

    [Fact]
    public void RecentTimeGetsMoreRoomAndTheMonthAnchorsSitWhereTheyAreLabelled()
    {
        var recentHour = TimelineScale.ToFraction(0, Month) - TimelineScale.ToFraction(60, Month);
        var dayOldHour = TimelineScale.ToFraction(Day, Month) - TimelineScale.ToFraction(Day + 60, Month);
        var weekOldHour = TimelineScale.ToFraction(7 * Day, Month) - TimelineScale.ToFraction(7 * Day + 60, Month);
        Assert.True(recentHour > 2.5 * dayOldHour);
        Assert.True(dayOldHour > 4 * weekOldHour);
        // The slope at "now" is finite: the last minute is not stretched without bound.
        Assert.InRange(TimelineScale.ToFraction(0, Month) - TimelineScale.ToFraction(1, Month), 1e-5, 1e-3);
        Assert.InRange(TimelineScale.ToFraction(Day, Month), .72, .74);
        Assert.InRange(TimelineScale.ToFraction(7 * Day, Month), .33, .35);
    }

    [Fact]
    public void ALongerSpanRescalesTheSameCurveAndKeepsItsEnds()
    {
        foreach (var maximum in new[] { Month, 3 * Month, 12 * Month })
        {
            Assert.Equal(1, TimelineScale.ToFraction(0, maximum));
            Assert.Equal(0, TimelineScale.ToFraction(maximum, maximum));
            Assert.Equal(maximum, TimelineScale.FromFraction(0, maximum), 6);
            Assert.Equal(0, TimelineScale.FromFraction(1, maximum));
            for (var index = 0; index <= 300; index++)
            {
                var position = index / 300d;
                Assert.Equal(position, TimelineScale.ToFraction(TimelineScale.FromFraction(position, maximum), maximum), 9);
            }
        }
        // A longer history compresses the older part; the recent day keeps at least its share.
        Assert.True(TimelineScale.ToFraction(Day, 3 * Month) > TimelineScale.ToFraction(Day, Month));
    }

    [Fact]
    public void SmallWindowsClampToAMonthAndNonFiniteDomainsCannotProduceInvalidCoordinates()
    {
        Assert.Equal(0, TimelineScale.ToFraction(43200, 100));
        Assert.Equal(43200, TimelineScale.FromFraction(0, -1));
        Assert.Equal(0, TimelineScale.ToFraction(double.PositiveInfinity, 43200));
        Assert.Equal(1, TimelineScale.ToFraction(double.NegativeInfinity, 43200));
        Assert.Throws<ArgumentOutOfRangeException>(() => TimelineScale.ToFraction(double.NaN, 43200));
        Assert.Throws<ArgumentOutOfRangeException>(() => TimelineScale.FromFraction(double.NaN, 43200));
        Assert.Throws<ArgumentOutOfRangeException>(() => TimelineScale.ToFraction(0, double.PositiveInfinity));
        Assert.Throws<ArgumentOutOfRangeException>(() => TimelineScale.FromFraction(1, double.NaN));
    }
}
