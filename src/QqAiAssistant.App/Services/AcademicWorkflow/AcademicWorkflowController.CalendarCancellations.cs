namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    public Task AcknowledgeCalendarCancellationAsync(string itemId, string key) => ChangeAsync(store =>
        store.AcknowledgeCalendarCancellation(itemId, key, VisibleCancellationGroups()));

    public Task RemoveCancelledCalendarItemAsync(string itemId, string key) => ChangeAsync(store =>
        store.RecordUserChange("从周历移除已取消的安排",
            () => store.RemoveCancelledCalendarItem(itemId, key, VisibleCancellationGroups())));

    private HashSet<string> VisibleCancellationGroups() =>
        _groups.Concat(_communityGroups).Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
}
