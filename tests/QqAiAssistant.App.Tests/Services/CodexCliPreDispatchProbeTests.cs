using System.IO;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class CodexCliPreDispatchProbeTests
{
    [Fact]
    public async Task AnIncompletePreferredDirectoryDoesNotInvalidateTheVerifiedUsableCandidate()
    {
        var root = Directory.CreateTempSubdirectory("arior-codex-verifier-");
        try
        {
            var preferred = Path.Combine(root.CreateSubdirectory("abcd0001").FullName, "codex.exe");
            var fallback = Path.Combine(root.CreateSubdirectory("abcd0002").FullName, "codex.exe");
            File.WriteAllText(fallback, "offline fixture");
            var checks = new List<string>();
            Task<bool> Verify(string path, CancellationToken _)
            {
                checks.Add(path);
                return Task.FromResult(true);
            }

            using var cache = new CodexCliAiClient.VerifiedExecutableCache();
            using var first = await cache.FindAsync([preferred, fallback], Verify, CancellationToken.None);
            using var next = await cache.FindAsync([preferred, fallback], Verify, CancellationToken.None);
            Assert.Equal(fallback, first.Path);
            Assert.Equal(fallback, next.Path);
            Assert.Equal(new[] { fallback }, checks);

            File.WriteAllText(preferred, "new offline fixture");
            using var updated = await cache.FindAsync([preferred, fallback], Verify, CancellationToken.None);
            Assert.Equal(preferred, updated.Path);
            Assert.Equal(new[] { fallback, preferred }, checks);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ALocalProbeCanRecoverBeforeAnyModelSubmission()
    {
        var probeCalls = 0;
        var accepted = await CodexCliAiClient.RunPreDispatchProbeAsync(_ =>
        {
            if (++probeCalls == 1) throw CodexCliAiClient.Error("timeout");
            return Task.FromResult(true);
        }, "cli_login_probe_timeout", CancellationToken.None);

        Assert.True(accepted);
        Assert.Equal(2, probeCalls);
    }

    [Theory]
    [InlineData("cli_signature_probe_timeout", DiagnosticFailure.CodexSignatureProbeTimeout)]
    [InlineData("cli_login_probe_timeout", DiagnosticFailure.CodexLoginProbeTimeout)]
    public async Task ARepeatedLocalDeadlineIdentifiesTheProbeAndConfirmsNoSubmission(string code,
        DiagnosticFailure diagnostic)
    {
        var probeCalls = 0;
        var failure = await Assert.ThrowsAsync<LocalAiException>(() =>
            CodexCliAiClient.RunPreDispatchProbeAsync<bool>(_ =>
            {
                probeCalls++;
                return Task.FromException<bool>(CodexCliAiClient.Error("timeout"));
            }, code, CancellationToken.None));

        Assert.Equal(2, probeCalls);
        Assert.Equal(code, failure.Code);
        Assert.True(failure.RejectedBeforeDispatch);
        Assert.Equal(diagnostic, DiagnosticEvents.ForAskAi(failure));
    }

    [Fact]
    public async Task CancellingAProbePreventsASecondAttempt()
    {
        using var cancellation = new CancellationTokenSource();
        var probeCalls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CodexCliAiClient.RunPreDispatchProbeAsync<bool>(token =>
            {
                Assert.Equal(cancellation.Token, token);
                probeCalls++;
                cancellation.Cancel();
                return Task.FromException<bool>(CodexCliAiClient.Error("timeout"));
            }, "cli_login_probe_timeout", cancellation.Token));

        Assert.Equal(1, probeCalls);
    }

    [Fact]
    public async Task ALoginRejectionIsNeverRetried()
    {
        var rejected = CodexCliAiClient.Error("authentication_failed");
        var probeCalls = 0;
        var failure = await Assert.ThrowsAsync<LocalAiException>(() =>
            CodexCliAiClient.RunPreDispatchProbeAsync<bool>(_ =>
            {
                probeCalls++;
                return Task.FromException<bool>(rejected);
            }, "cli_login_probe_timeout", CancellationToken.None));

        Assert.Same(rejected, failure);
        Assert.Equal(1, probeCalls);
    }

    [Fact]
    public async Task AModelTurnDeadlineDoesNotTriggerAnotherSubmission()
    {
        var deadline = CodexCliAiClient.Error("timeout");
        var dispatched = 0;
        var failure = await Assert.ThrowsAsync<LocalAiException>(() =>
            CodexCliAiClient.CompleteWithFullInputFallbackAsync(
                () =>
                {
                    dispatched++;
                    return Task.FromException<AiCompletion>(deadline);
                },
                () => throw new InvalidOperationException("The model request would be sent twice."),
                () => throw new InvalidOperationException("The model request would be sent twice."),
                CancellationToken.None));

        Assert.Same(deadline, failure);
        Assert.Equal(1, dispatched);
        Assert.Equal(DiagnosticFailure.ModelTimeout, DiagnosticEvents.ForAskAi(failure));
    }
}
