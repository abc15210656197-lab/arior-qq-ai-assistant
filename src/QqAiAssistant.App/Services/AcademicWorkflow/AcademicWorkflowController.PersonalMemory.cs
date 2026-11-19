namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    internal bool HasPersonalMemoryContext(string account)
    {
        lock (_gate) return !_disposed && _account == account && _store is not null;
    }

    internal PersonalMemoryMigrationResult MergeLegacyPersonalMemory(AriorMemoryDocument document,
        string expectedAccount, bool hasUnsavedDraft)
    {
        PersonalMemoryMigrationResult result;
        lock (_gate)
        {
            if (_disposed || _account != expectedAccount || _store is not { } store)
                return PersonalMemoryMigrationResult.ContextChanged;
            result = store.MergeLegacyPersonalMemory(expectedAccount, hasUnsavedDraft,
                document.Read, document.SaveIfUnchanged, _profileDisplayName());
        }
        if (result == PersonalMemoryMigrationResult.Completed) NotifyWorkspaceMemoryChanged();
        return result;
    }
}
