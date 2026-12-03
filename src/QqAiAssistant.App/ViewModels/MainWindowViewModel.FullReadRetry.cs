using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed record FullReadRetryAttempt(string Question, string Settings,
        bool FromQuickAction, FullReadAiService.RetryCheckpoint Checkpoint) : IDisposable
    {
        public void Dispose() => Checkpoint.Dispose();
    }

    private FullReadRetryAttempt? _failedFullReadAttempt;
    private FullReadRetryAttempt? _requestedFullReadRetry;

    private string FullReadRetrySettings() => JsonSerializer.Serialize(new
    {
        SelectedAiProvider,
        SelectedAiModel,
        Effort = CaptureAiReasoningEffort(),
        Budget = IsAiBudgetConfigured ? CaptureAiBudgetSettings() : null,
        QuestionAfterMaterials,
        StopOnDuplicateFullReadQuotes,
        SyncBeforeAsk,
        PublicWebEnabled,
        MediaGroups = SelectedMediaGroupIds.Order(StringComparer.Ordinal),
        AttachedMediaGroups = SelectedAttachAllGroupIds.Order(StringComparer.Ordinal),
        Documents = AttachedDocuments.Select(item => item.Info.Id).Order(StringComparer.Ordinal),
        Mentions = _mentionedAcademicItems.Select(item => item.Id).Order(StringComparer.Ordinal)
    });

    private FullReadRetryAttempt? TakeRequestedFullReadRetry(string question)
    {
        var retry = Interlocked.Exchange(ref _requestedFullReadRetry, null);
        if (retry is null) return null;
        if (!string.IsNullOrEmpty(SelectedAiModel) && _chatScopeManager?.GetCurrent()?.Generation is { } generation &&
            string.Equals(question, retry.Question, StringComparison.Ordinal) &&
            string.Equals(FullReadRetrySettings(), retry.Settings, StringComparison.Ordinal) &&
            retry.Checkpoint.TryBeginRetry(generation))
            return retry;
        retry.Dispose();
        return null;
    }

    private bool RetainFullReadRetry(FullReadRetryAttempt? attempt, Exception failure, CancellationToken token)
    {
        if (attempt is null || _disposed || token.IsCancellationRequested || _nextQuestionScopeChanged ||
            _chatScopeManager?.GetCurrent()?.Generation != attempt.Checkpoint.ScopeGeneration)
            return false;

        var code = failure switch
        {
            LocalAiException local => local.Code,
            AiQuestionBudgetException budget => budget.Code,
            _ => null
        };
        if (code is not ("full_read_timeout" or "full_read_cli_signature_probe_timeout" or "full_read_cli_login_probe_timeout"
            or "full_read_provider_transport_failed" or "full_read_provider_unavailable" or "full_read_connection_failed"
            or "full_read_rate_limited" or "full_read_incomplete_stream" or "full_read_invalid_findings"))
            return false;

        if (!attempt.Checkpoint.RetainForRetry()) return false;
        Interlocked.Exchange(ref _failedFullReadAttempt, attempt)?.Dispose();
        return true;
    }

    private void ClearFullReadRetry()
    {
        Interlocked.Exchange(ref _failedFullReadAttempt, null)?.Dispose();
        Interlocked.Exchange(ref _requestedFullReadRetry, null)?.Dispose();
    }
}
