using System.Windows;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    internal DataTemplate HistoricalVersionCardTemplate => (DataTemplate)ItemList.Resources["ChecklistItemTemplate"];

    internal static AcademicDrawerRow? CreateHistoricalVersionRow(AcademicDrawerRow current, AcademicCardVersion version,
        IReadOnlyList<AcademicVersionChange>? changes = null)
    {
        if (version.Value is not { } value || current.VersionOwner.IsUpdateHistoryRestricted) return null;
        var item = new AcademicItem(current.PersistedItemId, value with { ScheduleProposals = null },
            value.NeedsReview ? AcademicItemStatus.Review : AcademicItemStatus.Active,
            version.Source is { } source ? [source] : [], IsManual: version.Source is null && current.Item.IsManual);
        return new(item, null, folder: current.Folder)
        {
            IsHistoricalActivity = true,
            EvidenceHistoryOwner = current.VersionOwner,
            EvidenceVersion = version,
            HistoricalNoticeHeading = current.HistoricalHeadingFor(item, version, changes)
        };
    }

    internal sealed partial class AcademicDrawerRow
    {
        private IReadOnlyList<AcademicCardUpdate>? _updateHistory;

        internal AcademicItem? UpdateHistorySource { get; init; }
        private AcademicItem StoredUpdateCard => UpdateHistorySource ?? Item;

        public bool IsHistoricalActivity { get; init; }
        internal string? HistoricalNoticeHeading { get; init; }
        public bool CanChangeActivity => !IsHistoricalActivity && !IsSupplementBatch;
        // Earlier versions keep the same gold as the current card; the frame around them marks them as history.
        public AcademicCardTone ActivityHaloTone => CardTone;
        public string VisibleMessageTimeLabel => IsHistoricalActivity ? CardMessageTimeLabel : LatestVersionSentAtLabel ?? CardMessageTimeLabel;
        public bool ShowsCardDetails => HasDetails || IsHistoricalActivity && !string.IsNullOrWhiteSpace(Details);
        public bool ShowsCardEvidence => HasMore || ShowsCardDetails;

        public IReadOnlyList<AcademicCardUpdate> UpdateHistory => _updateHistory ??=
            CardVersions.Where(version => version.IsSupplement).Select(version => new AcademicCardUpdate(version)).ToArray();
        public bool HasUpdateHistory => StoredUpdateCard.PreviousValues?.Any(revision => revision.FollowUp is not null) == true;

        internal string? HistoricalHeadingFor(AcademicItem snapshot, AcademicCardVersion version,
            IReadOnlyList<AcademicVersionChange>? changes)
        {
            if (version.IsOriginal) return null;
            var eventTitle = AcademicItemTitle.Display(snapshot).Trim();
            var headline = Clean(snapshot.Value.LayeredText?.Headline);
            var structuralChange = changes?.FirstOrDefault(change => change.Kind is AcademicChangeKind.Reschedule or
                AcademicChangeKind.Relocate or AcademicChangeKind.SessionsAdded or AcademicChangeKind.SessionsRemoved or
                AcademicChangeKind.Cancelled or AcademicChangeKind.Renamed)?.Text;
            foreach (var text in new[] { UpdateDescriptionFor(version), version.Summary, structuralChange })
            {
                var heading = Clean(text)?.Split('\n', 2)[0].Trim();
                if (!string.IsNullOrEmpty(heading) && heading != eventTitle && heading != headline) return heading;
            }
            return null;
        }
    }
}
