using Microsoft.ML.Tokenizers;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Tests.Services;

public sealed class SelectionCostEstimatorTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-26T00:00:00Z");

    [Fact]
    public void ReadsOneCompleteScopeFiltersBoundariesAndRetainsTheLatestUniqueObservation()
    {
        var first = Message("first", "开头", at: Start);
        var old = Message("same", "旧观察", observed: Start.AddHours(1));
        var latest = Message("same", "较新的观察含更多文字", observed: Start.AddHours(2));
        var expected = SelectionCostEstimator.Estimate(new Store([first, latest]), Request());
        var store = new Store([latest, old, first, latest,
            Message("other", "范围外", group: "other"), Message("end", "结束边界", at: Start.AddDays(1)),
            Message("before", "开始前", at: Start.AddTicks(-1))]);
        var result = SelectionCostEstimator.Estimate(store, Request());

        Assert.Equal(1, store.Reads);
        Assert.Equal(2, result.MessageCount);
        Assert.Equal(expected.InputTokenEstimateLower, result.InputTokenEstimateLower);
        Assert.Equal(expected.InputTokenEstimateUpper, result.InputTokenEstimateUpper);
        Assert.Equal(1, result.OriginalBatchCount);
        Assert.True(result.CanRecalculateDialogue);
        Assert.Contains("经验区间", result.Details);
        Assert.Contains("不是精确分词", result.Details);
    }

    [Fact]
    public void PublishedQwenInputPriceUsesOnlyTheUncachedRateAndNeverPretendsToIncludeOutputOrDiscounts()
    {
        var result = SelectionCostEstimator.Estimate(new Store([Message("one", new string('课', 900))]), Request());
        Assert.Equal(result.InputTokenEstimateLower * 12m / 1_000_000m, result.InputPriceLowerCny);
        Assert.Equal(result.InputTokenEstimateUpper * 12m / 1_000_000m, result.InputPriceUpperCny);
        Assert.Equal(new DateOnly(2026, 10, 26), result.PricingVerifiedOn);
        Assert.Equal("https://help.aliyun.com/zh/model-studio/qwen3-8-max", result.PricingSourceUrl);
        Assert.Contains("未含输出费用", result.Details);
        Assert.Contains("不预测缓存、免费额度或优惠抵扣", result.Details);
        Assert.True(result.InputTokenEstimateUpper > result.InputTokenEstimateLower);
    }

    [Fact]
    public void FlashUsesItsVerifiedBeijingInputPriceWithoutReusingMaxOrAssumingACacheHit()
    {
        var request = Request() with { ModelId = QwenAiDefaults.FlashModelId };
        var result = SelectionCostEstimator.Estimate(new Store([Message("one", new string('课', 900))]), request);
        Assert.Equal(result.InputTokenEstimateLower * .8m / 1_000_000m, result.InputPriceLowerCny);
        Assert.Equal(result.InputTokenEstimateUpper * .8m / 1_000_000m, result.InputPriceUpperCny);
        Assert.Equal(new DateOnly(2026, 10, 28), result.PricingVerifiedOn);
        Assert.Equal("https://help.aliyun.com/zh/model-studio/qwen3-8-flash", result.PricingSourceUrl);
        Assert.Contains("qwen3.8-flash输入原价为0.8元", result.Details); Assert.DoesNotContain("输入原价为12元", result.Details);
        Assert.Contains("未含输出费用", result.Details); Assert.Contains("不预测缓存、免费额度或优惠抵扣", result.Details);
    }

    [Fact]
    public void FlashDialogueRecalculationKeepsFlashPricingWithoutReadingTheStoreAgain()
    {
        var store = new Store([Message("one", "完整材料")]);
        var request = Request() with { ModelId = QwenAiDefaults.FlashModelId };
        var original = SelectionCostEstimator.Estimate(store, request);
        var updated = SelectionCostEstimator.RecalculateDialogue(original, request with
        { Question = new string('问', 500), ConversationTurns = [new("之前的问题", new string('答', 600))] });
        Assert.Equal(1, store.Reads); Assert.True(updated.InputTokenEstimateUpper > original.InputTokenEstimateUpper);
        Assert.Equal(updated.InputTokenEstimateLower * .8m / 1_000_000m, updated.InputPriceLowerCny);
        Assert.Equal(updated.InputTokenEstimateUpper * .8m / 1_000_000m, updated.InputPriceUpperCny);
        Assert.Equal(original.PricingSourceUrl, updated.PricingSourceUrl); Assert.Equal(original.PricingVerifiedOn, updated.PricingVerifiedOn);
    }

    [Fact]
    public void EmptyFlashScopeHasZeroEstimatedInputRatherThanAnUnverifiedFreeQuotaClaim()
    {
        var result = SelectionCostEstimator.Estimate(new Store([]), Request() with { ModelId = QwenAiDefaults.FlashModelId });
        Assert.Equal(0m, result.InputPriceLowerCny); Assert.Equal(0m, result.InputPriceUpperCny); Assert.Equal(0, result.OriginalBatchCount);
        Assert.Equal(SelectionCostEstimator.QwenFlashPricingSourceUrl, result.PricingSourceUrl);
        Assert.Contains("不会因此调用模型", result.Details);
    }

    [Theory]
    [InlineData("Codex 订阅", "qwen3.8-max")]
    [InlineData("阿里云千问", "other-model")]
    [InlineData("未知服务", "qwen3.8-max")]
    [InlineData("Codex 订阅", "qwen3.8-flash")]
    [InlineData("阿里云千问", "qwen3.8-flash-latest")]
    public void UnverifiedModelOrProviderHasUnknownPriceRatherThanZero(string provider, string model)
    {
        var result = SelectionCostEstimator.Estimate(new Store([Message("one", "完整文本")]),
            Request() with { Provider = provider, ModelId = model });
        Assert.Equal(1, result.MessageCount);
        Assert.True(result.InputTokenEstimateLower > 0);
        Assert.Null(result.InputPriceLowerCny);
        Assert.Null(result.InputPriceUpperCny);
        Assert.Null(result.PricingSourceUrl);
        Assert.Null(result.PricingVerifiedOn);
        Assert.False(result.UsesLocalTextTokenizer);
    }

    [Theory]
    [InlineData("gpt-6.1-terra")]
    [InlineData("gpt-6.2-sol")]
    [InlineData("gpt-5.6-sol")]
    public void CodexPreviewCountsLocallyPackedTextWithShortCitations(string model)
    {
        var message = Message("one", "课程安排：周三 14:00，地点 A201。请查 https://example.com/课。🧪");
        var request = Request() with { Provider = MainWindowViewModel.CodexProvider, ModelId = model };
        var result = SelectionCostEstimator.Estimate(new Store([message]), request);
        var citation = new MessageSearchHit(message.MessageId, message.GroupId, message.GroupDisplayName,
            message.SenderDisplayName, message.ServerTimestampUtc, message.VisibleText).Citation;
        var original = new AiEvidence(message.MessageId, message.VisibleText, citation, AiSourceMetadataFactory.Create(message));
        var wire = CitationAliasTransport.Create(new AiRequest(model, string.Empty, [original]), () => "1a2b").WireRequest;
        var tokenizer = TiktokenTokenizer.CreateForEncoding("o200k_base");
        var expected = LocalAiRequestSizer.BuildMessages(wire).Sum(item => tokenizer.CountTokens(item.content));

        Assert.True(result.UsesLocalTextTokenizer);
        Assert.Equal(expected, result.InputTokenEstimateLower);
        Assert.Equal(expected, result.InputTokenEstimateUpper);
        Assert.Equal(1, result.OriginalBatchCount);
        Assert.Contains("o200k_base", result.Details);
        Assert.Contains("后续汇总", result.Details);
        Assert.Null(result.InputPriceUpperCny);
    }

    [Fact]
    public void CodexLocalCountsRecalculateDraftAndMemoryWithoutReadingArchivedTextAgain()
    {
        var store = new Store([Message("one", "原文内容，A201。")]);
        var request = Request() with { Provider = MainWindowViewModel.CodexProvider, ModelId = "gpt-6.1-terra" };
        var baseline = SelectionCostEstimator.Estimate(store, request);
        var changed = request with
        {
            Question = "报告里说了什么？",
            WorkspaceMemory = "课程安排",
            ConversationTurns = [new("报告在哪里？", "群公告里。")]
        };

        var cached = SelectionCostEstimator.RecalculateDialogue(baseline, changed);

        Assert.Equal(1, store.Reads);
        Assert.Equal(baseline.MaterialInputTokenEstimateLower, cached.MaterialInputTokenEstimateLower);
        Assert.True(cached.InputTokenEstimateLower > baseline.InputTokenEstimateLower);
        Assert.Equal(cached.InputTokenEstimateLower, cached.InputTokenEstimateUpper);
        Assert.Equal(SelectionCostEstimator.Estimate(new Store(store.Messages), changed), cached);
        Assert.Equal(baseline, SelectionCostEstimator.RecalculateDialogue(cached, request));
    }

    [Fact]
    public void EmptyScopeAndAttachmentOnlyScopeDoNotInventModelInput()
    {
        var empty = SelectionCostEstimator.Estimate(new Store([]), Request());
        var attachment = SelectionCostEstimator.Estimate(new Store([
            Message("image", "[图片]", kind: MessageElementKind.Image),
            Message("file", "[文件 合成.pdf]", kind: MessageElementKind.File)]), Request());
        Assert.Equal(0, empty.MessageCount);
        Assert.Equal(2, attachment.MessageCount);
        foreach (var result in new[] { empty, attachment })
        {
            Assert.Equal(0, result.InputTokenEstimateLower);
            Assert.Equal(0, result.InputTokenEstimateUpper);
            Assert.Equal(0m, result.InputPriceLowerCny);
            Assert.Equal(0m, result.InputPriceUpperCny);
            Assert.Equal(0, result.OriginalBatchCount);
            Assert.False(result.RequiresReduction);
        }
        Assert.Contains("正文未解析", attachment.Details);
    }

    [Fact]
    public void DraftAndHistoryCanBeRecalculatedUsingOnlyMaterialAggregatesWithoutReadingTheStoreAgain()
    {
        var store = new Store([Message("one", "完整原文，不能抽样")]);
        var request = Request();
        var material = SelectionCostEstimator.Estimate(store, request);
        var withDialogue = request with
        {
            Question = new string('问', 800),
            ConversationTurns = [new AiConversationTurn("上一轮问题", new string('答', 900))]
        };
        var updated = SelectionCostEstimator.RecalculateDialogue(material, withDialogue);
        var direct = SelectionCostEstimator.Estimate(new Store(store.Messages), withDialogue);
        Assert.Equal(1, store.Reads);
        Assert.Equal(material.MessageCount, updated.MessageCount);
        Assert.Equal(material.MaterialInputTokenEstimateLower, updated.MaterialInputTokenEstimateLower);
        Assert.Equal(material.MaterialInputTokenEstimateUpper, updated.MaterialInputTokenEstimateUpper);
        Assert.True(updated.InputTokenEstimateLower > material.InputTokenEstimateLower);
        Assert.True(updated.InputTokenEstimateUpper > material.InputTokenEstimateUpper);
        Assert.Equal(direct.InputTokenEstimateLower, updated.InputTokenEstimateLower);
        Assert.Equal(direct.InputTokenEstimateUpper, updated.InputTokenEstimateUpper);
        var restored = SelectionCostEstimator.RecalculateDialogue(updated, request);
        Assert.Equal(material.InputTokenEstimateLower, restored.InputTokenEstimateLower);
        Assert.Equal(material.InputTokenEstimateUpper, restored.InputTokenEstimateUpper);
    }

    [Fact]
    public void MaterialCacheReusesVerifiedAttachmentsAndRecomputesWhenTheirContentsOrScopeRevisionChanges()
    {
        var store = new Store([Message("one", "合成归档原文")]);
        var cache = new SelectionCostMaterialCache();
        var revision = 1L;
        var attachment = new AiEvidence($"attachment_{new string('A', 64)}_1", "合成附加正文", "用户附件 · 文件.txt");
        var request = Request() with { AttachmentEvidence = [attachment] };
        var first = cache.Estimate(store, request, () => revision);
        var editedQuestion = request with { Question = new string('问', 300), AttachmentEvidence = [attachment with { }] };

        var reused = cache.Estimate(store, editedQuestion, () => revision);
        Assert.Equal(1, store.Reads);
        Assert.Equal(1, reused.AttachmentUnitCount);
        Assert.Equal(first.MaterialInputTokenEstimateUpper, reused.MaterialInputTokenEstimateUpper);
        Assert.True(reused.InputTokenEstimateUpper > first.InputTokenEstimateUpper);

        var changedAttachment = editedQuestion with { AttachmentEvidence = [attachment with { Text = new string('文', 1000) }] };
        var updated = cache.Estimate(store, changedAttachment, () => revision);
        Assert.Equal(2, store.Reads);
        Assert.Equal(SelectionCostEstimator.Estimate(new Store(store.Messages), changedAttachment), updated);

        revision++;
        cache.Estimate(store, changedAttachment, () => revision);
        Assert.Equal(3, store.Reads);
    }

    [Fact]
    public void MaterialCacheCountsCurrentMemoryAndReusesItOnlyWhenThePackingInputsMatch()
    {
        var store = new Store([Message("one", "合成归档原文")]);
        var cache = new SelectionCostMaterialCache();
        var request = Request();
        var first = cache.Estimate(store, request, () => 1);
        var withWorkspace = request with { WorkspaceMemory = new string('课', 300) };
        var reused = cache.Estimate(store, withWorkspace, () => 1);
        Assert.Equal(1, store.Reads);
        Assert.True(reused.InputTokenEstimateUpper > first.InputTokenEstimateUpper);
        Assert.Equal(SelectionCostEstimator.Estimate(new Store(store.Messages), withWorkspace), reused);

        var withBindings = withWorkspace with { DynamicContextMemory = "user_group_note: 合成背景" };
        var bound = cache.Estimate(store, withBindings, () => 1);
        Assert.Equal(2, store.Reads);
        Assert.Equal(SelectionCostEstimator.Estimate(new Store(store.Messages), withBindings), bound);

        var largerMemory = withBindings with { DynamicContextMemory = withBindings.DynamicContextMemory + new string('背', 24_000) };
        var expanded = cache.Estimate(store, largerMemory, () => 1);
        Assert.Equal(3, store.Reads);
        Assert.True(expanded.InputTokenEstimateUpper > bound.InputTokenEstimateUpper);
        Assert.Equal(SelectionCostEstimator.Estimate(new Store(store.Messages), largerMemory), expanded);
    }

    [Fact]
    public void MaterialCacheCannotBeAppliedToAnotherScopeOrModel()
    {
        var material = SelectionCostEstimator.Estimate(new Store([Message("one", "原文")]), Request());
        Assert.Throws<ArgumentException>(() => SelectionCostEstimator.RecalculateDialogue(material,
            Request() with { ModelId = "other" }));
        Assert.Throws<ArgumentException>(() => SelectionCostEstimator.RecalculateDialogue(material,
            Request() with { Scope = new QueryScope(["group"], Start, Start.AddDays(2)) }));
        Assert.Throws<ArgumentException>(() => SelectionCostEstimator.RecalculateDialogue(material,
            Request() with { Provider = "Codex 订阅" }));
    }

    [Fact]
    public void LargeOriginalRangeHasMultipleInputBatchesAndExplicitlyExcludesUnknownReductionInput()
    {
        var text = new string('课', 60_000);
        var result = SelectionCostEstimator.Estimate(new Store(Enumerable.Range(0, 8)
            .Select(index => Message(index.ToString(), text)).ToArray()), Request());
        Assert.Equal(8, result.MessageCount);
        Assert.True(result.OriginalBatchCount > 1);
        Assert.True(result.RequiresReduction);
        Assert.Contains("后续汇总的输入尚未知，未计入此数", result.Details);
        Assert.True(result.InputTokenEstimateLower > 8 * 60_000L / 2);
    }

    [Fact]
    public void CancellationDuringReadAndAnArchiveResourceLimitNeverReturnAPartialEstimate()
    {
        using var cancelled = new CancellationTokenSource();
        var store = new Store([Message("one", "原文")], () => cancelled.Cancel());
        Assert.Throws<OperationCanceledException>(() => SelectionCostEstimator.Estimate(store, Request(), cancelled.Token));
        Assert.Equal(1, store.Reads);
        var limited = new Store([], () => throw new FullScopeReadLimitException());
        Assert.Throws<FullScopeReadLimitException>(() => SelectionCostEstimator.Estimate(limited, Request()));
        using var alreadyCancelled = new CancellationTokenSource();
        alreadyCancelled.Cancel();
        var unread = new Store([]);
        Assert.Throws<OperationCanceledException>(() => SelectionCostEstimator.Estimate(unread, Request(), alreadyCancelled.Token));
        Assert.Equal(0, unread.Reads);
    }

    [Fact]
    public void FallbackStoreAboveTheLocalTextLimitFailsRatherThanEstimatingItsFirstPortion()
    {
        var text = new string('课', 65_000);
        var messages = Enumerable.Range(0, 350).Select(index => Message(index.ToString(), text)).ToArray();
        var store = new ScopedStore(messages);
        Assert.Throws<FullScopeReadLimitException>(() => SelectionCostEstimator.Estimate(store, Request()));
        Assert.Equal(1, store.Reads);
    }

    [Fact]
    public void CharacterEstimateIsNotTheUtf8ProtectionAllowanceAndUnderstandsUnicodeScalars()
    {
        var chinese = SelectionCostEstimator.EstimateText(new string('课', 1000));
        var ascii = SelectionCostEstimator.EstimateText(new string('a', 1000));
        var emoji = SelectionCostEstimator.EstimateText(string.Concat(Enumerable.Repeat("🌸", 100)));
        Assert.Equal((500L, 1300L), chinese);
        Assert.Equal((200L, 500L), ascii);
        Assert.InRange(emoji.Lower, 70, 71);
        Assert.Equal(300L, emoji.Upper);
        Assert.True(chinese.Upper < 3000 + AiQuestionBudgetSettings.InputFramingReserve);
    }

    private static SelectionCostEstimateRequest Request() => new(
        new QueryScope(["group"], Start, Start.AddDays(1)), SelectionCostEstimator.QwenProvider,
        QwenAiDefaults.ModelId, string.Empty);

    private static CanonicalMessage Message(string id, string text, string group = "group",
        DateTimeOffset? at = null, DateTimeOffset? observed = null, MessageElementKind kind = MessageElementKind.Text)
    {
        var sent = at ?? Start.AddMinutes(1);
        return new CanonicalMessage(MessageIdentity.CreateStableNative(group, id), group, "合成群", "sender", "合成同学",
            sent, sent, observed ?? sent, [new MessageElement(0, kind, text)]);
    }

    private sealed class Store(IReadOnlyList<CanonicalMessage> messages, Action? onRead = null) : IFullScopeMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> Messages => messages;
        public int Reads { get; private set; }
        public IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope, CancellationToken cancellationToken = default)
        { Reads++; onRead?.Invoke(); return messages; }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Unscoped read forbidden");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => throw new InvalidOperationException("Full scope read required");
    }

    private sealed class ScopedStore(IReadOnlyList<CanonicalMessage> messages) : IMessageQueryStore
    {
        public int Reads { get; private set; }
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Unscoped read forbidden");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) { Reads++; return messages; }
    }
}
