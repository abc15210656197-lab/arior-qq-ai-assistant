namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>
/// Saves validated synthesis nodes. Implementations bind storage to the current account,
/// group and archive snapshot and check that the run still owns that scope on every access.
/// </summary>
public interface IAcademicGroupBackgroundSynthesisCheckpoint
{
    AcademicGroupBackgroundBatch? Read(string key);
    void Save(string key, AcademicGroupBackgroundBatch batch);
}
