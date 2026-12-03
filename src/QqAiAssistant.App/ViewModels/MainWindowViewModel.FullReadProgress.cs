using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.Attachments;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private static readonly TimeSpan FullReadProgressRefreshInterval = TimeSpan.FromMilliseconds(250);
    private bool _showFullReadProgress;
    private FullReadProgressTimeline _fullReadTimeline = new();

    public bool ShowFullReadProgress
    {
        get => _showFullReadProgress;
        private set => SetProperty(ref _showFullReadProgress, value);
    }

    public FullReadProgressTimeline FullReadTimeline
    {
        get => _fullReadTimeline;
        private set => SetProperty(ref _fullReadTimeline, value);
    }

    public string FullReadDispatchedBatchText => FullReadTimeline.FullReadSentBatchesText;
    public string FullReadParsedAttachmentText => FullReadTimeline.FullReadParsedAttachmentText;

    private void BeginFullReadProgress()
    {
        FullReadTimeline = new();
        FullReadTimeline.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(FullReadProgressTimeline.FullReadSentBatchesText))
                OnPropertyChanged(nameof(FullReadDispatchedBatchText));
            if (args.PropertyName == nameof(FullReadProgressTimeline.FullReadParsedAttachmentText))
                OnPropertyChanged(nameof(FullReadParsedAttachmentText));
        };
        OnPropertyChanged(nameof(FullReadDispatchedBatchText));
        OnPropertyChanged(nameof(FullReadParsedAttachmentText));
        ShowFullReadProgress = true;
    }

    private void SetFullReadLocalStage(string stage, AiLoadingStepKind kind)
    {
        if (ShowFullReadProgress) FullReadTimeline.SetLocalStage(stage, kind);
    }

    private ChatHistoryFullReadProgress? CaptureFullReadTimeline(ChatHistoryFullReadEnd end)
    {
        if (!ShowFullReadProgress) return null;
        FullReadTimeline.End(end);
        return FullReadTimeline.Capture();
    }

    private sealed class FullReadProgressRelay(Action<FullReadProgress> report) : IProgress<FullReadProgress>
    {
        public void Report(FullReadProgress value) => report(value);
    }

    private async Task<FullReadAiResult> AwaitFullReadProgressAsync(Task<FullReadAiResult> answer, CodexCliScopedMedia? attached,
        IHarnessQuestionSession? harness, CodexCliMaterialSession? codexMaterials, int preparedLocally,
        IReadOnlyList<AttachmentDocumentInfo> capturedAttachments, IReadOnlyList<AiEvidence> attachedEvidence,
        Guid generation, long operationVersion, CancellationToken token)
    {
        if (attached is null && harness is null && codexMaterials is null)
            return await answer;
        var originals = new FullReadOnDemandAttachments(capturedAttachments, attachedEvidence);
        while (!_disposed && _aiBusy && operationVersion == _aiOperationVersion && !token.IsCancellationRequested &&
            _chatScopeManager?.GetCurrent()?.Generation == generation)
        {
            var (scopedOnDemand, independentOnDemand) = originals.Capture(
                harness?.ImageReadStatus.PreparedAttachmentItems ?? codexMaterials?.ImageStatus.PreparedAttachmentItems ?? [],
                harness?.FileReadStatus.PreparedAttachmentItems ?? codexMaterials?.FileStatus.PreparedAttachmentItems ?? []);
            var parsed = preparedLocally + independentOnDemand +
                (attached?.StreamProgress.CountParsedWith(scopedOnDemand) ?? scopedOnDemand.Count);
            FullReadTimeline.ReportParsedAttachments(parsed);
            if (answer.IsCompleted) break;
            await Task.WhenAny(answer, Task.Delay(FullReadProgressRefreshInterval, token));
        }
        return await answer;
    }

    private sealed class FullReadOnDemandAttachments
    {
        private readonly HashSet<FullReadAttachmentSlot> _locallyPreparedSlots = [];
        private readonly HashSet<string> _locallyPreparedMarkers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, FullReadAttachmentSlot> _selectedSlotsByMarker = new(StringComparer.Ordinal);

        internal FullReadOnDemandAttachments(IReadOnlyList<AttachmentDocumentInfo> selections, IReadOnlyList<AiEvidence> evidence)
        {
            var preparedDocuments = selections.Where(item =>
                    AttachmentWorkspace.IsImageFormat(item.Format) || !item.IsStatusOnly && item.UnitCount > 0)
                .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var selected in evidence)
            {
                if (selected.LocalAttachment is not { } attachment) continue;
                var prepared = preparedDocuments.Contains(attachment.DocumentId);
                if (prepared) _locallyPreparedMarkers.Add(selected.MessageId);
                if (selected.FullReadAnchorMessageId is not { } messageId ||
                    selected.Metadata is not { } metadata ||
                    metadata.Resources.FirstOrDefault()?.ElementPosition is not { } position)
                    continue;
                var slot = new FullReadAttachmentSlot(metadata.GroupId, messageId, position, attachment.IsImage);
                _selectedSlotsByMarker.Add(selected.MessageId, slot);
                if (prepared) _locallyPreparedSlots.Add(slot);
            }
        }

        internal (HashSet<FullReadAttachmentSlot> Scoped, int Independent) Capture(
            IReadOnlyList<HarnessImageMaterialDescriptor> images, IReadOnlyList<HarnessFileMaterialDescriptor> files)
        {
            var slots = new HashSet<FullReadAttachmentSlot>();
            var independent = 0;
            foreach (var image in images)
                slots.Add(new(image.GroupId, image.SourceMessageId, image.ElementPosition, IsImage: true));
            foreach (var file in files)
            {
                if (!file.IsExplicitAttachment)
                    slots.Add(new(file.GroupId, file.SourceMessageId, file.ElementPosition, IsImage: false));
                else if (!_locallyPreparedMarkers.Contains(file.SourceMessageId))
                {
                    if (_selectedSlotsByMarker.TryGetValue(file.SourceMessageId, out var slot)) slots.Add(slot);
                    else independent++;
                }
            }
            slots.ExceptWith(_locallyPreparedSlots);
            return (slots, independent);
        }
    }

}
