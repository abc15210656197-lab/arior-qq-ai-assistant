namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    public async Task SetParticipationAsync(string itemId, bool participate)
    {
        await ChangeAsync(store =>
        {
            var snapshot = GetSnapshot();
            RequireVisibleDispositionItem(snapshot, itemId);
            store.RecordUserChange(participate ? "标记参加/报名" : "标记不参加", () =>
                store.SetParticipation(itemId, participate, snapshot.UnrelatedItems?.ContainsKey(itemId) == true));
        }).ConfigureAwait(false);
        // Once the user takes part, read the notice and its linked pages again for the registration deadline and the
        // actual sessions. The choice is already saved; this only fills in or flags dates, in the background.
        if (participate) _ = RecheckAfterParticipationAsync(itemId);
    }

    public Task SetRegistrationSessionAsync(string itemId, AcademicRegistrationSession session, bool selected) => ChangeAsync(store =>
    {
        var groups = _groups.Concat(_communityGroups).Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
        store.RecordUserChange(selected ? "加入活动场次" : "移出活动场次", () =>
            store.SetRegistrationSession(itemId, session, selected, groups));
    });

    private async Task RecheckAfterParticipationAsync(string itemId)
    {
        try { await RecheckItemAsync(itemId, afterParticipation: true).ConfigureAwait(false); }
        // The recheck reports its own outcome (busy, model unavailable, source changed); the saved choice stands.
        catch (Exception) { }
    }
}
