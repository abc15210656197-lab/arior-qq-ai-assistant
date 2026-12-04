using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Services;

public sealed record FullReadBatch(int Index, IReadOnlyList<AiEvidence> Evidence, int MessageCount)
{
    internal long? EstimatedInputTokens { get; init; }
    internal long EstimatedWireUtf8Bytes { get; init; }
    internal long ImageBytes { get; init; }
    internal FullReadCutReason CutReason { get; init; }
    internal bool HasAttachedMaterial { get; init; }
}

[Flags]
internal enum FullReadCutReason
{
    EndOfMaterials = 0,
    TextWireBytes = 1,
    InputTokens = 2,
    EvidenceFragment = 8
}

public sealed class FullReadPlan
{
    private readonly ActiveQueryScopeManager _scopeManager;

    internal FullReadPlan(ActiveQueryScopeManager scopeManager, Guid generation, string question,
        int messageCount, int textMessageCount, IReadOnlyList<FullReadBatch> batches,
        IReadOnlyDictionary<string, AiEvidence> sources, string notice,
        IReadOnlyList<AiConversationTurn>? conversationTurns = null, int attachmentUnitCount = 0, string background = "",
        string? workspaceMemory = null, string? dynamicContextMemory = null)
    {
        _scopeManager = scopeManager;
        Background = background;
        ScopeGeneration = generation;
        Question = question;
        MessageCount = messageCount;
        TextMessageCount = textMessageCount;
        AttachmentUnitCount = attachmentUnitCount;
        Batches = batches;
        Sources = sources;
        Notice = notice;
        ConversationTurns = conversationTurns ?? [];
        WorkspaceMemory = workspaceMemory;
        DynamicContextMemory = dynamicContextMemory;
    }

    public Guid ScopeGeneration { get; }
    public string Question { get; }
    internal bool QuestionAfterMaterial { get; init; }
    /// <summary>Locally generated question time, reading range, selection counts and calendar; empty in old plans.</summary>
    public string Background { get; }
    public int MessageCount { get; }
    internal IReadOnlySet<string> OriginalMessageIds { get; init; } = System.Collections.Frozen.FrozenSet<string>.Empty;
    public int TextMessageCount { get; }
    public int AttachmentUnitCount { get; }
    public int EvidenceUnitCount => MessageCount + AttachmentUnitCount;
    public IReadOnlyList<FullReadBatch> Batches { get; }
    public IReadOnlyDictionary<string, AiEvidence> Sources { get; }
    public string Notice { get; }
    public IReadOnlyList<AiConversationTurn> ConversationTurns { get; }
    internal string? WorkspaceMemory { get; }
    internal string? DynamicContextMemory { get; }
    internal IReadOnlyDictionary<string, string>? GroupBackgroundScope { get; init; }
    public void EnsureScopeStillActive() => _scopeManager.GetActive(ScopeGeneration);
}

/// <summary>Reads every authorized archived message and packs every visible character without keyword sampling.</summary>
public sealed class FullReadPlanner
{
    public const int InstructionReserveBytes = 16_000;
    /// <summary>Whole-request byte budget for the approved 1M-window GPT models; Qwen uses QwenAiDefaults.InputByteBudget.</summary>
    public const int DefaultInputByteBudget = 860_000;
    public const int MaximumFullReadMessages = 100_000;
    public const long MaximumFullReadTextBytes = 64L * 1024 * 1024;
    internal const int SliceOverlapCharacters = 500;
    private const int RecentOverlapMessages = 12;
    private const int RecentOverlapCharacters = 3_000;
    private readonly ActiveQueryScopeManager _scopeManager;
    private readonly IMessageQueryStore _store;
    private readonly string _recipient;
    private readonly bool _stableMaterialPacking;
    private readonly TimeProvider _timeProvider;
    private readonly ILocalAiVisualBudget? _visualBudget;
    private readonly ILocalAiTokenBudget? _tokenBudget;
    private readonly string? _tokenBudgetModelId;
    public const int StableMaterialFramingReserveBytes = 64 * 1024;
    private readonly record struct PackingEntry(AiEvidence Evidence, long ImageBytes, long ImageTokens)
    {
        // Direct picture inputs have a short source-number mapping row in the text prompt.
        public int ImageMappingBytes => ImageBytes > 0 ? 64 : 0;
        public int ImageMappingTokens => ImageBytes > 0 ? 32 : 0;
    }

    public FullReadPlanner(ActiveQueryScopeManager scopeManager, IMessageQueryStore store,
        int inputByteBudget = DefaultInputByteBudget, string recipient = "OpenAI", bool stableMaterialPacking = false,
        TimeProvider? timeProvider = null)
        : this(scopeManager, store, inputByteBudget, recipient, stableMaterialPacking, timeProvider, visualBudget: null,
            tokenBudget: null, tokenBudgetModelId: null)
    {
    }

    private FullReadPlanner(ActiveQueryScopeManager scopeManager, IMessageQueryStore store,
        int inputByteBudget, string recipient, bool stableMaterialPacking, TimeProvider? timeProvider,
        ILocalAiVisualBudget? visualBudget,
        ILocalAiTokenBudget? tokenBudget, string? tokenBudgetModelId)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _scopeManager = scopeManager ?? throw new ArgumentNullException(nameof(scopeManager));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        if (inputByteBudget <= InstructionReserveBytes || inputByteBudget > LocalAiRequestSizer.MaximumInputUtf8Bytes)
            throw new ArgumentOutOfRangeException(nameof(inputByteBudget));
        InputByteBudget = inputByteBudget;
        if (stableMaterialPacking && inputByteBudget <= StableMaterialFramingReserveBytes + InstructionReserveBytes + 1024)
            throw new ArgumentOutOfRangeException(nameof(inputByteBudget));
        _stableMaterialPacking = stableMaterialPacking;
        _visualBudget = visualBudget;
        _tokenBudget = tokenBudget;
        _tokenBudgetModelId = tokenBudgetModelId;
        _recipient = recipient is "OpenAI" or "阿里云千问" ? recipient : throw new ArgumentException("Unknown data recipient.", nameof(recipient));
    }

    public int InputByteBudget { get; }

    // Pure operation counts only. Internal synthetic-test seam; never receives content or identities.
    internal Action<long, long>? ObserveWorkForTests { get; set; }

    public FullReadPlanner ForProvider(int inputByteBudget, string recipient, bool stableMaterialPacking = false) =>
        new(_scopeManager, _store, inputByteBudget, recipient, stableMaterialPacking, _timeProvider, visualBudget: null,
            tokenBudget: null, tokenBudgetModelId: null);

    /// <summary>
    /// The same planner packing to a smaller whole-request budget, for a client whose request carries
    /// more than the generic sizer counts. Never raises the budget; never below what packing needs.
    /// </summary>
    internal FullReadPlanner WithInputByteBudget(int inputByteBudget)
    {
        var minimum = InstructionReserveBytes + 1 + (_stableMaterialPacking ? StableMaterialFramingReserveBytes + 1024 : 0);
        var budget = Math.Max(minimum, inputByteBudget);
        return budget >= InputByteBudget ? this :
            new(_scopeManager, _store, budget, _recipient, _stableMaterialPacking, _timeProvider, _visualBudget,
                _tokenBudget, _tokenBudgetModelId) { ObserveWorkForTests = ObserveWorkForTests };
    }

    internal FullReadPlanner WithVisualBudget(ILocalAiVisualBudget? visualBudget) =>
        ReferenceEquals(_visualBudget, visualBudget) ? this :
            new(_scopeManager, _store, InputByteBudget, _recipient, _stableMaterialPacking, _timeProvider, visualBudget,
                _tokenBudget, _tokenBudgetModelId) { ObserveWorkForTests = ObserveWorkForTests };

    internal FullReadPlanner WithTokenBudget(ILocalAiTokenBudget? tokenBudget, string? modelId = null) =>
        ReferenceEquals(_tokenBudget, tokenBudget) &&
        string.Equals(_tokenBudgetModelId, modelId, StringComparison.Ordinal)
            ? this
            : new(_scopeManager, _store, InputByteBudget, _recipient, _stableMaterialPacking, _timeProvider, _visualBudget,
                tokenBudget, modelId) { ObserveWorkForTests = ObserveWorkForTests };

    public FullReadPlan Build(Guid generation, string question, CancellationToken token = default,
        IReadOnlyList<AiConversationTurn>? conversationTurns = null,
        IReadOnlyList<AiEvidence>? attachmentEvidence = null, string? workspaceMemory = null, string? dynamicContextMemory = null,
        bool questionAfterMaterial = false) => BuildCoreAsync(generation, question, token, conversationTurns,
            attachmentEvidence, workspaceMemory, dynamicContextMemory, questionAfterMaterial).GetAwaiter().GetResult();

    internal Task<FullReadPlan> BuildStreamingAsync(Guid generation, string question,
        Func<AiEvidence, CancellationToken, IAsyncEnumerable<AiEvidence>> prepareForMessage,
        Func<FullReadPlan, FullReadBatch, CancellationToken, ValueTask> emitBatch,
        CancellationToken token = default, IReadOnlyList<AiConversationTurn>? conversationTurns = null,
        IReadOnlyList<AiEvidence>? attachmentEvidence = null, string? workspaceMemory = null, string? dynamicContextMemory = null,
        bool questionAfterMaterial = false, Func<CancellationToken, IAsyncEnumerable<AiEvidence>>? prepareIndependentAttachments = null,
        Func<IReadOnlyList<AiEvidence>, CancellationToken, IAsyncDisposable>? beginMediaPrefetch = null,
        DateTimeOffset? questionTime = null, Action? onPreparingBatches = null, Action<int>? onScopeKnown = null)
    {
        ArgumentNullException.ThrowIfNull(prepareForMessage);
        ArgumentNullException.ThrowIfNull(emitBatch);
        return BuildCoreAsync(generation, question, token, conversationTurns,
            attachmentEvidence, workspaceMemory, dynamicContextMemory, questionAfterMaterial,
            prepareForMessage, emitBatch, prepareIndependentAttachments, beginMediaPrefetch, questionTime, onPreparingBatches, onScopeKnown);
    }

    private async Task<FullReadPlan> BuildCoreAsync(Guid generation, string question, CancellationToken token,
        IReadOnlyList<AiConversationTurn>? conversationTurns, IReadOnlyList<AiEvidence>? attachmentEvidence,
        string? workspaceMemory, string? dynamicContextMemory, bool questionAfterMaterial,
        Func<AiEvidence, CancellationToken, IAsyncEnumerable<AiEvidence>>? prepareForMessage = null,
        Func<FullReadPlan, FullReadBatch, CancellationToken, ValueTask>? emitBatch = null,
        Func<CancellationToken, IAsyncEnumerable<AiEvidence>>? prepareIndependentAttachments = null,
        Func<IReadOnlyList<AiEvidence>, CancellationToken, IAsyncDisposable>? beginMediaPrefetch = null,
        DateTimeOffset? questionTime = null, Action? onPreparingBatches = null, Action<int>? onScopeKnown = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        if (question.Length > LocalAiEvidenceBuilder.MaximumQuestionCharacters)
            throw new ArgumentException($"问题最多{LocalAiEvidenceBuilder.MaximumQuestionCharacters}个字符。", nameof(question));
        Check(generation, token);
        var attachments = CaptureAttachmentEvidence(attachmentEvidence);
        var scope = _scopeManager.GetActive(generation).Scope;
        IReadOnlyList<CanonicalMessage> candidates;
        try
        {
            candidates = _store is IFullScopeMessageQueryStore full
                ? full.ReadFullScope(scope, token)
                : _store.SnapshotMessages(scope);
        }
        catch (FullScopeReadLimitException)
        {
            Check(generation, token);
            throw ResourceLimit();
        }
        Check(generation, token);
        var unique = new Dictionary<string, CanonicalMessage>(StringComparer.Ordinal);
        long bytes = 0;
        foreach (var message in candidates)
        {
            Check(generation, token);
            if (!scope.Contains(message.GroupId, message.ServerTimestampUtc)) continue;
            if (!unique.TryGetValue(message.MessageId, out var previous) ||
                message.LastObservedAtUtc > previous.LastObservedAtUtc)
            {
                if (previous is not null) bytes -= Encoding.UTF8.GetByteCount(previous.VisibleText);
                bytes += Encoding.UTF8.GetByteCount(message.VisibleText);
                unique[message.MessageId] = message;
            }
            if (unique.Count > MaximumFullReadMessages || bytes > MaximumFullReadTextBytes)
                throw ResourceLimit();
        }

        foreach (var attachment in attachments)
        {
            Check(generation, token);
            if (unique.ContainsKey(attachment.MessageId)) throw InvalidAttachment();
        }

        Check(generation, token);
        var originalMessageIds = unique.Keys.ToHashSet(StringComparer.Ordinal);
        onScopeKnown?.Invoke(unique.Count);
        // Filter dynamic context memory to only groups actually selected/present in this scope while preserving
        // global personal context (global knowledge cards, timetable, manual items, mentions).
        var activeGroupIds = unique.Count > 0
            ? unique.Values.Select(message => message.GroupId).Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.Ordinal)
            : scope.GroupIds;
        dynamicContextMemory = DynamicContextMemoryFilter.FilterForGroups(dynamicContextMemory, activeGroupIds);
        var unavailableSourceIds = _store is IMessageContentAvailabilityStore availability
            ? availability.GetMessagesWithUnavailableSourceContent(scope, token)
            : new HashSet<string>(StringComparer.Ordinal);
        Check(generation, token);
        var unavailableCount = unique.Keys.Count(unavailableSourceIds.Contains);
        var replyTargets = ScopedReplyEvidence.Resolve(unique, scope, _store, () => Check(generation, token));
        IDictionary<string, AiEvidence> sources = emitBatch is null
            ? new Dictionary<string, AiEvidence>(StringComparer.Ordinal)
            : new ConcurrentDictionary<string, AiEvidence>(StringComparer.Ordinal);
        var readOnlySources = new ReadOnlyDictionary<string, AiEvidence>(sources);
        var attachmentUnitCount = attachments.Length;
        var batches = new List<FullReadBatch>();
        var current = new List<AiEvidence>();
        var currentIds = new HashSet<string>(StringComparer.Ordinal);
        var earlierIds = new HashSet<string>(StringComparer.Ordinal);
        var overlap = new Dictionary<string, AiEvidence>(StringComparer.Ordinal);
        IReadOnlyList<AiEvidence> previousBatch = [];
        long membershipProbes = 0;
        long sizingOperations = 0;
        var textCount = 0;
        var trimmedQuestion = question.Trim();
        var background = QuestionBackground.Build(questionTime ?? _timeProvider.GetUtcNow(), scope, unique.Values);
        var backgroundScope = activeGroupIds.ToDictionary(id => id, _ => "", StringComparer.Ordinal);
        foreach (var message in unique.Values.DistinctBy(message => message.GroupId, StringComparer.Ordinal))
            backgroundScope[message.GroupId] = message.GroupDisplayName;
        var activeTokenBudget = _tokenBudget is not null && !string.IsNullOrWhiteSpace(_tokenBudgetModelId)
            ? _tokenBudget.GetPlanningInputTokenBudget(_tokenBudgetModelId)
            : 0;
        var useCalibratedTokens = activeTokenBudget > 0 && _tokenBudget!.UsesCalibratedFullReadEstimate(_tokenBudgetModelId!);
        var activeByteBudget = activeTokenBudget > 0
            ? _tokenBudget!.GetMaxWireUtf8Bytes(_tokenBudgetModelId!)
            : (long)InputByteBudget;
        var conversationFitBudget = (int)Math.Min(int.MaxValue, Math.Max(0L, activeByteBudget - InstructionReserveBytes - 1024));
        // Plan with the exact retained dialogue framing. A small evidence reserve
        // prevents optional history from consuming the entire original-text budget.
        var contextRequest = LocalAiRequestSizer.FitConversationTurns(
            new AiRequest(LocalAiDefaults.PreferredModelId, background + trimmedQuestion, [])
                { ConversationTurns = LocalAiRequestSizer.CaptureConversationTurns(conversationTurns), WorkspaceMemory = workspaceMemory,
                    DynamicContextMemory = dynamicContextMemory },
            conversationFitBudget);
        var retainedContext = contextRequest.ConversationTurns;
        long emptySize = LocalAiRequestSizer.GetInputUtf8ByteUpperBound(
            contextRequest);
        // Stable evidence boundaries let repeated questions share the same material
        // prefix. The reserve contains the optional dialogue and bounded question;
        // actual larger framing still wins rather than dropping any evidence.
        if (_stableMaterialPacking) emptySize = Math.Max(emptySize, StableMaterialFramingReserveBytes);
        long emptyTokensUpper = 0;
        if (activeTokenBudget > 0)
        {
            emptyTokensUpper = checked(6_000L +
                RequestTokenEstimator.EstimateFullReadTokens(background, useCalibratedTokens, token) +
                RequestTokenEstimator.EstimateFullReadTokens(trimmedQuestion, useCalibratedTokens, token) +
                RequestTokenEstimator.EstimateFullReadTokens(workspaceMemory, useCalibratedTokens, token) +
                RequestTokenEstimator.EstimateFullReadTokens(dynamicContextMemory, useCalibratedTokens, token));
            foreach (var turn in retainedContext)
                emptyTokensUpper = checked(emptyTokensUpper +
                    RequestTokenEstimator.EstimateFullReadTokens(turn.Question, useCalibratedTokens, token) +
                    RequestTokenEstimator.EstimateFullReadTokens(turn.Answer, useCalibratedTokens, token) + 32L);
            if (_stableMaterialPacking) emptyTokensUpper = Math.Max(emptyTokensUpper, 20_000L);
        }
        var currentSize = emptySize + CompactEvidenceTransport.HeaderReserveBytes;
        var currentTokensUpper = emptyTokensUpper;
        long currentImageBytes = 0;
        long currentImageTokens = 0;
        var currentEvidenceCharacters = 0;
        var includeBackgroundBindings = BackgroundGroupBindingTransport.NeedsBindings(dynamicContextMemory);
        var packing = new CompactEvidenceTransport.PackingSizer(includeBackgroundBindings, useCalibratedTokens: useCalibratedTokens);
        var overlapSizer = new CompactEvidenceTransport.PackingSizer(includeBackgroundBindings, useCalibratedTokens: useCalibratedTokens);
        var messageEntries = new List<AiEvidence>(unique.Count);
        foreach (var message in ReadingOrder(unique.Values))
        {
            Check(generation, token);
            var text = message.VisibleText;
            if (message.Elements.Any(element => element.Kind is MessageElementKind.Text or MessageElementKind.Link
                    or MessageElementKind.Mention or MessageElementKind.ReplyReference)) textCount++;
            var citation = new MessageSearchHit(message.MessageId, message.GroupId, message.GroupDisplayName,
                message.SenderDisplayName, message.ServerTimestampUtc, text).Citation;
            if (unavailableSourceIds.Contains(message.MessageId))
                citation = citation[..^(message.MessageId.Length + 1)] +
                    "【历史留存；曾遇来源内容缺失或冲突，当前内容不确定】 | " + message.MessageId + "]";
            var original = new AiEvidence(message.MessageId, text, citation, AiSourceMetadataFactory.Create(message))
            { ReplyToMessageIds = replyTargets.GetValueOrDefault(message.MessageId) ?? [] };
            sources.Add(message.MessageId, original);
            messageEntries.Add(original);
        }

        var attachmentsByMessage = new Dictionary<string, List<PackingEntry>>(StringComparer.Ordinal);
        var unmatchedQqAttachments = new List<PackingEntry>();
        var independentAttachments = new List<PackingEntry>();
        foreach (var captured in attachments)
        {
            Check(generation, token);
            var attachment = captured;
            var anchorId = attachment.FullReadAnchorMessageId;
            if (anchorId is not null && unique.ContainsKey(anchorId)) attachment = AttachToMessage(attachment, sources[anchorId]);
            sources.Add(attachment.MessageId, attachment);
            var entry = CreateEntry(attachment);
            if (anchorId is not null && unique.ContainsKey(anchorId))
            {
                if (!attachmentsByMessage.TryGetValue(anchorId, out var related))
                    attachmentsByMessage.Add(anchorId, related = []);
                related.Add(entry);
            }
            else if (anchorId is not null) unmatchedQqAttachments.Add(entry);
            else independentAttachments.Add(entry);
        }

        static string ConversationKey(AiEvidence item) => item.Metadata?.GroupId is { Length: > 0 } groupId
            ? groupId : "\0" + item.FullReadAnchorMessageId;
        static int? ElementPosition(AiEvidence item) => item.Metadata?.Resources.FirstOrDefault()?.ElementPosition;
        IEnumerable<PackingEntry> orderedEntries = messageEntries.Select(CreateEntry);
        if (unmatchedQqAttachments.Count > 0)
        {
            orderedEntries = orderedEntries.Concat(unmatchedQqAttachments)
                .OrderBy(item => ConversationKey(item.Evidence), StringComparer.Ordinal)
                .ThenBy(item => item.Evidence.Metadata?.ServerTimestampUtc)
                .ThenBy(item => item.Evidence.FullReadAnchorMessageId ?? item.Evidence.MessageId, StringComparer.Ordinal)
                .ThenBy(item => ElementPosition(item.Evidence));
        }
        Check(generation, token);
        onPreparingBatches?.Invoke();
        await using var mediaPrefetch = beginMediaPrefetch?.Invoke(messageEntries, token);
        string? currentConversation = null;
        foreach (var entry in orderedEntries)
        {
            Check(generation, token);
            SwitchConversation(entry.Evidence);
            await AddOriginalAsync(entry).ConfigureAwait(false);
            if (attachmentsByMessage.TryGetValue(entry.Evidence.MessageId, out var related))
                foreach (var media in related.OrderBy(item => ElementPosition(item.Evidence)))
                    await AddOriginalAsync(media).ConfigureAwait(false);
            if (prepareForMessage is not null && unique.ContainsKey(entry.Evidence.MessageId))
                await foreach (var media in prepareForMessage(entry.Evidence, token).WithCancellation(token).ConfigureAwait(false))
                    await AddPreparedAttachmentAsync(media, entry.Evidence).ConfigureAwait(false);
        }
        foreach (var attachment in independentAttachments)
        {
            Check(generation, token);
            SwitchConversation(attachment.Evidence);
            await AddOriginalAsync(attachment).ConfigureAwait(false);
        }
        if (prepareIndependentAttachments is not null)
        {
            await foreach (var attachment in prepareIndependentAttachments(token).WithCancellation(token).ConfigureAwait(false))
            {
                SwitchConversation(attachment);
                await AddPreparedAttachmentAsync(attachment, parent: null).ConfigureAwait(false);
            }
        }
        await FlushAsync(FullReadCutReason.EndOfMaterials).ConfigureAwait(false);
        ObserveWorkForTests?.Invoke(membershipProbes, sizingOperations);
        Check(generation, token);
        var notice = $"全量模式：所选会话和时间内共{unique.Count}条去重本机归档消息，含可读文字{textCount}条；" +
            (attachmentUnitCount > 0 ? $"本次另含{attachmentUnitCount}个附加材料单元；" : "") +
            $"所选材料分{batches.Count}批处理，不按关键词筛选、不抽样、不截断。" +
            (textCount < unique.Count ? attachmentUnitCount == 0
                ? $"其中{unique.Count - textCount}条仅含图片、文件等非文本占位；其内容只在提问时勾选关联、且模型实际读取后才会用到。"
                : $"其中{unique.Count - textCount}条QQ消息仅含图片、文件等非文本占位；其内容只在提问时勾选关联、且模型实际读取后才会用到。" : "") +
            (unavailableCount > 0 ? $"其中{unavailableCount}条使用较早历史留存：后来来源未返回可用内容，最新状态未知，不能据此认定未撤回或仍有效。" : "") +
            $"范围内全部已归档可见文本将发送至{_recipient}；这不代表完整QQ历史，未收录的历史和网页正文不可见。" +
            (attachmentUnitCount > 0 ? "附加材料中的可用正文也将发送至同一服务，媒体发送情况见“本轮材料”回执。" : "") +
            (activeTokenBudget > 0 ? "分段按模型的估算 token 预算及传输限制决定。" : "分段按 UTF-8 字节预算及传输限制决定。");
        return CreatePlan(batches.AsReadOnly(), notice);

        FullReadPlan CreatePlan(IReadOnlyList<FullReadBatch> planBatches, string planNotice) =>
            new(_scopeManager, generation, trimmedQuestion, unique.Count, textCount, planBatches, readOnlySources,
                planNotice, retainedContext, attachmentUnitCount, background, workspaceMemory, dynamicContextMemory)
        {
            QuestionAfterMaterial = questionAfterMaterial,
            OriginalMessageIds = originalMessageIds,
            GroupBackgroundScope = backgroundScope
        };

        void SwitchConversation(AiEvidence evidence)
        {
            var next = ConversationKey(evidence);
            if (currentConversation == next) return;
            // Already packed context still belongs to its own group's rows in this batch.
            // A new conversation only resets the context offered across the next cut.
            previousBatch = [];
            currentConversation = next;
        }

        async ValueTask AddPreparedAttachmentAsync(AiEvidence item, AiEvidence? parent)
        {
            Check(generation, token);
            ValidateAttachment(item);
            if (parent is not null)
            {
                if (item.FullReadAnchorMessageId is { } anchorId && anchorId != parent.MessageId) throw InvalidAttachment();
                item = AttachToMessage(item, parent);
            }
            if (!sources.TryAdd(item.MessageId, item)) throw InvalidAttachment();
            attachmentUnitCount = checked(attachmentUnitCount + 1);
            await AddOriginalAsync(CreateEntry(item)).ConfigureAwait(false);
        }

        PackingEntry CreateEntry(AiEvidence evidence)
        {
            return _visualBudget is not null && _visualBudget.TryGetVisualWeight(evidence.MessageId,
                out var imageBytes, out var imageTokens, _tokenBudgetModelId)
                ? new(evidence, imageBytes, imageTokens)
                : new(evidence, 0, 0);
        }

        async ValueTask AddOriginalAsync(PackingEntry entry)
        {
            var original = entry.Evidence;
            var text = original.Text;
            var offset = 0;
            while (offset < text.Length)
            {
                Check(generation, token);
                // Fragments from one evidence unit must not share a request: its original ID remains stable.
                membershipProbes++;
                var remaining = original with
                {
                    Text = text[offset..],
                    ReadOnlyOverlapPrefix = offset > 0 && previousBatch.Count > 0 && previousBatch[^1].MessageId == original.MessageId
                        ? Suffix(previousBatch[^1].Text, SliceOverlapCharacters)
                        : null
                };
                if (remaining.ReadOnlyOverlapPrefix is not null &&
                    FitEntry(remaining with { Text = FirstScalar(remaining.Text) }, entry) != FullReadCutReason.EndOfMaterials)
                    remaining = remaining with { ReadOnlyOverlapPrefix = null };
                var entryBytes = EntrySize(remaining);
                var entryTokens = EntryTokens(remaining);
                var entryCharacters = EntryCharacters(remaining);
                var cut = FitReason(entryBytes, entryTokens, entryCharacters, entry);
                if (remaining.Text.Length > LocalAiClient.MaximumEvidenceCharacters) cut |= FullReadCutReason.EvidenceFragment;
                if (cut != FullReadCutReason.EndOfMaterials && current.Count > 0)
                {
                    await FlushAsync(cut).ConfigureAwait(false);
                    continue;
                }
                if (cut != FullReadCutReason.EndOfMaterials)
                {
                    var length = MaximumPrefixLength(remaining, entry);
                    if (length == 0)
                        throw new LocalAiException("full_read_budget_too_small",
                            "本次全量读取预算不足以容纳单条材料及其画面；没有抽样或上传部分消息，请缩短问题或明确缩小时间范围。");
                    remaining = remaining with { Text = remaining.Text[..length] };
                    entryBytes = EntrySize(remaining);
                    entryTokens = EntryTokens(remaining);
                    entryCharacters = EntryCharacters(remaining);
                }
                if (remaining.FullReadAnchorMessageId is not null)
                    foreach (var anchor in AnchorOverlap([remaining], FindEarlierSource))
                        TryAddOverlap(anchor, entryBytes, entryTokens, entryCharacters, entry);
                if (current.Count == 0 && previousBatch.Count > 0 && offset == 0 && SameGroup(previousBatch[^1], remaining))
                {
                    foreach (var context in ReplyOverlap([remaining], FindEarlierSource)
                                 .Concat(RecentOverlap(previousBatch, remaining)))
                        TryAddOverlap(context, entryBytes, entryTokens, entryCharacters, entry);
                }
                else if (current.Count > 0 && previousBatch.Count > 0 &&
                         SameGroup(previousBatch[^1], current[0]) && SameGroup(current[0], remaining))
                {
                    foreach (var context in ReplyOverlap([remaining], FindEarlierSource))
                        TryAddOverlap(context, entryBytes, entryTokens, entryCharacters, entry);
                }
                currentSize += entryBytes + entry.ImageMappingBytes + (current.Count == 0 ? 0 : 1);
                currentTokensUpper += entryTokens + entry.ImageMappingTokens;
                currentImageBytes += entry.ImageBytes;
                currentImageTokens += entry.ImageTokens;
                currentEvidenceCharacters += entryCharacters;
                current.Add(remaining);
                packing.Accept(remaining);
                currentIds.Add(remaining.MessageId);
                offset += remaining.Text.Length;
                if (offset < text.Length) await FlushAsync(cut | FullReadCutReason.EvidenceFragment).ConfigureAwait(false);
            }
        }

        int EntrySize(AiEvidence evidence)
        {
            sizingOperations++;
            return packing.Measure(evidence) + FullReadPrompt.ReadOnlyOverlapBytes(evidence);
        }

        long EntryTokens(AiEvidence evidence) => activeTokenBudget > 0
            ? packing.MeasureTokensUpperBound(evidence, useShortCitationAlias: true) + FullReadPrompt.ReadOnlyOverlapTokens(evidence, useCalibratedTokens)
            : 0;

        int EntryCharacters(AiEvidence evidence) => useCalibratedTokens ? AiRequestPolicy.CountEvidenceCharacters(evidence) : 0;

        AiEvidence? FindEarlierSource(string id) => earlierIds.Contains(id) ? sources[id] : null;

        void TryAddOverlap(AiEvidence context, int requiredBytes, long requiredTokens, int requiredCharacters, PackingEntry required)
        {
            if (currentIds.Contains(context.MessageId)) return;
            // Size each context row with its own group header. This upper bound stays valid
            // after all accepted context rows are placed ahead of the responsibility rows.
            var bytes = OverlapBytes(context);
            var tokens = OverlapTokens(context);
            var characters = EntryCharacters(context);
            if (overlap.TryGetValue(context.MessageId, out var prior))
            {
                if (prior.Text.Length >= context.Text.Length) return;
                bytes -= OverlapBytes(prior);
                tokens -= OverlapTokens(prior);
                characters -= EntryCharacters(prior);
            }
            if (FitReason(requiredBytes + bytes, requiredTokens + tokens, requiredCharacters + characters, required) !=
                FullReadCutReason.EndOfMaterials) return;
            overlap[context.MessageId] = context;
            currentSize += bytes;
            currentTokensUpper += tokens;
            currentEvidenceCharacters += characters;
        }

        int OverlapBytes(AiEvidence context) => overlapSizer.Measure(context) + FullReadPrompt.ReadOnlyOverlapBytes(context) + 1;

        long OverlapTokens(AiEvidence context) => activeTokenBudget > 0
            ? overlapSizer.MeasureTokensUpperBound(context, useShortCitationAlias: true) + FullReadPrompt.ReadOnlyOverlapTokens(context, useCalibratedTokens)
            : 0;

        FullReadCutReason FitReason(int entryBytes, long entryTokens, int entryCharacters, PackingEntry entry)
        {
            var cut = FullReadCutReason.EndOfMaterials;
            var images = currentImageTokens + entry.ImageTokens;
            var byteOnlyVisionAllowance = activeTokenBudget == 0 ? images : 0;
            if (currentSize + entryBytes + entry.ImageMappingBytes + byteOnlyVisionAllowance +
                (current.Count == 0 ? 0 : 1) > activeByteBudget - InstructionReserveBytes)
                cut |= FullReadCutReason.TextWireBytes;
            if (activeTokenBudget > 0 && currentTokensUpper + entryTokens + entry.ImageMappingTokens + images > activeTokenBudget)
                cut |= FullReadCutReason.InputTokens;
            if (currentEvidenceCharacters + entryCharacters > LocalAiClient.MaximumTotalEvidenceCharacters)
                cut |= FullReadCutReason.EvidenceFragment;
            return cut;
        }

        FullReadCutReason FitEntry(AiEvidence evidence, PackingEntry entry) =>
            FitReason(EntrySize(evidence), EntryTokens(evidence), EntryCharacters(evidence), entry);

        int MaximumPrefixLength(AiEvidence evidence, PackingEntry entry)
        {
            var low = 0;
            var high = Math.Min(evidence.Text.Length, LocalAiClient.MaximumEvidenceCharacters);
            while (low < high)
            {
                Check(generation, token);
                var candidate = low + (high - low + 1) / 2;
                var length = candidate;
                if (length < evidence.Text.Length && char.IsHighSurrogate(evidence.Text[length - 1]) &&
                    char.IsLowSurrogate(evidence.Text[length])) length--;
                if (FitEntry(evidence with { Text = evidence.Text[..length] }, entry) == FullReadCutReason.EndOfMaterials) low = candidate;
                else high = candidate - 1;
            }
            if (low < evidence.Text.Length && low > 0 && char.IsHighSurrogate(evidence.Text[low - 1]) &&
                char.IsLowSurrogate(evidence.Text[low])) low--;
            return low;
        }

        async ValueTask FlushAsync(FullReadCutReason cutReason)
        {
            if (current.Count == 0) return;
            previousBatch = current.AsReadOnly();
            var evidence = overlap.Count == 0 ? previousBatch : OrderOverlap(overlap.Values).Concat(previousBatch).ToArray();
            var batch = new FullReadBatch(batches.Count + 1, evidence, current.Count)
            {
                CutReason = cutReason,
                EstimatedInputTokens = activeTokenBudget > 0 ? currentTokensUpper + currentImageTokens : null,
                EstimatedWireUtf8Bytes = currentSize + (activeTokenBudget == 0 ? currentImageTokens : 0),
                ImageBytes = currentImageBytes,
                HasAttachedMaterial = current.Any(item => !unique.ContainsKey(item.MessageId))
            };
            batches.Add(batch);
            earlierIds.UnionWith(currentIds);
            current = [];
            currentIds.Clear();
            overlap.Clear();
            currentSize = emptySize + CompactEvidenceTransport.HeaderReserveBytes;
            currentTokensUpper = emptyTokensUpper;
            currentImageBytes = 0;
            currentImageTokens = 0;
            currentEvidenceCharacters = 0;
            packing = new CompactEvidenceTransport.PackingSizer(includeBackgroundBindings, useCalibratedTokens: useCalibratedTokens);
            if (emitBatch is not null)
            {
                Check(generation, token);
                // The source map is safe for concurrent reads, and the worker never needs a guessed total batch count.
                await emitBatch(CreatePlan([], string.Empty), batch, token).ConfigureAwait(false);
                Check(generation, token);
            }
        }
    }

    private static AiEvidence AttachToMessage(AiEvidence attachment, AiEvidence parent) => attachment with
    {
        FullReadAnchorMessageId = parent.MessageId,
        Metadata = attachment.Metadata is { } data ? data with { GroupId = parent.Metadata?.GroupId } : parent.Metadata
    };

    /// <summary>Bisects responsibility rows and rebuilds read-only context across the new cut.</summary>
    internal static (IReadOnlyList<AiEvidence> Left, IReadOnlyList<AiEvidence> Right) SplitEvidence(
        IReadOnlyList<AiEvidence> batch, Func<IReadOnlyList<AiEvidence>, bool> fits,
        IReadOnlyDictionary<string, AiEvidence>? sources = null)
    {
        var responsibilities = batch.Where(item => !item.IsReadOnlyOverlapContext).ToArray();
        if (responsibilities.Length < 2) throw new ArgumentException("Splitting requires two responsibility rows.", nameof(batch));
        var half = responsibilities.Length / 2;
        var left = responsibilities[..half];
        var right = responsibilities[half..];
        var priorContext = batch.Where(item => item.IsReadOnlyOverlapContext).ToArray();
        var priorById = priorContext.Concat(left).ToDictionary(item => item.MessageId, StringComparer.Ordinal);
        var leftGroups = left.Select(item => item.Metadata?.GroupId).ToHashSet(StringComparer.Ordinal);
        var rightGroups = right.Select(item => item.Metadata?.GroupId).ToHashSet(StringComparer.Ordinal);

        AiEvidence? FindEarlierSource(string id, AiEvidence first)
        {
            if (sources?.GetValueOrDefault(id) is { } source && SameGroup(source, first) &&
                (source.Metadata!.ServerTimestampUtc < first.Metadata!.ServerTimestampUtc ||
                 source.Metadata.ServerTimestampUtc == first.Metadata.ServerTimestampUtc &&
                 string.CompareOrdinal(source.MessageId, first.MessageId) < 0))
                return source;
            return priorById.GetValueOrDefault(id);
        }

        AiEvidence? FindAnchor(string id) => sources?.GetValueOrDefault(id) ?? priorById.GetValueOrDefault(id);
        var leftCandidates = AnchorOverlap(left, FindAnchor)
            .Concat(ReplyOverlap(left.TakeWhile(item => SameGroup(item, left[0])), id => FindEarlierSource(id, left[0])))
            .Concat(priorContext.Where(item => item.Metadata?.GroupId is { Length: > 0 } group && leftGroups.Contains(group)));
        var rightCandidates = AnchorOverlap(right, FindAnchor);
        if (SameGroup(left[^1], right[0]))
            rightCandidates = rightCandidates
                .Concat(ReplyOverlap(right.TakeWhile(item => SameGroup(item, right[0])), id => FindEarlierSource(id, right[0])))
                .Concat(RecentOverlap(left, right[0]));
        // If the split moves an entire conversation to the right, its incoming
        // context follows it rather than being sent with unrelated left-hand rows.
        rightCandidates = rightCandidates.Concat(priorContext.Where(item =>
            item.Metadata?.GroupId is { Length: > 0 } group && !leftGroups.Contains(group) && rightGroups.Contains(group)));
        return (WithFittingOverlap(left, leftCandidates, fits), WithFittingOverlap(right, rightCandidates, fits));
    }

    /// <summary>Retries an oversized single text row without cutting a Unicode scalar or changing its source ID.</summary>
    internal static (IReadOnlyList<AiEvidence> Left, IReadOnlyList<AiEvidence> Right)? SplitSingleTextEvidence(
        IReadOnlyList<AiEvidence> batch, Func<IReadOnlyList<AiEvidence>, bool> fits)
    {
        var source = batch.SingleOrDefault(item => !item.IsReadOnlyOverlapContext);
        if (source is null || source.Text.Length <= 2 * SliceOverlapCharacters) return null;
        var split = source.Text.Length / 2;
        if (char.IsSurrogatePair(source.Text, split - 1)) split--;
        var left = source with { Text = source.Text[..split] };
        var right = source with { Text = source.Text[split..] };
        var withTail = right with { ReadOnlyOverlapPrefix = Suffix(left.Text, SliceOverlapCharacters) };
        right = fits([withTail]) ? withTail : right with { ReadOnlyOverlapPrefix = null };
        var context = batch.Where(item => item.IsReadOnlyOverlapContext && SameGroup(item, source));
        return (WithFittingOverlap([left], context, fits), WithFittingOverlap([right], context, fits));
    }

    private static IReadOnlyList<AiEvidence> WithFittingOverlap(AiEvidence[] own, IEnumerable<AiEvidence> candidates,
        Func<IReadOnlyList<AiEvidence>, bool> fits)
    {
        var added = new List<AiEvidence>();
        var ids = own.Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (!ids.Add(candidate.MessageId)) continue;
            added.Add(candidate);
            if (!fits(OrderOverlap(added).Concat(own).ToArray()))
            {
                added.RemoveAt(added.Count - 1);
                ids.Remove(candidate.MessageId);
            }
        }
        return added.Count == 0 ? own : OrderOverlap(added).Concat(own).ToArray();
    }

    private static IEnumerable<AiEvidence> AnchorOverlap(IEnumerable<AiEvidence> evidence, Func<string, AiEvidence?> getSource)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in evidence)
        {
            if (item.FullReadAnchorMessageId is not { } anchorId || !seen.Add(anchorId) ||
                getSource(anchorId) is not { } source || !SameGroup(item, source) || source.Text.Length == 0)
                continue;
            yield return AsOverlap(source, Suffix(source.Text, RecentOverlapCharacters));
        }
    }

    private static IEnumerable<AiEvidence> ReplyOverlap(IEnumerable<AiEvidence> evidence, Func<string, AiEvidence?> getSource)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in evidence)
        foreach (var targetId in item.ReplyToMessageIds)
        {
            if (!seen.Add(targetId) || getSource(targetId) is not { } target ||
                !SameGroup(item, target) || target.Text.Length is 0 or > LocalAiClient.MaximumEvidenceCharacters)
                continue;
            yield return AsOverlap(target, target.Text);
        }
    }

    private static IEnumerable<AiEvidence> RecentOverlap(IReadOnlyList<AiEvidence> previous, AiEvidence first)
    {
        var remainingCharacters = RecentOverlapCharacters;
        for (var index = previous.Count - 1; index >= 0 && previous.Count - index <= RecentOverlapMessages &&
             remainingCharacters > 0; index--)
        {
            var item = previous[index];
            if (!SameGroup(item, first) || item.MessageId == first.MessageId) yield break;
            if (item.FullReadAnchorMessageId is not null) continue;
            var tail = Suffix(item.Text, remainingCharacters);
            if (tail.Length == 0) yield break;
            remainingCharacters -= tail.Length;
            yield return AsOverlap(item, tail);
        }
    }

    private static AiEvidence AsOverlap(AiEvidence evidence, string text) => evidence with
    {
        Text = text,
        IsReadOnlyOverlapContext = true,
        ReadOnlyOverlapPrefix = null,
        LocalAttachment = null,
        FullReadAnchorMessageId = null,
        ReplyToMessageIds = []
    };

    private static IEnumerable<AiEvidence> OrderOverlap(IEnumerable<AiEvidence> items) =>
        items.OrderBy(item => item.Metadata?.ServerTimestampUtc).ThenBy(item => item.MessageId, StringComparer.Ordinal);

    private static bool SameGroup(AiEvidence left, AiEvidence right) =>
        left.Metadata?.GroupId is { Length: > 0 } group && group == right.Metadata?.GroupId;

    private static string Suffix(string text, int maximumCharacters)
    {
        var start = Math.Max(0, text.Length - maximumCharacters);
        if (start > 0 && start < text.Length && char.IsLowSurrogate(text[start])) start++;
        return text[start..];
    }

    private static string FirstScalar(string text) => text[..(char.IsSurrogatePair(text, 0) ? 2 : 1)];

    /// <summary>
    /// Each conversation in time order, conversations one after another: a chat reads as a whole (replies
    /// and corrections stay next to what they answer), the material groups into long conversation/date
    /// runs. A batch can span several conversations, and a long conversation can span several batches.
    /// </summary>
    internal static IOrderedEnumerable<CanonicalMessage> ReadingOrder(IEnumerable<CanonicalMessage> messages) =>
        messages.OrderBy(message => message.GroupId, StringComparer.Ordinal)
            .ThenBy(message => message.ServerTimestampUtc)
            .ThenBy(message => message.MessageId, StringComparer.Ordinal);

    internal static AiEvidence[] CaptureAttachmentEvidence(IReadOnlyList<AiEvidence>? evidence)
    {
        if (evidence is null || evidence.Count == 0) return [];
        var captured = evidence.ToArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in captured)
        {
            ValidateAttachment(item);
            if (!ids.Add(item.MessageId)) throw InvalidAttachment();
        }
        return captured;
    }

    private static void ValidateAttachment(AiEvidence item)
    {
        if (item is null || item.IsReadOnlyOverlapContext || item.ReadOnlyOverlapPrefix is not null ||
            !IsAttachmentId(item.MessageId) || string.IsNullOrWhiteSpace(item.Text) || item.Text.Contains('\0') ||
            string.IsNullOrWhiteSpace(item.SourceLabel) || item.SourceLabel.Length > 1024 ||
            item.SourceLabel.Any(char.IsControl)) throw InvalidAttachment();
    }

    private static bool IsAttachmentId(string? id)
    {
        const string prefix = "attachment_";
        if (id is null || id.Length is < 77 or > 160 || !id.StartsWith(prefix, StringComparison.Ordinal)) return false;
        if (id[prefix.Length..(prefix.Length + 64)].Any(character => !char.IsAsciiHexDigit(character)) ||
            id[prefix.Length + 64] != '_') return false;
        return id[(prefix.Length + 65)..].All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');
    }

    private static LocalAiException InvalidAttachment() => new("full_read_invalid_attachment",
        "附加材料未通过标识、内容或来源校验；未上传该次材料，请重新选择附件。");

    private void Check(Guid generation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _scopeManager.GetActive(generation);
    }

    private static LocalAiException ResourceLimit() => new("full_read_resource_limit",
        "所选会话的归档原文超过本机读取保护上限（10万条或64 MiB）；请明确缩小时间范围，没有抽样或上传部分消息。");
}
