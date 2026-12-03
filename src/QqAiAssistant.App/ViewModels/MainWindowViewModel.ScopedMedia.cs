using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private static readonly TimeSpan ScopedMediaRefreshInterval = TimeSpan.FromMilliseconds(250);

    private async Task<CodexCliScopedMedia> PrepareDirectCodexMediaAsync(Guid generation, long operationVersion,
        IReadOnlySet<string> attachAllGroupIds, IReadOnlyList<AttachmentDocumentInfo> scannedPdfs,
        IReadOnlyList<HarnessImageAsset> imageAssets, IReadOnlyList<AiEvidence> attachedEvidence, string question,
        CancellationToken token)
    {
        const string stepKey = "media";
        var attachScoped = attachAllGroupIds.Count > 0;
        var label = attachScoped ? "所选群聊的图片和文件" : "所选 PDF";
        SetAiStage($"准备{label}", ChatLocalPreparation.PreparingAttachments);
        EnterAiLoadingStep(stepKey, AiLoadingStepKind.Media,
            attachScoped ? "正在扫描所选群聊的图片和文件目录…" : "正在检查所选 PDF…", $"{label}准备未完成");
        var step = _aiLoadingTrail.Steps[^1];
        var scopedImages = attachScoped && _prepareHarnessImageMaterials is { } readImages
            ? await readImages(generation, attachAllGroupIds, token) : null;
        var scopedFiles = _prepareHarnessFileMaterials is { } readFiles
            ? await readFiles(generation, attachAllGroupIds, scannedPdfs, token) : null;
        if (attachScoped && (scopedImages is null || scopedFiles is null))
            throw new LocalAiException("attachment_unavailable", "所选群聊的媒体读取服务不可用，请重新连接后重试。");

        token.ThrowIfCancellationRequested();
        var progress = new CodexScopedMediaProgress();
        var preparation = CodexCliScopedMedia.PrepareAsync(generation, scopedImages, scopedFiles, imageAssets,
            attachedEvidence, token, question, progress);

        bool StepIsCurrent() => !_disposed && _aiBusy && !token.IsCancellationRequested && operationVersion == _aiOperationVersion &&
            _chatScopeManager?.GetCurrent()?.Generation == generation &&
            step.IsActive && _aiLoadingTrail.Steps.Count > 0 && ReferenceEquals(_aiLoadingTrail.Steps[^1], step);

        CodexScopedMediaProgressSnapshot? displayed = null;
        while (!preparation.IsCompleted && StepIsCurrent())
        {
            var current = progress.Snapshot;
            if (displayed != current)
            {
                step.UpdateActive($"正在准备{label}…", detail: current.ActiveDetail);
                step.MediaProgressText = current.ActiveText;
                displayed = current;
            }
            await Task.WhenAny(preparation, Task.Delay(ScopedMediaRefreshInterval));
        }

        var prepared = await preparation;
        try
        {
            if (StepIsCurrent())
            {
                var completed = progress.Snapshot;
                CompleteAiLoadingStep(stepKey, completed.CompletedTitle, completed.CompletedDetail);
            }
            return prepared;
        }
        catch { prepared.Dispose(); throw; }
    }
}
