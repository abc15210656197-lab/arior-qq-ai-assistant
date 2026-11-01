using System.Net;
using System.Net.Http;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.App.Tests.Services;

public sealed class QqAttachmentFailureTests
{
    [Theory]
    [InlineData(OneBotGatewayFailure.Timeout, "qq_source_timeout", "超时")]
    [InlineData(OneBotGatewayFailure.Transport, "qq_source_transport", "通道")]
    [InlineData(OneBotGatewayFailure.ApiRejected, "qq_source_rejected", "拒绝")]
    [InlineData(OneBotGatewayFailure.HttpRejected, "qq_source_rejected", "拒绝")]
    [InlineData(OneBotGatewayFailure.InvalidShape, "qq_source_invalid_reference", "引用")]
    [InlineData(OneBotGatewayFailure.InvalidJson, "qq_source_invalid_reference", "引用")]
    [InlineData(OneBotGatewayFailure.InvalidMessage, "qq_source_invalid_reference", "引用")]
    [InlineData(OneBotGatewayFailure.IdentityMismatch, "source_changed", "不一致")]
    public void SourceFailuresUseClosedReasonsAndNeverExposeUpstreamText(OneBotGatewayFailure failure, string code, string words)
    {
        var error = QqAttachmentFailures.Source(new OneBotGatewayException("PRIVATE_URL_AND_TOKEN", failure));
        Assert.Equal(code, error.Code);
        var shown = MainWindowViewModel.AttachmentFailureMessage(error);
        Assert.Contains(words, shown); Assert.DoesNotContain("PRIVATE", shown);
        Assert.DoesNotContain("PRIVATE", error.Message);
    }

    [Theory]
    [InlineData("qq_download_rejected", "服务器拒绝")]
    [InlineData("qq_download_address_rejected", "地址")]
    [InlineData("qq_download_timeout", "超时")]
    [InlineData("qq_image_invalid", "解析")]
    public async Task PreviewReportsTheSameSafeStageAsAttachmentPreparation(string code, string words)
    {
        var at = DateTimeOffset.UnixEpoch.AddDays(20000);
        var message = new CanonicalMessage(MessageIdentity.CreateStableNative("20001", "napcat:1"),
            "20001", "合成群", "30001", "合成用户", at, at, at,
            [new MessageElement(0, MessageElementKind.Image, "[图片]")]);
        using var previews = new QqImagePreviewService((_, _) => message,
            (MessageElement _, CancellationToken _) => Task.FromException<Uri>(QqAttachmentFailures.Create(code)));
        var generation = previews.BeginPage("20001"); previews.RegisterPage("20001", generation, [message]);
        var result = await previews.ReadAsync("20001", message.MessageId, 0);
        Assert.Equal(QqImagePreviewState.Unavailable, result.State);
        Assert.Contains(words, result.Notice);
        Assert.Equal(MainWindowViewModel.AttachmentFailureMessage(QqAttachmentFailures.Create(code)), result.Notice);
    }

    [Fact]
    public void UnsupportedDownloadAddressHasItsOwnReasonAndRetainsStrictValidation()
    {
        var error = Assert.Throws<AttachmentReadException>(() => LiveDesktopSession.ValidateQqDownload("http://127.0.0.1/private"));
        Assert.Equal("qq_download_address_rejected", error.Code);
        Assert.DoesNotContain("127.0.0.1", error.Message);
    }

    [Theory]
    [InlineData("http://223.109.208.36/ftn_handler/synthetic", true)]
    [InlineData("https://36.155.236.32/ftn_handler/synthetic", true)]
    [InlineData("http://127.0.0.1/synthetic", false)]
    [InlineData("http://10.1.2.3/synthetic", false)]
    [InlineData("http://172.16.0.5/synthetic", false)]
    [InlineData("http://192.168.1.10/synthetic", false)]
    [InlineData("http://100.64.0.1/synthetic", false)]
    [InlineData("http://169.254.1.1/synthetic", false)]
    [InlineData("http://224.0.0.1/synthetic", false)]
    [InlineData("http://223.109.208.36:8080/synthetic", false)]
    [InlineData("http://user@223.109.208.36/synthetic", false)]
    [InlineData("http://[2408:8000::1]/synthetic", false)]
    public void FileServerAddressesAllowOnlyPublicUnicastIpv4OnTheDefaultPort(string address, bool accepted)
    {
        // Measured: QQ file servers answer private-file URL requests with plain-http public IPv4 addresses.
        if (accepted)
        {
            var uri = LiveDesktopSession.ValidateQqFileServerDownload(address);
            Assert.Equal(new Uri(address), uri);
            Assert.True(LiveDesktopSession.RequiresDeclaredSizeMatch(uri));
        }
        else Assert.Equal("qq_download_address_rejected",
            Assert.Throws<AttachmentReadException>(() => LiveDesktopSession.ValidateQqFileServerDownload(address)).Code);
        // The strict rule for saved message and image URLs is unchanged.
        Assert.Throws<AttachmentReadException>(() => LiveDesktopSession.ValidateQqDownload(address));
        Assert.False(LiveDesktopSession.RequiresDeclaredSizeMatch(LiveDesktopSession.ValidateQqFileServerDownload("https://gzc-download.ftn.qq.com/synthetic")));
    }
}
