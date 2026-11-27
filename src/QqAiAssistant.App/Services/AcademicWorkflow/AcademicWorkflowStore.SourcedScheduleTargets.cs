namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    internal static bool CanReceiveSourceSchedule(AcademicItem item) =>
        item.Timetable is null && !item.RemovedFromUnrelated && !item.IsCompleted &&
        item.GetDisposition() != AcademicItemDisposition.Unrelated &&
        (item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review || IsLegacyReadEvent(item)) &&
        item.Value.Change == AcademicChange.Create && item.Sources.Count != 0 &&
        (item.Value.Kind == AcademicItemKind.Event || item.Value.Registration is not null);
}
