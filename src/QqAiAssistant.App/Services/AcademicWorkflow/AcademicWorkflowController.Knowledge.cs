using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed partial class AcademicWorkflowController
{
    public Task SaveKnowledgeCardAsync(string? id, AcademicKnowledgeKind kind, string text, string? key, string? groupId) =>
        ChangeAsync(store => store.SaveUserKnowledgeCard(id, kind, text, key, groupId, VisibleBackgroundGroups(), DateTimeOffset.UtcNow));

    /// <summary>Saves knowledge the user stated in chat as their own card.</summary>
    internal Task SaveChatKnowledgeCardAsync(AcademicKnowledgeKind kind, string text, string? key, string? groupId) =>
        ChangeAsync(store => store.SaveUserKnowledgeCard(null, kind, text, key, groupId, VisibleBackgroundGroups(),
            DateTimeOffset.UtcNow, AcademicKnowledgeOrigin.Chat));

    public Task ConfirmKnowledgeCardAsync(string id) => ChangeAsync(store =>
    {
        RequireVisibleKnowledgeCard(store, id);
        store.ConfirmKnowledgeCard(id, DateTimeOffset.UtcNow);
    });

    public Task DeleteKnowledgeCardAsync(string id) => ChangeAsync(store =>
    {
        RequireVisibleKnowledgeCard(store, id);
        store.DeleteKnowledgeCard(id);
    });

    private void RequireVisibleKnowledgeCard(AcademicWorkflowStore store, string id)
    {
        if (!store.ReadKnowledgeCards(VisibleBackgroundGroups()).Any(card => card.Id == id))
            throw new InvalidOperationException("这条知识已不存在，或所在的群已隐藏，请刷新。");
    }

    private DateTimeOffset _knowledgeMigrationRetryAfter;
    private int _knowledgeMigrationFailures;

    /// <summary>
    /// Takes one group's old memory into knowledge cards on a pass of the learning worker. Returns true while more
    /// groups wait. A failed call keeps the group's old text in use and tries again after a growing pause.
    /// </summary>
    private async Task<bool> MigrateNextKnowledgeGroupAsync(CancellationToken stop)
    {
        AcademicWorkflowStore store;
        AcademicKnowledgeMigrationInput input;
        int remaining;
        AcademicGroupBackgroundModelSelection? provider;
        bool reviewWithAi;
        lock (_gate)
        {
            if (_disposed || _groupBackgroundRun is not null || stop.IsCancellationRequested ||
                DateTimeOffset.UtcNow < _knowledgeMigrationRetryAfter || _store is not { } current || !current.IsReadingEnabled) return false;
            var inputs = current.ReadKnowledgeMigrationInputs(LearningGroups(current));
            if (inputs.Count == 0) return false;
            store = current;
            input = inputs[0];
            remaining = inputs.Count - 1;
            provider = CaptureProviderOverride();
            var community = _communityGroups.Any(group => group.Id == input.GroupId);
            reviewWithAi = VerificationOptionsFor(new AcademicSource("knowledge", input.GroupId, input.GroupId,
                DateTimeOffset.UtcNow, IsCommunity: community)).VerifyWithAi;
        }
        var cards = new List<AcademicKnowledgeCard>();
        if (input.Background is { Citations.Length: > 0 } background)
        {
            var model = SummaryModel(store.ReadLearningSnapshot().Settings, provider);
            if (!await PrepareModelAsync(model, stop).ConfigureAwait(false)) return false;
            try
            {
                cards.AddRange(await AcademicKnowledgeMigrator.ReadAsync(model.Client, model.ModelId, model.ReasoningEffort,
                    background, reviewWithAi, DateTimeOffset.UtcNow, stop).ConfigureAwait(false));
            }
            catch (Exception error) when (!stop.IsCancellationRequested &&
                error is LocalAiException or InvalidDataException or JsonException or CliProxyRuntimeException)
            {
                lock (_gate) _knowledgeMigrationRetryAfter = DateTimeOffset.UtcNow + LearningRetryPause(++_knowledgeMigrationFailures);
                return false;
            }
        }
        lock (_gate)
        {
            if (!ReferenceEquals(store, _store)) return false;
            store.CompleteKnowledgeMigration(input, cards, DateTimeOffset.UtcNow);
            _knowledgeMigrationFailures = 0;
        }
        Changed?.Invoke();
        return remaining > 0;
    }
}
