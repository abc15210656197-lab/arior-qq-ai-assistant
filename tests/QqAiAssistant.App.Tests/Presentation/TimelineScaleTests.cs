using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class TimelineScaleTests
{
    [Theory]
    [InlineData(0)] [InlineData(20)] [InlineData(1440)] [InlineData(4000)] [InlineData(10080)] [InlineData(43200)]
    public void TimeEndpointsRoundTripWithoutDroppingRange(double minutes)
    {
        var fraction = TimelineScale.ToFraction(minutes, 43200);
        Assert.Equal(minutes, TimelineScale.FromFraction(fraction, 43200), 7);
    }
    [Fact]
    public void ScaleIsMonotonicAndClamped()
    {
        Assert.Equal(1, TimelineScale.ToFraction(-10, 43200));
        Assert.Equal(0, TimelineScale.ToFraction(999999, 43200));
        var previous = 1d;
        for (var age = 0; age <= 43200; age += 100)
        {
            var current = TimelineScale.ToFraction(age, 43200);
            Assert.True(current <= previous);
            previous = current;
        }
    }

    [Theory]
    [InlineData(43200)]
    [InlineData(129600)]
    public void ProgressiveAnchorsAndRecentWidthsStayFixedWhenOlderHistoryExtends(double maximumMinutes)
    {
        Assert.Equal(0, TimelineScale.ToFraction(maximumMinutes, maximumMinutes));
        Assert.Equal(.42, TimelineScale.ToFraction(7 * 1440, maximumMinutes), 12);
        Assert.Equal(.72, TimelineScale.ToFraction(1440, maximumMinutes), 12);
        Assert.Equal(1, TimelineScale.ToFraction(0, maximumMinutes));
        Assert.Equal(maximumMinutes, TimelineScale.FromFraction(0, maximumMinutes), 7);
        Assert.Equal(7 * 1440, TimelineScale.FromFraction(.42, maximumMinutes), 7);
        Assert.Equal(1440, TimelineScale.FromFraction(.72, maximumMinutes), 7);
        Assert.Equal(0, TimelineScale.FromFraction(1, maximumMinutes));
        Assert.True(TimelineScale.ToFraction(30 * 1440, maximumMinutes) >= 0);
        if (maximumMinutes > 30 * 1440) Assert.True(TimelineScale.ToFraction(30 * 1440, maximumMinutes) > 0);
    }

    [Theory]
    [InlineData(43200)]
    [InlineData(129600)]
    public void EachProgressiveSectionIsLinearAndRoundTripsWithoutClaimingOneGlobalSpeed(double maximumMinutes)
    {
        foreach (var (start, end, ageSpan) in new[]
                 { (0d, .42, maximumMinutes - 7 * 1440), (.42, .72, 6 * 1440d), (.72, 1d, 1440d) })
        {
            var interval = (end - start) / 12;
            var previous = TimelineScale.FromFraction(start, maximumMinutes);
            for (var index = 1; index <= 12; index++)
            {
                var position = start + interval * index;
                var age = TimelineScale.FromFraction(position, maximumMinutes);
                Assert.Equal(ageSpan / 12, previous - age, 7);
                Assert.Equal(position, TimelineScale.ToFraction(age, maximumMinutes), 12);
                previous = age;
            }
        }
        var recentHour = TimelineScale.ToFraction(0, maximumMinutes) - TimelineScale.ToFraction(60, maximumMinutes);
        var middleHour = TimelineScale.ToFraction(2 * 1440, maximumMinutes) - TimelineScale.ToFraction(2 * 1440 + 60, maximumMinutes);
        Assert.True(recentHour > middleHour, "The overview intentionally allocates more width to the most recent day.");
    }

    [Theory]
    [InlineData(43200)]
    [InlineData(129600)]
    public void DayAndWeekTransitionsAreContinuousAndMonotonicInBothDirections(double maximumMinutes)
    {
        foreach (var (position, age) in new[] { (.42, 7 * 1440d), (.72, 1440d) })
        {
            Assert.InRange(Math.Abs(TimelineScale.FromFraction(position - 1e-9, maximumMinutes) - age), 0, .001);
            Assert.InRange(Math.Abs(TimelineScale.FromFraction(position + 1e-9, maximumMinutes) - age), 0, .001);
            Assert.True(TimelineScale.FromFraction(position - 1e-9, maximumMinutes) > age);
            Assert.True(TimelineScale.FromFraction(position + 1e-9, maximumMinutes) < age);
            Assert.InRange(Math.Abs(TimelineScale.ToFraction(age - 1e-6, maximumMinutes) - position), 0, 1e-8);
            Assert.InRange(Math.Abs(TimelineScale.ToFraction(age + 1e-6, maximumMinutes) - position), 0, 1e-8);
        }
        for (var index = 0; index <= 300; index++)
        {
            var position = index / 300d;
            Assert.Equal(position, TimelineScale.ToFraction(TimelineScale.FromFraction(position, maximumMinutes), maximumMinutes), 12);
        }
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
