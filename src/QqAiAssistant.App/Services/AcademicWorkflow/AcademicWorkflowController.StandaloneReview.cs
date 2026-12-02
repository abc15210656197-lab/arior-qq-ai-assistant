namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    public AcademicStandaloneReviewSnapshot? ReadStandaloneReview()
    {
        lock (_gate)
            return _disposed ? null : _store?.ReadStandaloneReview(StandaloneReviewVisibleGroups());
    }

    public async Task<AcademicStandaloneReviewLabel?> SubmitStandaloneReviewChoiceAsync(string context, string itemId,
        string revision, AcademicStandaloneReviewDecision decision, string? reason, CancellationToken requestToken = default)
    {
        AcademicStandaloneReviewLabel? receipt = null;
        await ChangeAsync(store =>
        {
            requestToken.ThrowIfCancellationRequested();
            receipt = store.RecordStandaloneReviewChoice(StandaloneReviewVisibleGroups(), context, itemId, revision, decision, reason);
        }).ConfigureAwait(false);
        return receipt;
    }

    public async Task<AcademicStandaloneRelearnResult?> RelearnStandaloneReviewAsync(string context, bool joint = false,
        CancellationToken requestToken = default)
    {
        AcademicStandaloneRelearnResult? receipt = null;
        await ChangeLearningAsync(store =>
        {
            requestToken.ThrowIfCancellationRequested();
            var visible = StandaloneReviewVisibleGroups();
            receipt = joint ? store.QueueStandaloneJointLearning(visible, context) : store.RequeueStandaloneReviewLearning(visible, context);
            if (receipt is { AlreadyRequested: false, PendingCount: > 0 })
            {
                ResetLearningRun();
                _learningForce = true;
            }
        }).ConfigureAwait(false);
        return receipt;
    }

    private HashSet<string> StandaloneReviewVisibleGroups() =>
        _groups.Concat(_communityGroups).Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
}
