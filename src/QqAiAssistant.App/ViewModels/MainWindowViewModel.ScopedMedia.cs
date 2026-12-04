using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private async Task<CodexCliScopedMedia> PrepareStreamingCodexMediaAsync(Guid generation,
        IReadOnlySet<string> attachAllGroupIds, IReadOnlyList<AttachmentDocumentInfo> selectedStreamedFiles,
        IReadOnlyList<HarnessImageAsset> imageAssets, IReadOnlyList<AiEvidence> attachedEvidence,
        CancellationToken token, bool supportsImages = true, IReadOnlySet<string>? cachedAttachmentIds = null,
        string? modelId = null)
    {
        var attachScoped = attachAllGroupIds.Count > 0;
        SetAiStage("检查图片和文件目录", ChatLocalPreparation.PreparingAttachments);
        var images = attachScoped && _prepareHarnessImageMaterials is { } listImages
            ? await listImages(generation, attachAllGroupIds, token) : null;
        var files = (attachScoped || selectedStreamedFiles.Count > 0) && _prepareHarnessFileMaterials is { } listFiles
            ? await listFiles(generation, attachAllGroupIds, selectedStreamedFiles, token) : null;
        if (attachScoped && (images is null || files is null))
            throw new LocalAiException("attachment_unavailable", "所选群聊的媒体读取服务不可用，请重新连接后重试。");

        return CodexCliScopedMedia.CreateStreaming(generation, images, files, imageAssets, attachedEvidence, token,
            supportsImages, cachedAttachmentIds, modelId: modelId);
    }
}
