using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    private readonly HashSet<(string ItemId, string ProposalId)> _resolvingProposals = [];
    private ProposalRow? _editingProposal;

    private ProposalRow[] PendingProposalRows(IReadOnlyList<AcademicItem> items) =>
        items.Where(item => !item.RemovedFromUnrelated && item.Status is (AcademicItemStatus.Active or AcademicItemStatus.Review))
            .SelectMany(item => item.PendingScheduleProposals.Select(proposal =>
            new ProposalRow(item.Id, proposal.IsRegistrationSession ? AcademicItemKind.Event : item.Value.Kind,
                proposal, _resolvingProposals.Contains((item.Id, proposal.Id))))).ToArray();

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
            if (!_detached) SetActionError("请点「修改后采用」，核对标题、日期和起止时间后再保存。");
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
            foreach (var current in _rows.OfType<ProposalRow>().Where(current => current.Key == row.Key))
                current.SetSaving(false);
        }
    }

    internal sealed class ProposalRow(string itemId, AcademicItemKind kind, AcademicScheduleProposal proposal, bool saving)
        : INotifyPropertyChanged
    {
        public string ItemId => itemId;
        public AcademicItemKind Kind => kind;
        public AcademicScheduleProposal Proposal => proposal;
        public (string, string) Key => (itemId, proposal.Id);
        public string SourceLabel => string.Join(" · ", new[] { "模型建议待核实", proposal.Evidence.Source.GroupName,
            proposal.Evidence.LinkedMaterial?.Title }.Where(value => !string.IsNullOrWhiteSpace(value)));
        public string Title => proposal.Title;
        public string Reason => proposal.Reason;
        public string EvidenceText => proposal.Evidence.Quote;
        public string ScheduleLabel
        {
            get
            {
                var time = FormatInputTime(proposal.Time);
                if (proposal.EndTime is { } end)
                    time = time.Length == 0 ? $"结束 {FormatInputTime(end)}" : $"{time}–{FormatInputTime(end)}";
                var when = string.Join(" ", new[] { proposal.Date?.ToString("yyyy-MM-dd"), time }
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
                if (when.Length != 0 && proposal.DateRole is AcademicDateRole.Start or AcademicDateRole.Deadline)
                    when = (proposal.DateRole == AcademicDateRole.Deadline ? "截止 " : "开始 ") + when;
                return string.Join(" · ", new[] { when, proposal.Location }.Where(value => !string.IsNullOrWhiteSpace(value)));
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
