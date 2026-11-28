using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    internal sealed partial class AcademicDrawerRow
    {
        private IReadOnlyList<AcademicCardUpdate>? _updateHistory;

        internal AcademicItem? UpdateHistorySource { get; init; }
        private AcademicItem StoredUpdateCard => UpdateHistorySource ?? Item;

        public bool IsActivityThreadCard { get; init; }
        public bool IsHistoricalActivity { get; init; }
        public bool CanChangeActivity => !IsActivityThreadCard && !IsHistoricalActivity;
        public bool ShowsActivityThreadEntry => !IsActivityThreadCard && HasUpdateHistory;
        public AcademicCardTone ActivityHaloTone => IsHistoricalActivity ? AcademicCardTone.HistoryGray : CardTone;
        public string VisibleMessageTimeLabel => IsActivityThreadCard ? CardMessageTimeLabel : LatestVersionSentAtLabel ?? CardMessageTimeLabel;
        public bool ShowsCardDetails => HasDetails || IsActivityThreadCard && !string.IsNullOrWhiteSpace(Details);
        public bool ShowsCardEvidence => HasMore || ShowsCardDetails;

        public IReadOnlyList<AcademicCardUpdate> UpdateHistory => _updateHistory ??= AcademicCardUpdates.ForItem(StoredUpdateCard);
        public bool HasUpdateHistory => UpdateHistory.Count > 0;
    }
}
