using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AttachmentHistoryTests
{
    [Fact]
    public void HistoryKeepsSourceLocationsAndBoundedExcerptsWithoutChangingCurrentAnswerEvidence()
    {
        var source = new AiEvidence("attachment_" + new string('A',64) + "_1", new string('中',8000), "用户附件 · 合成书.pdf · 第 2 页")
        {
            LocalAttachment = new AiLocalAttachmentSource(new string('A',64), "合成书.pdf", false)
        };
        var originalMessage = new AiEvidence("qq_original", new string('Q',3000), "合成原文");
        var turn = ChatHistoryCodecTests.Turn() with { Sources = [source, originalMessage] };
        var restored = ChatHistoryCodec.Decode(ChatHistoryCodec.Encode(turn, "10001"), "10001");
        Assert.Equal(source.MessageId, restored.Sources[0].MessageId);
        Assert.Equal(source.SourceLabel, restored.Sources[0].SourceLabel);
        Assert.Equal(source.LocalAttachment, restored.Sources[0].LocalAttachment);
        Assert.Contains("历史引用摘录", restored.Sources[0].Text);
        Assert.True(restored.Sources[0].Text.Length < 2100);
        Assert.Equal(8000, source.Text.Length);
        Assert.Equal(originalMessage, restored.Sources[1]);
    }
}
