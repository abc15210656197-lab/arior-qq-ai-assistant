using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.App.Services.Harness;

namespace QqAiAssistant.App.Services;

/// <summary>A per-question protection allowance, not a tokenizer or a billing limit.</summary>
public sealed record AiQuestionBudgetSettings
{
    // Zero explicitly disables the cumulative allowance.
    public const long DefaultTokenLimit = 5_000_000;
    public const long MinimumTokenLimit = 5_000;
    public const long MaximumTokenLimit = 10_000_000;
    // Answer allowance of one request (it was 8192). Qwen counts thinking separately up to its 131,072 output ceiling;
    // Codex models receive no output parameter, so their own maximum applies.
    public const int DefaultMaximumOutputTokens = 65_536;
    public const int InputFramingReserve = 8192;

    public AiQuestionBudgetSettings(long tokenLimit = DefaultTokenLimit,
        int maximumOutputTokens = DefaultMaximumOutputTokens)
    {
        if (tokenLimit != 0 && tokenLimit is < MinimumTokenLimit or > MaximumTokenLimit)
            throw new ArgumentOutOfRangeException(nameof(tokenLimit));
        if (maximumOutputTokens is < 1 or > DefaultMaximumOutputTokens)
            throw new ArgumentOutOfRangeException(nameof(maximumOutputTokens));
        TokenLimit = tokenLimit;
        MaximumOutputTokens = maximumOutputTokens;
    }

    public long TokenLimit { get; }
    public int MaximumOutputTokens { get; }
}

/// <summary>Known original requests only. Future model summaries and reduction rounds do not yet exist.</summary>
public sealed record FullReadPreparationPreview(int MessageCount, int OriginalBatchCount,
    int KnownOriginalRequests, long InputReservationTokens, long OutputReservationTokens,
    bool RequiresReduction, long? TokenLimit, int? MaximumOutputTokens)
{
    internal bool MayComposeNoFindingsAnswer { get; init; }
    public long KnownReservationTokens => checked(InputReservationTokens + OutputReservationTokens);
    public bool MayExceedBudget => TokenLimit is > 0 and var limit && KnownReservationTokens > limit;
    public string Summary => KnownOriginalRequests == 0
        ? $"所选归档 {MessageCount:N0} 条；本次仅在本机检查，不调用模型。"
        : $"所选归档 {MessageCount:N0} 条，原文分 {OriginalBatchCount:N0} 段；" +
          $"首轮已知输入保护量 {InputReservationTokens:N0}、输出预留 {OutputReservationTokens:N0}。" +
          (RequiresReduction ? "后续汇总的输入和请求数尚未知，会在每次发送前计入同一题预算。" : "预计无需额外汇总请求；若某段输出超出空间，会自动拆小重读再汇总，这些请求同样计入本题预算。") +
          (MayComposeNoFindingsAnswer ? "如果分段结束后没有发现，可能再调用一次模型组织答复，仍计入本题预算。" : "") +
          "某段仅有逐字引文不匹配时，最多再核对一次原文，同样计入本题预算。" +
          "符合原文出处漏填重试条件时，全题最多重做一次失败阶段。" +
          (TokenLimit is > 0 and var limit ? $"本题可选累计上限 {limit:N0} token。" : "本次未设置累计用量上限；仍按模型上下文分段与压缩。") +
          (MayExceedBudget ? "已知原文保护量可能超过预算；实际按逐次请求检查，不据此删除或抽样消息。" : "") +
          "保护量按模型可见 UTF-8 字节上界及每次 8,192 包装余量保守计算，不是精确分词或账单；缓存命中不打折。";
}

public sealed record AiQuestionBudgetStatus(long TokenLimit, AiTokenUsage? ActualUsage,
    int StartedRequests, int UsageReportedRequests, long UncertainReservedTokens,
    long PendingReservationTokens, long LastRequestedReservationTokens)
{
    public bool HasUncertainUsage => UncertainReservedTokens != 0;
    public long ActualTotalTokens => ActualUsage?.TotalTokens ?? 0;
    public long RemainingTokens => Math.Max(0, (TokenLimit == 0 ? long.MaxValue : TokenLimit) - ActualTotalTokens -
        UncertainReservedTokens - PendingReservationTokens);
    public string Summary => (StartedRequests == 0 ? "未调用模型；" : ActualUsage is null
        ? $"用量未知（{UsageReportedRequests}/{StartedRequests} 次请求已报告）；"
        : $"已报告用量 {ActualTotalTokens:N0} token（{UsageReportedRequests}/{StartedRequests} 次请求）；") +
        (HasUncertainUsage ? $"另有消耗未确定，保留 {UncertainReservedTokens:N0} 保护量。" : "") +
        (TokenLimit == 0 ? "未设置累计用量上限。" : $"剩余保护额度 {RemainingTokens:N0}。");
}

public interface IAiQuestionBudgetFailure
{
    AiQuestionBudgetStatus BudgetStatus { get; }
}

public sealed class AiQuestionBudgetException(string code, string message, AiQuestionBudgetStatus budgetStatus,
    Exception? innerException = null) : Exception(message, innerException), IAiQuestionBudgetFailure
{
    public string Code { get; } = code;
    public AiQuestionBudgetStatus BudgetStatus { get; } = budgetStatus;
}

public sealed class AiQuestionBudgetCanceledException(AiQuestionBudgetStatus budgetStatus,
    OperationCanceledException innerException, CancellationToken cancellationToken)
    : OperationCanceledException("本次问答已取消。" + budgetStatus.Summary, innerException, cancellationToken), IAiQuestionBudgetFailure
{
    public AiQuestionBudgetStatus BudgetStatus { get; } = budgetStatus;
}

/// <summary>A scope-bound, one-use preparation. Execution never rebuilds or widens its original plan.</summary>
public sealed class PreparedFullReadAnswer
{
    private int _executionStarted;
    private readonly FullReadAiService _owner;
    internal PreparedFullReadAnswer(FullReadAiService owner, FullReadPlan plan, string modelId,
        FullReadPreparationPreview preview, AiQuestionBudgetLedger? budget, string? reasoningEffort = null,
        AiQuestionBudgetSettings? reviewBudgetSettings = null)
    {
        _owner = owner; Plan = plan; ModelId = modelId; Preview = preview; Budget = budget; ReviewBudgetSettings = reviewBudgetSettings;
        ReasoningEffort = reasoningEffort;
    }

    internal FullReadPlan Plan { get; }
    internal AiQuestionBudgetLedger? Budget { get; }
    internal AiQuestionBudgetSettings? ReviewBudgetSettings { get; }
    internal bool RejectDuplicateCitations { get; init; }
    public string ModelId { get; }
    public string? ReasoningEffort { get; }
    /// <summary>Optional scope-level append-only session reused across same-scope follow-up questions on single-batch scopes.</summary>
    internal AiAppendSession? ScopeAppendSession { get; set; }
    public Guid ScopeGeneration => Plan.ScopeGeneration;
    public FullReadPreparationPreview Preview { get; }
    public AiQuestionBudgetStatus? BudgetStatus => Budget?.Snapshot;
    public void EnsureScopeStillActive() => Plan.EnsureScopeStillActive();
    internal void BeginExecution(FullReadAiService owner)
    {
        if (!ReferenceEquals(owner, _owner)) throw new ArgumentException("Prepared answer belongs to a different service.");
        if (Interlocked.CompareExchange(ref _executionStarted, 1, 0) != 0)
            throw new InvalidOperationException("A prepared answer can only be executed once.");
    }
}

internal sealed class AiQuestionBudgetLedger(AiQuestionBudgetSettings settings, Func<AiRequest, long> inputSizer)
{
    private readonly Lock _sync = new();
    // Harness usage includes lower-level tool rounds. Snapshot it directly; reserving the
    // same completion in the application ledger would count it twice.
    private readonly Dictionary<IHarnessQuestionSession, HarnessQuestionBudgetStatus?> _sessions = new(ReferenceEqualityComparer.Instance);
    private Func<AiRequest, long> _inputSizer = inputSizer;
    internal void SizeWith(ILocalAiClient client) => _inputSizer = client is ILocalAiRequestInputSizer sizer
        ? sizer.GetInputUtf8ByteUpperBound : request => LocalAiRequestSizer.GetInputUtf8ByteUpperBound(request);
    internal long NextHarnessLimit()
    {
        lock (_sync)
        {
            var status = SnapshotCore();
            if (status.HasUncertainUsage) throw UnknownUsage();
            if (Settings.TokenLimit == 0) return 0;
            // Every gateway request reserves at least 8192 input framing tokens.
            if (status.RemainingTokens < AiQuestionBudgetSettings.MinimumTokenLimit) throw Exceeded();
            return status.RemainingTokens;
        }
    }
    internal void Track(IHarnessQuestionSession session)
    {
        lock (_sync) _sessions.Add(session, null);
    }
    internal void Seal(IHarnessQuestionSession session)
    {
        lock (_sync)
            if (_sessions.TryGetValue(session, out var prior) && prior is null)
                _sessions[session] = session.BudgetStatus;
    }
    private readonly AiTokenUsageAccumulator _usage = new();
    private readonly Dictionary<long, long> _activeReservations = [];
    private long _nextReservationId;
    private long _activeReservation;
    private long _uncertainReservation;
    private long _completedWithoutUsageReservation;
    private long _lastRequestedReservation;
    private int _startedRequests;
    internal AiQuestionBudgetSettings Settings { get; } = settings;
    internal AiQuestionBudgetStatus Snapshot { get { lock (_sync) return SnapshotCore(); } }
    internal bool HasVerifiedCompletionWithUnknownUsage
    {
        get
        {
            lock (_sync)
                return _completedWithoutUsageReservation != 0 &&
                    SnapshotCore().UncertainReservedTokens == _completedWithoutUsageReservation;
        }
    }

    // Reservations can wait behind preflight work or a transport write gate. Recheck at dispatch
    // because a sibling can settle without usage or with more usage than it reserved.
    internal void EnsureCanDispatch()
    {
        lock (_sync)
        {
            var status = SnapshotCore();
            if (status.HasUncertainUsage) throw UnknownUsage();
            if (status.TokenLimit != 0 &&
                status.PendingReservationTokens > status.TokenLimit - status.ActualTotalTokens)
                throw Exceeded();
        }
    }

    internal long InputReservation(AiRequest request)
    {
        var bytes = _inputSizer(request);
        if (bytes < 0) throw new InvalidOperationException("Provider input size cannot be negative.");
        return checked(bytes + AiQuestionBudgetSettings.InputFramingReserve);
    }

    internal int OutputReservation(AiRequest request) => QwenOutputPolicy.MaximumCompletionTokens(
        request.ModelId, request.ReasoningEffort, request.MaximumOutputTokens ?? Settings.MaximumOutputTokens);

    internal long Reserve(AiRequest request)
    {
        var reservation = checked(InputReservation(request) + OutputReservation(request));
        lock (_sync)
        {
            if (_activeReservations.Count != 0) throw new InvalidOperationException("A model reservation is already active.");
            return ReserveLocked(reservation);
        }
    }

    internal long ReserveHandle(AiRequest request)
    {
        var reservation = checked(InputReservation(request) + OutputReservation(request));
        lock (_sync) return ReserveLocked(reservation);
    }

    private long ReserveLocked(long reservation)
    {
        var status = SnapshotCore();
        if (status.HasUncertainUsage) throw UnknownUsage();
        _lastRequestedReservation = reservation;
        if (reservation > status.RemainingTokens) throw Exceeded();
        var handle = ++_nextReservationId;
        _activeReservations.Add(handle, reservation);
        _activeReservation = checked(_activeReservation + reservation);
        _startedRequests++;
        return handle;
    }

    internal void CompleteResponse(long handle, AiCompletion? completion, bool mayDeliverWithoutUsage = true)
    {
        lock (_sync)
            CompleteLocked(handle, completion?.Usage, mayDeliverWithoutUsage && completion is
            {
                Status: AiCompletionStatus.Completed, FinishReason: "stop", Usage: null, HasInvalidTokenUsage: false
            } && !string.IsNullOrWhiteSpace(completion.Answer));
    }

    internal void Complete(AiTokenUsage? usage)
    {
        lock (_sync)
        {
            if (_activeReservations.Count != 1) throw new InvalidOperationException("No model reservation is active.");
            CompleteLocked(_activeReservations.Keys.First(), usage);
        }
    }

    private void CompleteLocked(long handle, AiTokenUsage? usage, bool completedWithoutUsage = false)
    {
        if (!_activeReservations.Remove(handle, out var amount))
            throw new InvalidOperationException("No model reservation is active.");
        _activeReservation -= amount;
        if (usage is null || usage.InputTokens < 0 || usage.OutputTokens < 0 || usage.TotalTokens < 0 ||
            usage.InputTokens > usage.TotalTokens || usage.OutputTokens != usage.TotalTokens - usage.InputTokens)
        {
            _uncertainReservation = checked(_uncertainReservation + amount);
            if (Settings.TokenLimit != 0 || !completedWithoutUsage) throw UnknownUsage();
            _completedWithoutUsageReservation = checked(_completedWithoutUsageReservation + amount);
            return;
        }
        _usage.Add(usage);
        if (Settings.TokenLimit != 0 && SnapshotCore().ActualTotalTokens > Settings.TokenLimit) throw Exceeded();
    }

    internal void ReleaseUndispatched(long handle)
    {
        lock (_sync)
        {
            if (!_activeReservations.Remove(handle, out var amount))
                throw new InvalidOperationException("No model reservation is active.");
            _activeReservation -= amount;
            _startedRequests--;
        }
    }

    internal void MarkInterrupted() { lock (_sync) MarkInterruptedCore(); }

    internal void MarkInterrupted(long handle)
    {
        lock (_sync)
        {
            if (!_activeReservations.Remove(handle, out var amount)) return;
            _activeReservation -= amount;
            _uncertainReservation = checked(_uncertainReservation + amount);
        }
    }

    private void MarkInterruptedCore()
    {
        // A possibly transmitted request is never refunded merely because no
        // usable response arrived. Its one-use preparation cannot resume.
        _uncertainReservation = checked(_uncertainReservation + _activeReservation);
        _activeReservation = 0;
        _activeReservations.Clear();
    }
    private AiQuestionBudgetStatus SnapshotCore()
    {
        var usage = _usage.Usage;
        var started = _startedRequests;
        var reported = _usage.ReportedRequests;
        var uncertain = _uncertainReservation;
        var pending = _activeReservation;
        var last = _lastRequestedReservation;
        foreach (var entry in _sessions)
        {
            var observed = entry.Value ?? entry.Key.BudgetStatus;
            started += observed.StartedRequests;
            reported += observed.UsageReportedRequests;
            uncertain += observed.UncertainReservedTokens;
            pending += observed.PendingReservationTokens;
            if (observed.LastRequestedReservationTokens != 0) last = observed.LastRequestedReservationTokens;
            if (observed.ActualUsage is { } added)
            {
                if (usage is null) usage = added;
                else usage = new(usage.InputTokens + added.InputTokens, usage.OutputTokens + added.OutputTokens,
                    usage.TotalTokens + added.TotalTokens)
                {
                    CachedInputTokens = usage.CachedInputTokens is null && added.CachedInputTokens is null
                        ? null : (usage.CachedInputTokens ?? 0) + (added.CachedInputTokens ?? 0),
                    CachedInputReportedRequests = usage.CachedInputReportedRequests + added.CachedInputReportedRequests
                };
            }
        }
        return new(Settings.TokenLimit, usage, started, reported, uncertain, pending, last);
    }
    private AiQuestionBudgetException Exceeded() => new("full_read_token_budget_exceeded",
        $"本题 token 预算不足，已停止发送后续请求。已报告累计 {SnapshotCore().ActualTotalTokens:N0}，" +
        $"本次需预留 {_lastRequestedReservation:N0}，剩余额度 {SnapshotCore().RemainingTokens:N0}。" +
        "保护量按保守估算。可缩短所选时段，或在「模型与授权」调整单题用量安全上限。", SnapshotCore());
    private AiQuestionBudgetException UnknownUsage() => new("full_read_token_usage_unknown",
        "其中一次请求未返回可核验的 token 用量，已停止后续请求，未释放该次保护量。" + SnapshotCore().Summary, SnapshotCore());
}
