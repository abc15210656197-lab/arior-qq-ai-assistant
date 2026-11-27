using QqAiAssistant.App.Presentation;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    public Task AcknowledgeScheduleUpdateAsync(string itemId, string key) =>
        ChangeAsync(store => store.AcknowledgeScheduleUpdate(itemId, key, VisibleCancellationGroups()));

    public Task AcknowledgeUserScheduleUpdateAsync(string itemId, string key) =>
        ChangeAsync(store => store.AcknowledgeUserScheduleUpdate(itemId, key, VisibleCancellationGroups()));

    public Task AdoptUserScheduleUpdateAsync(string itemId, string key) => ChangeAsync(store =>
        store.RecordUserChange("采用群里最新时间", () => store.AdoptUserScheduleUpdate(itemId, key, VisibleCancellationGroups())));

    public Task ResolveScheduleProposalAsync(string itemId, string proposalId, bool accept, AcademicDrawerDraft? correction = null) =>
        ChangeAsync(store =>
        {
            var groups = _groups.Concat(_communityGroups).Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
            var revision = correction is null ? null :
                new AcademicScheduleCorrection(correction.Title, correction.Date, correction.Time, correction.EndTime, correction.Location);
            store.RecordUserChange(accept ? "采纳日程建议" : "忽略日程建议", () =>
                store.ResolveScheduleProposal(itemId, proposalId, accept, groups, revision));
        });
}
