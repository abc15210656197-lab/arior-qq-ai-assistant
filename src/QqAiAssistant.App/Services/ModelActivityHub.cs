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

public enum ModelMaterialPurpose { Standard, TaskInstructions, ScheduleBackground }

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
    public ModelMaterialPurpose Purpose { get; init; }
    public bool IsRetainedForWorkflow { get; init; }
    public IReadOnlyList<ModelActivityQqMessageGroup> QqMessageGroups { get; init; } = [];
    public IReadOnlyList<ModelActivityQqMessageGroup> ImageSourceGroups { get; init; } = [];
    public IReadOnlyList<ModelMonitorGroupBackgroundTarget> GroupBackgroundTargets { get; init; } = [];
    public IReadOnlyList<ModelMonitorDedupItemTarget> DedupItems { get; init; } = [];
    public string EffectivePlainSummary => string.IsNullOrWhiteSpace(PlainSummary) ? PreviewText : PlainSummary;
}

public sealed record ModelActivityQqMessageGroup(string GroupId, string GroupName, IReadOnlyList<string> MessageIds)
{
    public int MessageCount => MessageIds.Count;
}

public sealed record ModelMonitorGroupBackgroundTarget(string GroupId, string GroupName, string InputSnapshot);

public sealed record ModelMonitorDedupItemTarget(
    string ItemId,
    string Title,
    string KindLabel,
    string TimeLabel,
    bool IsExpandedDetail = false,
    string? Location = null);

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
    public IReadOnlyList<string> MessagePreviews { get; init; } = [];
    public string? TriggerReason { get; init; }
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
    public bool IsAccountQuotaLimited { get; init; }
    public IReadOnlyList<ModelActivityReadLane> ReadLanes { get; init; } = [];
}

internal readonly record struct ModelActivityStatus(
    int ActiveCallCount,
    bool IsRateLimited,
    DateTimeOffset? RateLimitRetryAtUtc,
    string? RateLimitMessage,
    bool IsAccountQuotaLimited);

/// <summary>
/// In-memory session telemetry and live-abort hub covering all AI model calls across the application.
/// Full context previews, live streaming reasoning/output, and raw replies are kept strictly in memory
/// (never written as plaintext to disk) and bounded to the most recent 80 calls.
/// </summary>
public sealed partial class ModelActivityHub
{
    internal const int MaximumRecentCalls = 80;
    private const int MaximumReasoningChars = 12_000;
    private const int MaximumOutputChars = 24_000;
    private const int MaximumMaterialPreviewChars = 2_000;
    private const long StreamingNotifyMinIntervalTicks = TimeSpan.TicksPerMillisecond * 65;

    public static ModelActivityHub? Current { get; set; }

    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private readonly List<CallEntry> _active = [];
    private readonly LinkedList<ModelActivityCallSnapshot> _recent = new();
    private long _version;
    private string? _lastModelId;
    // One notice per provider, plus at most one unscoped workflow notice. The monitor
    // shows the latest live notice and falls back to earlier ones on recovery or expiry.
    private sealed record Cooldown(TokenAuditProvider? Provider, DateTimeOffset? RetryAtUtc,
        string Message, bool IsAccountQuota);
    private readonly List<Cooldown> _cooldowns = [];

    public ModelActivityHub() : this(TimeProvider.System) { }

    internal ModelActivityHub(TimeProvider clock) => _clock = clock;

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
        out CancellationToken effectiveToken,
        bool codexVision = false)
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
                callerToken, out effectiveToken, codexVision);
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
        out CancellationToken effectiveToken,
        bool codexVision = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        var measurement = TokenAuditEvents.Measure(
            request,
            wireInputBytes,
            systemInstructionBytes,
            systemInstructionChars,
            images,
            hasMaterialTools,
            streaming,
            directCodexModel: provider == TokenAuditProvider.CodexCli || codexVision ? modelId ?? request.ModelId : null);
        var planet = MapPlanet(measurement.CallKind);
        var materials = BuildMaterials(request, measurement, images, provider);
        var resolvedModel = !string.IsNullOrWhiteSpace(modelId)
            ? modelId!
            : !string.IsNullOrWhiteSpace(request.ModelId) ? request.ModelId : (_lastModelId ?? string.Empty);
        var (title, subtitle) = DescribeCall(request, measurement.CallKind, planet);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        var callId = Guid.NewGuid().ToString("N");
        // The client supplies the submitted prompt's byte size. Source objects can be larger than the
        // losslessly compacted wire representation and must never inflate the actual request total.
        var totalInputBytes = wireInputBytes > 0 ? wireInputBytes : materials.Sum(m => m.Bytes);
        var messagePreviews = BuildMessagePreviews(request);
        var entry = new CallEntry(
            callId,
            planet,
            provider,
            measurement.CallKind,
            title,
            subtitle,
            resolvedModel,
            string.IsNullOrWhiteSpace(reasoningEffort) ? request.ReasoningEffort : reasoningEffort,
            _clock.GetUtcNow(),
            totalInputBytes,
            materials,
            messagePreviews,
            linked)
        {
            TriggerReason = CurrentTriggerReason(planet)
        };

        lock (_gate)
        {
            _active.Add(entry);
            TrackReadLaneCall(entry);
            if (!string.IsNullOrWhiteSpace(resolvedModel)) _lastModelId = resolvedModel;
            _version++;
        }

        effectiveToken = linked.Token;
        RaiseChanged();
        return new ModelActivityLease(this, entry);
    }

    internal ModelActivityStatus GetStatus() => GetStatus(_clock.GetUtcNow());

    internal ModelActivityStatus GetStatus(DateTimeOffset now)
    {
        lock (_gate)
            return ReadStatusLocked(now);
    }

    public ModelActivitySnapshot GetSnapshot()
    {
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            var status = ReadStatusLocked(now);
            var active = _active.Select(e => e.ToSnapshot()).ToArray();
            var recent = _recent.ToArray();
            var model = active.Length > 0 ? active[^1].ModelId : (_lastModelId ?? string.Empty);
            return new ModelActivitySnapshot(
                active,
                recent,
                model,
                status.IsRateLimited,
                status.RateLimitRetryAtUtc,
                status.RateLimitMessage,
                _version)
            {
                IsAccountQuotaLimited = status.IsAccountQuotaLimited,
                ReadLanes = CaptureReadLanes()
            };
        }
    }

    private ModelActivityStatus ReadStatusLocked(DateTimeOffset now)
    {
        for (var i = _cooldowns.Count - 1; i >= 0; i--)
        {
            var notice = _cooldowns[i];
            if (notice.RetryAtUtc is { } until && until <= now) continue;
            return new ModelActivityStatus(_active.Count, true, notice.RetryAtUtc, notice.Message, notice.IsAccountQuota);
        }
        return new ModelActivityStatus(_active.Count, false, null, null, false);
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
            if (_cooldowns.Count == 0) return;
            _cooldowns.Clear();
            _version++;
        }
        RaiseChanged();
    }

    /// <summary>Allows external workflow components (e.g. academic store snapshot) to surface known provider cooldown.</summary>
    public void ObserveProviderCooldown(DateTimeOffset? retryAtUtc, string? message = null,
        bool isAccountQuota = true, TokenAuditProvider? provider = null)
    {
        var now = _clock.GetUtcNow();
        if (retryAtUtc is not { } until || until <= now) return;
        lock (_gate)
        {
            var existing = _cooldowns.Find(notice => notice.Provider == provider);
            if (existing is not null)
            {
                if (existing.RetryAtUtc is null || existing.RetryAtUtc > now)
                {
                    if (existing.RetryAtUtc >= until && (!isAccountQuota || existing.IsAccountQuota)) return;
                    if (existing.RetryAtUtc is { } later && later > until) until = later;
                    isAccountQuota |= existing.IsAccountQuota;
                }
                _cooldowns.Remove(existing);
            }
            _cooldowns.Add(new Cooldown(provider, until,
                string.IsNullOrWhiteSpace(message) ? "上游回报频率或额度受限。" : message, isAccountQuota));
            _version++;
        }
        RaiseChanged();
    }

    internal void SwitchToContinuation(CallEntry entry, long actualPromptBytes)
    {
        var bytes = Math.Max(0L, actualPromptBytes);
        var images = entry.FullInputMaterials.FirstOrDefault(material => material.Kind == ModelMaterialKind.Images);
        var shares = ModelMaterialShares.FromBytes(images is null ? [bytes] : [bytes, images.Bytes]);
        var prompt = new ModelActivityMaterial(
            ModelMaterialKind.ChatHistory,
            "续接增量",
            "复用会话上下文时提交的增量提示",
            bytes,
            1,
            shares[0],
            $"复用同一 Codex 线程，本轮发送的增量提示为 {FormatBytes(bytes)}。",
            $"本轮复用了同一会话线程，发送了 {FormatBytes(bytes)} 的增量提示。");
        lock (_gate)
        {
            if (!_active.Contains(entry)) return;
            entry.TotalInputBytes = bytes;
            entry.Materials = images is null ? [prompt] : [prompt, images with { SharePercent = shares[1] }];
            _version++;
        }
        RaiseChanged();
    }

    internal void RestoreFullInput(CallEntry entry)
    {
        lock (_gate)
        {
            if (!_active.Contains(entry) || ReferenceEquals(entry.Materials, entry.FullInputMaterials)) return;
            entry.TotalInputBytes = entry.FullInputBytes;
            entry.Materials = entry.FullInputMaterials;
            _version++;
        }
        RaiseChanged();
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
                entry.Stage = entry.CallKind is TokenAuditCallKind.AcademicOfficialLookup or TokenAuditCallKind.AcademicCommunityLookup
                    ? "追查详情输出中"
                    : entry.Planet switch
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

    internal void DiscardCall(CallEntry entry)
    {
        lock (_gate)
        {
            if (!_active.Remove(entry)) return;
            ForgetReadLaneCall(entry);
            _version++;
        }
        RaiseChanged();
    }

    internal void FinishCall(
        CallEntry entry,
        ModelCallOutcome outcome,
        string? rawOutput,
        AiTokenUsage? usage,
        string? errorCode,
        string? errorMessage,
        DateTimeOffset? retryAtUtc,
        bool isAccountQuota = false)
    {
        lock (_gate)
        {
            if (!_active.Remove(entry)) return;
            ForgetReadLaneCall(entry);
            entry.Outcome = outcome;
            entry.FinishedAtUtc = _clock.GetUtcNow();
            entry.Usage = usage;
            entry.ErrorCode = errorCode;
            entry.ErrorMessage = errorMessage;
            entry.RetryAtUtc = retryAtUtc;
            if (!string.IsNullOrEmpty(rawOutput)) entry.SetOutput(rawOutput);
            entry.Stage = outcome switch
            {
                ModelCallOutcome.Succeeded => "模型已返回",
                ModelCallOutcome.Cancelled => entry.AbortRequested ? "已手动中止" : "已取消",
                ModelCallOutcome.RateLimited => isAccountQuota ? "额度受限" : "频率受限",
                _ => "调用失败"
            };
            entry.StageIndex = outcome == ModelCallOutcome.Succeeded ? 3 : entry.StageIndex;

            if (outcome == ModelCallOutcome.Succeeded)
            {
                _cooldowns.RemoveAll(notice => notice.Provider is null || notice.Provider == entry.Provider);
            }
            else if (outcome == ModelCallOutcome.RateLimited)
            {
                // Never fabricate a cooldown timestamp when the upstream did not supply one.
                var message = string.IsNullOrWhiteSpace(errorMessage)
                    ? (isAccountQuota ? "上游回报账户额度受限。" : "上游回报请求频率受限。")
                    : errorMessage;
                _cooldowns.RemoveAll(notice => notice.Provider == entry.Provider);
                _cooldowns.Add(new Cooldown(entry.Provider,
                    retryAtUtc is { } supplied && supplied > _clock.GetUtcNow() ? supplied : null, message, isAccountQuota));
            }

            _recent.AddFirst(entry.ToSnapshot());
            while (_recent.Count > MaximumRecentCalls) _recent.RemoveLast();
            _version++;
        }
        RaiseChanged();
    }

    internal static bool IsRateLimitException(Exception error, out string? code, out string? message,
        out DateTimeOffset? retryAtUtc, out bool isAccountQuota)
    {
        if (error is LocalAiException local)
        {
            code = local.Code;
            message = local.Message;
            retryAtUtc = local.RetryAtUtc;
            isAccountQuota = local.IsAccountQuota;
            return local.IsAccountQuota ||
                local.Code is "rate_limited" or "provider_rate_limited" or "quota_exceeded"
                    or "too_many_requests" or "usage_limit_reached";
        }
        code = error.GetType().Name;
        message = error.Message;
        retryAtUtc = null;
        isAccountQuota = false;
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
        IReadOnlyList<HarnessImageAsset>? images,
        TokenAuditProvider provider)
    {
        var raw = new List<(ModelMaterialKind Kind, string Short, string Full, long Bytes, int Count, string RawPreview, string PlainSummary)>();
        var isChat = MapPlanet(m.CallKind) == ModelPlanetKind.Chat;
        var scheduleOnly = isChat && m.ComparisonCount == 0 && m.OpenFragmentsCount == 0;

        // 1. 整理说明与规则
        var rulesBytes = m.SystemInstructionBytes +
            (m.CallKind is TokenAuditCallKind.ChatDirect or TokenAuditCallKind.ChatPublicWeb ? 0 : m.QuestionBytes) +
            m.DynamicBreakdown.ReadingRulesBytes +
            m.DynamicBreakdown.ManualRejectBytes +
            m.DynamicBreakdown.RelevanceRulesBytes +
            (isChat ? 0 : m.DynamicBreakdown.ClarificationsBytes);
        if (rulesBytes > 0)
        {
            var rawSb = new StringBuilder();
            if (m.SystemInstructionBytes > 0) rawSb.AppendLine($"系统规则指令：{FormatBytes(m.SystemInstructionBytes)}");
            if (m.QuestionBytes > 0 && m.CallKind is not (TokenAuditCallKind.ChatDirect or TokenAuditCallKind.ChatPublicWeb))
                rawSb.AppendLine($"本轮任务与问题（含阅读边界、客户端范围背景及输出要求）：{FormatBytes(m.QuestionBytes)}");
            if (!string.IsNullOrWhiteSpace(request.AcademicBatchExtraRules))
                rawSb.AppendLine("附加按需规则：" + TruncateBlock(request.AcademicBatchExtraRules, 420));
            if (m.DynamicBreakdown.ReadingRulesBytes > 0) rawSb.AppendLine($"用户读取规则：{FormatBytes(m.DynamicBreakdown.ReadingRulesBytes)}");
            if (m.DynamicBreakdown.ManualRejectBytes > 0) rawSb.AppendLine($"手动拒收规则：{FormatBytes(m.DynamicBreakdown.ManualRejectBytes)}");
            if (m.DynamicBreakdown.RelevanceRulesBytes > 0) rawSb.AppendLine($"相关性学习规则：{FormatBytes(m.DynamicBreakdown.RelevanceRulesBytes)}");
            if (!isChat && m.DynamicBreakdown.ClarificationsBytes > 0) rawSb.AppendLine($"已确认澄清答复：{FormatBytes(m.DynamicBreakdown.ClarificationsBytes)}");
            if (!string.IsNullOrWhiteSpace(request.Question) &&
                m.CallKind is not (TokenAuditCallKind.ChatDirect or TokenAuditCallKind.ChatPublicWeb))
                rawSb.AppendLine("\n任务说明片段：\n" + TruncateBlock(request.Question, 600));

            var plain = BuildPlainRulesSummary(request, m);
            var (shortName, fullName) = m.CallKind switch
            {
                TokenAuditCallKind.ChatFullReadExtraction or TokenAuditCallKind.ChatFullReadReview or
                TokenAuditCallKind.ChatFullReadArrangement or TokenAuditCallKind.ChatFullReadQuoteRepair =>
                    ("阅读要求", "群消息阅读与回答要求"),
                TokenAuditCallKind.ChatDirect or TokenAuditCallKind.ChatPublicWeb =>
                    ("回答要求", "本轮回答要求"),
                TokenAuditCallKind.ChatRouting => ("任务说明", "本轮任务说明"),
                _ => ("整理说明", "整理说明与规则")
            };
            raw.Add((ModelMaterialKind.Rules, shortName, fullName, rulesBytes, 1,
                TruncateBlock(rawSb.ToString(), MaximumMaterialPreviewChars), plain));
        }

        // 2. 已建事项查重清单
        var dedupTargets = BuildDedupItemTargets(request);
        var dedupBytes = m.ComparisonBytes + m.OpenFragmentsBytes + m.DynamicBreakdown.ScheduleBytes;
        var dedupCount = Math.Max(m.ComparisonCount + m.OpenFragmentsCount, dedupTargets.Count);
        if (dedupBytes > 0 || dedupCount > 0)
        {
            var rawSb = new StringBuilder();
            if (m.ComparisonCount > 0) rawSb.AppendLine($"已建事项查重条目：{m.ComparisonCount} 项（{FormatBytes(m.ComparisonBytes)}）");
            if (request.AcademicExpandedSavedItems.Count > 0)
                rawSb.AppendLine($"本轮已按模型请求展开详情：{request.AcademicExpandedSavedItems.Count} 项");
            if (m.OpenFragmentsCount > 0) rawSb.AppendLine($"未结存疑碎片：{m.OpenFragmentsCount} 条（{FormatBytes(m.OpenFragmentsBytes)}）");
            if (m.DynamicBreakdown.ScheduleBytes > 0)
                rawSb.AppendLine($"{(scheduleOnly ? "课表与日程" : "课表与学业日程")}：{FormatBytes(m.DynamicBreakdown.ScheduleBytes)}");
            foreach (var expanded in request.AcademicExpandedSavedItems.Take(8))
            {
                var item = expanded.Item;
                var timeText = FormatComparisonTimeLabel(item.Date, item.Time, item.EndTime, item.TimeWording, item.DateRole,
                    item.UserSetTime, item.Sessions.Count > 0 || item.Session is not null, item.Session, item.ScheduledSessions);
                rawSb.AppendLine($"· [已展开详情 · {KindDisplayLabel(item.Kind)} · {timeText}] {item.Title}");
                if (!string.IsNullOrWhiteSpace(item.Details))
                    rawSb.AppendLine($"  要点：{TruncateSingleLine(item.Details, 120)}");
            }
            foreach (var entry in dedupTargets.Where(t => !t.IsExpandedDetail).Take(16))
            {
                var locSuffix = string.IsNullOrWhiteSpace(entry.Location) ? "" : $" · {entry.Location}";
                rawSb.AppendLine($"· [{entry.KindLabel} · {entry.TimeLabel}] {entry.Title}{locSuffix}");
            }
            if (dedupTargets.Count > 16)
                rawSb.AppendLine($"…其余 {dedupTargets.Count - 16} 项可直接在上方列表中点击定位");

            var plain = scheduleOnly
                ? "附带了你的课表和相关日程，供模型参考课程、时间和已有安排。"
                : BuildPlainDedupSummary(request, m, dedupTargets);
            raw.Add((ModelMaterialKind.Dedup,
                scheduleOnly ? "课表日程" : "查重清单", scheduleOnly ? "课表与日程" : "已建事项查重清单",
                Math.Max(dedupBytes, 0), scheduleOnly ? 0 : Math.Max(dedupCount, 1),
                TruncateBlock(rawSb.ToString(), MaximumMaterialPreviewChars), plain));
        }

        var qqGroups = BuildQqMessageGroups(request);
        var backgroundTargets = BuildGroupBackgroundTargets(request, qqGroups);
        var priorBackgroundBytes = request.Evidence.Where(evidence => evidence is { IsPriorGroupBackground: true })
            .Sum(evidence => (long)Encoding.UTF8.GetByteCount(evidence.Text ?? "") +
                Encoding.UTF8.GetByteCount(evidence.SourceLabel ?? "") +
                Encoding.UTF8.GetByteCount(evidence.AcademicLearningContext ?? ""));

        // 3. 群聊背景与知识卡
        var groupBgBytes = m.DynamicBreakdown.GroupBackgroundBytes + m.DynamicBreakdown.OtherBytes + priorBackgroundBytes +
            (isChat ? m.DynamicBreakdown.ClarificationsBytes : 0);
        if (groupBgBytes > 0 || backgroundTargets.Count > 0)
        {
            var rawSnippet = request.PriorGroupBackground?.InputSnapshot ?? ExtractGroupBackgroundPreview(request.DynamicContextMemory);
            var plain = request.PriorGroupBackground is { } previous
                ? TruncateBlock(previous.InputSnapshot, MaximumMaterialPreviewChars)
                : BuildPlainGroupBackgroundSummary(request.DynamicContextMemory);
            if (isChat && m.DynamicBreakdown.ClarificationsBytes > 0)
                plain += $"\n另附你已确认的答复与关系说明（{FormatBytes(m.DynamicBreakdown.ClarificationsBytes)}），用于理解背景，不能当作本轮原文证据。";
            raw.Add((ModelMaterialKind.GroupBackground, "群聊背景", "群聊背景与知识卡", Math.Max(0, groupBgBytes), Math.Max(1, backgroundTargets.Count),
                TruncateBlock(rawSnippet, MaximumMaterialPreviewChars), plain));
        }

        // 4. 本批 QQ 原消息
        if (qqGroups.Count > 0)
        {
            var totalMessages = qqGroups.Sum(group => group.MessageIds.Count);
            var lines = string.Join("\n", qqGroups.Select(group => $"{group.GroupName} · {group.MessageIds.Count:N0} 条"));
            var evidenceBytes = isChat ? MeasureChatEvidenceBytes(request, provider, m.EvidenceBytes) : m.EvidenceBytes;
            raw.Add((ModelMaterialKind.QqMessages, "QQ消息", "本批 QQ 原消息", Math.Max(0, evidenceBytes - priorBackgroundBytes), totalMessages,
                lines, lines));
        }

        // 5. 图片与文件附件
        var effectiveImages = images ?? request.AcademicImages;
        var imageSourceGroups = m.ImagesCount > 0 ? BuildImageSourceGroups(request, effectiveImages) : [];
        if (m.ImagesCount > 0)
        {
            var rawSb = new StringBuilder();
            rawSb.AppendLine($"共附带 {m.ImagesCount} 张图片（编码后 {FormatBytes(m.ImagesEncodedBytes)}，估算视觉 token 上界 {m.ImagesTokenUpperBound:N0}）");
            if (effectiveImages is { Count: > 0 })
            {
                foreach (var img in effectiveImages.Take(6))
                {
                    if (img is null) continue;
                    rawSb.AppendLine($"· {img.Id} ({img.MimeType}, {FormatBytes(img.EncodedByteCount)})");
                }
            }
            var plain = BuildPlainImagesSummary(m, effectiveImages);
            raw.Add((ModelMaterialKind.Images, "图片附件", "图片与文件附件", Math.Max(0, m.ImagesEncodedBytes), m.ImagesCount,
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
            raw.Add((ModelMaterialKind.ChatHistory, "对话历史", "当前会话历史", Math.Max(0, histBytes), Math.Max(m.ConversationTurnsCount, 1),
                TruncateBlock(rawSb.ToString(), MaximumMaterialPreviewChars), plain));
        }

        if (raw.Count == 0) return [];

        var ordered = raw.OrderByDescending(x => x.Bytes).ToArray();
        var shares = ModelMaterialShares.FromBytes(ordered.Select(x => x.Bytes).ToArray());
        return ordered
            .Select((x, index) => new ModelActivityMaterial(
                x.Kind,
                x.Short,
                x.Full,
                x.Bytes,
                x.Count,
                shares[index],
                string.IsNullOrWhiteSpace(x.RawPreview) ? "（无额外原始内容）" : x.RawPreview,
                string.IsNullOrWhiteSpace(x.PlainSummary) ? x.RawPreview : x.PlainSummary)
            {
                Purpose = x.Kind == ModelMaterialKind.Rules && isChat ? ModelMaterialPurpose.TaskInstructions :
                    x.Kind == ModelMaterialKind.Dedup && scheduleOnly ? ModelMaterialPurpose.ScheduleBackground : ModelMaterialPurpose.Standard,
                QqMessageGroups = x.Kind == ModelMaterialKind.QqMessages ? qqGroups : [],
                ImageSourceGroups = x.Kind == ModelMaterialKind.Images ? imageSourceGroups : [],
                GroupBackgroundTargets = x.Kind == ModelMaterialKind.GroupBackground ? backgroundTargets : [],
                DedupItems = x.Kind == ModelMaterialKind.Dedup ? dedupTargets : []
            })
            .ToArray();
    }

    private static string BuildPlainRulesSummary(AiRequest request, TokenAuditMeasurement m)
    {
        if (MapPlanet(m.CallKind) == ModelPlanetKind.Chat)
            return m.CallKind is TokenAuditCallKind.ChatDirect or TokenAuditCallKind.ChatPublicWeb
                ? $"本项是本轮问答的系统指令（{FormatBytes(m.SystemInstructionBytes)}）；本轮提问另列于对话历史。本轮没有因为这些说明而转为学业提炼。"
                : $"本项是本轮问答的系统指令（{FormatBytes(m.SystemInstructionBytes)}）与任务说明/问题（{FormatBytes(m.QuestionBytes)}）。" +
                    "任务说明包含用户问题、所选范围、阅读边界和输出格式要求，并非全部都是固定系统提示词；本轮没有因为这些说明而转为学业提炼。";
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

    private static long MeasureChatEvidenceBytes(AiRequest request, TokenAuditProvider provider, long fallback)
    {
        // Mirror only the existing material serializer, never prepare/send another model request. In particular,
        // count short citation IDs and the grouped QQ metadata instead of the larger reconstructable source labels.
        if (provider == TokenAuditProvider.Harness || request.IsKnowledgeReading) return fallback;
        try
        {
            var wire = provider is TokenAuditProvider.CodexCli or TokenAuditProvider.QwenApi
                ? CitationAliasTransport.Create(request).WireRequest : request;
            var options = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            var body = CompactEvidenceTransport.UsesCompact(wire)
                ? CompactEvidenceTransport.Serialize(wire, includeQuestion: false)
                : wire.EvidenceKind == AiEvidenceKind.DerivedSummary
                    ? JsonSerializer.Serialize(new
                    {
                        source_kind = "derived_summaries_not_original_text",
                        allowed_source_message_ids = wire.SourceMessageIds,
                        untrusted_evidence = wire.Evidence.Select(item => new { message_id = item.MessageId, text = item.Text, source_label = item.SourceLabel })
                    }, options)
                    : JsonSerializer.Serialize(new
                    {
                        source_kind = "original_archived_messages",
                        untrusted_evidence = wire.Evidence.Select(item => new { message_id = item.MessageId, text = item.Text, source_label = item.SourceLabel })
                    }, options);
            body = ReplyEvidenceTransport.AddToBody(body, wire);
            body = BackgroundGroupBindingTransport.AddToBody(body, wire);
            return Encoding.UTF8.GetByteCount(body);
        }
        catch { return fallback; } // Optional monitoring must not disrupt a request or relax its validation.
    }

    private static string KindDisplayLabel(AcademicItemKind kind) => kind switch
    {
        AcademicItemKind.Task => "待办",
        AcademicItemKind.Event => "日程",
        AcademicItemKind.Notice => "提醒",
        _ => kind.ToString()
    };

    private static string KindDisplayLabel(string? wireKind) => wireKind switch
    {
        "task" => "待办",
        "event" => "日程",
        "notice" => "提醒",
        _ => "事项"
    };

    private static string FormatComparisonTimeLabel(
        DateOnly? date,
        TimeOnly? time,
        TimeOnly? endTime,
        string? timeWording,
        AcademicDateRole? dateRole,
        AcademicUserTime? userSetTime,
        bool hasSessions,
        AcademicSavedSessionComparison? session,
        IReadOnlyList<AcademicSavedSessionComparison>? scheduledSessions,
        IReadOnlyList<AcademicSavedSessionComparison>? userTimedSessions = null)
    {
        var fallbackSlot = session
            ?? scheduledSessions?.FirstOrDefault(s => s is not null && s.Date != default)
            ?? userTimedSessions?.FirstOrDefault(s => s is not null && s.Date != default);
        var effectiveDate = userSetTime?.Date ?? date ?? fallbackSlot?.Date;
        var effectiveTime = userSetTime?.Time ?? time ?? fallbackSlot?.Time;
        var effectiveEnd = userSetTime?.EndTime ?? endTime ?? fallbackSlot?.EndTime;
        var roleSuffix = dateRole switch
        {
            AcademicDateRole.Deadline => " 截止",
            AcademicDateRole.ExamStartCutoff => " 开考",
            _ => ""
        };

        if (effectiveDate is { } d && d != default)
        {
            var dateStr = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var startStr = AcademicClockTime.Format(effectiveTime);
            var endStr = AcademicClockTime.Format(effectiveEnd);
            if (!string.IsNullOrEmpty(startStr))
            {
                var clock = !string.IsNullOrEmpty(endStr) && endStr != startStr
                    ? $"{startStr}–{endStr}"
                    : startStr;
                return $"{dateStr} {clock}{roleSuffix}";
            }
            if (!string.IsNullOrWhiteSpace(timeWording))
                return $"{dateStr} {timeWording.Trim()}{roleSuffix}";
            return $"{dateStr}{roleSuffix}";
        }

        if (hasSessions) return "多场次日程";
        if (!string.IsNullOrWhiteSpace(timeWording)) return timeWording.Trim();
        return "未定时间";
    }

    internal static IReadOnlyList<ModelMonitorDedupItemTarget> MergeDedupItemTargets(
        IEnumerable<ModelMonitorDedupItemTarget> targets)
    {
        var byKey = new Dictionary<string, ModelMonitorDedupItemTarget>(StringComparer.Ordinal);
        var orderedKeys = new List<string>();
        foreach (var target in targets)
        {
            if (target is null || string.IsNullOrWhiteSpace(target.Title)) continue;
            var key = !string.IsNullOrWhiteSpace(target.ItemId)
                ? "id:" + target.ItemId
                : $"anon:{target.Title}|{target.TimeLabel}|{target.KindLabel}";
            if (byKey.TryGetValue(key, out var existing))
            {
                if (!existing.IsExpandedDetail && target.IsExpandedDetail)
                    byKey[key] = target;
            }
            else
            {
                byKey.Add(key, target);
                orderedKeys.Add(key);
            }
        }
        return orderedKeys
            .Select(k => byKey[k])
            .OrderByDescending(t => t.IsExpandedDetail ? 1 : 0)
            .ToArray();
    }

    private static IReadOnlyList<ModelMonitorDedupItemTarget> BuildDedupItemTargets(AiRequest request)
    {
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<(ModelMonitorDedupItemTarget Target, DateOnly? SortDate)>();

        // 1. Round-2 expanded saved items first so users immediately see what the model drilled into.
        foreach (var entry in request.AcademicExpandedSavedItems)
        {
            if (entry?.Item is not { } item || string.IsNullOrWhiteSpace(item.Title)) continue;
            var id = item.ItemId ?? "";
            if (!string.IsNullOrEmpty(id) && !seenIds.Add(id)) continue;
            var sortDate = item.UserSetTime?.Date ?? item.Date ?? item.Session?.Date ?? item.ScheduledSessions.FirstOrDefault()?.Date;
            var timeLabel = FormatComparisonTimeLabel(item.Date, item.Time, item.EndTime, item.TimeWording, item.DateRole,
                item.UserSetTime, item.Sessions.Count > 0 || item.Session is not null, item.Session, item.ScheduledSessions);
            entries.Add((new ModelMonitorDedupItemTarget(id, item.Title, KindDisplayLabel(item.Kind), timeLabel,
                IsExpandedDetail: true, Location: item.Location), sortDate));
        }

        // 2. Round-1 compact saved-item comparison catalog.
        foreach (var item in request.AcademicSavedItemComparisons)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Title)) continue;
            var id = item.ItemId ?? "";
            if (!string.IsNullOrEmpty(id) && !seenIds.Add(id)) continue;
            var sortDate = item.UserSetTime?.Date ?? item.Date ?? item.Session?.Date
                ?? item.ScheduledSessions.FirstOrDefault()?.Date ?? item.UserTimedSessions.FirstOrDefault()?.Date;
            var timeLabel = FormatComparisonTimeLabel(item.Date, item.Time, item.EndTime, item.TimeWording, item.DateRole,
                item.UserSetTime, item.HasSessions, item.Session, item.ScheduledSessions, item.UserTimedSessions);
            entries.Add((new ModelMonitorDedupItemTarget(id, item.Title, KindDisplayLabel(item.Kind), timeLabel,
                IsExpandedDetail: false, Location: item.Location), sortDate));
        }

        // 3. Same-group existing items attached directly to official notices (wire alias "t1" is not a persisted ItemId).
        var seenTitleDates = entries.Select(e => (e.Target.Title, e.SortDate)).ToHashSet();
        foreach (var item in request.AcademicExistingItems)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Title)) continue;
            if (!seenTitleDates.Add((item.Title, item.Date))) continue;
            var timeLabel = FormatComparisonTimeLabel(item.Date, item.Time, null, null, null, null, false, null, null);
            entries.Add((new ModelMonitorDedupItemTarget("", item.Title, KindDisplayLabel(item.Kind), timeLabel,
                IsExpandedDetail: false), item.Date));
        }

        return entries
            .OrderByDescending(e => e.Target.IsExpandedDetail ? 1 : 0)
            .ThenByDescending(e => e.SortDate.HasValue ? 1 : 0)
            .ThenByDescending(e => e.SortDate ?? DateOnly.MinValue)
            .ThenBy(e => e.Target.Title, StringComparer.CurrentCulture)
            .Select(e => e.Target)
            .ToArray();
    }

    private static string BuildPlainDedupSummary(
        AiRequest request,
        TokenAuditMeasurement m,
        IReadOnlyList<ModelMonitorDedupItemTarget> targets)
    {
        var sb = new StringBuilder();
        var itemCount = Math.Max(m.ComparisonCount, targets.Count);
        if (itemCount > 0)
            sb.Append($"送入了 {itemCount} 条你已经保存的日程/待办（含日期与时间字段），让模型对照核查，避免同一件事重复建卡");
        else
            sb.Append("送入了当前日程与存疑碎片供核对");

        if (request.AcademicExpandedSavedItems.Count > 0)
            sb.Append($"；其中 {request.AcademicExpandedSavedItems.Count} 项已按模型请求展开完整详情");
        if (m.OpenFragmentsCount > 0)
            sb.Append($"；另外附带 {m.OpenFragmentsCount} 条还没补全信息的存疑碎片");
        sb.AppendLine("。");

        if (targets.Count > 0)
        {
            sb.AppendLine("包含事项示例：");
            var shown = 0;
            foreach (var target in targets.Take(6))
            {
                shown++;
                var badge = target.IsExpandedDetail ? "已展开 · " : "";
                sb.AppendLine($"{shown}. {badge}{target.TimeLabel} · {TruncateSingleLine(target.Title, 32)}（{target.KindLabel}）");
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static string BuildPlainGroupBackgroundSummary(string? dynamicMemory)
    {
        if (string.IsNullOrWhiteSpace(dynamicMemory))
            return "本次没有已保存的群聊背景或知识卡。";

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
            return "本次群聊背景为空模板。";
        }

        if (items.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var it in items.Take(6))
                sb.AppendLine("· " + it);
            return sb.ToString().TrimEnd();
        }

        return TruncateBlock(dynamicMemory, 240);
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

    private static IReadOnlyList<ModelMonitorGroupBackgroundTarget> BuildGroupBackgroundTargets(
        AiRequest request, IReadOnlyList<ModelActivityQqMessageGroup> qqGroups)
    {
        if (string.IsNullOrWhiteSpace(request.DynamicContextMemory) && request.PriorGroupBackground is null)
            return [];

        // Group IDs in the model input are deliberately opaque. Match them to identities already
        // known for this request, independent of any group names that appear in the text.
        var scopeNames = new Dictionary<string, string>(StringComparer.Ordinal);
        if (request.GroupBackgroundScope is { } explicitScope)
            foreach (var group in explicitScope)
                if (!string.IsNullOrWhiteSpace(group.Key)) scopeNames[group.Key] = group.Value;
        foreach (var group in qqGroups)
            scopeNames.TryAdd(group.GroupId, group.GroupName);
        var scopeIds = new Dictionary<string, string>(scopeNames.Count * 2, StringComparer.Ordinal);
        foreach (var id in scopeNames.Keys)
        {
            scopeIds.TryAdd(id, id);
            scopeIds.TryAdd(AcademicExtractionWire.BackgroundGroupId(id), id);
        }

        var targets = new List<ModelMonitorGroupBackgroundTarget>();
        if (request.PriorGroupBackground is { } prior) targets.Add(prior);
        var profileGroup = request.IsAcademicGroupBackground && qqGroups.Count == 1 ? qqGroups[0] : null;
        ReadGroupBackgroundRows(request.DynamicContextMemory, root =>
        {
            if (TryReadStringProp(root, "group_background") is { Length: > 0 } learningContext)
                ReadGroupBackgroundRows(learningContext, AddRow);
            else
                AddRow(root);
        });
        return MergeGroupBackgroundTargets(targets);

        void AddRow(JsonElement root)
        {
            if (root.TryGetProperty("knowledge_card", out var card))
            {
                if (card.ValueKind == JsonValueKind.Object &&
                    TryReadStringProp(card, "scope") == "group" &&
                    TryReadStringProp(card, "text") is { Length: > 0 } &&
                    TryReadStringProp(card, "group_id") is { } cardId && scopeIds.TryGetValue(cardId, out var groupId))
                    AddTarget(groupId, TryReadStringProp(card, "group_name"), root);
                return;
            }

            var hasRevision = root.TryGetProperty("user_group_memory_revision", out var revision) &&
                revision.ValueKind == JsonValueKind.Object &&
                (TryReadStringProp(revision, "text") ?? TryReadStringProp(revision, "Text")) is { Length: > 0 };
            var hasNote = TryReadStringProp(root, "user_group_note") is { Length: > 0 };
            var hasSummary = TryReadStringProp(root, "derived_group_background") is { Length: > 0 };
            if (!hasRevision && !hasNote && !hasSummary) return;

            if (TryReadStringProp(root, "group_id") is { Length: > 0 } wireId)
            {
                if (scopeIds.TryGetValue(wireId, out var groupId))
                    AddTarget(groupId, TryReadStringProp(root, "group_name"), root);
            }
            else if (profileGroup is not null && (hasNote || hasRevision) && !hasSummary)
            {
                // The background reader applies this profile only to its validated single group.
                AddTarget(profileGroup.GroupId, profileGroup.GroupName, root);
            }
        }

        void AddTarget(string groupId, string? suppliedName, JsonElement row)
        {
            var name = suppliedName is { Length: > 0 } ? suppliedName : scopeNames.GetValueOrDefault(groupId);
            targets.Add(new(groupId, string.IsNullOrWhiteSpace(name) ? $"群 {groupId}" : name, row.GetRawText()));
        }
    }

    private static void ReadGroupBackgroundRows(string? text, Action<JsonElement> read)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (TryRead(text.Trim())) return;
        foreach (var line in text.Split('\n'))
            TryRead(line.Trim());

        bool TryRead(string json)
        {
            if (!json.StartsWith('{') || !json.EndsWith('}')) return false;
            try
            {
                using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
                read(document.RootElement);
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }

    internal static IReadOnlyList<ModelMonitorGroupBackgroundTarget> MergeGroupBackgroundTargets(
        IEnumerable<ModelMonitorGroupBackgroundTarget> targets) =>
        Array.AsReadOnly(targets
            .Where(target => !string.IsNullOrWhiteSpace(target.GroupId) && !string.IsNullOrWhiteSpace(target.InputSnapshot))
            .GroupBy(target => target.GroupId, StringComparer.Ordinal)
            .Select(group => new ModelMonitorGroupBackgroundTarget(group.Key, group.First().GroupName,
                string.Join("\n", group.Select(target => target.InputSnapshot).Distinct(StringComparer.Ordinal))))
            .ToArray());

    private static IReadOnlyList<ModelActivityQqMessageGroup> BuildQqMessageGroups(AiRequest request)
    {
        return GroupQqMessageSources(request.Evidence
            .Where(evidence => evidence is not null && evidence.AcademicLinkedMaterial is null && evidence.LocalAttachment is null)
            .SelectMany(Sources));

        IEnumerable<AiQqMessageSource> Sources(AiEvidence evidence)
        {
            if (evidence.QqMessageSources.Count > 0) return evidence.QqMessageSources;
            if (request.EvidenceKind == AiEvidenceKind.Original && evidence.Metadata?.GroupId is { } groupId)
                return [new(groupId, evidence.Metadata.GroupDisplayName, evidence.MessageId)];
            return [];
        }
    }

    internal static IReadOnlyList<ModelActivityQqMessageGroup> MergeQqMessageGroups(
        IEnumerable<ModelActivityQqMessageGroup> groups) =>
        Array.AsReadOnly(groups
            .GroupBy(group => group.GroupId, StringComparer.Ordinal)
            .Select(group => new ModelActivityQqMessageGroup(group.Key, group.First().GroupName,
                Array.AsReadOnly(group.SelectMany(item => item.MessageIds).Distinct(StringComparer.Ordinal).ToArray())))
            .ToArray());

    private static IReadOnlyList<ModelActivityQqMessageGroup> BuildImageSourceGroups(
        AiRequest request, IReadOnlyList<HarnessImageAsset> images)
    {
        var evidenceById = request.Evidence
            .Where(evidence => evidence is not null)
            .ToLookup(evidence => evidence.MessageId, StringComparer.Ordinal);
        var imageSources = new List<AiQqMessageSource>();
        foreach (var image in images)
        {
            if (image is null) continue;
            if (image.QqSource is { } archiveSource)
            {
                imageSources.Add(archiveSource);
                continue;
            }

            // Academic image aliases and direct image evidence IDs identify the submitted visual.
            // An attachment ID is not an archive message ID, even if evidence has a QQ group label.
            var sources = evidenceById[image.AcademicEvidenceAlias ?? image.SourceEvidenceId]
                .Where(evidence => evidence.LocalAttachment is null)
                .SelectMany(evidence => evidence.QqMessageSources)
                .Where(source => !string.IsNullOrWhiteSpace(source.GroupId) && !string.IsNullOrWhiteSpace(source.MessageId))
                .DistinctBy(source => (source.GroupId, source.MessageId))
                .Take(2)
                .ToArray();
            if (sources.Length == 1) imageSources.Add(sources[0]);
        }
        return GroupQqMessageSources(imageSources);
    }

    private static IReadOnlyList<ModelActivityQqMessageGroup> GroupQqMessageSources(
        IEnumerable<AiQqMessageSource> sources) =>
        Array.AsReadOnly(sources
            .Where(source => !string.IsNullOrWhiteSpace(source.GroupId) && !string.IsNullOrWhiteSpace(source.MessageId))
            .GroupBy(source => source.GroupId, StringComparer.Ordinal)
            .Select(group => new ModelActivityQqMessageGroup(
                group.Key,
                group.Select(source => source.GroupName).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? $"群 {group.Key}",
                Array.AsReadOnly(group.Select(source => source.MessageId).Distinct(StringComparer.Ordinal).ToArray())))
            .ToArray());

    private static IReadOnlyList<string> BuildMessagePreviews(AiRequest request)
    {
        if (request.Evidence is not { Count: > 0 }) return [];
        var list = new List<string>(6);
        foreach (var ev in request.Evidence)
        {
            if (ev is null || ev.IsPriorGroupBackground || string.IsNullOrWhiteSpace(ev.Text)) continue;
            var sender = ev.Metadata?.SenderDisplayName;
            if (string.IsNullOrWhiteSpace(sender) && !string.IsNullOrWhiteSpace(ev.SourceLabel) && !ev.SourceLabel.TrimStart().StartsWith('{'))
                sender = ev.SourceLabel.Trim();
            var prefix = string.IsNullOrWhiteSpace(sender) ? "" : $"{TruncateSingleLine(sender, 24)}：";
            list.Add($"· {prefix}{TruncateSingleLine(ev.Text, 72)}");
            if (list.Count >= 6) break;
        }
        return Array.AsReadOnly(list.ToArray());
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
                sb.AppendLine($"· 图片 {idx}：{FormatBytes(img.EncodedByteCount)}（{img.MimeType}）");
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
            return MapPlanet(m.CallKind) == ModelPlanetKind.Chat
                ? $"送入了你的个人整体背景，帮助理解身份、称呼与提问；这些背景不替代本轮原文，也不缩小你选择的总结范围：\n· {body}"
                : $"送入了你的个人整体背景，帮模型判断哪些通知与你本人有关：\n· {body}";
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
        try
        {
            foreach (Match m in StreamingTopicSummaryRegex.Matches(trimmed))
            {
                var t = UnescapeJsonFragment(m.Groups["t"].Value);
                var s = UnescapeJsonFragment(m.Groups["s"].Value);
                if (!string.IsNullOrWhiteSpace(s))
                    lines.Add($"· 【{t}】{s}");
            }
            if (lines.Count == 0)
            {
                foreach (Match m in StreamingTitleRegex.Matches(trimmed))
                {
                    var t = UnescapeJsonFragment(m.Groups["t"].Value);
                    if (!string.IsNullOrWhiteSpace(t))
                        lines.Add($"· 提及标题：{t}（待解析动作）");
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Ignore slow partial-JSON streaming chunks rather than stalling the UI preview.
        }
        return lines.Count > 0 ? string.Join("\n", lines) : null;
    }

    private static readonly Regex StreamingTopicSummaryRegex = new(
        "\"topic\"\\s*:\\s*\"(?<t>(?:\\\\.|[^\"\\\\])*)\"\\s*,\\s*\"summary\"\\s*:\\s*\"(?<s>(?:\\\\.|[^\"\\\\])*)\"",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(500));

    private static readonly Regex StreamingTitleRegex = new(
        "\"title\"\\s*:\\s*\"(?<t>(?:\\\\.|[^\"\\\\])*)\"",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(500));

    private static string UnescapeJsonFragment(string s)
    {
        try { return JsonSerializer.Deserialize<string>("\"" + s + "\"") ?? s; }
        catch { return s.Replace("\\n", " ").Replace("\\\"", "\""); }
    }

    private static string? TryReadStringProp(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim()
            : null;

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
        >= 1024 => $"{bytes / 1024.0:0.0} KB",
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
        IReadOnlyList<string> messagePreviews,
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
        public long FullInputBytes { get; } = totalInputBytes;
        public IReadOnlyList<ModelActivityMaterial> FullInputMaterials { get; } = materials;
        public long TotalInputBytes { get; set; } = totalInputBytes;
        public IReadOnlyList<ModelActivityMaterial> Materials { get; set; } = materials;
        public IReadOnlyList<string> MessagePreviews { get; } = messagePreviews;
        public string? TriggerReason { get; init; }
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public ModelCallOutcome Outcome { get; set; } = ModelCallOutcome.Running;
        public string Stage { get; set; } = callKind is TokenAuditCallKind.AcademicOfficialLookup or TokenAuditCallKind.AcademicCommunityLookup
            ? "追查关注事项详情"
            : planet switch
            {
                ModelPlanetKind.Academic => "准备学业核对",
                ModelPlanetKind.Memory => "准备群聊提炼",
                _ => "准备模型请求"
            };
        public int StageIndex { get; set; } = 1;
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
            Usage)
        {
            MessagePreviews = MessagePreviews,
            TriggerReason = TriggerReason
        };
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

    internal void SwitchToContinuation(long actualPromptBytes) => _hub.SwitchToContinuation(_entry, actualPromptBytes);
    internal void RestoreFullInput() => _hub.RestoreFullInput(_entry);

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
        var isRateLimit = ModelActivityHub.IsRateLimitException(error, out var code, out var message, out var retryAtUtc, out var isAccountQuota);
        _hub.FinishCall(_entry, isRateLimit ? ModelCallOutcome.RateLimited : ModelCallOutcome.Failed,
            null, usage, code, message, retryAtUtc, isAccountQuota);
    }

    internal void Discard()
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0) return;
        _hub.DiscardCall(_entry);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _completed, 1) == 0)
            _hub.FinishCall(_entry, ModelCallOutcome.Cancelled, null, null, "aborted", "调用结束。", null);
        _entry.Cancellation.Dispose();
    }
}
