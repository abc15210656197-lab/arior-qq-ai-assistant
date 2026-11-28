using System.Windows;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    internal DataTemplate HistoricalVersionCardTemplate => (DataTemplate)ItemList.Resources["ChecklistItemTemplate"];

    internal static AcademicDrawerRow? CreateHistoricalVersionRow(AcademicDrawerRow current, AcademicCardVersion version)
    {
        if (version.Value is not { } value || current.VersionOwner.IsUpdateHistoryRestricted) return null;
        var item = new AcademicItem(current.PersistedItemId, value with { ScheduleProposals = null },
            value.NeedsReview ? AcademicItemStatus.Review : AcademicItemStatus.Active,
            version.Source is { } source ? [source] : [], IsManual: version.Source is null && current.Item.IsManual);
        return new(item, null, folder: current.Folder)
        {
            IsHistoricalActivity = true,
            EvidenceHistoryOwner = current.VersionOwner,
            EvidenceVersion = version
        };
    }

    internal sealed partial class AcademicDrawerRow
    {
        private IReadOnlyList<AcademicCardUpdate>? _updateHistory;

        internal AcademicItem? UpdateHistorySource { get; init; }
        private AcademicItem StoredUpdateCard => UpdateHistorySource ?? Item;

        public bool IsHistoricalActivity { get; init; }
        public bool CanChangeActivity => !IsHistoricalActivity;
        // Earlier versions keep the same gold as the current card; the frame around them marks them as history.
        public AcademicCardTone ActivityHaloTone => CardTone;
        public string VisibleMessageTimeLabel => IsHistoricalActivity ? CardMessageTimeLabel : LatestVersionSentAtLabel ?? CardMessageTimeLabel;
        public bool ShowsCardDetails => HasDetails || IsHistoricalActivity && !string.IsNullOrWhiteSpace(Details);
        public bool ShowsCardEvidence => HasMore || ShowsCardDetails;

        public IReadOnlyList<AcademicCardUpdate> UpdateHistory => _updateHistory ??= AcademicCardUpdates.ForItem(StoredUpdateCard);
        public bool HasUpdateHistory => UpdateHistory.Count > 0;
    }
}
