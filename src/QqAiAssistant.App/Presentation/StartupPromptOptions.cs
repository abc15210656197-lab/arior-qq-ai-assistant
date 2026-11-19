namespace QqAiAssistant.App.Presentation;

internal enum StartupPromptChoice { Retry, SignIn, Offline, Cancel, FreeSpace, LimitedEntry }

/// <summary>Fixed UI choices, separate from the services that perform startup work.</summary>
internal sealed record StartupPromptOptions(string Message, bool CanRetry = true,
    bool CanSignIn = false, bool CanOffline = true, string ArchiveEntryLabel = "离线进入",
    bool CanFreeSpace = false, bool CanEnterLimited = false)
{
    internal static readonly IReadOnlyList<(StartupPromptChoice Choice, string Label)> Buttons =
        Array.AsReadOnly(new[]
        {
            (StartupPromptChoice.Retry, "重试"),
            (StartupPromptChoice.FreeSpace, "清理空间"),
            (StartupPromptChoice.LimitedEntry, "受限进入"),
            (StartupPromptChoice.SignIn, "本人登录 QQ"),
            (StartupPromptChoice.Offline, "离线进入"),
            (StartupPromptChoice.Cancel, "关闭助手")
        });

    internal string DisplayMessage => ToDisplayText(Message, 600) is { Length: > 0 } text
        ? text : "启动准备未完成，请选择下一步。";

    internal bool Allows(StartupPromptChoice choice) => choice switch
    {
        StartupPromptChoice.Retry => CanRetry,
        StartupPromptChoice.SignIn => CanSignIn,
        StartupPromptChoice.Offline => CanOffline,
        StartupPromptChoice.FreeSpace => CanFreeSpace,
        StartupPromptChoice.LimitedEntry => CanEnterLimited,
        StartupPromptChoice.Cancel => true,
        _ => false
    };

    internal static string ToDisplayText(string? text, int maxLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 2);
        var plain = new string((text ?? "").Where(character =>
            !char.IsControl(character) || character is '\n' or '\t').ToArray()).Trim();
        if (plain.Length <= maxLength) return plain;
        var length = maxLength - 1;
        if (char.IsHighSurrogate(plain[length - 1])) length--;
        return plain[..length] + "…";
    }
}

/// <summary>A choice can settle once only; stale clicks cannot start another operation.</summary>
internal sealed class StartupPromptSession(StartupPromptOptions options)
{
    private readonly TaskCompletionSource<StartupPromptChoice> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task<StartupPromptChoice> Completion => _completion.Task;
    internal bool TryComplete(StartupPromptChoice choice) => options.Allows(choice) && _completion.TrySetResult(choice);
    internal bool TryCancel(CancellationToken token) => _completion.TrySetCanceled(token);
}
