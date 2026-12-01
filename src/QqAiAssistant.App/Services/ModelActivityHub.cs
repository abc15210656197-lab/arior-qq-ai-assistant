using System.Text;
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
    string PreviewText);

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

    private static (string Title, string Subtitle) DescribeCall(AiRequest request, TokenAuditCallKind kind, ModelPlanetKind planet)
    {
        var group = !string.IsNullOrWhiteSpace(request.AcademicGroupName) ? request.AcademicGroupName!.Trim() : null;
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
            TokenAuditCallKind.AcademicGroupBackground => "群聊记忆 · 背景提炼",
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

    private static IReadOnlyList<ModelActivityMaterial> BuildMaterials(
        AiRequest request,
        TokenAuditMeasurement m,
        IReadOnlyList<HarnessImageAsset>? images)
    {
        var raw = new List<(ModelMaterialKind Kind, string Short, string Full, long Bytes, int Count, string Preview)>();

        // 1. 整理说明与规则
        var rulesBytes = m.SystemInstructionBytes +
            (m.CallKind is TokenAuditCallKind.ChatDirect or TokenAuditCallKind.ChatPublicWeb ? 0 : m.QuestionBytes) +
            m.DynamicBreakdown.ReadingRulesBytes +
            m.DynamicBreakdown.ManualRejectBytes +
            m.DynamicBreakdown.RelevanceRulesBytes +
            m.DynamicBreakdown.ClarificationsBytes;
        if (rulesBytes > 0)
        {
            var preview = new StringBuilder();
            if (m.SystemInstructionBytes > 0) preview.AppendLine($"系统规则指令：{FormatBytes(m.SystemInstructionBytes)}");
            if (!string.IsNullOrWhiteSpace(request.AcademicBatchExtraRules))
                preview.AppendLine("附加按需规则：" + TruncateBlock(request.AcademicBatchExtraRules, 420));
            if (m.DynamicBreakdown.ReadingRulesBytes > 0) preview.AppendLine($"用户读取规则：{FormatBytes(m.DynamicBreakdown.ReadingRulesBytes)}");
            if (m.DynamicBreakdown.ManualRejectBytes > 0) preview.AppendLine($"手动拒收规则：{FormatBytes(m.DynamicBreakdown.ManualRejectBytes)}");
            if (m.DynamicBreakdown.RelevanceRulesBytes > 0) preview.AppendLine($"相关性学习规则：{FormatBytes(m.DynamicBreakdown.RelevanceRulesBytes)}");
            if (m.DynamicBreakdown.ClarificationsBytes > 0) preview.AppendLine($"已确认澄清答复：{FormatBytes(m.DynamicBreakdown.ClarificationsBytes)}");
            if (preview.Length == 0 && !string.IsNullOrWhiteSpace(request.Question))
                preview.Append(TruncateBlock(request.Question, 600));
            raw.Add((ModelMaterialKind.Rules, "整理说明", "整理说明与规则", rulesBytes, 1, TruncateBlock(preview.ToString(), MaximumMaterialPreviewChars)));
        }

        // 2. 已建事项查重清单
        var dedupBytes = m.ComparisonBytes + m.OpenFragmentsBytes + m.DynamicBreakdown.ScheduleBytes;
        var dedupCount = m.ComparisonCount + m.OpenFragmentsCount;
        if (dedupBytes > 0 || dedupCount > 0)
        {
            var sb = new StringBuilder();
            if (m.ComparisonCount > 0) sb.AppendLine($"已建事项查重条目：{m.ComparisonCount} 项（{FormatBytes(m.ComparisonBytes)}）");
            if (m.OpenFragmentsCount > 0) sb.AppendLine($"未结存疑碎片：{m.OpenFragmentsCount} 条（{FormatBytes(m.OpenFragmentsBytes)}）");
            if (m.DynamicBreakdown.ScheduleBytes > 0) sb.AppendLine($"课表与学业日程：{FormatBytes(m.DynamicBreakdown.ScheduleBytes)}");
            foreach (var item in request.AcademicSavedItemComparisons.Take(8))
                sb.AppendLine($"· [{item.Kind}] {item.Title}");
            foreach (var item in request.AcademicExistingItems.Take(6))
                sb.AppendLine($"· {item.Title}");
            raw.Add((ModelMaterialKind.Dedup, "查重清单", "已建事项查重清单", Math.Max(dedupBytes, 1), Math.Max(dedupCount, 1), TruncateBlock(sb.ToString(), MaximumMaterialPreviewChars)));
        }

        // 3. 群聊背景与知识卡
        var groupBgBytes = m.DynamicBreakdown.GroupBackgroundBytes + m.DynamicBreakdown.OtherBytes;
        if (groupBgBytes > 0)
        {
            var snippet = ExtractGroupBackgroundPreview(request.DynamicContextMemory);
            raw.Add((ModelMaterialKind.GroupBackground, "群聊背景", "群聊背景与知识卡", groupBgBytes, 1, TruncateBlock(snippet, MaximumMaterialPreviewChars)));
        }

        // 4. 本批 QQ 原消息
        var totalEvCount = m.EvidenceAnchorCount + m.EvidenceContextCount + m.EvidenceTranscriptCount + m.EvidenceLinkedMaterialCount;
        if (m.EvidenceBytes > 0 || totalEvCount > 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"共 {totalEvCount} 条消息（锚点 {m.EvidenceAnchorCount} · 上下文 {m.EvidenceContextCount} · 关联材料 {m.EvidenceLinkedMaterialCount}）");
            if (request.Evidence is { Count: > 0 })
            {
                var shown = 0;
                foreach (var ev in request.Evidence)
                {
                    if (ev is null) continue;
                    var src = string.IsNullOrWhiteSpace(ev.SourceLabel) ? ev.MessageId : ev.SourceLabel;
                    sb.AppendLine($"· {src}：{TruncateSingleLine(ev.Text, 120)}");
                    if (++shown >= 8) break;
                }
                if (request.Evidence.Count > shown)
                    sb.AppendLine($"…其余 {request.Evidence.Count - shown} 条消息略");
            }
            raw.Add((ModelMaterialKind.QqMessages, "QQ消息", "本批 QQ 原消息", Math.Max(m.EvidenceBytes, 1), Math.Max(totalEvCount, 1), TruncateBlock(sb.ToString(), MaximumMaterialPreviewChars)));
        }

        // 5. 图片与文件附件
        var effectiveImages = images ?? request.AcademicImages;
        if (m.ImagesCount > 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"共附带 {m.ImagesCount} 张图片（编码后 {FormatBytes(m.ImagesEncodedBytes)}，估算视觉 token 上界 {m.ImagesTokenUpperBound:N0}）");
            if (effectiveImages is { Count: > 0 })
            {
                foreach (var img in effectiveImages.Take(6))
                {
                    if (img is null) continue;
                    sb.AppendLine($"· {img.Id} ({img.MimeType}, {FormatBytes(img.EncodedBytes.Length)})");
                }
            }
            // Use encoded bytes (or minimum weight so the share stays visible when images accompany text).
            raw.Add((ModelMaterialKind.Images, "图片附件", "图片与文件附件", Math.Max(m.ImagesEncodedBytes, 1), m.ImagesCount, TruncateBlock(sb.ToString(), MaximumMaterialPreviewChars)));
        }

        // 6. 个人整体记忆
        var profileBytes = m.WorkspaceMemoryBytes + m.WorkspaceFeedbackBytes;
        if (profileBytes > 0)
        {
            var preview = !string.IsNullOrWhiteSpace(request.WorkspaceMemory)
                ? TruncateBlock(request.WorkspaceMemory, 900)
                : "包含用户近期反馈偏好。";
            raw.Add((ModelMaterialKind.Profile, "整体记忆", "个人整体记忆", profileBytes, 1, preview));
        }

        // 7. 当前会话历史
        var histBytes = m.ConversationTurnsBytes +
            (m.CallKind is TokenAuditCallKind.ChatDirect or TokenAuditCallKind.ChatPublicWeb ? m.QuestionBytes : 0);
        if (histBytes > 0 || m.ConversationTurnsCount > 0)
        {
            var sb = new StringBuilder();
            if (m.ConversationTurnsCount > 0) sb.AppendLine($"历史对话轮次：{m.ConversationTurnsCount} 轮");
            if (m.CallKind is TokenAuditCallKind.ChatDirect or TokenAuditCallKind.ChatPublicWeb && !string.IsNullOrWhiteSpace(request.Question))
                sb.AppendLine($"本轮提问：{TruncateSingleLine(request.Question, 240)}");
            if (request.ConversationTurns is { Count: > 0 })
            {
                foreach (var turn in request.ConversationTurns.TakeLast(4))
                {
                    if (turn is null) continue;
                    sb.AppendLine($"问：{TruncateSingleLine(turn.Question, 100)}");
                }
            }
            raw.Add((ModelMaterialKind.ChatHistory, "对话历史", "当前会话历史", Math.Max(histBytes, 1), Math.Max(m.ConversationTurnsCount, 1), TruncateBlock(sb.ToString(), MaximumMaterialPreviewChars)));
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
                string.IsNullOrWhiteSpace(x.Preview) ? "（无额外文本摘要）" : x.Preview))
            .ToArray();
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
