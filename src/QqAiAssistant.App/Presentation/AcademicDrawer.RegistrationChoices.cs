using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    private async Task RecordParticipationAsync(AcademicDrawerRow row, bool participate)
    {
        var origin = _page;
        var revision = _navigationRevision;
        if (!await RunAsync(() => _source.SetParticipationAsync(row.PersistedItemId, participate),
                "活动选择未能保存，请重试。") || !participate || _detached || _page != origin ||
            _navigationRevision != revision ||
            _snapshot.Workflow?.Items.FirstOrDefault(item => item.Id == row.PersistedItemId)?.GetRegistrationSessions().Count is not > 0)
            return;

        SelectPage(DrawerPage.Held);
        var heldRow = _rows.OfType<AcademicDrawerRow>().FirstOrDefault(current => current.PersistedItemId == row.PersistedItemId);
        if (heldRow is not { ShowsRegistrationChoices: true }) return;
        ItemList.ScrollIntoView(heldRow);
        if (!SystemParameters.ClientAreaAnimation) return;
        heldRow.SetRegistrationHighlight(true);
        await Task.Delay(1000);
        heldRow.SetRegistrationHighlight(false);
    }

    private async void RegistrationSession_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: RegistrationChoice choice } button || !button.IsEnabled || _detached)
            return;
        button.IsEnabled = false;
        SetActionError(null);
        try
        {
            await _source.SetRegistrationSessionAsync(choice.ItemId, choice.Session, !choice.IsSelected);
            if (_detached) return;
            QueueSnapshotRefresh();
            await SnapshotRefreshTask;
        }
        catch (Exception)
        {
            if (!_detached) SetActionError("场次选择未能保存，请重试。");
        }
        finally
        {
            button.ClearValue(IsEnabledProperty);
        }
    }

    internal sealed partial class AcademicDrawerRow
    {
        public bool HighlightsRegistration { get; private set; }

        internal void SetRegistrationHighlight(bool highlight)
        {
            HighlightsRegistration = highlight;
            PropertyChanged?.Invoke(this, new(nameof(HighlightsRegistration)));
        }

        public bool ShowsRegistrationChoices => AcademicRegistrationActions.OffersSessions(Item, Folder);
        public bool ShowsRegistrationSummary => HasRegistration && !ShowsRegistrationChoices &&
            (Item.Value.Registration?.GetSessions().Count > 0 || !HasAttachedProposals);

        public IReadOnlyList<RegistrationChoice> RegistrationChoices => !ShowsRegistrationChoices ? [] :
            Item.GetRegistrationSessions().OrderBy(session => session.Date).ThenBy(session => session.Time)
                .ThenBy(session => session.Title, StringComparer.CurrentCulture)
                .Select(session => new RegistrationChoice(PersistedItemId, session,
                    session.Title ?? Item.Value.Registration!.ActivityTitle, Item.IsRegistrationSessionSelected(session))
                    { EvidenceBadge = SessionEvidenceBadge(session) }).ToArray();

        private bool SameSessionSelections(AcademicDrawerRow other) =>
            (Item.ConfirmedRegistrationSessionIds ?? []).SequenceEqual(other.Item.ConfirmedRegistrationSessionIds ?? []);
    }

    internal sealed record RegistrationChoice(string ItemId, AcademicRegistrationSession Session, string Title, bool IsSelected)
    {
        public AcademicEvidenceBadgeEntry? EvidenceBadge { get; init; }
        public string Arrangement => string.Join(" · ", new[]
        {
            FormatDay(Session.Date),
            ScheduleTimeLabel(new AcademicCandidate(Title, AcademicItemKind.Event, Session.Evidence.Quote,
                Date: Session.Date, Time: Session.Time, EndTime: Session.EndTime,
                ScheduleEvidence: Session.Evidence, DateRole: AcademicDateRole.Start)
                { ScheduleWording = Session.ScheduleWording }),
            Session.Location
        }.Where(part => !string.IsNullOrWhiteSpace(part)));

        public string ActionLabel => IsSelected ? "移出周历" : "加入周历";
        public string AccessibleAction => $"{Title}，{Arrangement}，{ActionLabel}";
    }
}
