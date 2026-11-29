namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    public Task MarkUpdatesSeenAsync(string itemId, DateTimeOffset seenAtUtc) =>
        ChangeAsync(store => store.MarkUpdatesSeen(itemId, seenAtUtc));

    public Task AcknowledgeSupplementBatchAsync(string itemId, DateTimeOffset batchTime) => ChangeAsync(store =>
        store.RecordUserChange("标记本次补充已读",
            () => store.AcknowledgeSupplementBatch(itemId, batchTime, VisibleCancellationGroups())));
}
