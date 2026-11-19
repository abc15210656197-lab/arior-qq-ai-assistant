namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal enum PersonalMemoryMigrationResult { Completed, AlreadyCompleted, DeferredForDraft, RetryNeeded, ContextChanged }

public sealed partial class AcademicWorkflowStore
{
    /// <summary>The Markdown CAS commits first. A failed journal write can safely retry the idempotent merge.</summary>
    internal PersonalMemoryMigrationResult MergeLegacyPersonalMemory(string expectedAccount, bool hasUnsavedDraft,
        Func<string> readDocument, Func<string, string, bool> saveIfUnchanged, string? displayName = null)
    {
        if (!string.Equals(expectedAccount, _accountId, StringComparison.Ordinal))
            return PersonalMemoryMigrationResult.ContextChanged;
        if (hasUnsavedDraft) return PersonalMemoryMigrationResult.DeferredForDraft;
        lock (_sync)
        {
            var (previous, state) = ReadProfileState();
            if (state.MergedIntoPersonalMemory) return PersonalMemoryMigrationResult.AlreadyCompleted;
            var legacy = state.Profile ?? AcademicProfileDiscoveryService.CreateDefault(displayName, _state.Timetables);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var before = readDocument();
                var merged = PersonalMemoryPolicy.CompleteLegacyProfile(before, legacy);
                // Enforce the same document bound even for callers with an in-memory CAS delegate.
                _ = AriorMemoryDocument.Encode(merged);
                if (!saveIfUnchanged(merged, before)) continue;
                WriteProfileState(previous, state with { MergedIntoPersonalMemory = true });
                return PersonalMemoryMigrationResult.Completed;
            }
            return PersonalMemoryMigrationResult.RetryNeeded;
        }
    }
}
