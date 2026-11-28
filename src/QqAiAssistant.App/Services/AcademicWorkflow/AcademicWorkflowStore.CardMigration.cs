using System.Collections.Immutable;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed record AcademicCardMigrationScope(long OfficialAuthorization, long CommunityAuthorization, DateTimeOffset AuthorizedFromUtc,
    IReadOnlySet<string> OfficialGroups, IReadOnlySet<string> CommunityGroups)
{
    internal IReadOnlySet<string> Groups { get; } = OfficialGroups.Concat(CommunityGroups).ToHashSet(StringComparer.Ordinal);

    internal bool Allows(AcademicSource source) =>
        source.SentAtUtc >= AuthorizedFromUtc && (source.IsCommunity ? CommunityGroups : OfficialGroups).Contains(source.GroupId);
}

public sealed partial class AcademicWorkflowStore
{
    private sealed partial record AcademicWorkflowState
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string[]? CardMigrationCohort { get; init; }
    }

    internal void StartCardMigration()
    {
        lock (_sync)
        {
            if (_state.CardMigrationCohort is not null) return;
            var ids = ReadCardMigrationInputs().Select(input => input.Item.Id).ToArray();
            PersistCardMigration(_state with { CardMigrationCohort = ids });
        }
    }

    internal AcademicCardMigrationScope ReadCardMigrationScope(IEnumerable<string> official, IEnumerable<string> community)
    {
        lock (_sync)
            return new(_state.AuthorizationVersion, _state.CommunityAuthorizationVersion,
                _state.EnabledAtUtc?.AddDays(-7) ?? DateTimeOffset.MaxValue,
                official.Where(IsAuthorized).ToHashSet(StringComparer.Ordinal),
                community.Intersect(_state.CommunityGroupIds, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal));
    }

    internal AcademicCardMigrationProgress ReadCardMigrationProgress(AcademicCardMigrationScope scope, DateTimeOffset now)
    {
        lock (_sync)
        {
            var inputs = ReadCardMigrationInputs();
            var localChecked = 0;
            var uncheckable = 0;
            var written = 0;
            var pending = 0;
            var failed = 0;
            var unavailable = 0;
            var oversized = 0;
            foreach (var input in inputs)
            {
                if (input.FingerprintsReady)
                {
                    localChecked++;
                    uncheckable += input.Item.CardFingerprintCheckpoint!.Fingerprints.Count(fingerprint => fingerprint is null);
                }
                if (!IsCardLayerCandidate(input, scope, now)) continue;
                switch (input.LayerOutcome)
                {
                    case AcademicCardLayerOutcome.Completed: written++; break;
                    case null: pending++; break;
                    case AcademicCardLayerOutcome.SourceUnavailable: unavailable++; failed++; break;
                    case AcademicCardLayerOutcome.InputTooLarge: oversized++; failed++; break;
                    default: failed++; break;
                }
            }
            return new(localChecked, inputs.Length - localChecked, uncheckable, written, pending, failed, unavailable, oversized,
                CanSendToCurrentRecipient, false, null, null, ReadAcademicServiceHoldUtc(now));
        }
    }

    internal AcademicCardMigrationInput[] ReadCardFingerprintWork()
    {
        lock (_sync) return ReadCardMigrationInputs().Where(input => !input.FingerprintsReady).ToArray();
    }

    internal void SaveCardFingerprintBatch(IReadOnlyList<(AcademicCardMigrationInput Input,
        ImmutableArray<AcademicMessageFingerprint?> Fingerprints)> batch)
    {
        lock (_sync)
        {
            var results = batch.ToDictionary(result => result.Input.Item.Id, StringComparer.Ordinal);
            var changed = false;
            var items = _state.Items.Select(item =>
            {
                if (!results.TryGetValue(item.Id, out var result) || !ReferenceEquals(item, result.Input.Item) ||
                    result.Input.FingerprintsReady) return item;
                changed = true;
                return AcademicCardMigration.WithFingerprints(result.Input, result.Fingerprints);
            }).ToArray();
            if (changed) PersistCardMigration(_state with { Items = items });
        }
    }

    internal AcademicCardMigrationInput[] ReadCardLayerWork(AcademicCardMigrationScope scope, DateTimeOffset now)
    {
        lock (_sync)
            return !IsCurrentCardMigrationScope(scope) ? [] : ReadCardMigrationInputs()
                .Where(input => input.FingerprintsReady && input.LayerOutcome != AcademicCardLayerOutcome.Completed &&
                    IsCardLayerCandidate(input, scope, now)).ToArray();
    }

    internal bool CanWriteCardLayers(AcademicCardMigrationScope scope, AcademicCardMigrationInput input, DateTimeOffset now)
    {
        lock (_sync) return IsCurrentCardMigrationScope(scope) &&
            _state.Items.Any(item => ReferenceEquals(item, input.Item)) &&
            IsCardLayerCandidate(input, scope, now);
    }

    internal bool SaveCardLayerResult(AcademicCardMigrationScope scope, AcademicCardMigrationInput input,
        AcademicCardLayerOutcome outcome, AcademicCardPresentationPatch? patch, DateTimeOffset now)
    {
        lock (_sync)
        {
            if (!CanWriteCardLayers(scope, input, now) || input.Item.CardLayerCheckpoint ==
                new AcademicCardLayerCheckpoint(input.SourceStamp, outcome)) return false;
            var item = input.Item;
            var revisions = item.PreviousValues;
            if (patch is { Changes.Count: > 0 } && revisions is not null)
                revisions = revisions.Select((revision, index) => patch.Changes.TryGetValue(index, out var description) &&
                    revision is { ChangeDescription: null, FollowUp: not null, ExactDuplicateOf: null }
                        ? revision with { ChangeDescription = description } : revision).ToArray();

            var updated = item with
            {
                Value = item.Value.LayeredText is null && patch is { CardText: { } text }
                    ? item.Value with { LayeredText = text, LayeredTextEvidence = patch.ProseEvidence } : item.Value,
                PreviousValues = revisions,
                CardLayerCheckpoint = new(input.SourceStamp, outcome)
            };
            PersistCardMigration(_state with
            {
                Items = _state.Items.Select(current => ReferenceEquals(current, item) ? updated : current).ToArray()
            });
            return true;
        }
    }

    private AcademicCardMigrationInput[] ReadCardMigrationInputs()
    {
        var cohort = _state.CardMigrationCohort?.ToHashSet(StringComparer.Ordinal);
        return _state.Items.Where(item => (cohort is null || cohort.Contains(item.Id)) &&
                (item.Sources.Count != 0 || item.PreviousValues?.Any(revision => revision.Source is not null || revision.FollowUp is not null) == true))
            .Select(AcademicCardMigration.Describe).ToArray();
    }

    private bool IsCardLayerCandidate(AcademicCardMigrationInput input, AcademicCardMigrationScope scope, DateTimeOffset now)
    {
        if (input.Sources.Length == 0 || !input.Sources.All(scope.Allows) || !AcademicCardMigration.IsUnfinished(input.Item, now) ||
            (_state.Feedback ?? []).Any(entry => entry.ItemId == input.Item.Id && entry.Action == AcademicFeedbackAction.Edited))
            return false;
        if (input.LayerOutcome == AcademicCardLayerOutcome.Completed) return true;
        if (!AcademicCardMigration.HasUnwrittenPresentation(input.Item)) return false;
        return ProjectAuthorizedItem(input.Item, scope.Groups) is { IsUpdateHistoryRestricted: false };
    }

    private bool IsCurrentCardMigrationScope(AcademicCardMigrationScope scope) => CanSendToCurrentRecipient &&
        _state.AuthorizationVersion == scope.OfficialAuthorization && _state.CommunityAuthorizationVersion == scope.CommunityAuthorization;

    private void PersistCardMigration(AcademicWorkflowState next)
    {
        // No queue or calendar housekeeping. Each batch preserves any other latest state and commits atomically.
        Persist(next, [], NoHandledJobs, [], refreshItemDerivedState: false);
    }
}
