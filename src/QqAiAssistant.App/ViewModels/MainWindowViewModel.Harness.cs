using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<HarnessImageAsset>>>? _prepareHarnessImages;
    // The set passed in is the selected conversations whose images and files are given to the model (the
    // sidebar icon); it can be empty when only chosen PDFs are read. Explicitly attached files are unaffected.
    private Func<Guid, IReadOnlySet<string>, CancellationToken, Task<HarnessImageMaterialSource>>? _prepareHarnessImageMaterials;
    private Func<Guid, IReadOnlySet<string>, IReadOnlyList<AttachmentDocumentInfo>, CancellationToken, Task<HarnessFileMaterialSource>>? _prepareHarnessFileMaterials;

    public void ConfigureHarnessImageMaterials(Func<Guid, CancellationToken, Task<HarnessImageMaterialSource>> prepare)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        ConfigureHarnessImageMaterials((generation, _, token) => prepare(generation, token));
    }
    internal void ConfigureHarnessImageMaterials(Func<Guid, IReadOnlySet<string>, CancellationToken, Task<HarnessImageMaterialSource>> prepare) =>
        _prepareHarnessImageMaterials = prepare ?? throw new ArgumentNullException(nameof(prepare));
    public void ConfigureHarnessFileMaterials(Func<Guid, CancellationToken, Task<HarnessFileMaterialSource>> prepare)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        ConfigureHarnessFileMaterials((generation, _, selectedPdfs, token) => selectedPdfs.Count == 0
            ? prepare(generation, token) : throw new LocalAiException("attachment_unavailable", "所选 PDF 的逐页读取服务不可用。"));
    }
    internal void ConfigureHarnessFileMaterials(Func<Guid, IReadOnlySet<string>, IReadOnlyList<AttachmentDocumentInfo>, CancellationToken,
        Task<HarnessFileMaterialSource>> prepare) =>
        _prepareHarnessFileMaterials = prepare ?? throw new ArgumentNullException(nameof(prepare));
    public void ConfigureHarnessImagePreparation(Func<IReadOnlyList<string>, CancellationToken,
        Task<IReadOnlyList<HarnessImageAsset>>> prepare) => _prepareHarnessImages = prepare ?? throw new ArgumentNullException(nameof(prepare));

    // Opens the 按需读取 material tools of one Codex CLI question; disposing the session revokes them.
    private Func<Guid, HarnessImageMaterialSource?, HarnessFileMaterialSource?, CancellationToken, Task<CodexCliMaterialSession>>? _openCodexMaterials;
    internal void ConfigureCodexMaterialTools(
        Func<Guid, HarnessImageMaterialSource?, HarnessFileMaterialSource?, CancellationToken, Task<CodexCliMaterialSession>> open) =>
        _openCodexMaterials = open ?? throw new ArgumentNullException(nameof(open));

    private async Task<IReadOnlyList<AiConversationTurn>> PrepareHarnessHistoryAsync(IHarnessQuestionSession question,
        QueryScope scope, IReadOnlySet<string> selectedAttachments, bool qqImages, bool qqFiles, CancellationToken token,
        bool compactOlder = true, IReadOnlySet<string>? mediaGroups = null)
    {
        if (!compactOlder) return GetConversationContext(scope, selectedAttachments, qqImages, qqFiles, mediaGroups);
        var all = _chatHistoryStore is { } store && CurrentChatSessionId is { } session
            ? await HarnessConversationHistory.ReadEligibleAsync(store, session, scope, token, selectedAttachments, qqImages, qqFiles,
                mediaGroups ?? SelectedMediaGroupIds, CarriedAcademicTurnIds())
            : GetConversationContext(scope, selectedAttachments, qqImages, qqFiles, mediaGroups);
        var recent = LocalAiRequestSizer.CaptureConversationTurns(all);
        // Older turns are compacted into memory sent with every later request: drop their citation
        // markers too, or the model copies those IDs. The memory fingerprint covers this stripped text.
        var older = all.Take(all.Count - recent.Count)
            .Select(turn => new AiConversationTurn(turn.Question, LocalAiRequestSizer.WithoutCitations(turn.Answer))).ToArray();
        if (older.Length != 0)
        {
            SetAiStage("压缩较早对话");
            EnterAiLoadingStep("compact", AiLoadingStepKind.Memory,
                $"正在整理 {older.Length} 轮较早对话上下文…", $"已整理 {older.Length} 轮较早对话上下文");
            AiRuntimeStatus = "正在压缩同一对话内较早的问答；原始历史保留在本机，用量计入本题统计。";
            await question.CompactHistoryAsync(older, token);
            CompleteAiLoadingStep("compact");
        }
        ConversationContextNotice = older.Length == 0
            ? $"参考最近 {recent.Count} 轮对话；旧回答不作为原文证据。"
            : $"已压缩 {older.Length} 轮较早问答，保留最近 {recent.Count} 轮原话；完整历史保存在本机。";
        return recent;
    }

    private void CaptureQuestionUsage(AiQuestionBudgetLedger? budget, IHarnessQuestionSession? session)
    {
        if (budget is null) CaptureHarnessUsage(session);
        else
        {
            CaptureRoutingUsage(budget);
            CaptureHarnessContextUsage(session);
        }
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

    private static ChatHistoryMediaReceipt CaptureMediaReceipt(IHarnessQuestionSession? question,
        IReadOnlyList<HarnessImageAsset> imageAssets, ChatHistoryMediaScope selection, int attachedTextUnits = 0,
        IReadOnlySet<string>? directVisualSources = null, CodexCliScopedMedia? directMedia = null,
        CodexCliMaterialSession? tools = null, IReadOnlySet<string>? explicitPdfPageIds = null)
    {
        var offer = question?.MediaOffer ?? tools?.Tools.MediaOffer ?? default;
        var images = question?.ImageReadStatus ?? tools?.ImageStatus ?? HarnessImageReadStatus.Empty;
        var files = question?.FileReadStatus ?? tools?.FileStatus ?? HarnessFileReadStatus.Empty;
        var readVisualSources = question?.ReadVisualSourceIds ?? directVisualSources;
        var sentAttachedImages = readVisualSources is null ? 0 : imageAssets.Count(asset =>
            readVisualSources.Contains(asset.SourceEvidenceId) && explicitPdfPageIds?.Contains(asset.SourceEvidenceId) != true);
        var receivedPdfPages = directMedia is not null && readVisualSources is not null
            ? directMedia.DeliveredPdfPages(readVisualSources) + images.DeliveredFilePages : images.DeliveredFilePages;
        if (explicitPdfPageIds is not null && readVisualSources is not null)
            receivedPdfPages += explicitPdfPageIds.Count(readVisualSources.Contains);
        return new(selection.QqImages && offer.Images, offer.Files, offer.PageImages,
            (directMedia?.CandidateImages ?? 0) + images.CandidateImages,
            directMedia is not null && readVisualSources is not null ? directMedia.DeliveredImages(readVisualSources) + images.DeliveredImages : images.DeliveredImages,
            (directMedia?.CandidateFiles ?? 0) + files.CandidateFiles, (directMedia?.FileUnits ?? 0) + files.ReturnedPages,
            receivedPdfPages, sentAttachedImages, attachedTextUnits);
    }

    private static AiQuestionBudgetException? CaptureHarnessBudgetFailure(IHarnessQuestionSession? question, AiQuestionBudgetLedger? budget = null)
    {
        if (question is null) return null;
        var status = question.BudgetStatus;
        if (status.State is not (HarnessBudgetState.BudgetExceeded or HarnessBudgetState.UsageUnknown) &&
            status.UncertainReservedTokens == 0) return null;
        var unknown = status.State == HarnessBudgetState.UsageUnknown || status.UncertainReservedTokens != 0;
        var providerMessage = status.ProviderFailureCode switch
        {
            "qwen_authentication_failed" => "千问拒绝了 API Key。请在模型设置里核对工作空间和 API Key。",
            "qwen_access_denied" => "千问拒绝了模型访问。请检查百炼服务开通状态和当前工作空间的模型权限。",
            "qwen_rate_limited" => "千问额度、余额或请求频率受限。请检查百炼账户用量。",
            _ => null
        };
        return new AiQuestionBudgetException(providerMessage is not null ? status.ProviderFailureCode! :
            unknown ? "harness_usage_unknown" : "harness_budget_exceeded",
            providerMessage ?? (unknown ? "本题有模型消耗未能确认；已保留保护量并停止后续请求。" : "本题总预算不足；下一次模型请求没有发出。请缩小范围或调整预算后重试。"),
            budget?.Snapshot ?? new(status.TokenLimit, status.ActualUsage, status.StartedRequests, status.UsageReportedRequests,
                status.UncertainReservedTokens, status.PendingReservationTokens, status.LastRequestedReservationTokens));
    }
}
