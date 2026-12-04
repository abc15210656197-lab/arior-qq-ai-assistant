using System.Collections.Frozen;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.Harness;

/// <summary>A captured question identity. No credential or provider endpoint belongs here.</summary>
public sealed class HarnessQuestionBinding
{
    public HarnessQuestionBinding(string sessionId, string userMessageId, Guid scopeGeneration,
        string provider, string model, string? reasoningEffort, IEnumerable<string> allowedToolNames,
        long tokenLimit = 0, int maximumOutputTokens = AiQuestionBudgetSettings.DefaultMaximumOutputTokens,
        IReadOnlyDictionary<string, long>? authorizedImageTokenBounds = null)
    {
        if (!Identifier(sessionId) || !Identifier(userMessageId) || scopeGeneration == Guid.Empty ||
            !Identifier(provider) || !AiRequestPolicy.IsModelId(model) ||
            !ReasoningEffortPolicy.IsCapturedValue(reasoningEffort)) throw new ArgumentException("Invalid question binding.");
        if (tokenLimit != 0 && tokenLimit is < AiQuestionBudgetSettings.MinimumTokenLimit or > AiQuestionBudgetSettings.MaximumTokenLimit)
            throw new ArgumentOutOfRangeException(nameof(tokenLimit));
        if (maximumOutputTokens is < 1 or > AiQuestionBudgetSettings.DefaultMaximumOutputTokens)
            throw new ArgumentOutOfRangeException(nameof(maximumOutputTokens));
        ArgumentNullException.ThrowIfNull(allowedToolNames);
        var tools = allowedToolNames.Take(513).ToArray();
        if (tools.Length > 512 || tools.Any(name => !ToolName(name)) ||
            tools.Distinct(StringComparer.Ordinal).Count() != tools.Length) throw new ArgumentException("Invalid tool allowlist.");
        var images = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (authorizedImageTokenBounds is not null)
            foreach (var item in authorizedImageTokenBounds)
                if (images.Count >= 64 || !ImageHash(item.Key) || item.Value is < 1 or > 1_000_000_000 ||
                    !images.TryAdd(item.Key, item.Value)) throw new ArgumentException("Invalid image allowance.");
        SessionId = sessionId; UserMessageId = userMessageId; ScopeGeneration = scopeGeneration;
        Provider = provider; Model = model; ReasoningEffort = reasoningEffort;
        TokenLimit = tokenLimit; MaximumOutputTokens = maximumOutputTokens;
        AllowedToolNames = tools.ToFrozenSet(StringComparer.Ordinal);
        AuthorizedImageTokenBounds = images.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    public string SessionId { get; }
    public string UserMessageId { get; }
    public Guid ScopeGeneration { get; }
    public string Provider { get; }
    public string Model { get; }
    public string? ReasoningEffort { get; }
    public long TokenLimit { get; }
    public int MaximumOutputTokens { get; }
    public IReadOnlySet<string> AllowedToolNames { get; }
    public IReadOnlyDictionary<string, long> AuthorizedImageTokenBounds { get; }
    internal CancellationToken? IndependentLifetime { get; init; }
    internal static bool ToolName(string? name) => name is { Length: >= 1 and <= 128 } &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');
    internal static bool ImageHash(string? hash) => hash?.Length == 64 && hash.All(char.IsAsciiHexDigit);
    internal static bool Identifier(string? value) => value is { Length: >= 1 and <= 256 } &&
        value.All(c => c is >= '!' and <= '~');
    public override string ToString() => "Captured harness question binding";
}

public enum HarnessBudgetState { Open, Completed, Revoked, BudgetExceeded, UsageUnknown }

public sealed record HarnessQuestionBudgetStatus(HarnessBudgetState State, long TokenLimit,
    AiTokenUsage? ActualUsage, int StartedRequests, int UsageReportedRequests,
    long PendingReservationTokens, long UncertainReservedTokens, long LastRequestedReservationTokens)
{
    public Guid ScopeGeneration { get; init; }
    public int ContextWindowTokens { get; init; }
    public long? CurrentContextTokens { get; init; }
    public bool ContextUsageIsEstimated { get; init; }
    public bool HasCompletedReplyWithUnknownUsage { get; init; }
    internal string? ProviderFailureCode { get; init; }
    public long ActualTotalTokens => ActualUsage?.TotalTokens ?? 0;
    public long RemainingTokens
    {
        get
        {
            var ceiling = TokenLimit == 0 ? long.MaxValue : TokenLimit;
            if (ActualTotalTokens >= ceiling) return 0;
            var remaining = ceiling - ActualTotalTokens;
            if (UncertainReservedTokens >= remaining) return 0;
            return Math.Max(0, remaining - UncertainReservedTokens - PendingReservationTokens);
        }
    }
}

public sealed class HarnessQuestionBudgetException : Exception
{
    internal HarnessQuestionBudgetException(string code, HarnessQuestionBudgetStatus status)
        : base(code switch
        {
            "harness_scope_revoked" => "当前参考范围已改变；本题后续模型请求已停止。",
            "harness_budget_exceeded" => "本题预算不足；没有发送下一次模型请求。",
            "harness_usage_unknown" => "本次用量无法确认或超出保护上限；保留保护量并停止后续请求。",
            "harness_duplicate_call" => "模型调用编号已经使用；没有重复发送。",
            "harness_provider_denied" => "当前模型渠道尚未获准调用；没有发送请求。",
            "harness_call_limit" => "本题已达到调用次数上限；没有发送下一次请求。",
            _ => "本题或本次模型调用已结束；没有继续发送请求。"
        }) { Code = code; Status = status; }
    public string Code { get; }
    public HarnessQuestionBudgetStatus Status { get; }
}

/// <summary>An opaque capability, constructed only by its owning budget gateway.</summary>
public sealed class HarnessQuestionLease
{
    internal HarnessQuestionLease(HarnessQuestionBudget owner, HarnessQuestionBinding binding)
    { Owner = owner; Binding = binding; }
    public Guid Id { get; } = Guid.NewGuid();
    internal HarnessQuestionBudget Owner { get; }
    internal HarnessQuestionBinding Binding { get; }
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal Lock Sync { get; } = new();
    internal HashSet<string> CallIds { get; } = new(StringComparer.Ordinal);
    internal AiTokenUsageAccumulator Usage { get; } = new();
    internal AiTokenUsage? LatestUsage;
    internal HarnessBudgetState State;
    internal HarnessBudgetCall? Active;
    internal long Uncertain;
    internal long LastReservation;
    internal int Started;
    internal bool HasCompletedReplyWithUnknownUsage;
    internal string? ProviderFailureCode;
}

/// <summary>
/// Local accounting only. A transport must MarkSent immediately before forwarding,
/// then Complete with provider-verified usage, and dispose the call on every path.
/// No network, credential access, automatic retry or free-quota inference occurs here.
/// </summary>
public sealed class HarnessQuestionBudget(Func<Guid, bool> scopeIsActive)
{
    public const int MaximumCallsPerQuestion = 512;
    private readonly Func<Guid, bool> _scopeIsActive = scopeIsActive ?? throw new ArgumentNullException(nameof(scopeIsActive));

    public HarnessQuestionLease BeginQuestion(HarnessQuestionBinding binding, bool providerAllowed)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var lease = new HarnessQuestionLease(this, binding);
        if (!providerAllowed) throw Error(lease, "harness_provider_denied");
        lock (lease.Sync) EnsureOpenAndScoped(lease);
        return lease;
    }

    public async Task<HarnessBudgetCall> BeginCallAsync(HarnessQuestionLease lease, string callId,
        HarnessProviderRequestKind kind, ReadOnlyMemory<byte> utf8Json, CancellationToken cancellationToken = default)
        => await BeginCallCoreAsync(lease, callId, kind, utf8Json, [], cancellationToken, textOnly: false).ConfigureAwait(false);

    internal Task<HarnessBudgetCall> BeginCallWithImagesAsync(HarnessQuestionLease lease, string callId,
        HarnessProviderRequestKind kind, ReadOnlyMemory<byte> utf8Json, IReadOnlyList<HarnessScopedImageInjection> images,
        CancellationToken cancellationToken, bool textOnly = false, int? maximumOutputTokens = null,
        IReadOnlyList<HarnessFullReadImagePart>? fullReadImages = null, bool estimateTextTokens = false, string? reasoningEffort = null) =>
        BeginCallCoreAsync(lease, callId, kind, utf8Json, images, cancellationToken, textOnly, maximumOutputTokens,
            fullReadImages, estimateTextTokens, reasoningEffort);

    private async Task<HarnessBudgetCall> BeginCallCoreAsync(HarnessQuestionLease lease, string callId,
        HarnessProviderRequestKind kind, ReadOnlyMemory<byte> utf8Json, IReadOnlyList<HarnessScopedImageInjection> images,
        CancellationToken cancellationToken, bool textOnly, int? maximumOutputTokens = null,
        IReadOnlyList<HarnessFullReadImagePart>? fullReadImages = null, bool estimateTextTokens = false, string? reasoningEffort = null)
    {
        Own(lease);
        if (!HarnessQuestionBinding.Identifier(callId)) throw new ArgumentException("Invalid model call identifier.", nameof(callId));
        // Capture before yielding, so an HTTP buffer cannot be reused while this call queues.
        if (utf8Json.Length > HarnessProviderRequestPolicy.MaximumRequestBytes)
            throw new HarnessProviderRequestException("harness_request_too_large");
        var captured = utf8Json.ToArray();
        lock (lease.Sync) EnsureOpenAndScoped(lease);
        await lease.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var ownsGate = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (lease.Sync) EnsureOpenAndScoped(lease);
            var binding = lease.Binding;
            if (textOnly)
                binding = new(binding.SessionId, binding.UserMessageId, binding.ScopeGeneration, binding.Provider,
                    binding.Model, reasoningEffort ?? binding.ReasoningEffort, [], binding.TokenLimit, maximumOutputTokens ?? binding.MaximumOutputTokens);
            var request = HarnessScopedImageRequest.Capture(binding, kind, captured, textOnly ? [] : images, estimateTextTokens);
            if (!textOnly && fullReadImages is { Count: > 0 })
                request = HarnessProviderRequestPolicy.AddFullReadImages(binding, request, fullReadImages);
            lock (lease.Sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureOpenAndScoped(lease);
                if (lease.CallIds.Contains(callId)) throw Error(lease, "harness_duplicate_call");
                if (lease.CallIds.Count >= MaximumCallsPerQuestion) throw Error(lease, "harness_call_limit");
                var reservation = checked(request.InputReservationTokens + request.MaximumOutputTokens);
                lease.LastReservation = reservation;
                if (reservation > Snapshot(lease).RemainingTokens)
                { lease.State = HarnessBudgetState.BudgetExceeded; throw Error(lease, "harness_budget_exceeded"); }
                var call = new HarnessBudgetCall(this, lease, callId, request, reservation, cancellationToken);
                lease.CallIds.Add(callId);
                lease.Active = call;
                ownsGate = false;
                return call;
            }
        }
        finally { if (ownsGate) lease.Gate.Release(); }
    }

    public HarnessQuestionBudgetStatus GetStatus(HarnessQuestionLease lease)
    { Own(lease); lock (lease.Sync) return Snapshot(lease); }

    public void CompleteQuestion(HarnessQuestionLease lease)
    {
        Own(lease);
        lock (lease.Sync)
        {
            EnsureOpenAndScoped(lease);
            if (lease.Active is not null) throw Error(lease, "harness_question_closed");
            lease.State = HarnessBudgetState.Completed;
        }
    }

    public void Revoke(HarnessQuestionLease lease)
    {
        Own(lease);
        HarnessBudgetCall? active;
        lock (lease.Sync)
        {
            // Closing the host session must preserve the terminal accounting reason for the receipt.
            if (lease.State is not (HarnessBudgetState.BudgetExceeded or HarnessBudgetState.UsageUnknown))
                lease.State = HarnessBudgetState.Revoked;
            active = lease.Active;
        }
        if (active is not null) Abandon(active);
    }

    internal void MarkSent(HarnessBudgetCall call)
    {
        var lease = call.Lease;
        lock (lease.Sync)
        {
            if (call.Finished || !ReferenceEquals(lease.Active, call) || call.Sent) throw Error(lease, "harness_question_closed");
            call.CancellationToken.ThrowIfCancellationRequested();
            EnsureOpenAndScoped(lease);
            call.Sent = true;
            lease.Started++;
        }
        call.RegisterCancellation();
        call.CancellationToken.ThrowIfCancellationRequested();
    }

    internal void Complete(HarnessBudgetCall call, AiTokenUsage? usage, bool missingUsageOnFinalReply)
    {
        var lease = call.Lease;
        try
        {
            lock (lease.Sync)
            {
                if (call.Finished || !ReferenceEquals(lease.Active, call) || !call.Sent)
                    throw Error(lease, "harness_question_closed");
                var preserveReply = usage is null && missingUsageOnFinalReply && lease.Binding.TokenLimit == 0;
                if (preserveReply)
                {
                    call.CancellationToken.ThrowIfCancellationRequested();
                    EnsureOpenAndScoped(lease);
                }
                call.Finished = true;
                lease.Active = null;
                if (!ValidUsage(usage))
                {
                    lease.Uncertain = checked(lease.Uncertain + call.Reservation);
                    if (lease.State != HarnessBudgetState.Revoked) lease.State = HarnessBudgetState.UsageUnknown;
                    if (preserveReply)
                    {
                        lease.HasCompletedReplyWithUnknownUsage = true;
                        return;
                    }
                    throw Error(lease, "harness_usage_unknown");
                }
                lease.Usage.Add(usage);
                lease.LatestUsage = usage;
                // Without a sent output cap the reservation's output part is only an estimate; real usage is still counted
                // against the question's token limit below.
                var capped = !call.Request.OutputUncapped;
                if (capped && (usage!.TotalTokens > call.Reservation || usage.OutputTokens > call.Request.MaximumOutputTokens) ||
                    usage!.InputTokens > call.Request.InputReservationTokens ||
                    lease.Binding.TokenLimit != 0 && lease.Usage.Usage!.TotalTokens > lease.Binding.TokenLimit)
                {
                    if (lease.State != HarnessBudgetState.Revoked) lease.State = HarnessBudgetState.BudgetExceeded;
                    throw Error(lease, "harness_budget_exceeded");
                }
                EnsureOpenAndScoped(lease);
            }
        }
        finally { if (call.Finished) call.ReleaseGate(); }
    }

    internal void Abandon(HarnessBudgetCall call)
    {
        var lease = call.Lease;
        lock (lease.Sync)
        {
            if (call.Finished) return;
            call.Finished = true;
            if (ReferenceEquals(lease.Active, call)) lease.Active = null;
            if (call.Sent)
            {
                lease.Uncertain = checked(lease.Uncertain + call.Reservation);
                if (lease.State != HarnessBudgetState.Revoked) lease.State = HarnessBudgetState.UsageUnknown;
            }
        }
        call.ReleaseGate();
    }

    internal void RejectedByProvider(HarnessBudgetCall call)
    {
        var lease = call.Lease;
        lock (lease.Sync)
        {
            if (call.Finished || !ReferenceEquals(lease.Active, call) || !call.Sent)
                throw Error(lease, "harness_question_closed");
            // An explicit input-size rejection admitted no inference and reported no usage.
            call.Finished = true;
            lease.Active = null;
        }
        call.ReleaseGate();
    }

    private static bool ValidUsage(AiTokenUsage? usage) => usage is not null && usage.InputTokens >= 0 &&
        usage.OutputTokens >= 0 && usage.InputTokens <= long.MaxValue - usage.OutputTokens &&
        usage.InputTokens + usage.OutputTokens == usage.TotalTokens &&
        (usage.CachedInputTokens is null ? usage.CachedInputReportedRequests == 0 :
            usage.CachedInputTokens >= 0 && usage.CachedInputTokens <= usage.InputTokens && usage.CachedInputReportedRequests == 1);

    private void EnsureOpenAndScoped(HarnessQuestionLease lease)
    {
        if (lease.State != HarnessBudgetState.Open) throw Error(lease, lease.State switch
        {
            HarnessBudgetState.Revoked => "harness_scope_revoked",
            HarnessBudgetState.BudgetExceeded => "harness_budget_exceeded",
            HarnessBudgetState.UsageUnknown => "harness_usage_unknown",
            _ => "harness_question_closed"
        });
        bool active;
        try
        {
            active = lease.Binding.IndependentLifetime is { } lifetime
                ? !lifetime.IsCancellationRequested : _scopeIsActive(lease.Binding.ScopeGeneration);
        }
        catch { active = false; }
        if (!active) { lease.State = HarnessBudgetState.Revoked; throw Error(lease, "harness_scope_revoked"); }
    }
    private void Own(HarnessQuestionLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (!ReferenceEquals(lease.Owner, this)) throw new ArgumentException("Question lease belongs to a different budget gateway.", nameof(lease));
    }
    private static HarnessQuestionBudgetStatus Snapshot(HarnessQuestionLease lease) => new(lease.State,
        lease.Binding.TokenLimit, lease.Usage.Usage, lease.Started, lease.Usage.ReportedRequests,
        lease.Active?.Reservation ?? 0, lease.Uncertain, lease.LastReservation)
    {
        ScopeGeneration = lease.Binding.ScopeGeneration,
        ContextWindowTokens = HarnessModelContextPolicy.Window(lease.Binding.Provider, lease.Binding.Model),
        CurrentContextTokens = lease.Active?.Reservation ?? (lease.Uncertain != 0 ? null : lease.LatestUsage?.TotalTokens),
        ContextUsageIsEstimated = lease.Active is not null,
        HasCompletedReplyWithUnknownUsage = lease.HasCompletedReplyWithUnknownUsage,
        ProviderFailureCode = lease.ProviderFailureCode
    };
    private static HarnessQuestionBudgetException Error(HarnessQuestionLease lease, string code) => new(code, Snapshot(lease));
}

public sealed class HarnessBudgetCall : IDisposable, IAsyncDisposable
{
    private readonly HarnessQuestionBudget _owner;
    private CancellationTokenRegistration _registration;
    private int _gateReleased;
    internal HarnessBudgetCall(HarnessQuestionBudget owner, HarnessQuestionLease lease, string callId,
        HarnessPreparedProviderRequest request, long reservation, CancellationToken cancellationToken)
    { _owner = owner; Lease = lease; CallId = callId; Request = request; Reservation = reservation; CancellationToken = cancellationToken; }
    public string CallId { get; }
    public HarnessPreparedProviderRequest Request { get; }
    public long Reservation { get; }
    internal HarnessQuestionLease Lease { get; }
    internal CancellationToken CancellationToken { get; }
    internal bool Sent;
    internal bool Finished;
    public void MarkSent() => _owner.MarkSent(this);
    public void Complete(AiTokenUsage? usage) => Complete(usage, missingUsageOnFinalReply: false);
    internal void Complete(AiTokenUsage? usage, bool missingUsageOnFinalReply) =>
        _owner.Complete(this, usage, missingUsageOnFinalReply);
    internal void RejectedByProvider() => _owner.RejectedByProvider(this);
    public void Dispose() => _owner.Abandon(this);
    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    internal void RegisterCancellation()
    {
        var registration = CancellationToken.UnsafeRegister(static state => ((HarnessBudgetCall)state!).Dispose(), this);
        _registration = registration;
        if (Volatile.Read(ref _gateReleased) != 0) registration.Unregister();
    }
    internal void ReleaseGate()
    {
        if (Interlocked.Exchange(ref _gateReleased, 1) != 0) return;
        _registration.Unregister();
        Lease.Gate.Release();
    }
    public override string ToString() => "Captured harness model call";
}
