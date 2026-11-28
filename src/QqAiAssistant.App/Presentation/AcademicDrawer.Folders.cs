using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    private readonly HashSet<string> _savingDispositions = new(StringComparer.Ordinal);
    // A write has removed these rows from their original folder. Keep cached page navigation
    // from bringing them back while the first post-write snapshot is being read.
    private readonly Dictionary<string, AcademicItemDisposition> _committedFolderDepartures = new(StringComparer.Ordinal);

    internal sealed partial class AcademicDrawerRow : INotifyPropertyChanged
    {
        public bool IsSavingDisposition { get; private set; }
        public bool CanInteract => !IsSavingDisposition;
        public event PropertyChangedEventHandler? PropertyChanged;

        internal void SetSavingDisposition(bool saving)
        {
            if (IsSavingDisposition == saving) return;
            IsSavingDisposition = saving;
            PropertyChanged?.Invoke(this, new(nameof(IsSavingDisposition)));
            PropertyChanged?.Invoke(this, new(nameof(CanInteract)));
        }
    }

    private static AcademicItemDisposition? InboxFolder(AcademicDrawerSnapshot snapshot, AcademicItem item)
    {
        if (item.RemovedFromUnrelated || item.Status is AcademicItemStatus.Cancelled or AcademicItemStatus.Preview) return null;
        return item.GetDisposition(snapshot.UnrelatedReason(item) is not null);
    }

    internal static IEnumerable<AcademicItem> PlacedCalendarItems(AcademicDrawerSnapshot snapshot)
    {
        var held = (snapshot.Workflow?.Items ?? []).Where(item => InboxFolder(snapshot, item) == AcademicItemDisposition.Held);
        var placed = held.SelectMany(item => item.GetCalendarItems(), (parent, card) => (Parent: parent, Card: card));
        foreach (var group in placed.GroupBy(entry => ForwardedSessionKey(entry.Card)))
        {
            var first = group.First();
            if (group.Key is null || group.Count() == 1)
            {
                foreach (var entry in group) yield return entry.Card;
                continue;
            }
            var named = group.Where(entry => entry.Card.Value.Title != entry.Parent.Value.Registration?.ActivityTitle).ToArray();
            if (named.Select(entry => entry.Card.Value.Title).Distinct().Skip(1).Any() ||
                group.GroupBy(entry => entry.Parent.Id).Any(parent => parent.Count() > 1))
            {
                foreach (var entry in group) yield return entry.Card;
                continue;
            }

            yield return (named.Length > 0 ? named[0].Card : first.Card) with
            {
                Sources = group.SelectMany(entry => entry.Card.Sources).DistinctBy(source => (source.GroupId, source.MessageId)).ToArray()
            };
        }
    }

    private static (string Url, DateOnly Date, TimeOnly Start, TimeOnly? End, string Location, string Quote)?
        ForwardedSessionKey(AcademicItem item)
    {
        var value = item.Value;
        if (item.RegistrationItemId is null || value.Date is not { } date || value.Time is not { } start ||
            string.IsNullOrWhiteSpace(value.Location) || value.ScheduleEvidence is not { LinkedMaterial: { } material } evidence ||
            string.IsNullOrWhiteSpace(evidence.Quote) || !Uri.TryCreate(material.Url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)) return null;
        return (uri.AbsoluteUri, date, start, value.EndTime, value.Location.Trim(), evidence.Quote.Trim());
    }

    private static bool IsHeldFolderItem(AcademicItem item) => item.Timetable is null;

    private static void SetFolderTab(ToggleButton tab, Border badge, TextBlock label, string name, int count, bool selected, string unit = "项")
    {
        tab.IsChecked = selected;
        label.Text = $"{count} {unit}";
        badge.Visibility = Visible(count > 0);
        AutomationProperties.SetName(tab, $"{name}，{count} {unit}");
    }

    private AcademicDrawerRow[] BuildFolderRows(IReadOnlyList<AcademicItem> items, DateOnly today, TimeOnly time)
    {
        if (_page == DrawerPage.Preview)
            return items.Where(item => IsCurrentPreviewItem(item, today, time))
                .GroupBy(item => GetSection(item, today, time)).OrderBy(group => group.Key)
                .SelectMany(group => InLatestSentOrder(group).Select((item, index) => new AcademicDrawerRow(item,
                    index == 0 ? SectionHeading(group.Key) : null, unrelatedReason: _snapshot.UnrelatedReason(item)))).ToArray();

        var folder = _page switch
        {
            DrawerPage.Unrelated => AcademicItemDisposition.Unrelated,
            DrawerPage.Held => AcademicItemDisposition.Held,
            DrawerPage.Read => AcademicItemDisposition.Read,
            _ => AcademicItemDisposition.Pending
        };
        var selected = items.Where(item => InboxFolder(_snapshot, item) == folder &&
            (!_committedFolderDepartures.TryGetValue(item.Id, out var departed) || departed != folder) &&
            (folder != AcademicItemDisposition.Held || IsHeldFolderItem(item)));
        return InLatestSentOrder(selected).Select(item =>
        {
            var unrelatedReason = folder == AcademicItemDisposition.Unrelated
                ? _snapshot.UnrelatedReason(item) ?? "你已移到与我无关。" : null;
            var needsDecision = item.Value.Registration is not null && item.Participation is null;
            var displayed = folder == AcademicItemDisposition.Held && !needsDecision ? item.GetCalendarItem() ?? item : item;
            var row = new AcademicDrawerRow(displayed, null, item.Id == _calendarItemToExpand,
                unrelatedReason: unrelatedReason, folder: folder)
            {
                UpdateHistorySource = item
            };
            row.SetSavingDisposition(_savingDispositions.Contains(item.Id));
            return row;
        }).ToArray();
    }

    private AcademicDrawerRow[] HeldWeekRows(IReadOnlyList<AcademicItem> items) => InLatestSentOrder(items.Where(item =>
            InboxFolder(_snapshot, item) == AcademicItemDisposition.Held && IsHeldFolderItem(item) && !item.GetCalendarItems().Any()))
        .Select(item => new AcademicDrawerRow(item, null, folder: AcademicItemDisposition.Held))
        .ToArray();

    private void HeldTab_OnClick(object sender, RoutedEventArgs args) => SelectPage(DrawerPage.Held);

    private void ReadTab_OnClick(object sender, RoutedEventArgs args) => SelectPage(DrawerPage.Read);

    private void OpenHeldWeek_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: AcademicDrawerRow { CanPlaceInWeek: true } }) return;
        SelectPage(DrawerPage.Agenda, showWeek: true);
    }

    private async void ItemDisposition_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: AcademicDrawerRow row, Tag: string tag } &&
            Enum.TryParse<AcademicItemDisposition>(tag, out var target))
        {
            MarkUpdatesSeen(row);
            await SaveFolderRowAsync(row, () => _source.SetItemDispositionAsync(row.PersistedItemId, target), "事项未能移动，请重试。");
        }
    }

    private async Task<bool> SaveFolderRowAsync(AcademicDrawerRow row, Func<Task> save, string failureMessage)
    {
        var id = row.PersistedItemId;
        if (_busy || _detached || !_savingDispositions.Add(id)) return false;
        row.SetSavingDisposition(true);
        SetActionError(null);
        try
        {
            await save();
            if (_detached) return false;
            _committedFolderDepartures[id] = row.Folder;
            var current = _rows.OfType<AcademicDrawerRow>().FirstOrDefault(item => item.PersistedItemId == id && item.Folder == row.Folder);
            if (current is not null) _rows.Remove(current);
            var refreshed = await ReadAfterFolderSaveAsync();
            if (!refreshed && !_detached) SetActionError("事项已保存，列表暂时无法刷新。");
            return refreshed;
        }
        catch (Exception)
        {
            if (!_detached) SetActionError(failureMessage);
            return false;
        }
        finally
        {
            _savingDispositions.Remove(id);
            row.SetSavingDisposition(false);
            // A refresh during the save can replace the row while reusing its list container.
            foreach (var current in _rows.OfType<AcademicDrawerRow>())
                if (current.PersistedItemId == id) current.SetSavingDisposition(false);
        }
    }

    private async void Participation_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: AcademicDrawerRow { AsksParticipation: true } row, Tag: string tag } &&
            bool.TryParse(tag, out var participate))
        {
            MarkUpdatesSeen(row);
            await RecordParticipationAsync(row, participate);
        }
    }

    private async void RestoreReadItem_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: AcademicDrawerRow { CanRestoreRead: true } row }) return;
        var revision = _navigationRevision;
        var id = row.PersistedItemId;
        if (!await SaveFolderRowAsync(row, () => _source.RestoreReadItemAsync(id), "事项未能还原，请重试。") ||
            _page != DrawerPage.Read || _navigationRevision != revision) return;
        var saved = _snapshot.Workflow?.Items.FirstOrDefault(item => item.Id == id);
        if (saved is null || InboxFolder(_snapshot, saved) != AcademicItemDisposition.Held) return;
        var restored = saved.GetCalendarItems().FirstOrDefault(item => item.Value.Date.HasValue && CanProjectInCalendar(item));
        if (restored?.Value.Date is not { } date) return;
        _weekStart = StartOfWeek(date);
        SelectPage(DrawerPage.Agenda, showWeek: true);
    }

    private async void DeleteUnrelatedItem_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: AcademicDrawerRow { CanDeleteUnrelated: true } row })
            await RunAsync(() => _source.DeleteUnrelatedItemAsync(row.Item.Id), "事项未能删除，请重试。");
    }
}
