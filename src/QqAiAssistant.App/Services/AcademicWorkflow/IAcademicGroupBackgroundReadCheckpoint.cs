namespace QqAiAssistant.App.Services.AcademicWorkflow;

// A saved entry with no batch records a split that must be replayed on resume.
internal sealed record AcademicGroupBackgroundReadCheckpoint(AcademicGroupBackgroundBatch? Batch);

internal interface IAcademicGroupBackgroundReadCheckpoint
{
    AcademicGroupBackgroundReadCheckpoint? Read(string key);
    void Save(string key, AcademicGroupBackgroundReadCheckpoint checkpoint);
}
