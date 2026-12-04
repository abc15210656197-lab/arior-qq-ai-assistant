using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private bool _answerReviewInProgress;
    public bool IsAnswerReviewInProgress
    {
        get => _answerReviewInProgress;
        private set
        {
            if (SetProperty(ref _answerReviewInProgress, value)) OnPropertyChanged(nameof(ShowAiGenerationPanel));
        }
    }
    public bool ShowAiGenerationPanel => IsAiBusy && !IsAnswerReviewInProgress;

    internal async Task ReviewAnswerAsync(ChatTurnViewModel turn)
    {
        if (_disposed || _historyDraining || turn.IsReviewing || turn.IsReviewed || turn.ReviewSnapshot is not { } snapshot ||
            _currentHistorySession is not { } session) return;
        var index = ChatTurns.IndexOf(turn);
        if (index < 0 || !ReferenceEquals(ChatTurns[index], turn)) return;
        if (!snapshot.IsScopeActive)
        {
            ChatTurns[index] = Unavailable(turn);
            return;
        }
        if (_aiBusy || IsStorageManagementBusy || IsSharedStorageBusy || !snapshot.IsAvailable)
        {
            ChatTurns[index] = turn with { ReviewFeedback = "请等当前操作完成后再复核回答。" };
            return;
        }

        var rejectDuplicateCitations = StopOnDuplicateFullReadQuotes;
        using var monitorTrigger = ModelActivityHub.PushTriggerReason(ModelPlanetKind.Chat, "主对话 · 手动复核回答");
        IsAnswerReviewInProgress = true;
        var token = StartAiOperation(review: true);
        var reviewing = turn with { IsReviewing = true, ReviewFeedback = null };
        ChatTurns[index] = reviewing;
        SetAiStage("对照原文复核回答");
        AiRuntimeStatus = "正在对照原文复核回答。";
        bool TryLocateTurn(out int currentIndex)
        {
            currentIndex = ChatTurns.IndexOf(reviewing);
            return !_disposed && !_historyDraining && CurrentChatSessionId == session.SessionId &&
                currentIndex >= 0 && ReferenceEquals(ChatTurns[currentIndex], reviewing);
        }
        void ShowOutcome(ChatTurnViewModel updated)
        {
            if (!TryLocateTurn(out var currentIndex)) return;
            ChatTurns[currentIndex] = updated;
            AiRuntimeStatus = updated.ReviewFeedback ?? string.Empty;
        }

        try
        {
            FullReadAiResult result;
            try
            {
                result = await snapshot.ReviewAsync(token, rejectDuplicateCitations);
                token.ThrowIfCancellationRequested();
                if (!snapshot.IsScopeActive)
                {
                    ShowOutcome(Unavailable(turn));
                    return;
                }
                if (turn.ReviewSourceMap is { } sourceMap) result = sourceMap.RestoreSourceIds(result);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                ShowOutcome(snapshot.IsScopeActive ? turn with { ReviewFeedback = "复核已取消，原回答保留。" } : Unavailable(turn));
                return;
            }
            catch (Exception)
            {
                ShowOutcome(snapshot.IsScopeActive
                    ? turn with { ReviewFeedback = "复核未完成，原回答保留。可稍后重试。" }
                    : Unavailable(turn));
                return;
            }
            if (!TryLocateTurn(out index)) return;
            var feedback = result.ReviewAddedFindings + result.ReviewReplacedFindings + result.ReviewExcludedFindings == 0
                ? "复核完成：与原文一致，未发现遗漏。"
                : $"复核完成：补充 {result.ReviewAddedFindings} 项、修订 {result.ReviewReplacedFindings} 项、排除 {result.ReviewExcludedFindings} 项。";
            var evidenceNotice = turn.EvidenceNotice.StartsWith(turn.FullReadNotice, StringComparison.Ordinal)
                ? result.Notice + turn.EvidenceNotice[turn.FullReadNotice.Length..]
                : turn.EvidenceNotice;
            var updated = turn with
            {
                Answer = result.Completion.Answer,
                Citations = result.Citations,
                Sources = result.SourceEvidence,
                EvidenceNotice = evidenceNotice,
                AnswerDraft = result.AnswerDraft,
                IsReviewed = true,
                ReviewFeedback = feedback,
                ReviewSnapshot = null,
                ReviewSourceMap = null,
                Elapsed = turn.Elapsed + TimeSpan.FromMilliseconds(result.StageTimings?.ReadPhaseMs ?? 0),
                TokenUsage = CombineReviewUsage(turn.TokenUsage, result.TokenUsage),
                ModelRequests = turn.ModelRequests + result.RequestCount,
                UsageReportedRequests = turn.UsageReportedRequests + result.UsageReportedRequests
            };
            ChatTurns[index] = updated;
            AiRuntimeStatus = feedback;
            if (index == ChatTurns.Count - 1)
            {
                AiAnswer = updated.Answer;
                AiCitations = updated.Citations;
                AiEvidenceNotice = updated.EvidenceNotice;
            }
            if (_chatHistoryStore is not null)
            {
                ChatHistorySaveTask = PersistChatTurnAsync(_currentHistorySession!, ToStoredTurn(updated));
                await ChatHistorySaveTask;
            }
        }
        finally
        {
            FinishAiOperation();
            IsAnswerReviewInProgress = false;
        }
    }

    private static ChatTurnViewModel Unavailable(ChatTurnViewModel turn) => turn with
    {
        ReviewFeedback = "原阅读范围的授权已变更，无法复核这条回答。",
        ReviewSnapshot = null,
        ReviewSourceMap = null
    };

    private static AiTokenUsage? CombineReviewUsage(AiTokenUsage? initial, AiTokenUsage? review)
    {
        if (initial is null) return review;
        if (review is null) return initial;
        var cached = initial.CachedInputTokens.HasValue || review.CachedInputTokens.HasValue
            ? initial.CachedInputTokens.GetValueOrDefault() + review.CachedInputTokens.GetValueOrDefault()
            : (long?)null;
        return new(initial.InputTokens + review.InputTokens, initial.OutputTokens + review.OutputTokens,
            initial.TotalTokens + review.TotalTokens)
        {
            CachedInputTokens = cached,
            CachedInputReportedRequests = initial.CachedInputReportedRequests + review.CachedInputReportedRequests
        };
    }
}
