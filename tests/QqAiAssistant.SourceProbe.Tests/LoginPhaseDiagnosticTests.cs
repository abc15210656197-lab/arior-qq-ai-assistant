using System.Text.Json;
using QqAiAssistant.SourceProbe;
using Xunit;

namespace QqAiAssistant.SourceProbe.Tests;

public sealed class LoginPhaseDiagnosticTests
{
    [Theory]
    [InlineData("waiting_qrcode")]
    [InlineData("generating_qrcode")]
    [InlineData("qrcode_scanned")]
    [InlineData("initializing")]
    [InlineData("ready")]
    [InlineData("offline")]
    [InlineData("reconnecting")]
    public void OnlyWhitelistedPhasesLeaveTheProjection(string phase)
    {
        using var document = JsonDocument.Parse(Response(phase, phase == "ready", phase == "ready"));
        var result = LoginPhaseDiagnostic.ProjectStatus(document.RootElement);
        Assert.Equal(LoginPhaseDiagnosticStatus.StatusReceived, result.Status);
        Assert.Equal(phase, result.LoginPhase);
        Assert.False(result.LoginPathAccepted);
        Assert.False(result.ProductionReady);
        var output = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("private-qr-url", output);
        Assert.DoesNotContain("private-login-error", output);
        Assert.DoesNotContain("private-token", output);
    }

    [Fact]
    public void ScannedQrDoesNotRequireLoginAcceptedOrClaimLoginSuccess()
    {
        using var document = JsonDocument.Parse(Response("qrcode_scanned", false, false));
        var result = LoginPhaseDiagnostic.ProjectStatus(document.RootElement);
        Assert.Equal(LoginPhaseDiagnosticStatus.StatusReceived, result.Status);
        Assert.False(result.QrLoginAccepted);
        Assert.False(result.IsLogin);
        Assert.True(result.HasQr);
        Assert.True(result.HasError);
    }

    [Theory]
    [InlineData("private-login-phase", false, false)]
    [InlineData("ready", true, false)]
    [InlineData("ready", false, true)]
    public void UnknownPhaseAndContradictionsFailClosed(string phase, bool login, bool ready)
    {
        using var document = JsonDocument.Parse(Response(phase, login, ready));
        AssertFailure(LoginPhaseDiagnostic.ProjectStatus(document.RootElement));
    }

    [Theory]
    [InlineData("\"isLogin\":\"true\"")]
    [InlineData("\"isLogin\":true,\"isLogin\":false")]
    [InlineData("\"differentField\":false")]
    public void WrongTypesDuplicatesAndMissingFieldsFailClosed(string loginField)
    {
        var json = Response("initializing", false, false).Replace("\"isLogin\":false", loginField, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(json);
        AssertFailure(LoginPhaseDiagnostic.ProjectStatus(document.RootElement));
    }

    [Fact]
    public void ProviderErrorDoesNotLeakMessageOrData()
    {
        using var document = JsonDocument.Parse("{\"code\":-1,\"message\":\"private-auth-error\",\"data\":{\"token\":\"private-token\"}}");
        var result = LoginPhaseDiagnostic.ProjectStatus(document.RootElement);
        AssertFailure(result);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(result));
    }

    private static string Response(string phase, bool login, bool ready) => JsonSerializer.Serialize(new
    {
        code = 0,
        data = new
        {
            isLogin = login,
            isOffline = false,
            qrLoginAccepted = false,
            coreReady = ready,
            loginPhase = phase,
            loginError = "private-login-error",
            qrcodeurl = "private-qr-url",
            token = "private-token"
        }
    });

    private static void AssertFailure(LoginPhaseDiagnosticResult result)
    {
        Assert.Equal(LoginPhaseDiagnosticStatus.InvalidResponse, result.Status);
        Assert.Equal("unknown", result.LoginPhase);
        Assert.False(result.IsLogin);
        Assert.False(result.CoreReady);
        Assert.False(result.LoginPathAccepted);
        Assert.False(result.ProductionReady);
    }
}
