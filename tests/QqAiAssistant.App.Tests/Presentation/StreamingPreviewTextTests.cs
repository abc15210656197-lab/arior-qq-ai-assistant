using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Tests.Presentation;

public sealed class StreamingPreviewTextTests
{
    [Theory]
    [InlineData("## 通知\n**明天**上课[message_id:q123456789abc_00001]", "## 通知\n**明天**上课[message_id:q123456789abc_00001]")]
    [InlineData("报名[message_id:不完整", "报名")]
    [InlineData("上课[message_", "上课")]
    [InlineData("时间［message_id：some-id］", "时间[message_id:some-id]")]
    [InlineData("普通的[说明]", "普通的[说明]")]
    public void PreservesMarkdownAndCompleteReferencesWhileHidingPartialMarkers(string input, string expected) =>
        Assert.Equal(expected, StreamingPreviewText.Format(input));

    [Fact]
    public void RejectsOversizedDraftInsteadOfAllocatingAFormattedCopy() =>
        Assert.Empty(StreamingPreviewText.Format(new string('x', 24001)));
}
