using System.Collections.ObjectModel;
using System.Text;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;
using QqAiAssistant.Search.Query;

namespace QqAiAssistant.App.Services;

public sealed record FullReadBatch(int Index, IReadOnlyList<AiEvidence> Evidence, int MessageCount);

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
    /// <summary>Minimum text payload size before parallel group-boundary sharding or text/visual decoupling activates.</summary>
    public const int ParallelShardMinimumTextBytes = 16 * 1024;
    internal const int SliceOverlapCharacters = 500;
    private const int RecentOverlapMessages = 12;
    private const int RecentOverlapCharacters = 3_000;
    private readonly ActiveQueryScopeManager _scopeManager;
    private readonly IMessageQueryStore _store;
    private readonly string _recipient;
    private readonly bool _stableMaterialPacking;
    private readonly TimeProvider _timeProvider;
    private readonly ILocalAiVisualBudget? _visualBudget;
    private readonly int _parallelTextShards;
    private readonly ILocalAiTokenBudget? _tokenBudget;
    private readonly string? _tokenBudgetModelId;
    public const int StableMaterialFramingReserveBytes = 64 * 1024;

    public FullReadPlanner(ActiveQueryScopeManager scopeManager, IMessageQueryStore store,
        int inputByteBudget = DefaultInputByteBudget, string recipient = "OpenAI", bool stableMaterialPacking = false,
        TimeProvider? timeProvider = null)
        : this(scopeManager, store, inputByteBudget, recipient, stableMaterialPacking, timeProvider, visualBudget: null,
            parallelTextShards: 1, tokenBudget: null, tokenBudgetModelId: null)
    {
    }

    private FullReadPlanner(ActiveQueryScopeManager scopeManager, IMessageQueryStore store,
        int inputByteBudget, string recipient, bool stableMaterialPacking, TimeProvider? timeProvider,
        ILocalAiVisualBudget? visualBudget, int parallelTextShards,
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
        _parallelTextShards = Math.Clamp(parallelTextShards, 1, 4);
        _tokenBudget = tokenBudget;
        _tokenBudgetModelId = tokenBudgetModelId;
        _recipient = recipient is "OpenAI" or "阿里云千问" ? recipient : throw new ArgumentException("Unknown data recipient.", nameof(recipient));
    }

    public int InputByteBudget { get; }

    // Pure operation counts only. Internal synthetic-test seam; never receives content or identities.
    internal Action<long, long>? ObserveWorkForTests { get; set; }

    public FullReadPlanner ForProvider(int inputByteBudget, string recipient, bool stableMaterialPacking = false) =>
        new(_scopeManager, _store, inputByteBudget, recipient, stableMaterialPacking, _timeProvider, visualBudget: null,
            parallelTextShards: 1, tokenBudget: null, tokenBudgetModelId: null);

    /// <summary>
    /// The same planner packing to a smaller whole-request budget, for a client whose request carries
    /// more than the generic sizer counts. Never raises the budget; never below what packing needs.
    /// </summary>
    internal FullReadPlanner WithInputByteBudget(int inputByteBudget)
    {
        var minimum = InstructionReserveBytes + 1 + (_stableMaterialPacking ? StableMaterialFramingReserveBytes + 1024 : 0);
        var budget = Math.Max(minimum, inputByteBudget);
        return budget >= InputByteBudget ? this :
            new(_scopeManager, _store, budget, _recipient, _stableMaterialPacking, _timeProvider, _visualBudget, _parallelTextShards,
                _tokenBudget, _tokenBudgetModelId) { ObserveWorkForTests = ObserveWorkForTests };
    }

    internal FullReadPlanner WithVisualBudget(ILocalAiVisualBudget? visualBudget) =>
        ReferenceEquals(_visualBudget, visualBudget) ? this :
            new(_scopeManager, _store, InputByteBudget, _recipient, _stableMaterialPacking, _timeProvider, visualBudget, _parallelTextShards,
                _tokenBudget, _tokenBudgetModelId) { ObserveWorkForTests = ObserveWorkForTests };

    internal FullReadPlanner WithParallelSharding(int maxParallelTextShards)
    {
        var clamped = Math.Clamp(maxParallelTextShards, 1, 4);
        return clamped == _parallelTextShards ? this :
            new(_scopeManager, _store, InputByteBudget, _recipient, _stableMaterialPacking, _timeProvider, _visualBudget, clamped,
                _tokenBudget, _tokenBudgetModelId) { ObserveWorkForTests = ObserveWorkForTests };
    }

    internal FullReadPlanner WithTokenBudget(ILocalAiTokenBudget? tokenBudget, string? modelId = null) =>
        ReferenceEquals(_tokenBudget, tokenBudget) &&
        string.Equals(_tokenBudgetModelId, modelId, StringComparison.Ordinal)
            ? this
            : new(_scopeManager, _store, InputByteBudget, _recipient, _stableMaterialPacking, _timeProvider, _visualBudget, _parallelTextShards,
                tokenBudget, modelId) { ObserveWorkForTests = ObserveWorkForTests };

    public FullReadPlan Build(Guid generation, string question, CancellationToken token = default,
        IReadOnlyList<AiConversationTurn>? conversationTurns = null,
        IReadOnlyList<AiEvidence>? attachmentEvidence = null, string? workspaceMemory = null, string? dynamicContextMemory = null,
        bool questionAfterMaterial = false)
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
            bytes += Encoding.UTF8.GetByteCount(attachment.Text) + Encoding.UTF8.GetByteCount(attachment.SourceLabel!);
            if (unique.ContainsKey(attachment.MessageId)) throw InvalidAttachment();
            if ((long)unique.Count + attachments.Length > MaximumFullReadMessages || bytes > MaximumFullReadTextBytes)
                throw ResourceLimit();
        }

        Check(generation, token);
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
        var sources = new Dictionary<string, AiEvidence>(StringComparer.Ordinal);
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
        var background = QuestionBackground.Build(_timeProvider.GetUtcNow(), scope, unique.Values);
        var activeTokenBudget = _tokenBudget is not null && !string.IsNullOrWhiteSpace(_tokenBudgetModelId)
            ? _tokenBudget.GetPlanningInputTokenBudget(_tokenBudgetModelId)
            : 0;
        var activeByteBudget = activeTokenBudget > 0
            ? Math.Max((long)InputByteBudget, _tokenBudget!.GetMaxWireUtf8Bytes(_tokenBudgetModelId!))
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
                RequestTokenEstimator.EstimateUpperTokens(background, token) +
                RequestTokenEstimator.EstimateUpperTokens(trimmedQuestion, token) +
                RequestTokenEstimator.EstimateUpperTokens(workspaceMemory, token) +
                RequestTokenEstimator.EstimateUpperTokens(dynamicContextMemory, token));
            foreach (var turn in retainedContext)
                emptyTokensUpper = checked(emptyTokensUpper +
                    RequestTokenEstimator.EstimateUpperTokens(turn.Question, token) +
                    RequestTokenEstimator.EstimateUpperTokens(turn.Answer, token) + 32L);
            if (_stableMaterialPacking) emptyTokensUpper = Math.Max(emptyTokensUpper, 20_000L);
        }
        var currentSize = emptySize + CompactEvidenceTransport.HeaderReserveBytes;
        var currentTokensUpper = emptyTokensUpper;
        long currentImageBytes = 0;
        long currentImageTokens = 0;
        var includeBackgroundBindings = BackgroundGroupBindingTransport.NeedsBindings(dynamicContextMemory);
        var packing = new CompactEvidenceTransport.PackingSizer(includeBackgroundBindings);
        var overlapSizer = new CompactEvidenceTransport.PackingSizer(includeBackgroundBindings);
        var messageEntries = new List<(string GroupId, AiEvidence Evidence, int TextBytes)>(unique.Count);
        long totalTextPayloadBytes = 0;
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
            var textBytes = Encoding.UTF8.GetByteCount(text);
            totalTextPayloadBytes += textBytes;
            messageEntries.Add((message.GroupId, original, textBytes));
        }

        var nonVisualAttachments = new List<AiEvidence>();
        var visualAttachments = new List<AiEvidence>();
        long totalVisualBytes = 0;
        foreach (var attachment in attachments)
        {
            Check(generation, token);
            sources.Add(attachment.MessageId, attachment);
            long visualBytes = 0;
            long visualTokens = 0;
            if (_visualBudget is not null && _visualBudget.TryGetVisualWeight(attachment.MessageId, out visualBytes, out visualTokens))
            {
                visualAttachments.Add(attachment);
                totalVisualBytes += visualBytes;
            }
            else
            {
                nonVisualAttachments.Add(attachment);
                totalTextPayloadBytes += Encoding.UTF8.GetByteCount(attachment.Text);
            }
        }

        // Balance large multi-group scopes along strict group boundaries so concurrent turns split
        // the text critical path without ever breaking intra-group context or ReadingOrder.
        var shardCuts = ComputeGroupShardCuts(messageEntries, totalTextPayloadBytes, _parallelTextShards);
        // Decouple visuals into dedicated pure-visual batches whenever visuals or text already require
        // multiple batches (or text is substantial), keeping pure-text Extraction/Review prefix-cacheable
        // and letting visuals execute concurrently without slowing the text critical path.
        var hasTextSide = messageEntries.Count > 0 || nonVisualAttachments.Count > 0;
        var decoupleVisuals = _visualBudget is not null && hasTextSide && visualAttachments.Count > 0 &&
            (totalVisualBytes > _visualBudget.MaximumRequestImageBytes ||
             shardCuts.Count > 0 ||
             (activeTokenBudget == 0 && totalTextPayloadBytes >= ParallelShardMinimumTextBytes));

        var nextCutCursor = 0;
        for (var index = 0; index < messageEntries.Count; index++)
        {
            Check(generation, token);
            if (nextCutCursor < shardCuts.Count && index == shardCuts[nextCutCursor])
            {
                Flush();
                nextCutCursor++;
            }
            AddOriginal(messageEntries[index].Evidence);
        }
        foreach (var attachment in nonVisualAttachments)
        {
            Check(generation, token);
            AddOriginal(attachment);
        }
        if (decoupleVisuals && current.Count > 0) Flush();
        foreach (var attachment in visualAttachments)
        {
            Check(generation, token);
            AddOriginal(attachment);
        }
        Flush();
        ObserveWorkForTests?.Invoke(membershipProbes, sizingOperations);
        Check(generation, token);
        var notice = $"全量模式：所选会话和时间内共{unique.Count}条去重本机归档消息，含可读文字{textCount}条；" +
            (attachments.Length > 0 ? $"本次另含{attachments.Length}个附加材料单元；" : "") +
            $"所选材料分{batches.Count}批处理，不按关键词筛选、不抽样、不截断。" +
            (textCount < unique.Count ? attachments.Length == 0
                ? $"其中{unique.Count - textCount}条仅含图片、文件等非文本占位；其内容只在提问时勾选关联、且模型实际读取后才会用到。"
                : $"其中{unique.Count - textCount}条QQ消息仅含图片、文件等非文本占位；其内容只在提问时勾选关联、且模型实际读取后才会用到。" : "") +
            (unavailableCount > 0 ? $"其中{unavailableCount}条使用较早历史留存：后来来源未返回可用内容，最新状态未知，不能据此认定未撤回或仍有效。" : "") +
            $"范围内全部已归档可见文本将发送至{_recipient}；这不代表完整QQ历史，未收录的历史和网页正文不可见。" +
            (attachments.Length > 0 ? "附加材料中的可用正文也将发送至同一服务，媒体发送情况见“本轮材料”回执。" : "") +
            "批次使用UTF-8字节保守预算，不是精确token计数，也不保证服务的最大上下文。";
        var backgroundScope = activeGroupIds.ToDictionary(id => id, _ => "", StringComparer.Ordinal);
        foreach (var message in unique.Values.DistinctBy(message => message.GroupId, StringComparer.Ordinal))
            backgroundScope[message.GroupId] = message.GroupDisplayName;
        return new FullReadPlan(_scopeManager, generation, trimmedQuestion, unique.Count, textCount,
            batches.AsReadOnly(), new ReadOnlyDictionary<string, AiEvidence>(sources), notice, retainedContext,
            attachments.Length, background, workspaceMemory, dynamicContextMemory)
        {
            QuestionAfterMaterial = questionAfterMaterial,
            GroupBackgroundScope = backgroundScope
        };

        void AddOriginal(AiEvidence original)
        {
            long imageBytes = 0;
            long imageTokens = 0;
            var hasVisual = _visualBudget is not null &&
                _visualBudget.TryGetVisualWeight(original.MessageId, out imageBytes, out imageTokens);
            var text = original.Text;
            var offset = 0;
            while (offset < text.Length)
            {
                Check(generation, token);
                // Fragments from one evidence unit must not share a request: its original ID remains stable.
                membershipProbes++;
                if (currentIds.Contains(original.MessageId)) Flush();
                var remaining = original with
                {
                    Text = text[offset..],
                    ReadOnlyOverlapPrefix = offset > 0 && previousBatch.Count > 0 && previousBatch[^1].MessageId == original.MessageId
                        ? Suffix(previousBatch[^1].Text, SliceOverlapCharacters)
                        : null
                };
                if (remaining.ReadOnlyOverlapPrefix is not null &&
                    !FitsNext(remaining with { Text = FirstScalar(remaining.Text) }))
                    remaining = remaining with { ReadOnlyOverlapPrefix = null };
                var entryBytes = EntrySize(remaining);
                var entryTokens = EntryTokens(remaining);
                var visualFits = !hasVisual ||
                    (currentImageBytes + imageBytes <= _visualBudget!.MaximumRequestImageBytes &&
                     (current.Count == 0 ||
                      (activeTokenBudget > 0
                          ? currentTokensUpper + entryTokens + currentImageTokens + imageTokens <= activeTokenBudget &&
                            currentSize + entryBytes + 1 <= activeByteBudget - InstructionReserveBytes
                          : currentSize + entryBytes + 1 + currentImageTokens + imageTokens <= activeByteBudget - InstructionReserveBytes)));
                var completeFits = remaining.Text.Length <= LocalAiClient.MaximumEvidenceCharacters &&
                    visualFits && FitsNextSize(entryBytes, entryTokens);
                if (current.Count == 0 && previousBatch.Count > 0 && offset == 0 && SameGroup(previousBatch[^1], remaining))
                {
                    var required = completeFits ? remaining : remaining with { Text = FirstScalar(remaining.Text) };
                    var requiredBytes = completeFits ? entryBytes : EntrySize(required);
                    var requiredTokens = completeFits ? entryTokens : EntryTokens(required);
                    foreach (var context in ReplyOverlap([required], FindEarlierSource)
                                 .Concat(RecentOverlap(previousBatch, required)))
                        TryAddOverlap(context, requiredBytes, requiredTokens);
                }
                else if (completeFits && current.Count > 0 && previousBatch.Count > 0 &&
                         SameGroup(previousBatch[^1], current[0]) && SameGroup(current[0], remaining))
                {
                    foreach (var context in ReplyOverlap([remaining], FindEarlierSource))
                        TryAddOverlap(context, entryBytes, entryTokens);
                }
                if (completeFits && FitsNextSize(entryBytes, entryTokens))
                {
                    currentSize += entryBytes + (current.Count == 0 ? 0 : 1);
                    currentTokensUpper += entryTokens;
                    if (hasVisual)
                    {
                        currentImageBytes += imageBytes;
                        currentImageTokens += imageTokens;
                    }
                    current.Add(remaining);
                    packing.Accept(remaining);
                    currentIds.Add(remaining.MessageId);
                    offset = text.Length;
                    continue;
                }
                if (current.Count != 0) { Flush(); continue; }
                var length = MaximumPrefixLength(remaining);
                if (length == 0)
                    throw new LocalAiException("full_read_budget_too_small",
                        "本次全量读取预算不足以容纳单条消息的元数据和一个字符；没有抽样或上传部分消息，请缩短问题或明确缩小时间范围。");
                current.Add(remaining with { Text = remaining.Text[..length] });
                currentIds.Add(remaining.MessageId);
                offset += length;
                Flush();
            }
        }

        int EntrySize(AiEvidence evidence)
        {
            sizingOperations++;
            return packing.Measure(evidence) + FullReadPrompt.ReadOnlyOverlapBytes(evidence);
        }

        long EntryTokens(AiEvidence evidence) => activeTokenBudget > 0
            ? packing.MeasureTokensUpperBound(evidence, useShortCitationAlias: true) + FullReadPrompt.ReadOnlyOverlapTokens(evidence)
            : 0;

        AiEvidence? FindEarlierSource(string id) => earlierIds.Contains(id) ? sources[id] : null;

        void TryAddOverlap(AiEvidence context, int requiredBytes, long requiredTokens)
        {
            if (currentIds.Contains(context.MessageId)) return;
            // Size each context row with its own group header. This upper bound stays valid
            // after all accepted context rows are placed ahead of the responsibility rows.
            var bytes = OverlapBytes(context);
            var tokens = OverlapTokens(context);
            if (overlap.TryGetValue(context.MessageId, out var prior))
            {
                if (prior.Text.Length >= context.Text.Length) return;
                bytes -= OverlapBytes(prior);
                tokens -= OverlapTokens(prior);
            }
            if (!FitsNextSize(requiredBytes + bytes, requiredTokens + tokens)) return;
            overlap[context.MessageId] = context;
            currentSize += bytes;
            currentTokensUpper += tokens;
        }

        int OverlapBytes(AiEvidence context) => overlapSizer.Measure(context) + FullReadPrompt.ReadOnlyOverlapBytes(context) + 1;

        long OverlapTokens(AiEvidence context) => activeTokenBudget > 0
            ? overlapSizer.MeasureTokensUpperBound(context, useShortCitationAlias: true) + FullReadPrompt.ReadOnlyOverlapTokens(context)
            : 0;

        bool FitsNextSize(int entryBytes, long entryTokens)
        {
            if (activeTokenBudget > 0)
                return currentTokensUpper + entryTokens + currentImageTokens <= activeTokenBudget &&
                    currentSize + entryBytes + (current.Count == 0 ? 0 : 1) <= activeByteBudget - InstructionReserveBytes;
            return currentSize + entryBytes + (current.Count == 0 ? 0 : 1) + currentImageTokens <= activeByteBudget - InstructionReserveBytes;
        }

        bool FitsNext(AiEvidence evidence) => FitsNextSize(EntrySize(evidence), EntryTokens(evidence));

        int MaximumPrefixLength(AiEvidence evidence)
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
                if (FitsNext(evidence with { Text = evidence.Text[..length] })) low = candidate;
                else high = candidate - 1;
            }
            if (low < evidence.Text.Length && low > 0 && char.IsHighSurrogate(evidence.Text[low - 1]) &&
                char.IsLowSurrogate(evidence.Text[low])) low--;
            return low;
        }

        void Flush()
        {
            if (current.Count == 0) return;
            previousBatch = current.AsReadOnly();
            var evidence = overlap.Count == 0 ? previousBatch : OrderOverlap(overlap.Values).Concat(previousBatch).ToArray();
            batches.Add(new FullReadBatch(batches.Count + 1, evidence, current.Count));
            earlierIds.UnionWith(currentIds);
            current = [];
            currentIds.Clear();
            overlap.Clear();
            currentSize = emptySize + CompactEvidenceTransport.HeaderReserveBytes;
            currentTokensUpper = emptyTokensUpper;
            currentImageBytes = 0;
            currentImageTokens = 0;
            packing = new CompactEvidenceTransport.PackingSizer(includeBackgroundBindings);
        }
    }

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

        AiEvidence? FindEarlierSource(string id, AiEvidence first)
        {
            if (sources?.GetValueOrDefault(id) is { } source && SameGroup(source, first) &&
                (source.Metadata!.ServerTimestampUtc < first.Metadata!.ServerTimestampUtc ||
                 source.Metadata.ServerTimestampUtc == first.Metadata.ServerTimestampUtc &&
                 string.CompareOrdinal(source.MessageId, first.MessageId) < 0))
                return source;
            return priorById.GetValueOrDefault(id);
        }

        var leftCandidates = ReplyOverlap(left.TakeWhile(item => SameGroup(item, left[0])),
                id => FindEarlierSource(id, left[0]))
            .Concat(priorContext);
        var rightCandidates = SameGroup(left[^1], right[0])
            ? ReplyOverlap(right.TakeWhile(item => SameGroup(item, right[0])), id => FindEarlierSource(id, right[0]))
                .Concat(RecentOverlap(left, right[0]))
            : Enumerable.Empty<AiEvidence>();
        return (WithContext(left, leftCandidates), WithContext(right, rightCandidates));

        IReadOnlyList<AiEvidence> WithContext(AiEvidence[] own, IEnumerable<AiEvidence> candidates)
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
    /// runs, and a split falls between conversations rather than through them.
    /// </summary>
    internal static IOrderedEnumerable<CanonicalMessage> ReadingOrder(IEnumerable<CanonicalMessage> messages) =>
        messages.OrderBy(message => message.GroupId, StringComparer.Ordinal)
            .ThenBy(message => message.ServerTimestampUtc)
            .ThenBy(message => message.MessageId, StringComparer.Ordinal);

    /// <summary>
    /// Computes deterministic, question-independent cut indices strictly between distinct groups in
    /// <see cref="ReadingOrder"/> using minimax contiguous partitioning (Painter's Partition).
    /// Returns empty when fewer than 2 groups exist, text is below threshold, or splitting would not
    /// shrink the heaviest group shard by at least 20%.
    /// </summary>
    private static List<int> ComputeGroupShardCuts(
        IReadOnlyList<(string GroupId, AiEvidence Evidence, int TextBytes)> orderedEntries,
        long totalTextPayloadBytes, int maxParallelTextShards)
    {
        if (maxParallelTextShards <= 1 || orderedEntries.Count < 2 || totalTextPayloadBytes < ParallelShardMinimumTextBytes)
            return [];

        var runs = new List<(int StartIndex, long Weight)>();
        var runStart = 0;
        long runWeight = 0;
        var currentGroup = orderedEntries[0].GroupId;
        for (var index = 0; index < orderedEntries.Count; index++)
        {
            var entry = orderedEntries[index];
            if (!string.Equals(entry.GroupId, currentGroup, StringComparison.Ordinal))
            {
                runs.Add((runStart, runWeight));
                currentGroup = entry.GroupId;
                runStart = index;
                runWeight = 0;
            }
            // Add small per-message framing weight so dense short-message chats balance fairly against long posts.
            runWeight += entry.TextBytes + 64L;
        }
        runs.Add((runStart, runWeight));
        if (runs.Count < 2) return [];

        var shardCap = Math.Min(maxParallelTextShards, runs.Count);
        long low = 0;
        long totalWeight = 0;
        foreach (var run in runs)
        {
            if (run.Weight > low) low = run.Weight;
            totalWeight += run.Weight;
        }
        long high = totalWeight;
        while (low < high)
        {
            var mid = low + (high - low) / 2;
            var needed = 1;
            long acc = 0;
            foreach (var run in runs)
            {
                if (acc + run.Weight > mid)
                {
                    needed++;
                    acc = run.Weight;
                }
                else
                {
                    acc += run.Weight;
                }
            }
            if (needed <= shardCap) high = mid;
            else low = mid + 1;
        }

        // Only pay for cross-batch arrangement when sharding reduces the critical-path shard by >= 20%.
        if (low > totalWeight * 4 / 5) return [];

        var cuts = new List<int>(shardCap - 1);
        long currentWeight = 0;
        for (var index = 0; index < runs.Count; index++)
        {
            var run = runs[index];
            if (index > 0 && currentWeight + run.Weight > low)
            {
                cuts.Add(run.StartIndex);
                currentWeight = run.Weight;
            }
            else
            {
                currentWeight += run.Weight;
            }
        }
        return cuts;
    }

    internal static AiEvidence[] CaptureAttachmentEvidence(IReadOnlyList<AiEvidence>? evidence)
    {
        if (evidence is null || evidence.Count == 0) return [];
        if (evidence.Count > MaximumFullReadMessages) throw ResourceLimit();
        var captured = evidence.ToArray();
        if (captured.Length > MaximumFullReadMessages) throw ResourceLimit();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        long bytes = 0;
        foreach (var item in captured)
        {
            if (item is null || item.IsReadOnlyOverlapContext || item.ReadOnlyOverlapPrefix is not null ||
                !IsAttachmentId(item.MessageId) || !ids.Add(item.MessageId) ||
                string.IsNullOrWhiteSpace(item.Text) || item.Text.Contains('\0') ||
                string.IsNullOrWhiteSpace(item.SourceLabel) || item.SourceLabel.Length > 1024 ||
                item.SourceLabel.Any(char.IsControl)) throw InvalidAttachment();
            bytes += Encoding.UTF8.GetByteCount(item.Text) + Encoding.UTF8.GetByteCount(item.SourceLabel);
            if (bytes > MaximumFullReadTextBytes) throw ResourceLimit();
        }
        return captured;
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
        "所选范围超过本机全量读取保护上限（10万条或64 MiB）；请明确缩小时间范围，没有抽样或上传部分消息。");
}
