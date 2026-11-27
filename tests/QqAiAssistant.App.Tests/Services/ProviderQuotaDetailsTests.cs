using System.Net;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class ProviderQuotaDetailsTests
{
    private static readonly DateTimeOffset Reset = new(2090, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static LocalAiException SafeError(string code) => new(code, "固定提示");

    [Theory]
    [InlineData("""{"error":{"code":"rate_limit_exceeded"}}""", false)]
    [InlineData("""{"error":{"code":"rate_limit_exceeded","scope":"account"}}""", true)]
    [InlineData("""{"error":{"type":"usage_limit_reached","scope":"model"}}""", false)]
    [InlineData("""{"error":{"type":"usage_limit_reached","limit_id":"other"}}""", false)]
    [InlineData("""{"error":{"type":"usage_limit_reached"}}""", false)]
    [InlineData("""{"error":{"type":"usage_limit_reached","plan_type":"plus"}}""", true)]
    [InlineData("private transport diagnostic", false)]
    public async Task HttpRetryTimeAndScopeAreIndependent(string body, bool account)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent(body) };
        response.Headers.RetryAfter = new RetryConditionHeaderValue(Reset);
        var error = await ProviderQuotaDetails.HttpErrorAsync(response, SafeError, "rate_limited", default);
        Assert.Equal("固定提示", error.Message);
        Assert.Equal(account, error.IsAccountQuota);
        Assert.Equal(Reset, error.RetryAtUtc);
    }

    [Fact]
    public async Task StructuredResetIsUsedWithoutAHeaderAndUnknownResetStaysEmpty()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            { Content = new StringContent(JsonSerializer.Serialize(new { error = new { code = "account_quota_exceeded", resets_at = Reset.ToUnixTimeSeconds() } })) };
        var error = await ProviderQuotaDetails.HttpErrorAsync(response, SafeError, "rate_limited", default);
        Assert.Equal(Reset, error.RetryAtUtc);
        Assert.True(error.IsAccountQuota);
        var unavailable = ProviderQuotaDetails.EnvelopeError(JsonSerializer.SerializeToElement(new
            { code = "account_quota_exceeded", resets_at = "later" }), SafeError, "request_failed");
        Assert.True(unavailable.IsAccountQuota);
        Assert.Null(unavailable.RetryAtUtc);
    }

    [Theory]
    [InlineData("usageLimitExceeded", true)]
    [InlineData("rateLimitExceeded", false)]
    public async Task AppServerAppliesExhaustedAccountWindowOnlyToExplicitQuota(string failureType, bool account)
    {
        var window = JsonSerializer.SerializeToElement(new { limitId = "codex",
            primary = new { usedPercent = 100, resetsAt = Reset.ToUnixTimeSeconds() },
            secondary = new { usedPercent = 80, resetsAt = Reset.AddDays(6).ToUnixTimeSeconds() } });
        Assert.True(ProviderQuotaDetails.TryReadCodexAccountWindow(window, DateTimeOffset.UtcNow, out var reset));
        var session = new CodexCliAppServerPool.TurnSession(null);
        session.SetAccountReset(reset);
        session.HandleNotification("error", JsonSerializer.SerializeToElement(new { error = new { codexErrorInfo = failureType } }));
        session.HandleNotification("turn/completed", JsonSerializer.SerializeToElement(new { turn = new { status = "failed", error = new { message = "turn failed" } } }));
        var error = await Assert.ThrowsAsync<LocalAiException>(() => session.WaitAsync(default));
        Assert.Equal("provider_rate_limited", error.Code);
        Assert.Equal(account, error.IsAccountQuota);
        Assert.Equal(account ? Reset : (DateTimeOffset?)null, error.RetryAtUtc);
    }

    [Fact]
    public void ModelWindowAndLaterUnrelatedFailureCannotPauseAccount()
    {
        var limited = JsonSerializer.SerializeToElement(new { limitId = "model-x", primary = new { usedPercent = 100, resetsAt = Reset.ToUnixTimeSeconds() } });
        Assert.False(ProviderQuotaDetails.TryReadCodexAccountWindow(limited, DateTimeOffset.UtcNow, out _));
        var pending = ProviderQuotaDetails.CliError(JsonSerializer.SerializeToElement(new { codexErrorInfo = "usageLimitExceeded", resets_at = Reset.ToUnixTimeSeconds() }), null, false);
        var attachment = ProviderQuotaDetails.CliError(JsonSerializer.SerializeToElement(new { message = "invalid attachment" }), pending, true);
        Assert.False(attachment.IsAccountQuota);
        Assert.Null(attachment.RetryAtUtc);
    }

    [Fact]
    public async Task CodexExecKeepsOnlyTypedQuotaMetadataFromUnexpectedStatus()
    {
        var providerBody = JsonSerializer.Serialize(new { error = new { type = "usage_limit_reached", resets_at = Reset.ToUnixTimeSeconds() } });
        using var input = new StringReader(JsonSerializer.Serialize(new
            { type = "turn.failed", error = new { message = "unexpected status 429 Too Many Requests: " + providerBody + ", url: private-address" } }));
        var failure = await Assert.ThrowsAsync<LocalAiException>(() => CodexCliAiClient.ReadTurnAsync(input, default));
        Assert.Equal(Reset, failure.RetryAtUtc);
        Assert.True(failure.IsAccountQuota);
        Assert.DoesNotContain("private-address", failure.Message);
    }
}
