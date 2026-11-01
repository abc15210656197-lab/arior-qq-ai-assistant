using System.Net;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.OneBotGateway.Tests;

/// <summary>Only synthesized source messages and a fake HTTP handler; no QQ service is contacted.</summary>
public sealed class LosslessControlNormalizerTests
{
    private const string Account = "10001000";
    private const string Peer = "123456";
    private static readonly DateTimeOffset Observed = DateTimeOffset.Parse("2026-10-24T01:00:00Z");

    [Theory]
    [InlineData(ConversationKind.Group, MessageSourceType.NapCatBackfill)]
    [InlineData(ConversationKind.Private, MessageSourceType.NapCatBackfill)]
    [InlineData(ConversationKind.Group, MessageSourceType.NapCatRealtime)]
    [InlineData(ConversationKind.Private, MessageSourceType.NapCatRealtime)]
    public void BodyControlsAreReversibleAndNormalTextIsStillVisibleInOrder(
        ConversationKind kind, MessageSourceType sourceType)
    {
        const string original = "前文\u0001中间\\u0001\\ ⟦U+0001⟧\r\n\t🙂\u007f\u0085后文";
        var value = Message(kind, new[] { Text(original) });
        var message = Normalize(value, kind, sourceType).Message;
        Assert.Equal(original, OriginalText(message));
        Assert.Contains("前文⟦U+0001⟧中间\\u0001\\ ⟦U+0001⟧\r\n\t🙂", message.VisibleText, StringComparison.Ordinal);
        Assert.EndsWith("⟦U+007F⟧⟦U+0085⟧后文", message.VisibleText, StringComparison.Ordinal);
        Assert.All(message.Elements, element => Assert.DoesNotContain(element.Text,
            character => char.IsControl(character) && character is not '\r' and not '\n' and not '\t'));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExactSourceTextLimitSurvivesEncodingExpansionForArrayAndCq(bool cq)
    {
        var original = new string('\u0001', 64 * 1024);
        var message = Normalize(Message(ConversationKind.Group, cq ? original : new[] { Text(original) }),
            ConversationKind.Group).Message;
        Assert.True(message.Elements.Count > 1);
        Assert.Equal(original, OriginalText(message));
        Assert.All(message.Elements, element => Assert.InRange(element.Text.Length, 1, 64 * 1024));
        Assert.Equal(Enumerable.Range(0, message.Elements.Count), message.Elements.Select(element => element.Position));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CanonicalFragmentsDoNotConsumeTheSourceSegmentQuota(bool cq)
    {
        var expandedFirst = new string('\u0001', 14_000);
        object source = cq
            ? expandedFirst + string.Concat(Enumerable.Repeat("[CQ:text,text=x]", 127))
            : new[] { Text(expandedFirst) }.Concat(Enumerable.Range(0, 127).Select(_ => Text("x"))).ToArray();
        var message = Normalize(Message(ConversationKind.Group, source), ConversationKind.Group).Message;
        Assert.True(message.Elements.Count > 128);
        Assert.Equal(expandedFirst + new string('x', 127), OriginalText(message));
        Assert.Equal(Enumerable.Range(0, message.Elements.Count), message.Elements.Select(element => element.Position));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void True129SourceSegmentsStillFailEvenWhenTheyContainControls(bool cq)
    {
        object source = cq
            ? "\u0001" + string.Concat(Enumerable.Repeat("[CQ:text,text=x]", 128))
            : new[] { Text("\u0001") }.Concat(Enumerable.Range(0, 128).Select(_ => Text("x"))).ToArray();
        var error = Assert.Throws<OneBotGatewayException>(() => Normalize(
            Message(ConversationKind.Group, source), ConversationKind.Group));
        Assert.Equal(SourceValidationReason.TooManySegments, error.ValidationReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TrulyOversizedOriginalBodyStillFailsAfterControlCompatibility(bool cq)
    {
        var oversized = new string('\u0001', 64 * 1024 + 1);
        var error = Assert.Throws<OneBotGatewayException>(() => Normalize(
            Message(ConversationKind.Group, cq ? oversized : new[] { Text(oversized) }), ConversationKind.Group));
        Assert.Equal(SourceValidationReason.TextTooLong, error.ValidationReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AggregateOriginalTextLimitIsCheckedBeforeEncodingCanHideItsLength(bool cq)
    {
        var first = new string('\u0001', 32 * 1024);
        var second = new string('x', 32 * 1024 + 1);
        object source = cq ? first + "[CQ:text,text=" + second + "]" : new[] { Text(first), Text(second) };
        var error = Assert.Throws<OneBotGatewayException>(() => Normalize(
            Message(ConversationKind.Group, source), ConversationKind.Group));
        Assert.Equal(SourceValidationReason.TextTooLong, error.ValidationReason);
    }

    [Fact]
    public void CqDecodingAndControlEncodingDoNotConfuseEscapedCqOrLiteralUnicodeEscapes()
    {
        const string source = "before\u0001&#91;CQ:text,text=fake&#93; \\u0001[CQ:text,text=中间&#44;\u0085]after";
        var message = Normalize(Message(ConversationKind.Group, source), ConversationKind.Group).Message;
        Assert.Equal("before\u0001[CQ:text,text=fake] \\u0001中间,\u0085after", OriginalText(message));
        Assert.Equal("before⟦U+0001⟧[CQ:text,text=fake] \\u0001中间,⟦U+0085⟧after", message.VisibleText);
    }

    [Fact]
    public void NormalMessagesKeepTheirTextAndAttributesWithoutEncodingMarkers()
    {
        const string original = "\\u0001 ⟦U+0001⟧ normal\r\n\t🙂";
        var envelope = Normalize(Message(ConversationKind.Group, new[] { Text(original) }), ConversationKind.Group);
        var element = Assert.Single(envelope.Message.Elements);
        Assert.Equal(original, element.Text);
        Assert.Equal(original, envelope.Message.VisibleText);
        Assert.Empty(element.Attributes);
        Assert.Empty(envelope.Observation.ParserWarnings);
    }

    [Theory]
    [InlineData("file", "[文件 头\u0001尾]", "[文件 头⟦U+0001⟧尾]")]
    [InlineData("share", "头\u0001尾 https://example.invalid/", "头⟦U+0001⟧尾 https://example.invalid/")]
    public void DerivedElementBodyCanBeEncodedWhileItsAttributesRemainIntact(string type, string original, string visible)
    {
        object data = type == "file"
            ? new { file_id = "synthetic-file", name = "头\u0001尾" }
            : new { title = "头\u0001尾", url = "https://example.invalid/" };
        var message = Normalize(Message(ConversationKind.Group, new[] { new { type, data } }),
            ConversationKind.Group).Message;
        Assert.Equal(original, OriginalText(message));
        Assert.Equal(visible, message.VisibleText);
        Assert.All(message.Elements, element => Assert.Equal(type == "file" ? "synthetic-file" : "https://example.invalid/",
            element.Attributes[type == "file" ? "file_id" : "url"]));
    }

    [Theory]
    [InlineData(ConversationKind.Group)]
    [InlineData(ConversationKind.Private)]
    public async Task ControlInOneMessageNoLongerRejectsItsEntireHistoryPage(ConversationKind kind)
    {
        var before = Message(kind, new[] { Text("before") }, "10");
        var control = Message(kind, new[] { Text("middle\u0001body") }, "11");
        var after = Message(kind, new[] { Text("after") }, "12");
        var handler = new PageHandler(JsonSerializer.Serialize(new
        {
            status = "ok", retcode = 0, data = new { messages = new[] { before, control, after } }
        }));
        using var client = new LoopbackOneBotClient(LoopbackOneBotClientTests.Options(), handler);
        var page = await client.GetConversationHistoryPageAsync(Descriptor(kind));
        Assert.Equal(1, handler.Requests);
        Assert.Equal(new[] { "10", "11", "12" }, page.Messages.Select(item => item.Observation.ExternalId));
        Assert.Equal(new[] { "before", "middle\u0001body", "after" }, page.Messages.Select(item => OriginalText(item.Message)));
        Assert.Equal("middle⟦U+0001⟧body", page.Messages[1].Message.VisibleText);
    }

    private static object Text(string text) => new { type = "text", data = new { text } };
    private static JsonElement Message(ConversationKind kind, object message, string id = "98765") => JsonSerializer.SerializeToElement(new
    {
        group_id = kind == ConversationKind.Group ? Peer : "0", self_id = Account, user_id = Peer,
        message_type = kind == ConversationKind.Group ? "group" : "private", message_id = id, time = 1787209200,
        sender = new { user_id = Peer, nickname = "Synthetic sender" }, message
    });
    private static ConversationDescriptor Descriptor(ConversationKind kind) => new(new(Account, kind, Peer), "Synthetic conversation");
    private static SourceMessageEnvelope Normalize(JsonElement value, ConversationKind kind,
        MessageSourceType sourceType = MessageSourceType.NapCatBackfill) => kind == ConversationKind.Group
        ? OneBotMessageNormalizer.NormalizeGroupMessage(value, "Synthetic conversation", Observed,
            sourceType, "batch_synthetic", Descriptor(kind).Identity)
        : OneBotMessageNormalizer.NormalizePrivateMessage(value, Descriptor(kind), Observed, sourceType, "batch_synthetic");
    private static string OriginalText(CanonicalMessage message) => string.Concat(message.Elements.Select(SourceTextEncoding.GetOriginalText));

    private sealed class PageHandler(string response) : HttpMessageHandler
    {
        internal int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(response, Encoding.UTF8, "application/json") });
        }
    }
}
