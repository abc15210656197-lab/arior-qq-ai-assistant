namespace QqAiAssistant.App.Presentation;

/// <summary>A frozen linear domain used only for local pointer-to-time mapping.</summary>
internal sealed record PrecisionTimelineViewport
{
    public DateTimeOffset StartUtc { get; }
    public DateTimeOffset EndUtc { get; }

    public PrecisionTimelineViewport(DateTimeOffset start, DateTimeOffset end)
    {
        if (end <= start) throw new ArgumentException("The timeline viewport must have a positive duration.");
        StartUtc = start.ToUniversalTime();
        EndUtc = end.ToUniversalTime();
    }

    public double Fraction(DateTimeOffset at) => Math.Clamp(
        (double)(at.UtcTicks - StartUtc.UtcTicks) / (EndUtc.UtcTicks - StartUtc.UtcTicks), 0, 1);

    public DateTimeOffset At(double fraction)
    {
        if (!double.IsFinite(fraction)) throw new ArgumentOutOfRangeException(nameof(fraction));
        if (fraction <= 0) return StartUtc;
        if (fraction >= 1) return EndUtc;
        var ticks = StartUtc.UtcTicks + (long)((EndUtc.UtcTicks - StartUtc.UtcTicks) * Math.Clamp(fraction, 0, 1));
        return new DateTimeOffset(Math.Clamp(ticks, StartUtc.UtcTicks, EndUtc.UtcTicks), TimeSpan.Zero);
    }

    /// <summary>Only expands during a drag; a reversal never moves the scale under the pointer.</summary>
    public PrecisionTimelineViewport ExpandToInclude(DateTimeOffset at)
    {
        var value = at.UtcTicks;
        if (value >= StartUtc.UtcTicks && value <= EndUtc.UtcTicks) return this;
        var start = StartUtc.UtcTicks;
        var end = EndUtc.UtcTicks;
        var maximum = DateTimeOffset.MaxValue.UtcTicks;
        while (value < start || value > end)
        {
            var span = Math.Max(TimeSpan.TicksPerMinute, end - start);
            if (value < start) start = Math.Max(0, start - span);
            else end = Math.Min(maximum, end + span);
        }
        // Leave room around an out-of-range locator instead of pinning it to an edge.
        var padding = Math.Max(1, (end - start) / 10);
        if (value - start < padding) start = Math.Max(0, value - padding);
        if (end - value < padding) end = Math.Min(maximum, value + padding);
        return new(new DateTimeOffset(start, TimeSpan.Zero), new DateTimeOffset(end, TimeSpan.Zero));
    }

    public static DateTimeOffset WholeMinute(DateTimeOffset at) =>
        new(at.UtcTicks - at.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);
}
