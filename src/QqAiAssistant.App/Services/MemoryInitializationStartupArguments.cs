namespace QqAiAssistant.App.Services;

/// <summary>The full-archive operation is opt-in for this launch, never a saved authorization switch.</summary>
internal sealed record MemoryInitializationStartupArguments(bool Demo, bool InitializeMemory, bool RetryFailedRecentWeek = false)
{
    internal static MemoryInitializationStartupArguments Parse(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Count > 2 || arguments.Distinct(StringComparer.Ordinal).Count() != arguments.Count ||
            arguments.Any(argument => argument is not ("--demo" or "--live" or "--initialize-memory" or "--retry-failed-memory-week")) ||
            arguments.Contains("--demo") && arguments.Count != 1 ||
            (arguments.Contains("--initialize-memory") || arguments.Contains("--retry-failed-memory-week")) && !arguments.Contains("--live"))
            throw new ArgumentException("Use --demo or --live, optionally with one explicit memory operation.", nameof(arguments));
        return new(arguments.Contains("--demo"), arguments.Contains("--initialize-memory"), arguments.Contains("--retry-failed-memory-week"));
    }
}
