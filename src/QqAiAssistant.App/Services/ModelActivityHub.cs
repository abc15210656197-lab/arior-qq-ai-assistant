using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services;

public enum ModelPlanetKind
{
    Academic,
    Memory,
    Chat
}

public enum ModelMaterialKind
{
    Rules,
    Dedup,
    GroupBackground,
    QqMessages,
    Images,
    Profile,
    ChatHistory
}

public enum ModelCallOutcome
{
    Running,
    Succeeded,
    Cancelled,
    Failed,
    RateLimited
}

public sealed record ModelActivityMaterial(
    ModelMaterialKind Kind,
    string ShortName,
    string FullName,
    long Bytes,
    int Count,
    int SharePercent,
    string PreviewText,
    string PlainSummary = "")
{
    public string EffectivePlainSummary => string.IsNullOrWhiteSpace(PlainSummary) ? PreviewText : PlainSummary;
}

public sealed record ModelActivityCallSnapshot(
    string CallId,
    ModelPlanetKind Planet,
    TokenAuditProvider Provider,
    TokenAuditCallKind CallKind,
    string Title,
    string Subtitle,
    string ModelId,
    string? ReasoningEffort,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? FinishedAtUtc,
    ModelCallOutcome Outcome,
    string Stage,
    int StageIndex,
    long TotalInputBytes,
    IReadOnlyList<ModelActivityMaterial> Materials,
    string ReasoningText,
    string OutputText,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset? RetryAtUtc,
    AiTokenUsage? Usage)
{
    public bool IsActive => Outcome == ModelCallOutcome.Running;
    public bool CanAbort => Outcome == ModelCallOutcome.Running;
}

public sealed record ModelActivitySnapshot(
    IReadOnlyList<ModelActivityCallSnapshot> ActiveCalls,
    IReadOnlyList<ModelActivityCallSnapshot> RecentCalls,
    string ActiveModelId,
    bool IsRateLimited,
    DateTimeOffset? RateLimitRetryAtUtc,
    string? RateLimitMessage,
    long Version)
{
    public int ActiveCallCount => ActiveCalls.Count;
}

/// <summary>
/// In-memory session telemetry and live-abort hub covering all AI model calls across the application.
/// Full context previews, live streaming reasoning/output, and raw replies are kept strictly in memory
/// (never written as plaintext to disk) and bounded to the most recent 80 calls.
/// </summary>
public sealed class ModelActivityHub
{
    internal const int MaximumRecentCalls = 80;
    private const int MaximumReasoningChars = 12_000;
    private const int MaximumOutputChars = 24_000;
    private const int MaximumMaterialPreviewChars = 2_000;
    private const long StreamingNotifyMinIntervalTicks = TimeSpan.TicksPerMillisecond * 65;

    public static ModelActivityHub? Current { get; set; }

    private readonly Lock _gate = new();
    private readonly List<CallEntry> _active = [];
    private readonly LinkedList<ModelActivityCallSnapshot> _recent = new();
    private long _version;
    private string _lastModelId = LocalAiDefaults.PreferredModelId;
    private bool _isRateLimited;
    private DateTimeOffset? _rateLimitRetryAtUtc;
    private string? _rateLimitMessage;

    public event Action? Changed;

    internal static ModelActivityLease? TryBeginCall(
        TokenAuditProvider provider,
        AiRequest request,
        string? modelId,
        string? reasoningEffort,
        long wireInputBytes,
        long systemInstructionBytes,
        long systemInstructionChars,
        IReadOnlyList<HarnessImageAsset>? images,
        bool hasMaterialTools,
        bool streaming,
        CancellationToken callerToken,
        out CancellationToken effectiveToken)
    {
        var hub = Current;
        if (hub is null)
        {
            effectiveToken = callerToken;
            return null;
        }
        try
        {
            return hub.BeginCall(provider, request, modelId, reasoningEffort, wireInputBytes,
                systemInstructionBytes, systemInstructionChars, images, hasMaterialTools, streaming,
                callerToken, out effectiveToken);
        }
        catch
        {
            effectiveToken = callerToken;
            return null;
        }
    }

    internal static IProgress<AiStreamingProgress>? CombineProgress(
        IProgress<AiStreamingProgress>? outer,
        ModelActivityLease? lease)
    {
        if (lease is null) return outer;
        return new CompositeProgress(outer, lease);
    }

    internal ModelActivityLease BeginCall(
        TokenAuditProvider provider,
        AiRequest request,
        string? modelId,
        string? reasoningEffort,
        long wireInputBytes,
        long systemInstructionBytes,
        long systemInstructionChars,
        IReadOnlyList<HarnessImageAsset>? images,
        bool hasMaterialTools,
        bool streaming,
        CancellationToken callerToken,
        out CancellationToken effectiveToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var measurement = TokenAuditEvents.Measure(
            request,
            wireInputBytes,
            systemInstructionBytes,
            systemInstructionChars,
            images,
            hasMaterialTools,
            streaming);
        var planet = MapPlanet(measurement.CallKind);
        var materials = BuildMaterials(request, measurement, images);
        var resolvedModel = !string.IsNullOrWhiteSpace(modelId)
            ? modelId!
            : !string.IsNullOrWhiteSpace(request.ModelId) ? request.ModelId : _lastModelId;
        var (title, subtitle) = DescribeCall(request, measurement.CallKind, planet);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        var callId = Guid.NewGuid().ToString("N");
        var totalInputBytes = Math.Max(wireInputBytes, materials.Sum(m => m.Bytes));
        var entry = new CallEntry(
            callId,
            planet,
            provider,
            measurement.CallKind,
            title,
            subtitle,
            resolvedModel,
            string.IsNullOrWhiteSpace(reasoningEffort) ? request.ReasoningEffort : reasoningEffort,
            DateTimeOffset.UtcNow,
            totalInputBytes,
            materials,
            linked);

        lock (_gate)
        {
            _active.Add(entry);
            if (!string.IsNullOrWhiteSpace(resolvedModel)) _lastModelId = resolvedModel;
            _version++;
        }

        effectiveToken = linked.Token;
        RaiseChanged();
        return new ModelActivityLease(this, entry);
    }

    public ModelActivitySnapshot GetSnapshot()
    {
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            var effectiveRateLimited = _isRateLimited &&
                (_rateLimitRetryAtUtc is null || _rateLimitRetryAtUtc > now);
            var active = _active.Select(e => e.ToSnapshot()).ToArray();
            var recent = _recent.ToArray();
            var model = active.Length > 0 ? active[^1].ModelId : _lastModelId;
            return new ModelActivitySnapshot(
                active,
                recent,
                model,
                effectiveRateLimited,
                effectiveRateLimited ? _rateLimitRetryAtUtc : null,
                effectiveRateLimited ? _rateLimitMessage : null,
                _version);
        }
    }

    public bool AbortCall(string callId)
    {
        if (string.IsNullOrWhiteSpace(callId)) return false;
        CancellationTokenSource? toCancel = null;
        lock (_gate)
        {
            var match = _active.FirstOrDefault(e => string.Equals(e.CallId, callId, StringComparison.Ordinal));
            if (match is null) return false;
            match.AbortRequested = true;
            match.Stage = "正在中止…";
            toCancel = match.Cancellation;
            _version++;
        }
        try { toCancel.Cancel(); } catch (ObjectDisposedException) { }
        RaiseChanged();
        return true;
    }

    public int AbortPlanet(ModelPlanetKind planet)
    {
        List<CancellationTokenSource> targets = [];
        lock (_gate)
        {
            foreach (var entry in _active)
            {
                if (entry.Planet != planet) continue;
                entry.AbortRequested = true;
                entry.Stage = "正在中止…";
                targets.Add(entry.Cancellation);
            }
            if (targets.Count > 0) _version++;
        }
        foreach (var cts in targets)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (targets.Count > 0) RaiseChanged();
        return targets.Count;
    }

    public void ClearRecentCalls()
    {
        lock (_gate)
        {
            if (_recent.Count == 0) return;
            _recent.Clear();
            _version++;
        }
        RaiseChanged();
    }

    public void ClearRateLimitNotice()
    {
        lock (_gate)
        {
            if (!_isRateLimited) return;
            _isRateLimited = false;
            _rateLimitRetryAtUtc = null;
            _rateLimitMessage = null;
            _version++;
        }
        RaiseChanged();
    }

    /// <summary>Allows external workflow components (e.g. academic store snapshot) to surface known provider cooldown.</summary>
    public void ObserveProviderCooldown(DateTimeOffset? retryAtUtc, string? message = null)
    {
        var now = DateTimeOffset.UtcNow;
        var changed = false;
        lock (_gate)
        {
            if (retryAtUtc is { } until && until > now)
            {
                if (!_isRateLimited || _rateLimitRetryAtUtc != until)
                {
                    _isRateLimited = true;
                    _rateLimitRetryAtUtc = until;
                    _rateLimitMessage = string.IsNullOrWhiteSpace(message)
                        ? "模型频率或额度受限，正在等待自动退避重试。"
                        : message;
                    _version++;
                    changed = true;
                }
            }
        }
        if (changed) RaiseChanged();
    }

    internal void UpdateProgress(CallEntry entry, AiStreamingProgress progress)
    {
        var shouldNotify = false;
        var nowTicks = DateTime.UtcNow.Ticks;
        lock (_gate)
        {
            if (!_active.Contains(entry)) return;
            var changed = false;
            if (!string.IsNullOrWhiteSpace(progress.Stage) &&
                !string.Equals(entry.Stage, progress.Stage, StringComparison.Ordinal))
            {
                entry.Stage = progress.Stage!;
                entry.StageIndex = Math.Max(entry.StageIndex, 2);
                changed = true;
            }
            if (!string.IsNullOrEmpty(progress.ReasoningDelta))
            {
                entry.AppendReasoning(progress.ReasoningDelta);
                if (entry.StageIndex < 2)
                {
                    entry.Stage = "模型正在思考";
                    entry.StageIndex = 2;
                }
                changed = true;
            }
            if (!string.IsNullOrEmpty(progress.Text))
            {
                entry.SetOutput(progress.Text);
                entry.Stage = entry.Planet switch
                {
                    ModelPlanetKind.Academic => "模型核对输出中",
                    ModelPlanetKind.Memory => "模型提炼输出中",
                    _ => "流式作答中"
                };
                entry.StageIndex = 2;
                changed = true;
            }
            if (changed)
            {
                _version++;
                if (nowTicks - entry.LastNotifyTicks >= StreamingNotifyMinIntervalTicks ||
                    !string.IsNullOrWhiteSpace(progress.Stage))
                {
                    entry.LastNotifyTicks = nowTicks;
                    shouldNotify = true;
                }
            }
        }
        if (shouldNotify) RaiseChanged();
    }

    internal void FinishCall(
        CallEntry entry,
        ModelCallOutcome outcome,
        string? rawOutput,
        AiTokenUsage? usage,
        string? errorCode,
        string? errorMessage,
        DateTimeOffset? retryAtUtc)
    {
        lock (_gate)
        {
            if (!_active.Remove(entry)) return;
            entry.Outcome = outcome;
            entry.FinishedAtUtc = DateTimeOffset.UtcNow;
            entry.Usage = usage;
            entry.ErrorCode = errorCode;
            entry.ErrorMessage = errorMessage;
            entry.RetryAtUtc = retryAtUtc;
            if (!string.IsNullOrEmpty(rawOutput)) entry.SetOutput(rawOutput);
            entry.Stage = outcome switch
            {
                ModelCallOutcome.Succeeded => "已完成",
                ModelCallOutcome.Cancelled => entry.AbortRequested ? "已手动中止" : "已取消",
                ModelCallOutcome.RateLimited => "频率或额度受限",
                _ => "调用失败"
            };
            entry.StageIndex = outcome == ModelCallOutcome.Succeeded ? 3 : entry.StageIndex;

            if (outcome == ModelCallOutcome.Succeeded)
            {
                _isRateLimited = false;
                _rateLimitRetryAtUtc = null;
                _rateLimitMessage = null;
            }
            else if (outcome == ModelCallOutcome.RateLimited)
            {
                _isRateLimited = true;
                _rateLimitRetryAtUtc = retryAtUtc ?? DateTimeOffset.UtcNow.AddMinutes(2);
                _rateLimitMessage = string.IsNullOrWhiteSpace(errorMessage)
                    ? "上游返回频率或额度受限，等待自动重试。"
                    : errorMessage;
            }

            _recent.AddFirst(entry.ToSnapshot());
            while (_recent.Count > MaximumRecentCalls) _recent.RemoveLast();
            _version++;
        }
        RaiseChanged();
    }

    internal static bool IsRateLimitException(Exception error, out string? code, out string? message, out DateTimeOffset? retryAtUtc)
    {
        if (error is LocalAiException local)
        {
            code = local.Code;
            message = local.Message;
            retryAtUtc = local.RetryAtUtc;
            return local.IsAccountQuota ||
                local.RetryAtUtc is not null ||
                local.Code is "rate_limited" or "quota_exceeded" or "too_many_requests" or "usage_limit_reached";
        }
        code = error.GetType().Name;
        message = error.Message;
        retryAtUtc = null;
        return false;
    }

    internal static ModelPlanetKind MapPlanet(TokenAuditCallKind kind) => kind switch
    {
        TokenAuditCallKind.AcademicGroupBackground or
        TokenAuditCallKind.AcademicMemoryLearning or
        TokenAuditCallKind.MemoryEdit => ModelPlanetKind.Memory,

        TokenAuditCallKind.ChatDirect or
        TokenAuditCallKind.ChatRouting or
        TokenAuditCallKind.ChatPublicWeb or
        TokenAuditCallKind.ChatFullReadExtraction or
        TokenAuditCallKind.ChatFullReadReview or
        TokenAuditCallKind.ChatFullReadArrangement or
        TokenAuditCallKind.ChatFullReadQuoteRepair => ModelPlanetKind.Chat,

        _ => ModelPlanetKind.Academic
    };

    private static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);

    private static (string Title, string Subtitle) DescribeCall(AiRequest request, TokenAuditCallKind kind, ModelPlanetKind planet)
    {
        var group = !string.IsNullOrWhiteSpace(request.AcademicGroupName)
            ? request.AcademicGroupName!.Trim()
            : ExtractGroupNameFromRequest(request);
        var kindLabel = kind switch
        {
            TokenAuditCallKind.AcademicOfficial => "学业整理 · 官方通知",
            TokenAuditCallKind.AcademicOfficialLookup => "学业整理 · 补查上下文",
            TokenAuditCallKind.AcademicOfficialRepair => "学业整理 · 核对纠偏",
            TokenAuditCallKind.AcademicOfficialRecheck => "学业整理 · 原卡复核",
            TokenAuditCallKind.AcademicCommunity => "学业整理 · 社群通知",
            TokenAuditCallKind.AcademicCommunityChronological => "学业整理 · 顺序整理",
            TokenAuditCallKind.AcademicCommunityLookup => "学业整理 · 社群补查",
            TokenAuditCallKind.AcademicCommunityRepair => "学业整理 · 社群纠偏",
            TokenAuditCallKind.AcademicScheduleReview => "学业整理 · 日程核实",
            TokenAuditCallKind.AcademicCardMigration => "学业整理 · 卡片迁移",
            TokenAuditCallKind.AcademicKnowledgeReview => "学业整理 · 知识审阅",
            TokenAuditCallKind.AcademicKnowledgeMigration => "学业整理 · 知识整理",
            TokenAuditCallKind.AcademicGroupBackground => DetectGroupBackgroundSubPhase(request),
            TokenAuditCallKind.AcademicMemoryLearning => "群聊记忆 · 规则学习",
            TokenAuditCallKind.MemoryEdit => "群聊记忆 · AI 帮改",
            TokenAuditCallKind.ChatRouting => "主对话 · 路由分析",
            TokenAuditCallKind.ChatPublicWeb => "主对话 · 公开网页检索",
            TokenAuditCallKind.ChatFullReadExtraction => "主对话 · 全量深读提取",
            TokenAuditCallKind.ChatFullReadReview => "主对话 · 证据核查",
            TokenAuditCallKind.ChatFullReadArrangement => "主对话 · 整理回答",
            TokenAuditCallKind.ChatFullReadQuoteRepair => "主对话 · 引用修复",
            TokenAuditCallKind.ChatAcademicImport => "学业整理 · 对话导入卡片",
            _ => "主对话 · 直接作答"
        };

        var title = group is not null
            ? group
            : planet switch
            {
                ModelPlanetKind.Academic => "学业整理任务",
                ModelPlanetKind.Memory => "群聊记忆任务",
                _ => TruncateSingleLine(request.Question, 36) is { Length: > 0 } q ? q : "当前对话窗口"
            };
        return (title, kindLabel);
    }

    private static string DetectGroupBackgroundSubPhase(AiRequest request)
    {
        if (request.Evidence is { Count: > 0 })
        {
            var hasPreviousMemory = request.Evidence.Any(e =>
                e?.SourceLabel?.Contains("previous_memory", StringComparison.Ordinal) == true);
            if (hasPreviousMemory) return "群聊记忆 · 增量更新";
            var hasBatchNotes = request.Evidence.Any(e =>
                e?.AcademicLearningContext?.Contains("derived_batch_notes", StringComparison.Ordinal) == true);
            if (hasBatchNotes) return "群聊记忆 · 综合整理";
        }
        return "群聊记忆 · 阅读群消息";
    }

    private static string? ExtractGroupNameFromRequest(AiRequest request)
    {
        if (request.Evidence is not { Count: > 0 }) return null;
        foreach (var ev in request.Evidence)
        {
            if (ev is null) continue;
            var fromCtx = ExtractGroupNameFromLearningContext(ev.AcademicLearningContext);
            if (!string.IsNullOrWhiteSpace(fromCtx)) return fromCtx;
            if (!string.IsNullOrWhiteSpace(ev.SourceLabel) && !ev.SourceLabel.TrimStart().StartsWith('{'))
            {
                var label = ev.SourceLabel.Trim();
                var sep = label.IndexOf(" · ", StringComparison.Ordinal);
                if (sep > 0) return label[..sep].Trim();
            }
        }
        return null;
    }

    private static string? ExtractGroupNameFromLearningContext(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("group_name", out var gn) && gn.ValueKind == JsonValueKind.String)
            {
                var name = gn.GetString()?.Trim();
                if (!string.IsNullOrEmpty(name)) return name;
            }
            if (root.TryGetProperty("original_sources", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("group_name", out var ogn) && ogn.ValueKind == JsonValueKind.String)
                    {
                        var name = ogn.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(name)) return name;
                    }
                }
            }
        }
        catch { /* Non-JSON learning context is ignored safely. */ }
        return null;
    }

    private static IReadOnlyList<ModelActivityMaterial> BuildMaterials(
        AiRequest request,
        TokenAuditMeasurement m,
        IReadOnlyList<HarnessImageAsset>? images)
    {
        var raw = new List<(ModelMaterialKind Kind, string Short, string Full, long Bytes, int Count, string RawPreview, string PlainSummary)>();

        // 1. 整理说明与规则
        var rulesBytes = m.SystemInstructionBytes +
            (m.CallKind is TokenAuditCallKind.ChatDirect or TokenAuditCallKind.ChatPublicWeb ? 0 : m.QuestionBytes) +
            m.DynamicBreakdown.ReadingRulesBytes +
            m.DynamicBreakdown.ManualRejectBytes +
            m.DynamicBreakdown.RelevanceRulesBytes +
            m.DynamicBreakdown.ClarificationsBytes;
        if (rulesBytes > 0)
        {
            var rawSb = new StringBuilder();
            if (m.SystemInstructionBytes > 0) rawSb.AppendLine($"系统规则指令：{FormatBytes(m.SystemInstructionBytes)}");
            if (!string.IsNullOrWhiteSpace(request.AcademicBatchExtraRules))
                rawSb.AppendLine("附加按需规则：" + TruncateBlock(request.AcademicBatchExtraRules, 420));
            if (m.DynamicBreakdown.ReadingRulesBytes > 0) rawSb.AppendLine($"用户读取规则：{FormatBytes(m.DynamicBreakdown.ReadingRulesBytes)}");
            if (m.DynamicBreakdown.ManualRejectBytes > 0) rawSb.AppendLine($"手动拒收规则：{FormatBytes(m.DynamicBreakdown.ManualRejectBytes)}");
            if (m.DynamicBreakdown.RelevanceRulesBytes > 0) rawSb.AppendLine($"相关性学习规则：{FormatBytes(m.DynamicBreakdown.RelevanceRulesBytes)}");
            if (m.DynamicBreakdown.ClarificationsBytes > 0) rawSb.AppendLine($"已确认澄清答复：{FormatBytes(m.DynamicBreakdown.ClarificationsBytes)}");
            if (!string.IsNullOrWhiteSpace(request.Question) &&
                m.CallKind is not (TokenAuditCallKind.ChatDirect or TokenAuditCallKind.ChatPublicWeb))
                rawSb.AppendLine("\n任务说明片段：\n" + TruncateBlock(request.Question, 600));

            var plain = BuildPlainRulesSummary(request, m);
            raw.Add((ModelMaterialKind.Rules, "整理说明", "整理说明与规则", rulesBytes, 1,
                TruncateBlock(rawSb.ToString(), MaximumMaterialPreviewChars), plain));
        }

        // 2. 已建事项查重清单
        var dedupBytes = m.ComparisonBytes + m.OpenFragmentsBytes + m.DynamicBreakdown.ScheduleBytes;
        var dedupCount = m.ComparisonCount + m.OpenFragmentsCount;
        if (dedupBytes > 0 || dedupCount > 0)
        {
            var rawSb = new StringBuilder();
            if (m.ComparisonCount > 0) rawSb.AppendLine($"已建事项查重条目：{m.ComparisonCount} 项（{FormatBytes(m.ComparisonBytes)}）");
            if (m.OpenFragmentsCount > 0) rawSb.AppendLine($"未结存疑碎片：{m.OpenFragmentsCount} 条（{FormatBytes(m.OpenFragmentsBytes)}）");
            if (m.DynamicBreakdown.ScheduleBytes > 0) rawSb.AppendLine($"课表与学业日程：{FormatBytes(m.DynamicBreakdown.ScheduleBytes)}");
            foreach (var item in request.AcademicSavedItemComparisons.Take(10))
                rawSb.AppendLine($"· [{item.Kind}] {item.Title}");
            foreach (var item in request.AcademicExistingItems.Take(8))
                rawSb.AppendLine($"· {item.Title}");

            var plain = BuildPlainDedupSummary(request, m);
            raw.Add((ModelMaterialKind.Dedup, "查重清单", "已建事项查重清单", Math.Max(dedupBytes, 1), Math.Max(dedupCount, 1),
                TruncateBlock(rawSb.ToString(), MaximumMaterialPreviewChars), plain));
        }

        // 3. 群聊背景与知识卡
        var groupBgBytes = m.DynamicBreakdown.GroupBackgroundBytes + m.DynamicBreakdown.OtherBytes;
        if (groupBgBytes > 0)
        {
            var rawSnippet = ExtractGroupBackgroundPreview(request.DynamicContextMemory);
            var plain = BuildPlainGroupBackgroundSummary(request.DynamicContextMemory, ExtractGroupNameFromRequest(request) ?? request.AcademicGroupName);
            raw.Add((ModelMaterialKind.GroupBackground, "群聊背景", "群聊背景与知识卡", groupBgBytes, 1,
                TruncateBlock(rawSnippet, MaximumMaterialPreviewChars), plain));
        }

        // 4. 本批 QQ 原消息
        var totalEvCount = m.EvidenceAnchorCount + m.EvidenceContextCount + m.EvidenceTranscriptCount + m.EvidenceLinkedMaterialCount;
        if (m.EvidenceBytes > 0 || totalEvCount > 0)
        {
            var rawSb = new StringBuilder();
            rawSb.AppendLine($"共 {totalEvCount} 条消息（锚点 {m.EvidenceAnchorCount} · 上下文 {m.EvidenceContextCount} · 关联材料 {m.EvidenceLinkedMaterialCount}）");
            if (request.Evidence is { Count: > 0 })
            {
                var shown = 0;
                foreach (var ev in request.Evidence)
                {
                    if (ev is null) continue;
                    var src = string.IsNullOrWhiteSpace(ev.SourceLabel) ? ev.MessageId : ev.SourceLabel;
                    rawSb.AppendLine($"· {src}：{TruncateSingleLine(ev.Text, 120)}");
                    if (++shown >= 8) break;
                }
                if (request.Evidence.Count > shown)
                    rawSb.AppendLine($"…其余 {request.Evidence.Count - shown} 条消息略");
            }
            var plain = BuildPlainQqMessagesSummary(request, m, totalEvCount);
            raw.Add((ModelMaterialKind.QqMessages, "QQ消息", "本批 QQ 原消息", Math.Max(m.EvidenceBytes, 1), Math.Max(totalEvCount, 1),
                TruncateBlock(rawSb.ToString(), MaximumMaterialPreviewChars), plain));
        }

        // 5. 图片与文件附件
        var effectiveImages = images ?? request.AcademicImages;
        if (m.ImagesCount > 0)
        {
            var rawSb = new StringBuilder();
            rawSb.AppendLine($"共附带 {m.ImagesCount} 张图片（编码后 {FormatBytes(m.ImagesEncodedBytes)}，估算视觉 token 上界 {m.ImagesTokenUpperBound:N0}）");
            if (effectiveImages is { Count: > 0 })
            {
                foreach (var img in effectiveImages.Take(6))
                {
                    if (img is null) continue;
                    rawSb.AppendLine($"· {img.Id} ({img.MimeType}, {FormatBytes(img.EncodedBytes.Length)})");
                }
            }
            var plain = BuildPlainImagesSummary(m, effectiveImages);
            raw.Add((ModelMaterialKind.Images, "图片附件", "图片与文件附件", Math.Max(m.ImagesEncodedBytes, 1), m.ImagesCount,
                TruncateBlock(rawSb.ToString(), MaximumMaterialPreviewChars), plain));
        }

        // 6. 个人整体记忆
        var profileBytes = m.WorkspaceMemoryBytes + m.WorkspaceFeedbackBytes;
        if (profileBytes > 0)
        {
            var rawPreview = !string.IsNullOrWhiteSpace(request.WorkspaceMemory)
                ? TruncateBlock(request.WorkspaceMemory, 900)
                : "包含用户近期反馈偏好。";
            var plain = BuildPlainProfileSummary(request, m);
            raw.Add((ModelMaterialKind.Profile, "整体记忆", "个人整体记忆", profileBytes, 1, rawPreview, plain));
        }

        // 7. 当前会话历史
        var histBytes = m.ConversationTurnsBytes +
            (m.CallKind is TokenAuditCallKind.ChatDirect or TokenAuditCallKind.ChatPublicWeb ? m.QuestionBytes : 0);
        if (histBytes > 0 || m.ConversationTurnsCount > 0)
        {
            var rawSb = new StringBuilder();
            if (m.ConversationTurnsCount > 0) rawSb.AppendLine($"历史对话轮次：{m.ConversationTurnsCount} 轮");
            if (m.CallKind is TokenAuditCallKind.ChatDirect or TokenAuditCallKind.ChatPublicWeb && !string.IsNullOrWhiteSpace(request.Question))
                rawSb.AppendLine($"本轮提问：{TruncateSingleLine(request.Question, 240)}");
            if (request.ConversationTurns is { Count: > 0 })
            {
                foreach (var turn in request.ConversationTurns.TakeLast(4))
                {
                    if (turn is null) continue;
                    rawSb.AppendLine($"问：{TruncateSingleLine(turn.Question, 100)}");
                }
            }
            var plain = BuildPlainHistorySummary(request, m);
            raw.Add((ModelMaterialKind.ChatHistory, "对话历史", "当前会话历史", Math.Max(histBytes, 1), Math.Max(m.ConversationTurnsCount, 1),
                TruncateBlock(rawSb.ToString(), MaximumMaterialPreviewChars), plain));
        }

        var sumBytes = raw.Sum(x => x.Bytes);
        if (sumBytes <= 0) return [];

        return raw
            .OrderByDescending(x => x.Bytes)
            .Select(x => new ModelActivityMaterial(
                x.Kind,
                x.Short,
                x.Full,
                x.Bytes,
                x.Count,
                Math.Max(1, (int)Math.Round(x.Bytes * 100.0 / sumBytes)),
                string.IsNullOrWhiteSpace(x.RawPreview) ? "（无额外原始内容）" : x.RawPreview,
                string.IsNullOrWhiteSpace(x.PlainSummary) ? x.RawPreview : x.PlainSummary))
            .ToArray();
    }

    private static string BuildPlainRulesSummary(AiRequest request, TokenAuditMeasurement m)
    {
        var sb = new StringBuilder();
        var goal = m.CallKind switch
        {
            TokenAuditCallKind.AcademicGroupBackground =>
                "告诉模型怎么总结这个群：通读本批群消息，用自然语言提炼群用途、常见发布者角色、近期推进事项和仍需你确认的问题，不能把群友猜测当成正式规定。",
            TokenAuditCallKind.AcademicMemoryLearning =>
                "告诉模型如何从你的操作与群聊中学习长期规则和术语简称，不覆盖你已手动确认的内容。",
            TokenAuditCallKind.MemoryEdit =>
                "告诉模型按你的修改意见润色或调整当前记忆条目，保留原意与来源依据。",
            TokenAuditCallKind.AcademicOfficial or TokenAuditCallKind.AcademicOfficialLookup or TokenAuditCallKind.AcademicOfficialRepair or TokenAuditCallKind.AcademicOfficialRecheck =>
                "告诉模型怎么筛选学业通知：从官方通知群找出作业、考试、讲座、报名截止等有效事项，对照查重清单避免重复建卡，过滤闲聊与过期旧闻。",
            TokenAuditCallKind.AcademicCommunity or TokenAuditCallKind.AcademicCommunityChronological or TokenAuditCallKind.AcademicCommunityLookup or TokenAuditCallKind.AcademicCommunityRepair =>
                "告诉模型怎么读社群与兴趣群消息：识别真正对你有用且尚未过期的活动或截止提醒，跳过日常水群讨论。",
            TokenAuditCallKind.AcademicScheduleReview =>
                "告诉模型复核已有日程和待办的时间、地点与完成状态，只纠正有原文依据的变化。",
            TokenAuditCallKind.ChatDirect or TokenAuditCallKind.ChatPublicWeb =>
                "告诉模型严格依据你勾选的 QQ 消息和补充资料回答你的提问，并标明原文依据；材料里没写的不编造。",
            TokenAuditCallKind.ChatFullReadExtraction or TokenAuditCallKind.ChatFullReadReview or TokenAuditCallKind.ChatFullReadArrangement or TokenAuditCallKind.ChatFullReadQuoteRepair =>
                "告诉模型分阶段通读较长的聊天记录：先找全相关线索，再核对原文引用，最后汇总成清晰回答。",
            _ => "附带本次任务的标准处理规则与输出格式要求。"
        };
        sb.AppendLine(goal);

        var extras = new List<string>(4);
        if (m.DynamicBreakdown.ReadingRulesBytes > 0) extras.Add("你的阅读偏好规则");
        if (m.DynamicBreakdown.ManualRejectBytes > 0) extras.Add("你手动拒收过的例子");
        if (m.DynamicBreakdown.RelevanceRulesBytes > 0) extras.Add("系统学到的相关性规则");
        if (m.DynamicBreakdown.ClarificationsBytes > 0) extras.Add("你亲自回答过的澄清");
        if (!string.IsNullOrWhiteSpace(request.AcademicBatchExtraRules)) extras.Add("本批按需补充规则");

        if (extras.Count > 0)
            sb.Append($"同时带上了：{string.Join("、", extras)}。");
        else
            sb.Append("本次只带了系统内置规则，没有附带额外个人规则。");
        return sb.ToString().TrimEnd();
    }

    private static string BuildPlainDedupSummary(AiRequest request, TokenAuditMeasurement m)
    {
        var sb = new StringBuilder();
        var itemCount = Math.Max(m.ComparisonCount, request.AcademicSavedItemComparisons.Count + request.AcademicExistingItems.Count);
        if (itemCount > 0)
            sb.Append($"送入了 {itemCount} 条你已经保存的日程/待办，让模型对照核查，避免同一件事重复建卡");
        else
            sb.Append("送入了当前日程与存疑碎片供核对");

        if (m.OpenFragmentsCount > 0)
            sb.Append($"；另外附带 {m.OpenFragmentsCount} 条还没补全信息的存疑碎片");
        sb.AppendLine("。");

        var titles = new List<string>(8);
        foreach (var item in request.AcademicSavedItemComparisons.Take(6))
        {
            var kindText = item.Kind switch
            {
                AcademicItemKind.Task => "待办",
                AcademicItemKind.Event => "日程",
                AcademicItemKind.Notice => "提醒",
                _ => item.Kind.ToString()
            };
            titles.Add($"{item.Title}（{kindText}）");
        }
        if (titles.Count == 0)
        {
            foreach (var item in request.AcademicExistingItems.Take(6))
                titles.Add(item.Title);
        }
        if (titles.Count > 0)
        {
            sb.AppendLine("包含事项示例：");
            for (var i = 0; i < titles.Count; i++)
                sb.AppendLine($"{i + 1}. {TruncateSingleLine(titles[i], 42)}");
        }
        return sb.ToString().TrimEnd();
    }

    private static string BuildPlainGroupBackgroundSummary(string? dynamicMemory, string? groupName)
    {
        var targetLabel = !string.IsNullOrWhiteSpace(groupName) ? $"「{groupName}」" : "这个群";
        if (string.IsNullOrWhiteSpace(dynamicMemory))
            return $"{targetLabel}目前没有已保存的群聊背景或知识卡。";

        var items = new List<string>(8);
        var sawStructuredJson = false;
        var hasAnyNonEmptyJsonValue = false;

        foreach (var rawLine in dynamicMemory.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            var jsonStart = line.IndexOf('{');
            if (jsonStart >= 0)
            {
                var candidate = line[jsonStart..];
                try
                {
                    using var doc = JsonDocument.Parse(candidate);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        sawStructuredJson = true;
                        CollectPlainGroupBackgroundObject(doc.RootElement, items, ref hasAnyNonEmptyJsonValue);
                        continue;
                    }
                }
                catch { /* Fall through to plain line check. */ }
            }
            if (!line.StartsWith("群聊背景用于理解", StringComparison.Ordinal) &&
                !line.StartsWith('{') && !line.StartsWith('}') &&
                line.Length > 2 && items.Count < 6)
            {
                items.Add(TruncateSingleLine(line, 110));
            }
        }

        // Also try parsing the whole string as a single multi-line JSON object.
        if (!sawStructuredJson && dynamicMemory.TrimStart().StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(dynamicMemory);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    sawStructuredJson = true;
                    CollectPlainGroupBackgroundObject(doc.RootElement, items, ref hasAnyNonEmptyJsonValue);
                }
            }
            catch { }
        }

        if (sawStructuredJson && !hasAnyNonEmptyJsonValue && items.Count == 0)
        {
            return $"{targetLabel}目前还没有已保存的群聊简介、知识卡或你的手动备注。\n本轮只向模型送入了一个空模板（表示暂无旧背景可参考，请模型根据本批消息从头提炼）。";
        }

        if (items.Count > 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"向模型提供了{targetLabel}的已有背景与备注，用来理解群内简称与语境：");
            foreach (var it in items.Take(6))
                sb.AppendLine("· " + it);
            return sb.ToString().TrimEnd();
        }

        return $"向模型提供了{targetLabel}的已有背景资料：\n{TruncateBlock(dynamicMemory, 240)}";
    }

    private static void CollectPlainGroupBackgroundObject(JsonElement obj, List<string> items, ref bool hasAnyNonEmpty)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            var val = prop.Value;
            if (val.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            if (val.ValueKind == JsonValueKind.String)
            {
                var s = val.GetString()?.Trim();
                if (string.IsNullOrEmpty(s)) continue;
                hasAnyNonEmpty = true;
                var label = FriendlyGroupFieldLabel(prop.Name);
                items.Add($"{label}：{TruncateSingleLine(s, 120)}");
            }
            else if (val.ValueKind == JsonValueKind.Array)
            {
                var count = val.GetArrayLength();
                if (count == 0) continue;
                hasAnyNonEmpty = true;
                var label = FriendlyGroupFieldLabel(prop.Name);
                var previewItems = new List<string>(3);
                foreach (var el in val.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString()))
                        previewItems.Add(TruncateSingleLine(el.GetString(), 50));
                    else if (el.ValueKind == JsonValueKind.Object)
                    {
                        var text = TryReadStringProp(el, "summary") ?? TryReadStringProp(el, "answer") ?? TryReadStringProp(el, "question") ?? TryReadStringProp(el, "value");
                        if (!string.IsNullOrWhiteSpace(text)) previewItems.Add(TruncateSingleLine(text, 50));
                    }
                    if (previewItems.Count >= 2) break;
                }
                items.Add(previewItems.Count > 0
                    ? $"{label}（共 {count} 条）：{string.Join("；", previewItems)}"
                    : $"{label}：共 {count} 条记录");
            }
            else if (val.ValueKind == JsonValueKind.Object)
            {
                var nested = new List<string>(4);
                var nestedHas = false;
                CollectPlainGroupBackgroundObject(val, nested, ref nestedHas);
                if (nestedHas)
                {
                    hasAnyNonEmpty = true;
                    items.AddRange(nested);
                }
            }
        }
    }

    private static string FriendlyGroupFieldLabel(string key) => key switch
    {
        "derived_group_background" or "group_background" or "background" => "已有群聊简介",
        "group_purpose" or "purpose" => "群用途",
        "knowledge_card" or "knowledge_cards" => "群内知识卡",
        "user_group_note" or "user_note" => "你写的群备注",
        "user_confirmed_clarifications" or "confirmed_clarifications" or "clarifications" => "你确认过的澄清",
        "summary" => "摘要",
        _ => key
    };

    private static string BuildPlainQqMessagesSummary(AiRequest request, TokenAuditMeasurement m, int totalEvCount)
    {
        var sb = new StringBuilder();
        var groupNames = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(request.AcademicGroupName))
            groupNames.Add(request.AcademicGroupName!.Trim());

        var currentCount = 0;
        var contextCount = 0;
        var prevMemoryCount = 0;
        DateTimeOffset? minTime = null;
        DateTimeOffset? maxTime = null;
        var excerpts = new List<string>(6);

        if (request.Evidence is { Count: > 0 })
        {
            foreach (var ev in request.Evidence)
            {
                if (ev is null) continue;
                var (scope, sender, group, sentAt) = ParseEvidenceMeta(ev);
                if (!string.IsNullOrWhiteSpace(group)) groupNames.Add(group!);
                if (sentAt is { } ts)
                {
                    if (minTime is null || ts < minTime) minTime = ts;
                    if (maxTime is null || ts > maxTime) maxTime = ts;
                }
                if (scope == "previous_memory") prevMemoryCount++;
                else if (scope == "preceding" || scope == "context") contextCount++;
                else currentCount++;

                if (excerpts.Count < 5 && scope != "previous_memory" && !string.IsNullOrWhiteSpace(ev.Text))
                {
                    var who = !string.IsNullOrWhiteSpace(sender) ? sender! : "群消息";
                    var timeTag = sentAt is { } t ? $"（{t.ToOffset(BeijingOffset):MM-dd HH:mm}）" : "";
                    excerpts.Add($"· {who}{timeTag}：{TruncateSingleLine(ev.Text, 64)}");
                }
            }
        }

        var groupLabel = groupNames.Count switch
        {
            0 => "当前选中会话",
            1 => $"「{groupNames.First()}」",
            <= 3 => string.Join("、", groupNames.Select(g => $"「{g}」")),
            _ => $"{string.Join("、", groupNames.Take(2).Select(g => $"「{g}」"))} 等 {groupNames.Count} 个会话"
        };

        var msgTotal = Math.Max(totalEvCount, currentCount + contextCount);
        var timeSpanText = minTime is { } lo && maxTime is { } hi
            ? (lo.ToOffset(BeijingOffset).Date == hi.ToOffset(BeijingOffset).Date
                ? $"，时间 {lo.ToOffset(BeijingOffset):MM-dd HH:mm}～{hi.ToOffset(BeijingOffset):HH:mm}"
                : $"，时间 {lo.ToOffset(BeijingOffset):MM-dd} 至 {hi.ToOffset(BeijingOffset):MM-dd}")
            : "";

        sb.AppendLine($"读取了来自{groupLabel}的 {msgTotal} 条聊天记录{timeSpanText}。");

        if (prevMemoryCount > 0)
            sb.AppendLine($"同时附带 {prevMemoryCount} 段此前已存的旧群记忆，方便模型做增量合并。");
        else if (m.EvidenceAnchorCount > 0 && m.EvidenceContextCount > 0)
            sb.AppendLine($"其中 {m.EvidenceAnchorCount} 条是本次要处理的新消息，{m.EvidenceContextCount} 条是用来补全前因后果的邻近上下文。");
        else if (contextCount > 0 && currentCount > 0)
            sb.AppendLine($"其中 {currentCount} 条是本轮重点阅读的新消息，{contextCount} 条是前文衔接上下文。");

        if (excerpts.Count > 0)
        {
            sb.AppendLine("消息内容摘录：");
            foreach (var ex in excerpts) sb.AppendLine(ex);
            if (currentCount + contextCount > excerpts.Count)
                sb.AppendLine($"…其余 {Math.Max(1, (currentCount + contextCount) - excerpts.Count)} 条略");
        }
        return sb.ToString().TrimEnd();
    }

    private static (string Scope, string? Sender, string? Group, DateTimeOffset? SentAt) ParseEvidenceMeta(AiEvidence ev)
    {
        var scope = "current";
        string? sender = null;
        string? group = null;
        DateTimeOffset? sentAt = null;

        if (!string.IsNullOrWhiteSpace(ev.SourceLabel))
        {
            var label = ev.SourceLabel.Trim();
            if (label.StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(label);
                    var r = doc.RootElement;
                    if (r.ValueKind == JsonValueKind.Object)
                    {
                        scope = TryReadStringProp(r, "record_scope") ?? scope;
                        sentAt = TryReadDateProp(r, "sent_at");
                        sender = TryReadStringProp(r, "sender");
                    }
                }
                catch { }
            }
            else
            {
                var sep = label.IndexOf(" · ", StringComparison.Ordinal);
                if (sep > 0)
                {
                    group = label[..sep].Trim();
                    sender = label[(sep + 3)..].Trim();
                }
                else
                {
                    sender = label;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(ev.AcademicLearningContext))
        {
            try
            {
                using var doc = JsonDocument.Parse(ev.AcademicLearningContext);
                var r = doc.RootElement;
                if (r.ValueKind == JsonValueKind.Object)
                {
                    group ??= TryReadStringProp(r, "group_name");
                    sentAt ??= TryReadDateProp(r, "source_sent_at");
                    if (r.TryGetProperty("original_sources", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in arr.EnumerateArray())
                        {
                            if (el.ValueKind != JsonValueKind.Object) continue;
                            group ??= TryReadStringProp(el, "group_name");
                            sender ??= TryReadStringProp(el, "sender");
                            sentAt ??= TryReadDateProp(el, "source_sent_at");
                            break;
                        }
                    }
                }
            }
            catch { }
        }
        return (scope, sender, group, sentAt);
    }

    private static string BuildPlainImagesSummary(TokenAuditMeasurement m, IReadOnlyList<HarnessImageAsset>? images)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"随消息附带了 {m.ImagesCount} 张图片（合计 {FormatBytes(m.ImagesEncodedBytes)}），交由模型直接看图识别文字、通知海报或表格。");
        if (images is { Count: > 0 })
        {
            var idx = 0;
            foreach (var img in images.Take(4))
            {
                if (img is null) continue;
                idx++;
                sb.AppendLine($"· 图片 {idx}：{FormatBytes(img.EncodedBytes.Length)}（{img.MimeType}）");
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static string BuildPlainProfileSummary(AiRequest request, TokenAuditMeasurement m)
    {
        if (!string.IsNullOrWhiteSpace(request.WorkspaceMemory))
        {
            var lines = request.WorkspaceMemory
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim().TrimStart('#', '-', '*', ' '))
                .Where(l => l.Length > 0)
                .Take(4)
                .ToArray();
            var body = lines.Length > 0 ? string.Join("\n· ", lines) : TruncateSingleLine(request.WorkspaceMemory, 140);
            return $"送入了你的个人整体背景，帮模型判断哪些通知与你本人有关：\n· {body}";
        }
        return m.WorkspaceFeedbackBytes > 0
            ? "送入了你此前在软件里点过「保留/忽略」形成的个人偏好记录，帮模型更准确筛选通知。"
            : "当前未填写个人整体记忆。";
    }

    private static string BuildPlainHistorySummary(AiRequest request, TokenAuditMeasurement m)
    {
        var sb = new StringBuilder();
        if (m.ConversationTurnsCount > 0)
            sb.AppendLine($"附带了当前对话之前的 {m.ConversationTurnsCount} 轮问答记录，方便模型衔接上下文。");
        if (m.CallKind is TokenAuditCallKind.ChatDirect or TokenAuditCallKind.ChatPublicWeb && !string.IsNullOrWhiteSpace(request.Question))
            sb.AppendLine($"本轮你的提问：{TruncateSingleLine(request.Question, 100)}");
        if (request.ConversationTurns is { Count: > 0 })
        {
            var last = request.ConversationTurns.LastOrDefault(t => t is not null && !string.IsNullOrWhiteSpace(t.Question));
            if (last is not null)
                sb.AppendLine($"上一轮你问过：{TruncateSingleLine(last.Question, 80)}");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Converts structured JSON model output (such as group-memory JSON arrays or academic decision objects)
    /// into a plain, human-readable Chinese summary, even while the JSON is still streaming mid-flight.
    /// Returns null if the output is already plain prose.
    /// </summary>
    internal static string? FormatPlainLiveOutput(string? rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput)) return null;
        var trimmed = rawOutput.TrimStart();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('[')) return null;

        var lines = new List<string>(12);

        // 1. Try clean full JSON parse first.
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    var topic = TryReadStringProp(el, "topic");
                    var summary = TryReadStringProp(el, "summary");
                    var kind = TryReadStringProp(el, "kind");
                    if (!string.IsNullOrWhiteSpace(summary))
                    {
                        var tag = !string.IsNullOrWhiteSpace(topic) ? $"【{topic}】" : "";
                        var suffix = string.Equals(kind, "tentative", StringComparison.OrdinalIgnoreCase) ? "（待核实）" : "";
                        lines.Add($"· {tag}{summary}{suffix}");
                    }
                }
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("decisions", out var decs) && decs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in decs.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.Object) continue;
                        var action = TryReadStringProp(el, "action") switch
                        {
                            "create" => "拟新建",
                            "update" => "拟更新",
                            "skip" or "ignore" => "跳过",
                            var other => other ?? "处理"
                        };
                        var title = TryReadStringProp(el, "title") ?? TryReadStringProp(el, "summary");
                        var loc = TryReadStringProp(el, "location");
                        if (!string.IsNullOrWhiteSpace(title))
                            lines.Add($"· {action}：{title}" + (!string.IsNullOrWhiteSpace(loc) ? $"（地点：{loc}）" : ""));
                    }
                }
                if (doc.RootElement.TryGetProperty("proposals", out var props) && props.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in props.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.Object) continue;
                        var key = TryReadStringProp(el, "key") ?? TryReadStringProp(el, "topic");
                        var val = TryReadStringProp(el, "value") ?? TryReadStringProp(el, "summary");
                        if (!string.IsNullOrWhiteSpace(val))
                            lines.Add($"· 提炼条目：{(!string.IsNullOrWhiteSpace(key) ? key + " → " : "")}{val}");
                    }
                }
            }
            if (lines.Count > 0) return string.Join("\n", lines);
        }
        catch { /* Mid-stream partial JSON falls back to regex extraction below. */ }

        // 2. Streaming partial-JSON extraction so users see plain Chinese WHILE it is still generating.
        var topicMatches = Regex.Matches(trimmed, "\"topic\"\\s*:\\s*\"(?<t>(?:\\\\.|[^\"\\\\])*)\"\\s*,\\s*\"summary\"\\s*:\\s*\"(?<s>(?:\\\\.|[^\"\\\\])*)\"");
        foreach (Match m in topicMatches)
        {
            var t = UnescapeJsonFragment(m.Groups["t"].Value);
            var s = UnescapeJsonFragment(m.Groups["s"].Value);
            if (!string.IsNullOrWhiteSpace(s))
                lines.Add($"· 【{t}】{s}");
        }
        if (lines.Count == 0)
        {
            var titleMatches = Regex.Matches(trimmed, "\"title\"\\s*:\\s*\"(?<t>(?:\\\\.|[^\"\\\\])*)\"");
            foreach (Match m in titleMatches)
            {
                var t = UnescapeJsonFragment(m.Groups["t"].Value);
                if (!string.IsNullOrWhiteSpace(t))
                    lines.Add($"· 识别事项：{t}");
            }
        }
        return lines.Count > 0 ? string.Join("\n", lines) : null;
    }

    private static string UnescapeJsonFragment(string s)
    {
        try { return JsonSerializer.Deserialize<string>("\"" + s + "\"") ?? s; }
        catch { return s.Replace("\\n", " ").Replace("\\\"", "\""); }
    }

    private static string? TryReadStringProp(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim()
            : null;

    private static DateTimeOffset? TryReadDateProp(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String) return null;
        return DateTimeOffset.TryParse(prop.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
            ? dt
            : null;
    }

    private static string ExtractGroupBackgroundPreview(string? dynamicMemory)
    {
        if (string.IsNullOrWhiteSpace(dynamicMemory)) return "已附带动态群聊背景与知识卡。";
        var lines = dynamicMemory.Split('\n');
        var picked = new List<string>(10);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.Contains("knowledge_card", StringComparison.Ordinal) ||
                line.Contains("derived_group_background", StringComparison.Ordinal) ||
                line.Contains("user_group_note", StringComparison.Ordinal) ||
                line.StartsWith("群聊背景", StringComparison.Ordinal))
            {
                picked.Add(TruncateSingleLine(line, 180));
                if (picked.Count >= 8) break;
            }
        }
        return picked.Count > 0 ? string.Join('\n', picked) : TruncateBlock(dynamicMemory, 700);
    }

    internal static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.0} MB",
        >= 1024 => $"{bytes / 1024.0:0.1} KB",
        _ => $"{bytes} B"
    };

    private static string TruncateSingleLine(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var clean = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= max ? clean : clean[..max] + "…";
    }

    private static string TruncateBlock(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var clean = text.Trim();
        return clean.Length <= max ? clean : clean[..max] + "\n…（已截断，完整内容仅存于本次内存）";
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); }
        catch { /* UI observers must never break AI pipelines. */ }
    }

    internal sealed class CallEntry(
        string callId,
        ModelPlanetKind planet,
        TokenAuditProvider provider,
        TokenAuditCallKind callKind,
        string title,
        string subtitle,
        string modelId,
        string? reasoningEffort,
        DateTimeOffset startedAtUtc,
        long totalInputBytes,
        IReadOnlyList<ModelActivityMaterial> materials,
        CancellationTokenSource cancellation)
    {
        private readonly StringBuilder _reasoning = new();
        private string _output = string.Empty;

        public string CallId { get; } = callId;
        public ModelPlanetKind Planet { get; } = planet;
        public TokenAuditProvider Provider { get; } = provider;
        public TokenAuditCallKind CallKind { get; } = callKind;
        public string Title { get; } = title;
        public string Subtitle { get; } = subtitle;
        public string ModelId { get; } = modelId;
        public string? ReasoningEffort { get; } = reasoningEffort;
        public DateTimeOffset StartedAtUtc { get; } = startedAtUtc;
        public DateTimeOffset? FinishedAtUtc { get; set; }
        public long TotalInputBytes { get; } = totalInputBytes;
        public IReadOnlyList<ModelActivityMaterial> Materials { get; } = materials;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public ModelCallOutcome Outcome { get; set; } = ModelCallOutcome.Running;
        public string Stage { get; set; } = planet switch
        {
            ModelPlanetKind.Academic => "模型核对中",
            ModelPlanetKind.Memory => "模型提炼中",
            _ => "等待响应"
        };
        public int StageIndex { get; set; } = 2;
        public bool AbortRequested { get; set; }
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
        public DateTimeOffset? RetryAtUtc { get; set; }
        public AiTokenUsage? Usage { get; set; }
        public long LastNotifyTicks { get; set; }

        public void AppendReasoning(string delta)
        {
            if (string.IsNullOrEmpty(delta) || _reasoning.Length >= MaximumReasoningChars) return;
            var remaining = MaximumReasoningChars - _reasoning.Length;
            _reasoning.Append(delta.Length <= remaining ? delta : delta[..remaining]);
        }

        public void SetOutput(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            _output = text.Length <= MaximumOutputChars ? text : text[..MaximumOutputChars] + "\n…";
        }

        public ModelActivityCallSnapshot ToSnapshot() => new(
            CallId,
            Planet,
            Provider,
            CallKind,
            Title,
            Subtitle,
            ModelId,
            ReasoningEffort,
            StartedAtUtc,
            FinishedAtUtc,
            Outcome,
            Stage,
            StageIndex,
            TotalInputBytes,
            Materials,
            _reasoning.ToString(),
            _output,
            ErrorCode,
            ErrorMessage,
            RetryAtUtc,
            Usage);
    }

    internal interface IMonitorStreamingProgress : IProgress<AiStreamingProgress> { }

    private sealed class CompositeProgress(IProgress<AiStreamingProgress>? outer, ModelActivityLease lease) : IMonitorStreamingProgress
    {
        public void Report(AiStreamingProgress value)
        {
            if (value is null) return;
            lease.ReportProgress(value);
            // Only forward real content or non-reasoning stages to outer chat stream (never monitor-only reasoning updates).
            if (outer is not null && !value.IsMonitorOnly && (value.HasContent || !string.IsNullOrEmpty(value.Stage)))
                outer.Report(value);
        }
    }
}

internal sealed class ModelActivityLease : IDisposable
{
    private readonly ModelActivityHub _hub;
    private readonly ModelActivityHub.CallEntry _entry;
    private int _completed;

    internal ModelActivityLease(ModelActivityHub hub, ModelActivityHub.CallEntry entry)
    {
        _hub = hub;
        _entry = entry;
    }

    internal string CallId => _entry.CallId;
    internal bool WasAbortedByMonitor => _entry.AbortRequested;

    internal void ReportProgress(AiStreamingProgress progress) => _hub.UpdateProgress(_entry, progress);

    internal void CompleteSucceeded(AiCompletion completion)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0) return;
        _hub.FinishCall(_entry, ModelCallOutcome.Succeeded, completion.Answer, completion.Usage, null, null, null);
    }

    internal void CompleteCancelled(AiTokenUsage? usage = null)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0) return;
        _hub.FinishCall(_entry, ModelCallOutcome.Cancelled, null, usage, "cancelled",
            _entry.AbortRequested ? "已从模型监控面板中止本次调用。" : "调用已取消。", null);
    }

    internal void CompleteFailed(Exception error, AiTokenUsage? usage = null)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0) return;
        var isRateLimit = ModelActivityHub.IsRateLimitException(error, out var code, out var message, out var retryAtUtc);
        _hub.FinishCall(_entry, isRateLimit ? ModelCallOutcome.RateLimited : ModelCallOutcome.Failed,
            null, usage, code, message, retryAtUtc);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _completed, 1) == 0)
            _hub.FinishCall(_entry, ModelCallOutcome.Cancelled, null, null, "aborted", "调用结束。", null);
        _entry.Cancellation.Dispose();
    }
}
