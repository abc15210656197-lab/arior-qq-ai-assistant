using System.IO;
using System.Text;
using QqAiAssistant.App.Services;

namespace QqAiAssistant.App.Tests.Services;

public sealed class RememberedQqAccountTests
{
    [Fact]
    public void MissingAccountDoesNotSelectAnAccount() =>
        Assert.Equal(string.Empty, RememberedQqAccount.BuildQuickLoginArguments(null));

    [Fact]
    public void VerifiedNumericAccountUsesNativeLauncherArgument() =>
        Assert.Equal(" -q 12345678", RememberedQqAccount.BuildQuickLoginArguments("12345678"));

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("012345")]
    [InlineData("123 456")]
    [InlineData("123456 -q 999999")]
    [InlineData("123456\" --anything")]
    [InlineData("１２３４５６")]
    [InlineData("123456789012345678901")]
    public void UntrustedAccountCannotAddLauncherOptions(string accountId)
    {
        Assert.False(RememberedQqAccount.IsValidAccountId(accountId));
        Assert.Throws<InvalidDataException>(() => RememberedQqAccount.BuildQuickLoginArguments(accountId));
    }

    [Fact]
    public void MetadataRoundTripsIncludingDisabledPreference()
    {
        var record = new RememberedQqAccountRecord("12345678", false, DateTimeOffset.Parse("2026-10-18T01:00:00Z"));
        var bytes = RememberedQqAccount.Serialize(record);
        Assert.Equal(record, RememberedQqAccount.Parse(bytes));
        var text = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DuplicateMetadataFieldsAreRejected()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"schema\":\"qq-ai-remembered-login/v1\",\"verification\":\"get_login_info+get_status\",\"accountId\":\"12345678\",\"enabled\":true,\"enabled\":false,\"verifiedAtUtc\":\"2026-10-18T01:00:00Z\"}");
        Assert.Throws<InvalidDataException>(() => RememberedQqAccount.Parse(bytes));
    }

    [Fact]
    public void OldQrIsHiddenWithoutClaimingServerSideExpiry()
    {
        var displayed = DateTimeOffset.Parse("2026-10-18T01:00:00Z");
        Assert.False(NapCatLoginQrPolicy.ShouldHide(displayed, displayed.AddSeconds(119)));
        Assert.True(NapCatLoginQrPolicy.ShouldHide(displayed, displayed.AddMinutes(2)));
        Assert.False(NapCatLoginQrPolicy.ShouldHide(displayed, displayed.AddSeconds(-1)));
    }
}
