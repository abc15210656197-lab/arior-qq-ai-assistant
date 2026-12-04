using System.IO;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AttachmentReadPolicyTests
{
    [Fact]
    public void AFileSharesItsAllowanceBetweenTextAndVisualPages()
    {
        const string beginning = "前面的原文";
        const string moreText = "后续原文后续原文后续原文🐈";
        var budget = new AttachmentReadBudget((int)AttachmentReadBudget.EstimateText(beginning) + 11);

        Assert.Equal(beginning, budget.TakeText(beginning));
        Assert.True(budget.TryTakeImage(8));
        var prefix = budget.TakeText(moreText);

        Assert.NotEmpty(prefix);
        Assert.StartsWith(prefix, moreText, StringComparison.Ordinal);
        Assert.True(prefix.Length < moreText.Length);
        Assert.InRange(AttachmentReadBudget.EstimateText(prefix), 1, 3);
        Assert.True(budget.WasLimited);
        Assert.Empty(budget.TakeText("下一段"));
        Assert.False(budget.TryTakeImage(1));
    }

    [Fact]
    public void UnlimitedDoesNotClipFilesAndGifMetadataMatchesCaseInsensitively()
    {
        var budget = new AttachmentReadBudget(0);
        Assert.Equal("附件原文", budget.TakeText("附件原文"));
        Assert.True(budget.TryTakeImage(120_000));
        Assert.False(budget.WasLimited);
        Assert.True(AttachmentReadBudget.IsGif("通知.GIF"));
        Assert.True(AttachmentReadBudget.IsGif("image/gif"));
        Assert.False(AttachmentReadBudget.IsGif("gif说明.pdf"));
    }

    [Fact]
    public async Task ReadingPreferencesDefaultAndRetainChangesWhenReopened()
    {
        var directory = Path.Combine(@"D:\QQ-AI-Assistant\Temp\dev", $"attachment-reading-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var preferences = ClientPreferences.LoadFromDirectory(directory);
            Assert.Equal(new AttachmentAiReadingOptions(false, 100_000), preferences.AttachmentAiReading);
            var custom = new AttachmentAiReadingOptions(true, 25_000);
            await preferences.SaveAttachmentAiReadingAsync(custom);
            Assert.Equal(custom, ClientPreferences.LoadFromDirectory(directory).AttachmentAiReading);
        }
        finally
        {
            File.Delete(Path.Combine(directory, "client-preferences.json"));
            Directory.Delete(directory);
        }
    }
}
