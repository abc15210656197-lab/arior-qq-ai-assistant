namespace QqAiAssistant.App.Services;

/// <summary>One controlled worker per operation; never a parallel task per page or message.</summary>
internal static class HistoryBackgroundWork
{
    internal static Task RunAsync(Func<Task> operation, CancellationToken token) => Task.Run(operation, token);
    internal static Task<T> RunAsync<T>(Func<Task<T>> operation, CancellationToken token) => Task.Run(operation, token);
}
