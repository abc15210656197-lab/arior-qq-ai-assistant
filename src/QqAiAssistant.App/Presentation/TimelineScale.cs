namespace QqAiAssistant.App.Presentation;

/// <summary>Progressive lookback overview: the recent day and week receive more space. Unit is minutes.</summary>
public static class TimelineScale
{
    private const double Day = 1440;
    private const double Week = 7 * Day;
    private const double Month = 30 * Day;

    public static double ToFraction(double ageMinutes, double maximumAgeMinutes)
    {
        if (double.IsNaN(ageMinutes)) throw new ArgumentOutOfRangeException(nameof(ageMinutes));
        var max = MaximumAge(maximumAgeMinutes);
        var age = Math.Clamp(ageMinutes, 0, max);
        if (age <= Day) return 1 - age / Day * .28;
        if (age <= Week) return .72 - (age - Day) / (Week - Day) * .30;
        // Only the oldest section stretches when a selected interval extends beyond a month.
        return .42 - (age - Week) / (max - Week) * .42;
    }

    public static double FromFraction(double fraction, double maximumAgeMinutes)
    {
        if (double.IsNaN(fraction)) throw new ArgumentOutOfRangeException(nameof(fraction));
        var max = MaximumAge(maximumAgeMinutes);
        var position = Math.Clamp(fraction, 0, 1);
        if (position >= .72) return (1 - position) / .28 * Day;
        if (position >= .42) return Day + (.72 - position) / .30 * (Week - Day);
        return Week + (.42 - position) / .42 * (max - Week);
    }

    private static double MaximumAge(double maximumAgeMinutes) => double.IsFinite(maximumAgeMinutes)
        ? Math.Max(Month, maximumAgeMinutes)
        : throw new ArgumentOutOfRangeException(nameof(maximumAgeMinutes));
}
