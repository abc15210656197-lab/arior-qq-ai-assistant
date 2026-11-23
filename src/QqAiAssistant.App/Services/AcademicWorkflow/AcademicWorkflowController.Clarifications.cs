namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    public Task AnswerClarificationAsync(string id, string answer) => ChangeAsync(store =>
    {
        store.AnswerClarification(id, answer, VisibleBackgroundGroups(), DateTimeOffset.UtcNow);
        store.SaveAnswerKnowledge(id, VisibleBackgroundGroups(), DateTimeOffset.UtcNow);
    }, cancelCurrent: true);

    public Task DismissClarificationAsync(string id) => ChangeAsync(store =>
    {
        store.DismissClarification(id, VisibleBackgroundGroups(), DateTimeOffset.UtcNow);
    }, cancelCurrent: true);

    private HashSet<string> VisibleBackgroundGroups() =>
        _backgroundGroups.Select(group => group.Id).ToHashSet(StringComparer.Ordinal);

    // Called only after a validated summary has committed under the controller gate. The knowledge cards proposed on the
    // accepted messages are saved here too.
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
        var cards = AcademicExtractionResult.ProposedKnowledge(result)
            .Where(proposal => acceptedSources.Contains(proposal.Source)).ToArray();
        if (cards.Length > 0) store.SaveProposedKnowledge(cards, LearningGroups(store), DateTimeOffset.UtcNow);
    }
}
