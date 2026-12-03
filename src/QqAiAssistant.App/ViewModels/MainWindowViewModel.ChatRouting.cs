using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private bool _enableAutomaticChatRouting;
    private string _aiLoadingDetail = string.Empty;

    internal void EnableAutomaticChatRouting()
    {
        _enableAutomaticChatRouting = true;
        OnPropertyChanged(nameof(AiReadModeLabel));
    }

    public string AiLoadingDetail
    {
        get => _aiLoadingDetail;
        private set => SetProperty(ref _aiLoadingDetail, value);
    }

    private async Task<AiCompletion> CompleteChatRouteRequestAsync(ILocalAiClient client, AiRequest request,
        AiQuestionBudgetLedger? budget, Guid? generation, CancellationToken token,
        IProgress<AiStreamingProgress>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        if (generation is { } active) _chatScopeManager!.GetActive(active);
        var reservation = budget?.Reserve(request);
        try
        {
            var response = progress is not null && client is IStreamingLocalAiClient streaming
                ? await streaming.CompleteStreamingAsync(request, progress, token)
                : await client.CompleteAsync(request, token);
            if (reservation is { } handle)
                budget!.CompleteResponse(handle, response, mayDeliverWithoutUsage: !request.IsChatRouting);
            token.ThrowIfCancellationRequested();
            if (generation is { } current) _chatScopeManager!.GetActive(current);
            return response;
        }
        catch (OperationCanceledException error) when (budget is not null)
        {
            budget.MarkInterrupted();
            throw new AiQuestionBudgetCanceledException(budget.Snapshot, error, token);
        }
        catch (Exception error) when (budget is not null &&
            error is not (AiQuestionBudgetException or NoActiveScopeException or StaleScopeException))
        {
            budget.MarkInterrupted();
            var local = error as LocalAiException;
            throw new AiQuestionBudgetException(local?.Code ?? "chat_request_failed",
                (local?.Message ?? "本次模型请求未完成。") + " " + budget.Snapshot.Summary, budget.Snapshot, error);
        }
    }

    private void CaptureRoutingUsage(AiQuestionBudgetLedger? budget)
    {
        if (budget is null) return;
        var usage = budget.Snapshot;
        _answerTokenUsage = usage.ActualUsage;
        _answerModelRequests = usage.StartedRequests;
        _answerUsageRequests = usage.UsageReportedRequests;
    }
}
