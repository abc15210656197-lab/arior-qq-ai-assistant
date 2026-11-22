using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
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
            return new(_client, _extractor, settings.SummaryModelId, settings.SummaryReasoningEffort, "OpenAI Codex");
        }
        // The review model choice lists the Codex models; with 阿里云千问 the review keeps the summary model.
        var qwenOptions = settings.Advanced with { ReviewModel = AcademicReviewModel.SameAsSummary, ReviewModelId = null };
        return new(selection.Client, new(selection.Client, _materialReader, reviewSchedules: true) { Options = qwenOptions },
            selection.ModelId, selection.ReasoningEffort, "阿里云千问");
    }

    private sealed record AcademicSummaryModel(ILocalAiClient Client, AcademicNoticeExtractor Extractor,
        string ModelId, string ReasoningEffort, string ProviderLabel);
}
