namespace QqAiAssistant.App.Presentation;

/// <summary>
/// Smooth logarithmic lookback overview: recent time receives more space and older time compresses
/// gradually, with no corner anywhere. Unit is minutes.
/// </summary>
/// <remarks>
/// position = 1 − ln(1 + age/τ) / ln(1 + span/τ). The time constant τ keeps the slope finite at "now"
/// (the last minutes are not stretched without bound); with the default one-month span a day sits near
/// 73% and a week near 34%. A longer span only rescales the same curve.
/// </remarks>
public static class TimelineScale
{
    /// <summary>Time constant τ: below it the curve is nearly linear, above it nearly logarithmic.</summary>
    public const double TimeConstantMinutes = 720;
    private const double Month = 30 * 1440;

    public static double ToFraction(double ageMinutes, double maximumAgeMinutes)
    {
        if (double.IsNaN(ageMinutes)) throw new ArgumentOutOfRangeException(nameof(ageMinutes));
        var max = MaximumAge(maximumAgeMinutes);
        var age = Math.Clamp(ageMinutes, 0, max);
        if (age >= max) return 0;
        return Math.Clamp(1 - double.LogP1(age / TimeConstantMinutes) / double.LogP1(max / TimeConstantMinutes), 0, 1);
    }

    public static double FromFraction(double fraction, double maximumAgeMinutes)
    {
        if (double.IsNaN(fraction)) throw new ArgumentOutOfRangeException(nameof(fraction));
        var max = MaximumAge(maximumAgeMinutes);
        var position = Math.Clamp(fraction, 0, 1);
        if (position <= 0) return max;
        if (position >= 1) return 0;
        return Math.Clamp(TimeConstantMinutes * double.ExpM1((1 - position) * double.LogP1(max / TimeConstantMinutes)), 0, max);
    }

    private static double MaximumAge(double maximumAgeMinutes) => double.IsFinite(maximumAgeMinutes)
        ? Math.Max(Month, maximumAgeMinutes)
        : throw new ArgumentOutOfRangeException(nameof(maximumAgeMinutes));
}
