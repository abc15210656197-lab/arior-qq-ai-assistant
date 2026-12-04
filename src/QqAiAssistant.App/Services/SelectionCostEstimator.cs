using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.ML.Tokenizers;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.ViewModels;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Services;

/// <summary>A local-only snapshot request. It grants no model access and never invokes synchronization.</summary>
public sealed record SelectionCostEstimateRequest(QueryScope Scope, string Provider, string ModelId,
    string Question, IReadOnlyList<AiConversationTurn>? ConversationTurns = null,
    IReadOnlyList<AiEvidence>? AttachmentEvidence = null)
{
    public string? WorkspaceMemory { get; init; }
    internal string? DynamicContextMemory { get; init; }
}

/// <summary>Local input preview using a reference tokenizer or a heuristic range, separate from request budgets.</summary>
public sealed record SelectionCostEstimate(int MessageCount, long InputTokenEstimateLower,
    long InputTokenEstimateUpper, decimal? InputPriceLowerCny, decimal? InputPriceUpperCny,
    string Details, bool RequiresReduction)
{
    public int OriginalBatchCount { get; init; }
    public int AttachmentUnitCount { get; init; }
    public string? PricingSourceUrl { get; init; }
    public DateOnly? PricingVerifiedOn { get; init; }
    public long MaterialInputTokenEstimateLower { get; init; }
    public long MaterialInputTokenEstimateUpper { get; init; }
    public bool UsesLocalTextTokenizer { get; init; }
    internal SelectionMaterialIdentity? MaterialIdentity { get; init; }
    public bool CanRecalculateDialogue => MaterialIdentity is not null;
    public long InputTokenEstimateMidpoint => InputTokenEstimateLower +
        (InputTokenEstimateUpper - InputTokenEstimateLower) / 2;
}

internal readonly record struct SelectionMaterialIdentity(string Provider, string ModelId, string ScopeHash,
    string? MaterialAttachmentHash, int FramingBytes, bool IncludeBackgroundBindings);

internal readonly record struct SelectionMaterialInputs(SelectionMaterialIdentity Identity, AiEvidence[] Attachments);

/// <summary>
/// Reads one complete local scope and estimates the original-input requests only. It has no client,
/// credentials, connection, write, authorization-generation or execution dependency.
/// </summary>
public static class SelectionCostEstimator
{
    public const string QwenProvider = "阿里云千问";
    public const string QwenPricingSourceUrl = "https://help.aliyun.com/zh/model-studio/qwen3-8-max";
    public static readonly DateOnly QwenPricingVerifiedOn = new(2026, 10, 26);
    public const decimal QwenUncachedInputCnyPerMillionTokens = 12m;
    public const string QwenFlashPricingSourceUrl = "https://help.aliyun.com/zh/model-studio/qwen3-8-flash";
    public static readonly DateOnly QwenFlashPricingVerifiedOn = new(2026, 10, 28);
    public const decimal QwenFlashUncachedInputCnyPerMillionTokens = .8m;
    private sealed record InputPricing(decimal Rate, string SourceUrl, DateOnly VerifiedOn, string Description);
    private static readonly InputPricing MaxInputPricing = new(QwenUncachedInputCnyPerMillionTokens, QwenPricingSourceUrl,
        QwenPricingVerifiedOn, "千问北京qwen3.8-max输入原价为12元/百万token，核对日2026-10-26。");
    private static readonly InputPricing FlashInputPricing = new(QwenFlashUncachedInputCnyPerMillionTokens, QwenFlashPricingSourceUrl,
        QwenFlashPricingVerifiedOn, "千问北京qwen3.8-flash输入原价为0.8元/百万token，核对日2026-10-28。");

    public static SelectionCostEstimate Estimate(IMessageQueryStore store,
        SelectionCostEstimateRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        return Estimate(store, request, CaptureMaterialInputs(request, token), token);
    }

    internal static SelectionMaterialInputs CaptureMaterialInputs(SelectionCostEstimateRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Scope);
        token.ThrowIfCancellationRequested();
        var attachments = FullReadPlanner.CaptureAttachmentEvidence(request.AttachmentEvidence);
        var modelId = request.ModelId ?? string.Empty;
        var baseline = new AiRequest(modelId, string.Empty, [])
        {
            WorkspaceMemory = request.WorkspaceMemory,
            DynamicContextMemory = request.DynamicContextMemory
        };
        // Memory affects packing through the framing budget and group bindings.
        // Its current text is counted separately with the dialogue, even on a cache hit.
        var framingBytes = Math.Max(LocalAiRequestSizer.GetInputUtf8ByteUpperBound(baseline),
            FullReadPlanner.StableMaterialFramingReserveBytes);
        var identity = new SelectionMaterialIdentity(request.Provider, modelId, ScopeHash(request.Scope),
            AttachmentHash(attachments, token), framingBytes, BackgroundGroupBindingTransport.NeedsBindings(request.DynamicContextMemory));
        return new(identity, attachments);
    }

    internal static SelectionCostEstimate Estimate(IMessageQueryStore store, SelectionCostEstimateRequest request,
        SelectionMaterialInputs material, CancellationToken token)
    {
        var question = (request.Question ?? string.Empty).Trim();
        if (question.Length > LocalAiEvidenceBuilder.MaximumQuestionCharacters)
            throw new ArgumentException($"问题最多{LocalAiEvidenceBuilder.MaximumQuestionCharacters}个字符。", nameof(request));
        var attachments = material.Attachments;
        var candidates = store is IFullScopeMessageQueryStore full
            ? full.ReadFullScope(request.Scope, token) : store.SnapshotMessages(request.Scope);
        var unique = new Dictionary<string, CanonicalMessage>(StringComparer.Ordinal);
        long originalTextBytes = 0;
        foreach (var message in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (!request.Scope.Contains(message.GroupId, message.ServerTimestampUtc)) continue;
            if (unique.TryGetValue(message.MessageId, out var previous) &&
                message.LastObservedAtUtc <= previous.LastObservedAtUtc) continue;
            if (previous is not null) originalTextBytes -= Encoding.UTF8.GetByteCount(previous.VisibleText);
            originalTextBytes = checked(originalTextBytes + Encoding.UTF8.GetByteCount(message.VisibleText));
            unique[message.MessageId] = message;
            if (unique.Count > FullReadPlanner.MaximumFullReadMessages ||
                originalTextBytes > FullReadPlanner.MaximumFullReadTextBytes)
                throw new FullScopeReadLimitException();
        }
        foreach (var attachment in attachments)
        {
            token.ThrowIfCancellationRequested();
            if (unique.ContainsKey(attachment.MessageId))
                throw new LocalAiException("full_read_invalid_attachment", "附件标识与消息原文冲突，请重新选择附件。");
        }
        token.ThrowIfCancellationRequested();
        var isQwen = request.Provider == QwenProvider;
        var usesLocalTextTokenizer = UsesLocalTextTokenizer(request);
        var pricing = GetInputPricing(request.Provider, request.ModelId);
        var readable = unique.Values.Any(message => message.Elements.Any(element => element.Kind is
            MessageElementKind.Text or MessageElementKind.Link or MessageElementKind.Mention or MessageElementKind.ReplyReference));
        if (attachments.Length == 0 && (unique.Count == 0 || !readable))
            return Result(0, 0, 0, unique.Count == 0
                ? "当前所选时段没有本地归档消息；不会因此调用模型。"
                : "所选消息只有图片、附件等占位，正文未解析。本次可估算文字为零，视觉和待解析附件的用量需在准备后确定。");

        var unavailable = store is IMessageContentAvailabilityStore availability
            ? availability.GetMessagesWithUnavailableSourceContent(request.Scope, token)
            : new HashSet<string>(StringComparer.Ordinal);
        var budget = isQwen ? QwenAiDefaults.InputByteBudget : FullReadPlanner.DefaultInputByteBudget;
        var baselineSize = material.Identity.FramingBytes;
        var currentSize = baselineSize + CompactEvidenceTransport.HeaderReserveBytes;
        var includeBackgroundBindings = material.Identity.IncludeBackgroundBindings;
        // The library shares the vocabulary. Keep its text-fragment cache scoped to one estimate.
        var tokenizer = usesLocalTextTokenizer ? TiktokenTokenizer.CreateForEncoding("o200k_base") : null;
        var baseline = new AiRequest(request.ModelId ?? string.Empty, string.Empty, []);
        // Activate the wire's group bindings without adding private memory to
        // material accounting. Its fixed framing is subtracted below.
        var bindingBaseline = baseline with { DynamicContextMemory = includeBackgroundBindings ? "user_group_note" : null };
        var bindingFraming = includeBackgroundBindings
            ? EstimateWire(BuildWire(bindingBaseline), token, tokenizer) : default;
        var ordinaryFraming = includeBackgroundBindings
            ? EstimateWire(BuildWire(baseline), token, tokenizer) : default;
        var packing = new CompactEvidenceTransport.PackingSizer(includeBackgroundBindings);
        var current = new List<AiEvidence>();
        var currentIds = new HashSet<string>(StringComparer.Ordinal);
        var batches = 0;
        long lower = 0;
        long upper = 0;
        foreach (var message in FullReadPlanner.ReadingOrder(unique.Values))
        {
            token.ThrowIfCancellationRequested();
            var text = message.VisibleText;
            var citation = new MessageSearchHit(message.MessageId, message.GroupId, message.GroupDisplayName,
                message.SenderDisplayName, message.ServerTimestampUtc, text).Citation;
            if (unavailable.Contains(message.MessageId))
                citation = citation[..^(message.MessageId.Length + 1)] +
                    "【历史留存；曾遇来源内容缺失或冲突，当前内容不确定】 | " + message.MessageId + "]";
            var original = new AiEvidence(message.MessageId, text, citation, AiSourceMetadataFactory.Create(message));
            AddOriginal(original);
        }
        foreach (var attachment in attachments)
        {
            token.ThrowIfCancellationRequested();
            AddOriginal(attachment);
        }
        Flush();
        token.ThrowIfCancellationRequested();
        var materialResult = Result(lower, upper, batches, usesLocalTextTokenizer
            ? "按 o200k_base 在本机分词，覆盖完整本地选区的消息、已读取的附件文字、来源标记、当前问题、保留的追问和记忆。" +
              "数字随实际路由、分批与模型编码而变化。图片、待解析或补查的材料、额外请求开销、后续汇总及输出另计。"
            : "仅本机估算：按完整选区的压缩材料、系统说明、当前问题、保留的追问、记忆文档与动态背景（如有）及分段提示计算经验区间；" +
              (attachments.Length > 0 ? $"另含{attachments.Length}个附件文字单元，已按完整文字、来源标签和分段包装计入输入估算。" : "") +
              "未调用模型或补查。该区间只估算首轮原文读取，不是精确分词，也不是UTF-8字节保护量。" +
              (batches > 1 ? "原文预计分多段；后续汇总的输入尚未知，未计入此数。" : "") +
              "未含输出费用；按未命中的输入原价估算，不预测缓存、免费额度或优惠抵扣。" +
              (pricing?.Description ?? "当前入口或模型没有已核实的适用按量价格，因此费用显示未知。"));
        return RecalculateDialogue(materialResult, request, material.Identity, token, tokenizer);

        void AddOriginal(AiEvidence original)
        {
            var text = original.Text;
            var offset = 0;
            while (offset < text.Length)
            {
                token.ThrowIfCancellationRequested();
                if (currentIds.Contains(original.MessageId)) Flush();
                var remaining = original with { Text = text[offset..] };
                var entryBytes = packing.Measure(remaining);
                if (Fits(entryBytes))
                {
                    Add(remaining, entryBytes);
                    offset = text.Length;
                    continue;
                }
                if (current.Count != 0) { Flush(); continue; }
                var length = LargestPrefix(remaining);
                if (length == 0) throw new FullScopeReadLimitException();
                var part = remaining with { Text = remaining.Text[..length] };
                Add(part, packing.Measure(part));
                offset += length;
                Flush();
            }
        }

        SelectionCostEstimate Result(long lo, long hi, int count, string detail) =>
            new(unique.Count, lo, hi, Price(lo, pricing), Price(hi, pricing), detail, count > 1)
            {
                OriginalBatchCount = count,
                AttachmentUnitCount = attachments.Length,
                PricingSourceUrl = pricing?.SourceUrl,
                PricingVerifiedOn = pricing?.VerifiedOn,
                MaterialInputTokenEstimateLower = lo,
                MaterialInputTokenEstimateUpper = hi,
                UsesLocalTextTokenizer = usesLocalTextTokenizer,
                MaterialIdentity = material.Identity
            };

        bool Fits(int additional) => (long)currentSize + additional + (current.Count == 0 ? 0 : 1) <=
            budget - FullReadPlanner.InstructionReserveBytes;
        void Add(AiEvidence item, int size)
        {
            currentSize = checked(currentSize + size + (current.Count == 0 ? 0 : 1));
            current.Add(item); currentIds.Add(item.MessageId); packing.Accept(item);
        }
        int LargestPrefix(AiEvidence evidence)
        {
            var lo = 0; var hi = evidence.Text.Length;
            while (lo < hi)
            {
                token.ThrowIfCancellationRequested();
                var candidate = lo + (hi - lo + 1) / 2;
                var length = candidate;
                if (length < evidence.Text.Length && char.IsHighSurrogate(evidence.Text[length - 1]) &&
                    char.IsLowSurrogate(evidence.Text[length])) length--;
                if (Fits(packing.Measure(evidence with { Text = evidence.Text[..length] }))) lo = candidate;
                else hi = candidate - 1;
            }
            if (lo < evidence.Text.Length && lo > 0 && char.IsHighSurrogate(evidence.Text[lo - 1]) &&
                char.IsLowSurrogate(evidence.Text[lo])) lo--;
            return lo;
        }
        void Flush()
        {
            if (current.Count == 0) return;
            token.ThrowIfCancellationRequested();
            var estimate = EstimateWire(BuildWire(bindingBaseline with { Evidence = current.AsReadOnly() }), token, tokenizer);
            lower = checked(lower + estimate.Lower - bindingFraming.Lower + ordinaryFraming.Lower);
            upper = checked(upper + estimate.Upper - bindingFraming.Upper + ordinaryFraming.Upper);
            if (tokenizer is null)
            {
                // Preserve the heuristic allowance for question-dependent reading/presentation instructions.
                lower = checked(lower + 250);
                upper = checked(upper + 700);
            }
            batches++;
            current = []; currentIds.Clear(); packing = new(includeBackgroundBindings);
            currentSize = baselineSize + CompactEvidenceTransport.HeaderReserveBytes;
        }
        IReadOnlyList<LocalAiRequestSizer.AiWireMessage> BuildWire(AiRequest requestToMeasure)
        {
            if (!isQwen && tokenizer is null) return LocalAiRequestSizer.BuildMessages(requestToMeasure);
            var nonce = isQwen ? 0 : 0x1a2b;
            var aliases = CitationAliasTransport.Create(requestToMeasure,
                () => (nonce++).ToString(isQwen ? "x12" : "x4", CultureInfo.InvariantCulture));
            return isQwen ? QwenWireCachePolicy.BuildMessages(aliases.WireRequest) :
                LocalAiRequestSizer.BuildMessages(aliases.WireRequest);
        }
    }

    /// <summary>Reuses only aggregate material counts; it retains no archived plaintext and performs no store read.</summary>
    public static SelectionCostEstimate RecalculateDialogue(SelectionCostEstimate material,
        SelectionCostEstimateRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(material);
        return RecalculateDialogue(material, request, CaptureMaterialInputs(request, token).Identity, token);
    }

    internal static SelectionCostEstimate RecalculateDialogue(SelectionCostEstimate material,
        SelectionCostEstimateRequest request, SelectionMaterialIdentity identity, CancellationToken token,
        TiktokenTokenizer? tokenizer = null)
    {
        token.ThrowIfCancellationRequested();
        if (material.MaterialIdentity != identity)
            throw new ArgumentException("预估材料与当前会话、时段或模型不一致，需要重新读取本地范围。", nameof(material));
        var question = (request.Question ?? string.Empty).Trim();
        if (question.Length > LocalAiEvidenceBuilder.MaximumQuestionCharacters)
            throw new ArgumentException($"问题最多{LocalAiEvidenceBuilder.MaximumQuestionCharacters}个字符。", nameof(request));
        var context = LocalAiRequestSizer.CaptureConversationTurns(request.ConversationTurns);
        long lower = material.MaterialInputTokenEstimateLower;
        long upper = material.MaterialInputTokenEstimateUpper;
        if (material.OriginalBatchCount != 0)
        {
            if (tokenizer is null && material.UsesLocalTextTokenizer)
                tokenizer = TiktokenTokenizer.CreateForEncoding("o200k_base");
            var empty = new AiRequest(request.ModelId ?? string.Empty, string.Empty, []);
            var dialogue = empty with { Question = question, ConversationTurns = context, WorkspaceMemory = request.WorkspaceMemory,
                DynamicContextMemory = request.DynamicContextMemory };
            var isQwen = request.Provider == QwenProvider;
            var emptyWire = isQwen ? QwenWireCachePolicy.BuildMessages(empty) : LocalAiRequestSizer.BuildMessages(empty);
            var dialogueWire = isQwen ? QwenWireCachePolicy.BuildMessages(dialogue) : LocalAiRequestSizer.BuildMessages(dialogue);
            var initial = EstimateWire(emptyWire, token, tokenizer);
            var updated = EstimateWire(dialogueWire, token, tokenizer);
            lower = checked(lower + Math.Max(0, updated.Lower - initial.Lower) * material.OriginalBatchCount);
            upper = checked(upper + Math.Max(0, updated.Upper - initial.Upper) * material.OriginalBatchCount);
        }
        var pricing = GetInputPricing(request.Provider, request.ModelId);
        return material with
        {
            InputTokenEstimateLower = lower,
            InputTokenEstimateUpper = upper,
            InputPriceLowerCny = Price(lower, pricing),
            InputPriceUpperCny = Price(upper, pricing)
        };
    }

    private static string? AttachmentHash(IReadOnlyList<AiEvidence> attachments, CancellationToken token)
    {
        if (attachments.Count == 0) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var item in attachments)
        {
            token.ThrowIfCancellationRequested();
            Append(item.MessageId);
            Append(item.Text);
            Append(item.SourceLabel);
            if (item.Metadata is { } metadata)
            {
                Append(metadata.GroupId);
                Append(metadata.GroupDisplayName);
                Append(metadata.SenderDisplayName);
                Append(metadata.ServerTimestampUtc.ToString("O", CultureInfo.InvariantCulture));
            }
            else { Append(null); Append(null); Append(null); Append(null); }
            hash.AppendData(BitConverter.GetBytes(item.ReplyToMessageIds.Count));
            foreach (var replyId in item.ReplyToMessageIds) Append(replyId);
        }
        return Convert.ToHexString(hash.GetHashAndReset());

        void Append(string? value)
        {
            if (value is null)
            {
                hash.AppendData(BitConverter.GetBytes(-1));
                return;
            }
            var bytes = Encoding.UTF8.GetBytes(value);
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }
    }

    private static (long Lower, long Upper) EstimateWire(
        IReadOnlyList<LocalAiRequestSizer.AiWireMessage> messages, CancellationToken token, TiktokenTokenizer? tokenizer)
    {
        long lower = 0; long upper = 0;
        foreach (var message in messages)
        {
            token.ThrowIfCancellationRequested();
            if (tokenizer is not null)
            {
                var count = tokenizer.CountTokens(message.content);
                lower = checked(lower + count);
                upper = checked(upper + count);
                continue;
            }
            var range = EstimateText(message.content, token);
            lower = checked(lower + range.Lower + 4);
            upper = checked(upper + range.Upper + 12);
        }
        return (lower, upper);
    }

    private static bool UsesLocalTextTokenizer(SelectionCostEstimateRequest request) =>
        request.Provider == MainWindowViewModel.CodexProvider &&
        (request.ModelId is "gpt-5" or "gpt-6" || request.ModelId is { } model &&
            (model.StartsWith("gpt-5.", StringComparison.OrdinalIgnoreCase) ||
             model.StartsWith("gpt-5-", StringComparison.OrdinalIgnoreCase) ||
             model.StartsWith("gpt-6.", StringComparison.OrdinalIgnoreCase) ||
             model.StartsWith("gpt-6-", StringComparison.OrdinalIgnoreCase)));

    private static string ScopeHash(QueryScope scope) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            groups = scope.GroupIds.Order(StringComparer.Ordinal),
            start = scope.StartUtcInclusive.UtcTicks, end = scope.EndUtcExclusive.UtcTicks
        }))));

    internal static (long Lower, long Upper) EstimateText(string text, CancellationToken token = default)
    {
        double lower = 0; double upper = 0;
        var asciiRun = 0;
        var steps = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if ((steps++ & 4095) == 0) token.ThrowIfCancellationRequested();
            if (rune.IsAscii && char.IsLetterOrDigit((char)rune.Value)) { asciiRun++; continue; }
            FlushAscii();
            if (Rune.IsWhiteSpace(rune)) { lower += .1; upper += 1; }
            else if (rune.IsAscii) { lower += .3; upper += 1; }
            else if (IsCjk(rune.Value)) { lower += .5; upper += 1.3; }
            else if (rune.Value is >= 0x3000 and <= 0x30ff or >= 0xac00 and <= 0xd7af)
                { lower += .6; upper += 2; }
            else { lower += .7; upper += 3; }
        }
        FlushAscii();
        token.ThrowIfCancellationRequested();
        return ((long)Math.Ceiling(lower), (long)Math.Ceiling(upper));

        void FlushAscii()
        {
            if (asciiRun == 0) return;
            lower += Math.Ceiling(asciiRun / 5d);
            upper += Math.Ceiling(asciiRun / 2d);
            asciiRun = 0;
        }
    }

    private static bool IsCjk(int value) => value is >= 0x3400 and <= 0x4dbf or >= 0x4e00 and <= 0x9fff
        or >= 0xf900 and <= 0xfaff or >= 0x20000 and <= 0x323af;
    private static InputPricing? GetInputPricing(string provider, string? model) => provider != QwenProvider ? null : model switch
    { QwenAiDefaults.ModelId => MaxInputPricing, QwenAiDefaults.FlashModelId => FlashInputPricing, _ => null };
    private static decimal? Price(long tokens, InputPricing? pricing) => pricing is null ? null : tokens * pricing.Rate / 1_000_000m;
}
