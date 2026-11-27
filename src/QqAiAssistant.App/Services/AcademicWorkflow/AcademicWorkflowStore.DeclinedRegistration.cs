namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private static bool IsDeclinedRegistration(AcademicItem item) =>
        item.Participation == AcademicParticipationDecision.Declined && item.Value.Registration is not null &&
        item.GetDisposition() is AcademicItemDisposition.Unrelated or AcademicItemDisposition.Read;

    // The old decline button always saved the folder it was pressed in. A later explicit move
    // to Read from Unrelated has a different return folder and must keep the user's choice.
    private static AcademicItem RestoreDeclinedRegistrationFolder(AcademicItem item) =>
        item is { Participation: AcademicParticipationDecision.Declined, Value.Registration: not null,
            Disposition: AcademicItemDisposition.Read, ReadReturnDisposition: AcademicItemDisposition.Pending or AcademicItemDisposition.Held,
            RemovedFromUnrelated: false }
            ? item with { Disposition = AcademicItemDisposition.Unrelated, ReadReturnDisposition = null, CalendarPlacement = null }
            : item;

    private bool TryAttachDeclinedRegistrationSource(List<AcademicItem> items, AcademicItem incoming, DateTimeOffset now)
    {
        var id = incoming.TargetItemId ?? incoming.Value.SameSavedItemId ??
            incoming.Value.CalendarCancellationTargetId;
        if (id is null || incoming.Sources.FirstOrDefault() is not { } source) return false;
        var index = items.FindIndex(item => item.Id == id && IsDeclinedRegistration(item));
        if (index < 0) return false;

        var original = items[index];
        var authorized = LearningGroups(_state);
        if (!authorized.Contains(source.GroupId) || ProjectAuthorizedItem(original, authorized) is not { } visible ||
            !IsDeclinedRegistration(visible) || !IsSavedComparisonItem(visible, authorized)) return false;

        items[index] = ApplyModelFollowUp(original, original.Value, incoming, source, now);
        if (incoming.Value is { Change: AcademicChange.Create, Kind: AcademicItemKind.Task, RequiredAfterDecline: true,
                Registration: null, SourceOnly: false, EvidenceUnverified: false })
        {
            var required = incoming with
            {
                Value = incoming.Value with { SameSavedItemId = null, RequiredAfterDecline = false },
                Status = incoming.Value.NeedsReview ? AcademicItemStatus.Review : AcademicItemStatus.Active,
                Disposition = AcademicItemDisposition.Pending,
                RelatedDeclinedRegistrationId = original.Id
            };
            var previous = items.FindIndex(item => item.RelatedDeclinedRegistrationId == original.Id && SameOccurrence(item, required));
            if (previous < 0) items.Add(required);
            else if (!items[previous].RemovedFromUnrelated)
                items[previous] = ApplyModelFollowUp(items[previous], items[previous].Value, required, source, now);
        }
        return true;
    }
}
