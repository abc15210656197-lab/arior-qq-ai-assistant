namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    public Task MarkUpdatesSeenAsync(string itemId, DateTimeOffset seenAtUtc) =>
        ChangeAsync(store => store.MarkUpdatesSeen(itemId, seenAtUtc));
}
