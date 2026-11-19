using QqAiAssistant.App.Services;
using QqAiAssistant.Contracts.Messages;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicGroupBackgroundNoticeTests
{
    [Fact]
    public void Encoded_text_parts_keep_visible_source_characters_and_original_identity()
    {
        var elements = SourceTextEncoding.CreateElements(0, MessageElementKind.Text,
            string.Concat(Enumerable.Repeat("正文\0\\", 7000)));
        Assert.True(elements.Count > 1);
        var at = new DateTimeOffset(2026, 11, 12, 0, 0, 0, TimeSpan.Zero);
        var message = new CanonicalMessage(MessageIdentity.CreateStableNative("20002", "test-parts"),
            "20002", "群", "10001", "本人", at, at, at, elements);

        var notice = LiveDesktopSession.ToGroupBackgroundNotice(message, "群", "10001");

        Assert.Equal(message.VisibleText, notice.Text);
        Assert.Equal(message.MessageId, notice.Source.MessageId);
        Assert.Equal(at, notice.Source.SentAtUtc);
        Assert.StartsWith("用户本人（本机账号核对）", notice.SenderName);
    }
}
