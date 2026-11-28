namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    // The drawer calls this on a worker, since the current authorization is protected by the workflow lock.
    internal bool CanShowPopupEvidence(AcademicSource source) => GetEvidenceScope(source) is not null;
}
