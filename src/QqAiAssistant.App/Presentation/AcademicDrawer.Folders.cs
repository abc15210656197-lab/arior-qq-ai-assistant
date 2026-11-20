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

    internal static IEnumerable<AcademicItem> PlacedCalendarItems(AcademicDrawerSnapshot snapshot) =>
        (snapshot.Workflow?.Items ?? []).Where(item => InboxFolder(snapshot, item) == AcademicItemDisposition.Held)
            .SelectMany(item => item.GetCalendarItems());

    private static bool IsHeldFolderItem(AcademicItem item) => item.Timetable is null;

    private static void SetFolderTab(ToggleButton tab, Border badge, TextBlock label, string name, int count, bool selected)
    {
        tab.IsChecked = selected;
        label.Text = $"{count} 项";
        badge.Visibility = Visible(count > 0);
        AutomationProperties.SetName(tab, $"{name}，{count} 项");
    }

    private AcademicDrawerRow[] BuildFolderRows(IReadOnlyList<AcademicItem> items, DateOnly today, TimeOnly time)
    {
        if (_page == DrawerPage.Preview)
            return items.Where(item => IsCurrentPreviewItem(item, today, time))
                .GroupBy(item => GetSection(item, today, time)).OrderBy(group => group.Key)
                .SelectMany(group => InAgendaOrder(group).Select((item, index) => new AcademicDrawerRow(item,
                    index == 0 ? SectionHeading(group.Key) : null, unrelatedReason: _snapshot.UnrelatedReason(item)))).ToArray();

        var folder = _page switch
        {
            DrawerPage.Unrelated => AcademicItemDisposition.Unrelated,
            DrawerPage.Held => AcademicItemDisposition.Held,
            DrawerPage.Read => AcademicItemDisposition.Read,
            _ => AcademicItemDisposition.Pending
        };
        var selected = items.Where(item => InboxFolder(_snapshot, item) == folder &&
            (folder != AcademicItemDisposition.Held || IsHeldFolderItem(item)));
        return InAgendaOrder(selected).Select(item =>
        {
            var unrelatedReason = folder == AcademicItemDisposition.Unrelated
                ? _snapshot.UnrelatedReason(item) ?? "你已移到与我无关。" : null;
            var needsDecision = item.Value.Registration is not null && item.Participation is null;
            var displayed = folder == AcademicItemDisposition.Held && !needsDecision ? item.GetCalendarItem() ?? item : item;
            var row = new AcademicDrawerRow(displayed, null, item.Id == _calendarItemToExpand,
                unrelatedReason: unrelatedReason, folder: folder);
            row.SetSavingDisposition(_savingDispositions.Contains(item.Id));
            return row;
        }).ToArray();
    }

    private AcademicDrawerRow[] HeldWeekRows(IReadOnlyList<AcademicItem> items) => InAgendaOrder(items.Where(item =>
            InboxFolder(_snapshot, item) == AcademicItemDisposition.Held && IsHeldFolderItem(item) && item.GetCalendarItem() is null))
        .Select(item => new AcademicDrawerRow(item, null, folder: AcademicItemDisposition.Held)).ToArray();

    private void HeldTab_OnClick(object sender, RoutedEventArgs args) => SelectPage(DrawerPage.Held);

    private void ReadTab_OnClick(object sender, RoutedEventArgs args) => SelectPage(DrawerPage.Read);

    private void OpenHeldWeek_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: AcademicDrawerRow { CanPlaceInWeek: true } }) return;
        SelectPage(DrawerPage.Agenda, showWeek: true);
    }

    private async void ItemDisposition_OnClick(object sender, RoutedEventArgs args)
    {
        if (_busy || _detached || sender is not Button { DataContext: AcademicDrawerRow row, Tag: string tag } ||
            !Enum.TryParse<AcademicItemDisposition>(tag, out var target) || !_savingDispositions.Add(row.Item.Id)) return;
        row.SetSavingDisposition(true);
        SetActionError(null);
        try
        {
            await _source.SetItemDispositionAsync(row.Item.Id, target);
            if (_detached) return;
            QueueSnapshotRefresh();
            await SnapshotRefreshTask;
        }
        catch (Exception)
        {
            if (!_detached) SetActionError("事项未能移动，请重试。");
        }
        finally
        {
            _savingDispositions.Remove(row.Item.Id);
            row.SetSavingDisposition(false);
            // A refresh during the save can replace the row while reusing its list container.
            foreach (var current in _rows.OfType<AcademicDrawerRow>())
                if (current.Item.Id == row.Item.Id) current.SetSavingDisposition(false);
        }
    }

    private async void Participation_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: AcademicDrawerRow { AsksParticipation: true } row, Tag: string tag } &&
            bool.TryParse(tag, out var participate))
            await RunAsync(() => _source.SetParticipationAsync(row.Item.Id, participate), "活动选择未能保存，请重试。");
    }

    private async void RestoreReadItem_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: AcademicDrawerRow { CanRestoreRead: true } row } ||
            !await RunAsync(() => _source.RestoreReadItemAsync(row.Item.Id), "事项未能还原，请重试。") || _page != DrawerPage.Read) return;
        var restored = PlacedCalendarItems(_snapshot).FirstOrDefault(item => item.Id == row.Item.Id);
        if (restored?.Value.Date is not { } date || !CanProjectInCalendar(restored)) return;
        _weekStart = StartOfWeek(date);
        SelectPage(DrawerPage.Agenda, showWeek: true);
    }

    private async void DeleteUnrelatedItem_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: AcademicDrawerRow { CanDeleteUnrelated: true } row })
            await RunAsync(() => _source.DeleteUnrelatedItemAsync(row.Item.Id), "事项未能删除，请重试。");
    }
}
