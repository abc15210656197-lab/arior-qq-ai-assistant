using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Attachment input estimates use only synthetic material and never open files or providers.</summary>
public sealed class AttachmentSelectionCostEstimatorTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 26, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AttachmentOnlyInputCountsItsCompleteWireEnvelopeAndPublishedInputPrice()
    {
        var attachment = Attachment("p1", new string('课', 1000));
        var request = Request([attachment]);
        var store = new Store([]);
        var result = SelectionCostEstimator.Estimate(store, request);
        var wireRequest = new AiRequest(QwenAiDefaults.ModelId, string.Empty, [attachment]);
        var citations = CitationAliasTransport.Create(wireRequest, () => "000000000000");
        var wire = QwenWireCachePolicy.BuildMessages(citations.WireRequest);
        long expectedLower = 250;
        long expectedUpper = 700;
        foreach (var message in wire)
        {
            var range = SelectionCostEstimator.EstimateText(message.content);
            expectedLower += range.Lower + 4;
            expectedUpper += range.Upper + 12;
        }

        Assert.Equal(0, result.MessageCount);
        Assert.Equal(1, result.AttachmentUnitCount);
        Assert.Equal(1, result.OriginalBatchCount);
        Assert.Equal(expectedLower, result.InputTokenEstimateLower);
        Assert.Equal(expectedUpper, result.InputTokenEstimateUpper);
        Assert.True(result.InputTokenEstimateLower > attachment.Text.Length / 4);
        Assert.Equal(expectedLower * 12m / 1_000_000m, result.InputPriceLowerCny);
        Assert.Equal(expectedUpper * 12m / 1_000_000m, result.InputPriceUpperCny);
        Assert.Contains("另含1个附件文字单元", result.Details, StringComparison.Ordinal);
        Assert.Contains("未调用模型", result.Details, StringComparison.Ordinal);
        Assert.Equal(1, store.Reads);
    }

    [Fact]
    public void AddingParsedUnitsToImagePlaceholdersNoLongerReturnsZeroInput()
    {
        var message = Message("image", "[图片]", MessageElementKind.Image);
        var empty = SelectionCostEstimator.Estimate(new Store([message]), Request());
        var populated = SelectionCostEstimator.Estimate(new Store([message]), Request([Attachment("ocr1", "合成图片中的文字正文")]));

        Assert.Equal(0, empty.InputTokenEstimateUpper);
        Assert.Equal(1, populated.MessageCount);
        Assert.Equal(1, populated.AttachmentUnitCount);
        Assert.True(populated.InputTokenEstimateLower > 0);
        Assert.True(populated.InputPriceUpperCny > 0);
        Assert.DoesNotContain("本次无需模型输入", populated.Details, StringComparison.Ordinal);
    }

    [Fact]
    public void ManyAttachmentUnitsArePackedIntoSeveralBatchesRatherThanAddedAsACharacterSurcharge()
    {
        var one = new string('课', 60_000);
        var attachments = Enumerable.Range(0, 8).Select(index => Attachment("unit_" + index, one)).ToArray();
        var result = SelectionCostEstimator.Estimate(new Store([]), Request(attachments));

        Assert.Equal(0, result.MessageCount);
        Assert.Equal(8, result.AttachmentUnitCount);
        Assert.True(result.OriginalBatchCount > 1);
        Assert.True(result.RequiresReduction);
        Assert.True(result.InputTokenEstimateLower > 8 * 60_000L / 2);
        Assert.Contains("后续汇总的输入尚未知，未计入此数", result.Details, StringComparison.Ordinal);
    }

    [Fact]
    public void ArchivedOnlyMemoCannotBeReusedAfterAnAttachmentIsAdded()
    {
        var material = SelectionCostEstimator.Estimate(new Store([Message("one", "合成原文")]), Request());

        Assert.Throws<ArgumentException>(() => SelectionCostEstimator.RecalculateDialogue(material,
            Request([Attachment("p1", "新加入的合成附件正文")])));
    }

    [Fact]
    public void AttachmentBoundMemoRejectsRemovedChangedOrReplacedMaterial()
    {
        var attachment = Attachment("p1", "附件原正文");
        var request = Request([attachment]);
        var material = SelectionCostEstimator.Estimate(new Store([]), request);

        Assert.Throws<ArgumentException>(() => SelectionCostEstimator.RecalculateDialogue(material, Request()));
        Assert.Throws<ArgumentException>(() => SelectionCostEstimator.RecalculateDialogue(material,
            Request([attachment with { Text = "相同ID但正文改变" }])));
        Assert.Throws<ArgumentException>(() => SelectionCostEstimator.RecalculateDialogue(material,
            Request([attachment with { SourceLabel = "用户附件 · 新名称.pdf · 第1页" }])));
        Assert.Throws<ArgumentException>(() => SelectionCostEstimator.RecalculateDialogue(material,
            Request([Attachment("p2", attachment.Text)])));
    }

    [Fact]
    public void DialogueAdjustmentWithTheSameAttachmentMatchesACompleteFreshEstimate()
    {
        var request = Request([Attachment("p1", "完整的合成附件正文")]);
        var store = new Store([Message("one", "相关的合成通知")]);
        var material = SelectionCostEstimator.Estimate(store, request);
        var followup = request with
        {
            Question = new string('问', 200),
            ConversationTurns = [new AiConversationTurn("合成上轮问题", new string('答', 400))]
        };

        var updated = SelectionCostEstimator.RecalculateDialogue(material, followup);
        var direct = SelectionCostEstimator.Estimate(new Store(store.Messages), followup);

        Assert.Equal(1, store.Reads);
        Assert.Equal(material.AttachmentUnitCount, updated.AttachmentUnitCount);
        Assert.Equal(material.MaterialInputTokenEstimateLower, updated.MaterialInputTokenEstimateLower);
        Assert.Equal(material.MaterialInputTokenEstimateUpper, updated.MaterialInputTokenEstimateUpper);
        Assert.Equal(direct.InputTokenEstimateLower, updated.InputTokenEstimateLower);
        Assert.Equal(direct.InputTokenEstimateUpper, updated.InputTokenEstimateUpper);
        Assert.Equal(direct.InputPriceUpperCny, updated.InputPriceUpperCny);
        Assert.True(updated.InputTokenEstimateLower > material.InputTokenEstimateLower);
    }

    [Fact]
    public void DynamicMemoryIsIncludedInEveryEstimatedRequestAndDialogueRecalculation()
    {
        foreach (var provider in new[] { SelectionCostEstimator.QwenProvider, "Codex 订阅" })
        {
            var request = Request([Attachment("p1", "本题合成附件正文")]) with
            { Provider = provider, ModelId = provider == SelectionCostEstimator.QwenProvider ? QwenAiDefaults.ModelId : "gpt-6.1-terra" };
            var message = Message("one", "本题合成通知");
            var baseline = SelectionCostEstimator.Estimate(new Store([message]), request);
            var remembered = request with { DynamicContextMemory = "背景：" + new string('课', 1200) };
            var fresh = SelectionCostEstimator.Estimate(new Store([message]), remembered);
            var reused = SelectionCostEstimator.RecalculateDialogue(baseline, remembered);

            Assert.Equal(1, fresh.MessageCount);
            Assert.Equal(1, fresh.AttachmentUnitCount);
            Assert.True(fresh.InputTokenEstimateLower > baseline.InputTokenEstimateLower);
            Assert.True(fresh.InputTokenEstimateUpper > baseline.InputTokenEstimateUpper);
            Assert.Equal(fresh.InputTokenEstimateLower, reused.InputTokenEstimateLower);
            Assert.Equal(fresh.InputTokenEstimateUpper, reused.InputTokenEstimateUpper);
            Assert.Equal(baseline.MaterialInputTokenEstimateUpper, fresh.MaterialInputTokenEstimateUpper);
            Assert.Equal(baseline.InputTokenEstimateUpper,
                SelectionCostEstimator.RecalculateDialogue(reused, request).InputTokenEstimateUpper);
        }
    }

    [Fact]
    public void UnknownSubscriptionPriceStaysUnknownEvenWhenAttachmentInputIsNonzero()
    {
        var request = Request([Attachment("p1", "合成正文")]) with { Provider = "Codex 订阅", ModelId = "gpt-6.1-sol" };

        var result = SelectionCostEstimator.Estimate(new Store([]), request);

        Assert.True(result.InputTokenEstimateLower > 0);
        Assert.Null(result.InputPriceLowerCny);
        Assert.Null(result.InputPriceUpperCny);
        Assert.Null(result.PricingSourceUrl);
        Assert.Equal(1, result.AttachmentUnitCount);
    }

    [Fact]
    public void AttachmentsAboveTheArchiveByteLimitStillContributeTheirEntireTextToTheEstimate()
    {
        var text = new string('a', 64 * 1024);
        var attachments = Enumerable.Range(0, 1025).Select(index => Attachment("unit_" + index, text)).ToArray();
        var store = new Store([Message("notice", "范围内归档原文")]);

        var result = SelectionCostEstimator.Estimate(store, Request(attachments));

        Assert.Equal(1, store.Reads);
        Assert.Equal(1, result.MessageCount);
        Assert.Equal(attachments.Length, result.AttachmentUnitCount);
        Assert.True(result.OriginalBatchCount > 1);
        Assert.True(result.MaterialInputTokenEstimateLower >= attachments.Length * text.Length / 5L);
    }

    [Fact]
    public void ArchivedTextStillHasTheArchiveByteLimitWhenAnAttachmentIsPresent()
    {
        var text = new string('a', 64 * 1024);
        var messages = Enumerable.Range(0, 1025).Select(index => Message("notice_" + index, text)).ToArray();
        var store = new Store(messages);

        Assert.Throws<FullScopeReadLimitException>(() =>
            SelectionCostEstimator.Estimate(store, Request([Attachment("unit_1", "少量附件正文")])));
        Assert.Equal(1, store.Reads);
    }

    [Fact]
    public void EmptyAttachmentCollectionKeepsTheOldEstimateAndMemoContract()
    {
        var store = new Store([Message("one", "合成原文")]);
        var omitted = SelectionCostEstimator.Estimate(store, Request());
        var empty = SelectionCostEstimator.Estimate(new Store(store.Messages), Request([]));

        Assert.Equal(0, omitted.AttachmentUnitCount);
        Assert.Equal(omitted.MessageCount, empty.MessageCount);
        Assert.Equal(omitted.InputTokenEstimateLower, empty.InputTokenEstimateLower);
        Assert.Equal(omitted.InputTokenEstimateUpper, empty.InputTokenEstimateUpper);
        Assert.Equal(omitted.Details, empty.Details);
        var refreshed = SelectionCostEstimator.RecalculateDialogue(omitted, Request([]));
        Assert.Equal(omitted.InputTokenEstimateUpper, refreshed.InputTokenEstimateUpper);
    }

    private static SelectionCostEstimateRequest Request(IReadOnlyList<AiEvidence>? attachments = null) =>
        new(new QueryScope(["group"], Start, Start.AddDays(1)), SelectionCostEstimator.QwenProvider,
            QwenAiDefaults.ModelId, string.Empty, AttachmentEvidence: attachments);

    private static AiEvidence Attachment(string unit, string text) =>
        new("attachment_" + new string('b', 64) + "_" + unit, text, "用户附件 · 合成资料.pdf · " + unit);

    private static CanonicalMessage Message(string id, string text, MessageElementKind kind = MessageElementKind.Text)
    {
        var at = Start.AddMinutes(1);
        return new(MessageIdentity.CreateStableNative("group", id), "group", "合成课程群", "sender", "合成同学",
            at, at, at, [new MessageElement(0, kind, text)]);
    }

    private sealed class Store(IReadOnlyList<CanonicalMessage> messages) : IFullScopeMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> Messages => messages;
        public int Reads { get; private set; }
        public IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope, CancellationToken cancellationToken = default)
        { Reads++; return messages; }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Unscoped read forbidden.");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => throw new InvalidOperationException("Full-scope read required.");
    }
}
