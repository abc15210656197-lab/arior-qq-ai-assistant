namespace QqAiAssistant.Sources.Import.Fixtures;

public sealed class FixtureFormatException(
    int lineNumber,
    string message,
    Exception? innerException = null) : Exception(
        $"Fixture line {lineNumber}: {message}",
        innerException)
{
    public int LineNumber { get; } = lineNumber;
}
