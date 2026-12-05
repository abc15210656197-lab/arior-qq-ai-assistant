using System.Buffers.Binary;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class VisualInputTokenEstimatorTests
{
    private const string Terra = "gpt-6.1-terra";
    private const string Luna = "gpt-6-luna";

    [Theory]
    [InlineData(1, 1, 66)]
    [InlineData(33, 64, 69)]
    [InlineData(2048, 32, 141)]
    [InlineData(2048, 2048, 4980)]
    [InlineData(2049, 2048, 32768)]
    [InlineData(0, 2048, 32768)]
    public void UsesEncodedDimensionsAndKeepsTheFallbackOutsideTheNormalizedRange(
        int width, int height, long expected)
    {
        using var image = Image(1, width, height);
        Assert.Equal(expected, VisualInputTokenEstimator.ForCodex(image, Terra));
    }

    [Theory]
    [InlineData(512, 512, 474)]
    [InlineData(2048, 512, 1511)]
    [InlineData(2048, 2048, 5658)]
    [InlineData(2049, 2048, 32768)]
    public void LunaUsesTheFullPreparedImageGridWithHeadroom(int width, int height, long expected)
    {
        using var image = Image(1, width, height);
        Assert.Equal(expected, VisualInputTokenEstimator.ForCodex(image, Luna));
    }

    [Fact]
    public void UnknownModelMalformedImageAndCustomCostKeepTheirOriginalAllowance()
    {
        using var image = Image(1, 100, 100);
        using var malformed = Image(2, 100, 100, encodedBytes: 5);
        using var custom = Image(3, 100, 100, inputTokens: 71);

        Assert.Equal(32768, VisualInputTokenEstimator.ForCodex(image, "unknown-model"));
        Assert.Equal(32768, VisualInputTokenEstimator.ForCodex(malformed, Terra));
        Assert.Equal(71, VisualInputTokenEstimator.ForCodex(custom, Terra));
        Assert.Equal(32768, VisualInputTokenEstimator.ForCodex(malformed, Luna));
        Assert.Equal(71, VisualInputTokenEstimator.ForCodex(custom, Luna));
    }

    [Theory]
    [InlineData(Terra, 664)]
    [InlineData(Luna, 803)]
    public void PlannerWirePreflightAndUsageAuditUseTheSameVisualEstimate(string model, long expectedTokens)
    {
        using var image = Image(1, 800, 640);
        var client = new CodexCliAiClient().WithFullReadImageLookup(_ => image);
        var request = new AiRequest(model, "总结", [new(image.SourceEvidenceId, "图片"), new("other-source", "文字")])
        {
            FullReadResponse = FullReadResponseKind.Findings
        };

        var visualBudget = (ILocalAiVisualBudget)client;
        Assert.True(visualBudget.TryGetVisualWeight(image.SourceEvidenceId, out var bytes, out var tokens, model));
        Assert.Equal(image.EncodedByteCount, bytes);
        Assert.Equal(expectedTokens, tokens);
        Assert.False(visualBudget.TryGetVisualWeight("other-source", out _, out _, model));
        Assert.Same(image, Assert.Single(client.ImagesFor(request)));

        var prepared = CodexCliAiClient.Prepare(request, [image]);
        var wire = ((ILocalAiTokenBudget)client).GetWireInputUtf8Bytes(request);
        var audit = TokenAuditEvents.Measure(request, wire, images: [image], directCodexModel: model);
        Assert.Equal(wire, prepared.InputBytes);
        Assert.Equal(wire + tokens, client.GetInputUtf8ByteUpperBound(request));
        Assert.Equal(tokens + RequestTokenEstimator.CodexCliBasePromptTokenReserve +
            RequestTokenEstimator.EstimateFullReadSendTextTokens(prepared.Prompt, client.UsesCalibratedFullReadEstimate(model)),
            client.GetInputTokenUpperBound(request));
        Assert.Equal(tokens, audit.ImagesTokenUpperBound);
        Assert.Equal(bytes, audit.ImagesEncodedBytes);
        Assert.Equal(image.InputTokenUpperBound, TokenAuditEvents.Measure(request, wire, images: [image]).ImagesTokenUpperBound);
        Assert.Empty(client.ImagesFor(request with { FullReadResponse = FullReadResponseKind.Arrangement }));
        Assert.Empty(client.ImagesFor(request with { QuoteRepairTargets = [new("key", "id", "text", "quote")] }));
    }

    [Fact]
    public void FullReadAcceptsMoreThanFiveMiBWhenTheSameOrdinaryRequestWouldFailPreflight()
    {
        using var first = Image(1, 2048, 1024, 2 * 1024 * 1024);
        using var second = Image(2, 2048, 1024, 2 * 1024 * 1024);
        using var third = Image(3, 2048, 1024, 2 * 1024 * 1024);
        HarnessImageAsset[] images = [first, second, third];
        var client = new CodexCliAiClient().WithImages(images);
        var ordinary = new AiRequest(Terra, "总结", images.Select(image => new AiEvidence(image.SourceEvidenceId, "图片")).ToArray());
        var fullRead = ordinary with { FullReadResponse = FullReadResponseKind.Findings };

        Assert.True(client.GetInputTokenUpperBound(ordinary) > client.GetInputTokenLimit(ordinary));
        Assert.True(client.GetInputTokenUpperBound(fullRead) < client.GetInputTokenLimit(fullRead));
        Assert.True(((ILocalAiTokenBudget)client).GetWireInputUtf8Bytes(fullRead) < client.GetMaxWireUtf8Bytes(Terra));
        Assert.Equal(images.Length, client.ImagesFor(fullRead).Length);
    }

    private static HarnessImageAsset Image(int id, int width, int height, int encodedBytes = 23, long inputTokens = 32768)
    {
        var encoded = new byte[encodedBytes];
        if (encoded.Length >= 23)
        {
            byte[] header = [0xff, 0xd8, 0xff, 0xc0, 0x00, 0x11, 0x08, 0, 0, 0, 0,
                0x03, 0x01, 0x11, 0, 0x02, 0x11, 0, 0x03, 0x11, 0, 0xff, 0xd9];
            header.CopyTo(encoded, 0);
            BinaryPrimitives.WriteUInt16BigEndian(encoded.AsSpan(7), (ushort)height);
            BinaryPrimitives.WriteUInt16BigEndian(encoded.AsSpan(9), (ushort)width);
        }
        var source = id.ToString("X64");
        return new HarnessImageAsset(source, "attachment_" + source + "_1", "image/jpeg", encoded, inputTokens);
    }
}
