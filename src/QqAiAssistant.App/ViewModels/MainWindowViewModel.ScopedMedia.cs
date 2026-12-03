using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const string StreamingMediaStepKey = "media";
    private static readonly TimeSpan ScopedMediaRefreshInterval = TimeSpan.FromMilliseconds(250);

    private async Task<CodexCliScopedMedia> PrepareStreamingCodexMediaAsync(Guid generation,
        IReadOnlySet<string> attachAllGroupIds, IReadOnlyList<AttachmentDocumentInfo> selectedStreamedFiles,
        IReadOnlyList<HarnessImageAsset> imageAssets, IReadOnlyList<AiEvidence> attachedEvidence,
        CancellationToken token, bool supportsImages = true, IReadOnlySet<string>? cachedAttachmentIds = null)
    {
        var attachScoped = attachAllGroupIds.Count > 0;
        SetAiStage("检查图片和文件目录", ChatLocalPreparation.PreparingAttachments);
        var step = _aiLoadingTrail.EnterStep(StreamingMediaStepKey, AiLoadingStepKind.Media,
            "正在扫描所选图片和文件目录…", "所选图片和文件准备未完成", keepActive: true);
        OnPropertyChanged(nameof(HasAiLoadingSteps));
        var images = attachScoped && _prepareHarnessImageMaterials is { } listImages
            ? await listImages(generation, attachAllGroupIds, token) : null;
        var files = (attachScoped || selectedStreamedFiles.Count > 0) && _prepareHarnessFileMaterials is { } listFiles
            ? await listFiles(generation, attachAllGroupIds, selectedStreamedFiles, token) : null;
        if (attachScoped && (images is null || files is null))
            throw new LocalAiException("attachment_unavailable", "所选群聊的媒体读取服务不可用，请重新连接后重试。");

        var source = CodexCliScopedMedia.CreateStreaming(generation, images, files, imageAssets, attachedEvidence, token,
            supportsImages, cachedAttachmentIds);
        UpdateStreamingMediaStep(step, source.StreamProgress.Snapshot);
        return source;
    }

    private async Task<FullReadAiResult> AwaitStreamingMediaAsync(Task<FullReadAiResult> answer, CodexCliScopedMedia source,
        Guid generation, long operationVersion, CancellationToken token)
    {
        var step = _aiLoadingTrail.Steps.FirstOrDefault(item => item.Key == StreamingMediaStepKey && item.IsActive);
        if (step is null) return await answer;

        bool StepIsCurrent() => !_disposed && _aiBusy && operationVersion == _aiOperationVersion && step.IsActive &&
            _aiLoadingTrail.Steps.Contains(step);
        bool ScopeIsCurrent() => !token.IsCancellationRequested && _chatScopeManager?.GetCurrent()?.Generation == generation;
        CodexScopedMediaProgressSnapshot? displayed = null;
        try
        {
            while (StepIsCurrent() && ScopeIsCurrent())
            {
                var snapshot = source.StreamProgress.Snapshot;
                if (snapshot.IsFinished)
                {
                    CompleteAiLoadingStep(StreamingMediaStepKey, snapshot.CompletedTitle, snapshot.CompletedDetail);
                    break;
                }
                if (displayed != snapshot)
                {
                    UpdateStreamingMediaStep(step, snapshot);
                    displayed = snapshot;
                }
                if (answer.IsCompleted) break;
                await Task.WhenAny(answer, Task.Delay(ScopedMediaRefreshInterval, token));
            }
            return await answer;
        }
        finally
        {
            if (StepIsCurrent())
            {
                var snapshot = source.StreamProgress.Snapshot;
                if (snapshot.IsFinished && ScopeIsCurrent())
                    CompleteAiLoadingStep(StreamingMediaStepKey, snapshot.CompletedTitle, snapshot.CompletedDetail);
                else
                    CompleteAiLoadingStep(StreamingMediaStepKey);
            }
        }
    }

    private static void UpdateStreamingMediaStep(AiLoadingStepViewModel step, CodexScopedMediaProgressSnapshot snapshot)
    {
        step.UpdateActive("正在随原文准备图片和文件…", detail: snapshot.StreamingDetail);
        step.MediaProgressText = snapshot.ActiveText;
    }
}
