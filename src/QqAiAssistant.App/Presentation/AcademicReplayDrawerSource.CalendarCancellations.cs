namespace QqAiAssistant.App.Presentation;

internal sealed partial class AcademicReplayDrawerSource
{
    public Task AcknowledgeCalendarCancellationAsync(string itemId, string key) => ChangeAsync(store =>
        store.AcknowledgeCalendarCancellation(itemId, key, _groupIds));

    public Task RemoveCancelledCalendarItemAsync(string itemId, string key) => ChangeAsync(store =>
        store.RecordUserChange("从周历移除已取消的安排",
            () => store.RemoveCancelledCalendarItem(itemId, key, _groupIds)));
}
