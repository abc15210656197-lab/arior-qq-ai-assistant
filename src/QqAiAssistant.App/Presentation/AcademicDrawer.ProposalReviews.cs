using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    private readonly HashSet<(string ItemId, string ProposalId)> _resolvingProposals = [];
    private ProposalRow? _editingProposal;

    private ProposalRow[] PendingProposalRows(IReadOnlyList<AcademicItem> items) =>
        items.Where(item => !item.RemovedFromUnrelated && item.Status is (AcademicItemStatus.Active or AcademicItemStatus.Review))
            .SelectMany(item => item.PendingScheduleProposals.Select(proposal =>
            new ProposalRow(item.Id, proposal.IsRegistrationSession ? AcademicItemKind.Event : item.Value.Kind,
                proposal, _resolvingProposals.Contains((item.Id, proposal.Id)), item.Value.Registration?.ActivityTitle,
                modelReason: !proposal.IsRegistrationSession && proposal.Reason == item.Value.ReviewReason
                    ? item.Value.ModelReason : null))).ToArray();

    private static IEnumerable<object> ProposalTimelineRows(IReadOnlyList<ProposalRow> proposals)
    {
        foreach (var group in proposals.GroupBy(row => row.ItemId, StringComparer.Ordinal))
        {
            var rows = group.ToArray();
            if (rows.Length > 1 && rows[0].RegistrationTitle is { } title &&
                rows.Any(row => row.Proposal.IsRegistrationSession))
            {
                yield return new ProposalGroupRow(title, rows.OrderBy(row => row.Proposal.IsRegistrationSession)
                    .ThenBy(row => PendingTimelineTime(row.Proposal.Date, row.Proposal.Time, row.Proposal.Evidence.Source))
                    .Select(row => row.ForRegistrationGroup()).ToArray());
                continue;
            }

            foreach (var row in rows) yield return row;
        }
    }

    internal static IEnumerable<object> MergePendingTimelineRows(IEnumerable<AcademicDrawerRow> items, IReadOnlyList<ProposalRow> proposals)
    {
        var replaced = proposals.Where(row => !row.Proposal.IsRegistrationSession)
            .Select(row => row.ItemId).ToHashSet(StringComparer.Ordinal);
        return items.Where(row => !replaced.Contains(row.PersistedItemId)).Select(row =>
                (Row: (object)row, When: PendingTimelineTime(row.Item.Value.Date, row.Item.Value.Time, PublicationSource(row.Item)),
                    SourceTime: LatestSourceTime(row.Item), row.IsCompleted, row.Title))
            .Concat(ProposalTimelineRows(proposals).Select(entry =>
            {
                var row = entry is ProposalGroupRow group ? group.Rows[0] : (ProposalRow)entry;
                return (Row: entry, When: PendingTimelineTime(row.Proposal.Date, row.Proposal.Time, row.Proposal.Evidence.Source),
                    SourceTime: row.Proposal.Evidence.Source.SentAtUtc, IsCompleted: false, row.Title);
            }))
            .OrderBy(entry => entry.When)
            .ThenBy(entry => entry.IsCompleted)
            .ThenByDescending(entry => entry.SourceTime)
            .ThenBy(entry => entry.Title, StringComparer.CurrentCulture)
            .Select(entry => entry.Row);
    }

    private static (DateOnly Date, TimeOnly Time) PendingTimelineTime(DateOnly? date, TimeOnly? time, AcademicSource? source)
    {
        if (date is { } day) return (day, time ?? TimeOnly.MaxValue);
        if (source is null || source.SentAtUtc == default) return (DateOnly.MaxValue, TimeOnly.MaxValue);
        var publication = BeijingTime.Of(source.SentAtUtc).DateTime;
        return (DateOnly.FromDateTime(publication), TimeOnly.FromDateTime(publication));
    }

    private async void ResolveProposal_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: ProposalRow row, Tag: string action } && action is "Accept" or "Reject")
            await ResolveProposalAsync(row, action == "Accept", null);
    }

    private void EditProposal_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: ProposalRow { CanResolve: true } row } button)
            ShowEditor(null, button, row);
    }

    private async Task<bool> ResolveProposalAsync(ProposalRow row, bool accept, AcademicDrawerDraft? correction)
    {
        if (_busy || _detached || !_resolvingProposals.Add(row.Key)) return false;
        row.SetSaving(true);
        SetActionError(null);
        try
        {
            await _source.ResolveScheduleProposalAsync(row.ItemId, row.Proposal.Id, accept, correction);
            if (_detached) return false;
            await ReadAfterFolderSaveAsync();
            return !_detached;
        }
        catch (ArgumentException)
        {
            if (!_detached) SetActionError("请点「修改」，核对标题、日期和起止时间后再保存。");
            return false;
        }
        catch (Exception)
        {
            if (!_detached) SetActionError("建议未能处理，请刷新后重试。");
            return false;
        }
        finally
        {
            _resolvingProposals.Remove(row.Key);
            row.SetSaving(false);
            foreach (var current in _rows.SelectMany(entry => entry switch
            {
                ProposalRow proposal => [proposal],
                ProposalGroupRow group => group.Rows,
                _ => Array.Empty<ProposalRow>()
            }).Where(current => current.Key == row.Key))
                current.SetSaving(false);
        }
    }

    internal sealed class ProposalGroupRow(string title, ProposalRow[] rows)
    {
        public string Title { get; } = title;
        public ProposalRow[] Rows { get; } = rows;
        public (string, string) Key => (Rows[0].ItemId, "");

        internal bool SameContent(ProposalGroupRow other) =>
            Title == other.Title && Rows.Length == other.Rows.Length &&
            Rows.Zip(other.Rows, (left, right) => left.SameContent(right)).All(equal => equal);
    }

    internal sealed class ProposalRow(string itemId, AcademicItemKind kind, AcademicScheduleProposal proposal, bool saving,
        string? registrationTitle = null, string? groupedHeading = null, string? modelReason = null)
        : INotifyPropertyChanged
    {
        public string ItemId => itemId;
        public AcademicItemKind Kind => kind;
        public AcademicScheduleProposal Proposal => proposal;
        public (string, string) Key => (itemId, proposal.Id);
        public string DateLabel => proposal.Date is { } day ? FormatDay(day) : proposal.Evidence.Source.SentAtUtc != default
            ? "消息发布于 " + BeijingTime.Of(proposal.Evidence.Source.SentAtUtc).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
            : "未定日期";
        public string SourceLabel => string.Join(" · ", new[] { "模型建议待核实", proposal.Evidence.Source.GroupName,
            proposal.Evidence.LinkedMaterial is { } mat
                ? LinkDisplayFormatter.FormatCardTitle(mat.Title, AnswerLinkPolicy.TryGetWebUri(mat.Url, out var matUri) ? matUri : null, maxLength: 24)
                : null }.Where(value => !string.IsNullOrWhiteSpace(value)));
        public string Title => proposal.Title;
        public string Heading => groupedHeading ?? Title;
        internal string? RegistrationTitle => registrationTitle;
        internal ProposalRow ForRegistrationGroup() => new(ItemId, Kind, Proposal, !CanResolve, RegistrationTitle,
            proposal.IsRegistrationSession ? (proposal.Title == RegistrationTitle ? "活动场次" : proposal.Title) :
            proposal.DateRole == AcademicDateRole.Deadline ? "报名截止" : proposal.Title, modelReason);
        public string Reason => modelReason ?? proposal.Reason;
        internal bool SameContent(ProposalRow other) => Proposal == other.Proposal && Kind == other.Kind && Reason == other.Reason;
        public string EvidenceText => proposal.Evidence.Quote;
        public string EvidenceDisplayText => LinkDisplayFormatter.ReplaceRawUrlsWithCompactLabels(proposal.Evidence.Quote);
        public AcademicDrawerEvidence SourceLink => new(proposal.Evidence.Source);
        public AcademicEvidencePictures Pictures { get; } = new(proposal.Evidence.Source);
        public string? Location => proposal.Location;
        public bool HasLocation => !string.IsNullOrWhiteSpace(Location);
        public string TimeLabel
        {
            get
            {
                var time = FormatInputTime(proposal.Time);
                if (proposal.EndTime is { } end)
                    time = time.Length == 0 ? $"结束 {FormatInputTime(end)}" : $"{time}–{FormatInputTime(end)}";
                if (time.Length == 0) return proposal.DateRole == AcademicDateRole.Deadline ? "截止时刻待核实" : "时刻待核实";
                if (proposal.Time is null) return time;
                return proposal.DateRole switch
                {
                    AcademicDateRole.Deadline => "截止 " + time,
                    AcademicDateRole.Start => "开始 " + time,
                    _ => time
                };
            }
        }
        public bool CanResolve => !saving;
        public event PropertyChangedEventHandler? PropertyChanged;
        internal void SetSaving(bool value)
        {
            if (saving == value) return;
            saving = value;
            PropertyChanged?.Invoke(this, new(nameof(CanResolve)));
        }
    }
}
