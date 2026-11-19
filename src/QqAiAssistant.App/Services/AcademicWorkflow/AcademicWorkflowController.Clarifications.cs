namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    public Task AnswerClarificationAsync(string id, string answer) => ChangeAsync(store =>
    {
        store.AnswerClarification(id, answer, VisibleBackgroundGroups(), DateTimeOffset.UtcNow);
    }, cancelCurrent: true);

    public Task DismissClarificationAsync(string id) => ChangeAsync(store =>
    {
        store.DismissClarification(id, VisibleBackgroundGroups(), DateTimeOffset.UtcNow);
    }, cancelCurrent: true);

    private HashSet<string> VisibleBackgroundGroups() =>
        _backgroundGroups.Select(group => group.Id).ToHashSet(StringComparer.Ordinal);

    // Called only after a validated summary has committed under the controller gate.
    private void SaveClarificationResults(AcademicWorkflowStore store,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> result,
        IReadOnlyCollection<AcademicSource> acceptedSources)
    {
        if (_disposed || !ReferenceEquals(store, _store)) return;
        var proposals = AcademicExtractionResult.Questions(result)
            .Where(question => acceptedSources.Contains(question.Source)).ToArray();
        // Resolve existing questions first; a newly proposed question is never automatically closed.
        store.SaveClarificationResolutions(AcademicExtractionResult.Resolutions(result), LearningGroups(store),
            acceptedSources, DateTimeOffset.UtcNow, proposals);
        store.SaveClarificationProposals(proposals, LearningGroups(store), DateTimeOffset.UtcNow);
    }
}
