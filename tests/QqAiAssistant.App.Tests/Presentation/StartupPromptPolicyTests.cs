using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class StartupPromptPolicyTests
{
    [Fact]
    public void Login_is_not_offered_without_the_callers_explicit_choice()
    {
        var options = new StartupPromptOptions("模型连接未完成。", CanRetry: true, CanOffline: true);
        Assert.True(options.Allows(StartupPromptChoice.Retry));
        Assert.False(options.Allows(StartupPromptChoice.SignIn));
        Assert.True(options.Allows(StartupPromptChoice.Offline));
        Assert.True(options.Allows(StartupPromptChoice.Cancel));
        Assert.False(options.Allows((StartupPromptChoice)99));
    }

    [Fact]
    public void Unsafe_core_failure_can_disable_retry_and_offline_but_never_traps_close()
    {
        var options = new StartupPromptOptions("本地核验未通过。", CanRetry: false, CanOffline: false);
        Assert.False(options.Allows(StartupPromptChoice.Retry));
        Assert.False(options.Allows(StartupPromptChoice.Offline));
        Assert.True(options.Allows(StartupPromptChoice.Cancel));
    }

    [Fact]
    public void Visible_prompt_is_plain_bounded_text_not_markup_or_control_characters()
    {
        var options = new StartupPromptOptions("\0\u001b  <test>\n" + new string('好', 800));
        Assert.StartsWith("<test>\n", options.DisplayMessage);
        Assert.Equal(600, options.DisplayMessage.Length);
        Assert.EndsWith("…", options.DisplayMessage);
        Assert.DoesNotContain('\0', options.DisplayMessage);
        Assert.DoesNotContain('\u001b', options.DisplayMessage);
    }

    [Fact]
    public void Empty_reason_has_a_readable_fallback()
    {
        Assert.Equal("启动准备未完成，请选择下一步。", new StartupPromptOptions("\0 \r").DisplayMessage);
    }

    [Fact]
    public void Truncation_does_not_leave_a_partial_surrogate()
    {
        var text = StartupPromptOptions.ToDisplayText(new string('a', 598) + "😀suffix", 600);
        Assert.Equal(new string('a', 598) + "…", text);
    }

    [Fact]
    public async Task Unsupported_choice_cannot_settle_and_a_late_click_cannot_revive_the_prompt()
    {
        var prompt = new StartupPromptSession(new StartupPromptOptions("需要登录。", CanRetry: false, CanSignIn: true));
        Assert.False(prompt.TryComplete(StartupPromptChoice.Retry));
        Assert.False(prompt.Completion.IsCompleted);
        Assert.True(prompt.TryComplete(StartupPromptChoice.SignIn));
        Assert.Equal(StartupPromptChoice.SignIn, await prompt.Completion);
        Assert.False(prompt.TryComplete(StartupPromptChoice.Offline));
        Assert.False(prompt.TryComplete(StartupPromptChoice.Cancel));
    }

    [Fact]
    public async Task Window_close_is_always_a_valid_choice()
    {
        var prompt = new StartupPromptSession(new StartupPromptOptions("正在准备。", false, false, false));
        Assert.True(prompt.TryComplete(StartupPromptChoice.Cancel));
        Assert.Equal(StartupPromptChoice.Cancel, await prompt.Completion);
    }

    [Fact]
    public async Task Cancelled_operation_cannot_be_resurrected_by_a_queued_click()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var prompt = new StartupPromptSession(new StartupPromptOptions("正在准备。"));
        Assert.True(prompt.TryCancel(cancellation.Token));
        Assert.False(prompt.TryComplete(StartupPromptChoice.Retry));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await prompt.Completion);
    }
}
