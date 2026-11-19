using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

internal static class AcademicScheduleClock
{
    internal static (DateOnly Today, TimeOnly Time) BeijingNow(DateTimeOffset instant)
    {
        var local = BeijingTime.Of(instant).DateTime;
        return (DateOnly.FromDateTime(local), TimeOnly.FromDateTime(local));
    }

    // Align minute-based schedule changes, including midnight, rather than waiting a
    // full minute from whenever a panel happened to be opened.
    internal static TimeSpan UntilNextMinute(DateTimeOffset instant) =>
        TimeSpan.FromTicks(TimeSpan.TicksPerMinute - instant.UtcTicks % TimeSpan.TicksPerMinute);
}
