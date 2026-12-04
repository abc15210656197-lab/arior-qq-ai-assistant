using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    internal Func<bool, CancellationToken, Task<string?>>? ReadServiceIdentity { get; init; }
    private DateTimeOffset _nextIdentityProbeUtc;
    private AcademicWorkflowStore? _identityProbeStore;
    private bool _identityProbeQwen;

    private async Task RefreshServiceIdentityAsync(AcademicWorkflowStore store, CancellationToken token, bool force = false)
    {
        if (ReadServiceIdentity is null) return;
        bool qwen;
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            if (!ReferenceEquals(store, _store)) return;
            qwen = _useQwenProvider;
            if (!force && ReferenceEquals(store, _identityProbeStore) && qwen == _identityProbeQwen && _nextIdentityProbeUtc > now) return;
            _identityProbeStore = store;
            _identityProbeQwen = qwen;
            _nextIdentityProbeUtc = now.AddMinutes(1);
        }
        string? stamp;
        try { stamp = await ReadServiceIdentity(qwen, token).ConfigureAwait(false); }
        catch (Exception) when (!token.IsCancellationRequested) { return; }
        lock (_gate)
        {
            if (stamp is not null && ReferenceEquals(store, _store) && qwen == _useQwenProvider)
                store.SelectAcademicAccountStamp(qwen, stamp);
        }
    }

    private async Task<bool> ObserveServiceQuotaAsync(AcademicWorkflowStore store, Exception error, CancellationToken token, string? dispatchedAccount = null)
    {
        if (error is not LocalAiException { IsAccountQuota: true, RetryAtUtc: { } until } || until <= DateTimeOffset.UtcNow)
            return false;
        if (dispatchedAccount is null) await RefreshServiceIdentityAsync(store, token, force: true);
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(store, _store)) return false;
            store.ObserveAcademicServiceHold(until, dispatchedAccount);
        }
        return true;
    }

    private bool _useQwenProvider;
    private bool _authorizeExistingProviderScope;

    internal string EffectiveProviderLabel
    {
        get { lock (_gate) return _useQwenProvider ? "阿里云千问" : "OpenAI Codex"; }
    }

    internal void SelectProviderRecipient(bool useQwen, bool authorizeExistingScope = true)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _store?.SelectProviderRecipient(useQwen, authorizeExistingScope);
            if (_useQwenProvider == useQwen && _authorizeExistingProviderScope == authorizeExistingScope) return;
            _authorizeExistingProviderScope = authorizeExistingScope;
            _useQwenProvider = useQwen;
            // Invalidates open group-authorization prompts for the previous recipient.
            // Running batches keep their original qualified client and scope.
            _readingRulesContext = Guid.NewGuid().ToString("N");
            ResetQuietWindow();
            _modelPrepared = false;
            _resummaryBlocked = false;
            ClearFailureHold();
            _communityRetryAfter = default;
            _learningRetryAfter = default;
            Signal();
            SignalLearning();
        }
        Changed?.Invoke();
        LearningChanged?.Invoke();
    }

    // Capture with the workflow lock held, at the same time as its authorized scope.
    private AcademicGroupBackgroundModelSelection? CaptureProviderOverride()
    {
        if (!_useQwenProvider) return null;
        return _captureProviderOverride?.Invoke() is { Provider: "qwen" } selection
            ? selection : throw new InvalidOperationException("学业整理未配置阿里云千问模型，请检查模型设置。");
    }

    private AcademicSummaryModel SummaryModel(AcademicLearningSettings settings, AcademicGroupBackgroundModelSelection? selection)
    {
        // Each cycle reads the saved settings, so a changed advanced option applies from the next batch on.
        if (selection is null)
        {
            _extractor.Options = settings.Advanced;
            return new(_client, _extractor, settings.SummaryModelId, settings.SummaryReasoningEffort, "OpenAI Codex")
                { Advanced = settings.Advanced };
        }
        var qwenOptions = WithApiCompatibleReview(settings.Advanced);
        return new(selection.Client, new(selection.Client, _materialReader, reviewSchedules: true) { Options = qwenOptions },
            selection.ModelId, selection.ReasoningEffort, "阿里云千问") { Advanced = settings.Advanced, UsesApiProvider = true };
    }

    /// <summary>
    /// Extractions started from here follow the checks of the rule group that reads <paramref name="source"/> until the
    /// result is disposed. A group without its own checks keeps the account-wide values saved before checks moved to
    /// rule groups. API reviews support the group's effort choice on the summary model.
    /// </summary>
    private IDisposable UseChecksOf(AcademicSummaryModel model, AcademicSource source)
    {
        var checks = ReadingOptionsFor(source).Checks ?? AcademicRuleChecks.From(model.Advanced);
        var options = model.Advanced.WithChecks(checks);
        return AcademicNoticeExtractor.UseBatchOptions(model.UsesApiProvider ? WithApiCompatibleReview(options) : options);
    }

    // The separate review picker lists Codex models, which cannot be sent to the API connection.
    internal static AcademicAdvancedOptions WithApiCompatibleReview(AcademicAdvancedOptions options) =>
        options.ReviewModel == AcademicReviewModel.Separate
            ? options with { ReviewModel = AcademicReviewModel.SameAsSummary, ReviewModelId = null }
            : options;

    private sealed record AcademicSummaryModel(ILocalAiClient Client, AcademicNoticeExtractor Extractor,
        string ModelId, string ReasoningEffort, string ProviderLabel)
    {
        /// <summary>The account-wide advanced options this cycle read.</summary>
        internal AcademicAdvancedOptions Advanced { get; init; } = AcademicAdvancedOptions.Default;
        internal bool UsesApiProvider { get; init; }
    }
}
