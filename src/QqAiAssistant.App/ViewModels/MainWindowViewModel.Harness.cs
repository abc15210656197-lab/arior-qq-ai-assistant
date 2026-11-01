using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<HarnessImageAsset>>>? _prepareHarnessImages;
    private Func<Guid, CancellationToken, Task<HarnessImageMaterialSource>>? _prepareHarnessImageMaterials;
    private Func<Guid, CancellationToken, Task<HarnessFileMaterialSource>>? _prepareHarnessFileMaterials;
    private bool _includeScopedImages = true;
    private bool _includeScopedFiles = true;

    /// <summary>
    /// Per-question choice to let the model read QQ images in the selected conversations. Captured
    /// when a question starts; off withholds the image tools and tells the model none were provided.
    /// Explicitly attached files and images are unaffected.
    /// </summary>
    public bool IncludeScopedImages { get => _includeScopedImages; set => SetProperty(ref _includeScopedImages, value); }

    /// <summary>Same choice for QQ files, including PDF page images.</summary>
    public bool IncludeScopedFiles { get => _includeScopedFiles; set => SetProperty(ref _includeScopedFiles, value); }
    public void ConfigureHarnessImageMaterials(Func<Guid, CancellationToken, Task<HarnessImageMaterialSource>> prepare) =>
        _prepareHarnessImageMaterials = prepare ?? throw new ArgumentNullException(nameof(prepare));
    public void ConfigureHarnessFileMaterials(Func<Guid, CancellationToken, Task<HarnessFileMaterialSource>> prepare) =>
        _prepareHarnessFileMaterials = prepare ?? throw new ArgumentNullException(nameof(prepare));
    public void ConfigureHarnessImagePreparation(Func<IReadOnlyList<string>, CancellationToken,
        Task<IReadOnlyList<HarnessImageAsset>>> prepare) => _prepareHarnessImages = prepare ?? throw new ArgumentNullException(nameof(prepare));

    private async Task<IReadOnlyList<AiConversationTurn>> PrepareHarnessHistoryAsync(IHarnessQuestionSession question,
        QueryScope scope, IReadOnlySet<string> selectedAttachments, CancellationToken token)
    {
        var all = _chatHistoryStore is { } store && CurrentChatSessionId is { } session
            ? await HarnessConversationHistory.ReadEligibleAsync(store, session, scope, token, selectedAttachments)
            : GetConversationContext(scope);
        var recent = LocalAiRequestSizer.CaptureConversationTurns(all);
        var older = all.Take(all.Count - recent.Count).ToArray();
        if (older.Length != 0)
        {
            SetAiStage("压缩较早对话");
            AiRuntimeStatus = "正在压缩同一对话内较早的问答；原始历史保留在本机，用量计入本题统计。";
            await question.CompactHistoryAsync(older, token);
        }
        ConversationContextNotice = older.Length == 0
            ? $"参考最近 {recent.Count} 轮对话；旧回答不作为原文证据。"
            : $"已压缩 {older.Length} 轮较早问答，保留最近 {recent.Count} 轮原话；完整历史保存在本机。";
        return recent;
    }

    private void CaptureHarnessUsage(IHarnessQuestionSession? question)
    {
        if (question is null) return;
        var usage = question.BudgetStatus;
        _answerTokenUsage = usage.ActualUsage;
        _answerModelRequests = usage.StartedRequests;
        _answerUsageRequests = usage.UsageReportedRequests;
        CaptureHarnessContextUsage(question);
    }

    private void AppendHarnessPersistenceNotice(IHarnessQuestionSession? question)
    {
        if (question?.ImageReadStatus.Summary is { Length: > 0 } images)
            AiEvidenceNotice += (AiEvidenceNotice.Length == 0 ? string.Empty : "\n") + images;
        if (question?.FileReadStatus.Summary is { Length: > 0 } files)
            AiEvidenceNotice += (AiEvidenceNotice.Length == 0 ? string.Empty : "\n") + files;
        if (question?.PersistenceNotice is not { Length: > 0 } notice) return;
        AiEvidenceNotice += (AiEvidenceNotice.Length == 0 ? string.Empty : "\n") + notice;
    }

    private void AppendHarnessImageNotices(IReadOnlyList<HarnessImageAsset> images)
    {
        foreach (var notice in images.Select(image => image.Notice).Where(notice => notice.Length != 0).Distinct(StringComparer.Ordinal))
            AiEvidenceNotice += (AiEvidenceNotice.Length == 0 ? string.Empty : "\n") + notice;
    }

    private static AiQuestionBudgetException? CaptureHarnessBudgetFailure(IHarnessQuestionSession? question)
    {
        if (question is null) return null;
        var status = question.BudgetStatus;
        if (status.State is not (HarnessBudgetState.BudgetExceeded or HarnessBudgetState.UsageUnknown) &&
            status.UncertainReservedTokens == 0) return null;
        var unknown = status.State == HarnessBudgetState.UsageUnknown || status.UncertainReservedTokens != 0;
        return new AiQuestionBudgetException(unknown ? "harness_usage_unknown" : "harness_budget_exceeded",
            unknown ? "本题有模型消耗未能确认；已保留保护量并停止后续请求。" : "本题总预算不足；下一次模型请求没有发出。请缩小范围或调整预算后重试。",
            new(status.TokenLimit, status.ActualUsage, status.StartedRequests, status.UsageReportedRequests,
                status.UncertainReservedTokens, status.PendingReservationTokens, status.LastRequestedReservationTokens));
    }
}
