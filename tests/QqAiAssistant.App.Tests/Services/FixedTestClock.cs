namespace QqAiAssistant.App.Tests.Services;

/// <summary>
/// A fixed "now" for full-read fixtures. The question background carries a calendar around today, so with the real
/// clock its size (and every byte budget near it) changed with the date and tight budgets failed as months grew to
/// two digits.
/// </summary>
internal sealed class FixedTestClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}
