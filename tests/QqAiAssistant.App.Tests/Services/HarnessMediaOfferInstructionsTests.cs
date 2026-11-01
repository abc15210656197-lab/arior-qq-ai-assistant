using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>The system prompt never names a tool the question does not offer, and says what was withheld.</summary>
public sealed class HarnessMediaOfferInstructionsTests
{
    [Fact]
    public void WithheldMediaIsDeclaredWithoutNamingItsTools()
    {
        var none = HarnessLocalAiClient.Instructions(AiEvidenceKind.Original, default);
        Assert.DoesNotContain("qqai_image", none, StringComparison.Ordinal);
        Assert.DoesNotContain("qqai_file", none, StringComparison.Ordinal);
        Assert.Contains("本题没有提供QQ图片", none, StringComparison.Ordinal);
        Assert.Contains("本题没有提供QQ文件", none, StringComparison.Ordinal);
    }

    [Fact]
    public void OfferedMediaKeepsTheOnDemandReadingRules()
    {
        var all = HarnessLocalAiClient.Instructions(AiEvidenceKind.Original, new(true, true, true));
        Assert.Contains("qqai_image_list/read", all, StringComparison.Ordinal);
        Assert.Contains("qqai_file_list/read", all, StringComparison.Ordinal);
        Assert.Contains("qqai_file_page_image", all, StringComparison.Ordinal);
        Assert.DoesNotContain("本题没有提供", all, StringComparison.Ordinal);

        var filesOnly = HarnessLocalAiClient.Instructions(AiEvidenceKind.Original, new(false, true, false));
        Assert.Contains("qqai_file_list/read", filesOnly, StringComparison.Ordinal);
        Assert.DoesNotContain("qqai_file_page_image", filesOnly, StringComparison.Ordinal);
        Assert.DoesNotContain("qqai_image", filesOnly, StringComparison.Ordinal);
        Assert.Contains("本题不能查看PDF页面画面", filesOnly, StringComparison.Ordinal);
        Assert.Contains("本题没有提供QQ图片", filesOnly, StringComparison.Ordinal);
    }
}
