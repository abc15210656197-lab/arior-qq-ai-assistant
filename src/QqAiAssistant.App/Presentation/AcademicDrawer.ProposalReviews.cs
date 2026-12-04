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
    // Keep cached refreshes from flashing a just-resolved proposal back while the post-write snapshot is read.
    private readonly HashSet<(string ItemId, string ProposalId)> _committedProposalResolutions = [];
    private ProposalRow? _editingProposal;

    private ProposalRow[] PendingProposalRows(IReadOnlyList<AcademicItem> items) =>
        items.Where(item => !item.RemovedFromUnrelated && item.Status is (AcademicItemStatus.Active or AcademicItemStatus.Review))
            .SelectMany(item => item.PendingScheduleProposals
                .Where(proposal => !_committedProposalResolutions.Contains((item.Id, proposal.Id)))
                .Select(proposal =>
                {
                    var conflict = item.GetScheduleProposalConflict(proposal);
                    return new ProposalRow(item.Id, proposal.IsRegistrationSession ? AcademicItemKind.Event : item.Value.Kind,
                        proposal, _resolvingProposals.Contains((item.Id, proposal.Id)), item.Value.Registration?.ActivityTitle,
                        modelReason: !proposal.IsRegistrationSession && proposal.Reason == item.Value.ReviewReason
                            ? item.Value.ModelReason : null,
                        conflict: conflict,
                        canOpenOriginal: conflict is not null && FindNavigableProposalOriginal(conflict.OriginalItemId) is not null);
                })).ToArray();

    private AcademicItem? FindNavigableProposalOriginal(string itemId) =>
        _snapshot.Workflow?.Items.FirstOrDefault(item => item.Id == itemId &&
            CanNavigateRelatedItem(_snapshot, item) && (item.Sources.Count == 0 || item.Sources.Any(CanReadRelatedSource)));

    private void OpenProposalOriginal_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: ProposalRow { Conflict: { } conflict } } &&
            FindNavigableProposalOriginal(conflict.OriginalItemId) is { } original)
            FocusItem(original.Id);
    }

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

    internal static IEnumerable<object> MergePendingTimelineRows(IEnumerable<AcademicDrawerRow> items,
        IReadOnlyList<ProposalRow> proposals, IEnumerable<ClarificationRow>? clarifications = null,
        IEnumerable<ScheduleNoticeRow>? scheduleNotices = null, IEnumerable<SupplementBatchRow>? supplementBatches = null)
    {
        var mainProposalOwners = proposals.Where(row => !row.Proposal.IsRegistrationSession)
            .Select(row => row.ItemId).ToHashSet(StringComparer.Ordinal);
        // Active items retain their saved arrangement and actions while a new suggestion is under review.
        var visibleItems = items.Where(row => row.Item.Status == AcademicItemStatus.Active ||
            !mainProposalOwners.Contains(row.PersistedItemId)).ToArray();

        // Use the saved item's ID first. Separately extracted proposals can still be attached by source and title.
        var attachedByParent = new Dictionary<string, List<ProposalRow>>(StringComparer.Ordinal);
        var standaloneProposals = new List<ProposalRow>(proposals.Count);
        var proposalsByItemCount = proposals.GroupBy(p => p.ItemId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        foreach (var proposal in proposals)
        {
            var parent = visibleItems.FirstOrDefault(row => row.PersistedItemId == proposal.ItemId);
            if (parent is null && proposalsByItemCount.GetValueOrDefault(proposal.ItemId) == 1)
                parent = FindCorrelatedParentRow(visibleItems, proposal);

            if (parent is not null)
            {
                if (!attachedByParent.TryGetValue(parent.PersistedItemId, out var bucket))
                {
                    bucket = [];
                    attachedByParent[parent.PersistedItemId] = bucket;
                }
                bucket.Add(proposal);
            }
            else
            {
                standaloneProposals.Add(proposal);
            }
        }

        foreach (var row in visibleItems)
        {
            if (attachedByParent.TryGetValue(row.PersistedItemId, out var attached))
            {
                row.SetAttachedProposals(attached
                    .OrderBy(p => PendingTimelineTime(p.Proposal.Date, p.Proposal.Time, p.Proposal.Evidence.Source))
                    .ToArray());
            }
            else if (row.HasAttachedProposals)
            {
                row.SetAttachedProposals([]);
            }
        }

        return visibleItems.Select(row =>
                (Row: (object)row, SentAt: DisplaySentTime(row.Item),
                    When: PendingTimelineTime(row.Item.Value.Date, row.Item.Value.Time, PublicationSource(row.Item)),
                    row.IsCompleted, row.Title))
            .Concat(ProposalTimelineRows(standaloneProposals).Select(entry =>
            {
                var row = entry is ProposalGroupRow group ? group.Rows[0] : (ProposalRow)entry;
                var sentAt = entry is ProposalGroupRow grouped
                    ? grouped.Rows.Max(candidate => candidate.Proposal.Evidence.Source.SentAtUtc)
                    : row.Proposal.Evidence.Source.SentAtUtc;
                return (Row: entry, SentAt: sentAt,
                    When: PendingTimelineTime(row.Proposal.Date, row.Proposal.Time, row.Proposal.Evidence.Source),
                    IsCompleted: false, row.Title);
            }))
            .Concat((clarifications ?? []).Select(question =>
                (Row: (object)question, SentAt: question.Source.SentAtUtc,
                    When: PendingTimelineTime(null, null, question.Source),
                    IsCompleted: false, Title: question.Question)))
            .Concat((scheduleNotices ?? []).Select(notice =>
                (Row: (object)notice, SentAt: notice.Citation.Source.SentAtUtc,
                    When: PendingTimelineTime(null, null, notice.Citation.Source),
                    IsCompleted: false, notice.Title)))
            .Concat((supplementBatches ?? []).Select(batch =>
                (Row: (object)batch, SentAt: batch.SentAtUtc,
                    When: PendingTimelineTime(null, null, batch.Lines[^1].Evidence.Source),
                    IsCompleted: false, batch.Title)))
            .OrderByDescending(entry => entry.SentAt)
            .ThenBy(entry => entry.IsCompleted)
            .ThenBy(entry => entry.When)
            .ThenBy(entry => entry.Title, StringComparer.CurrentCulture)
            .Select(entry => entry.Row);
    }

    private static AcademicDrawerRow? FindCorrelatedParentRow(AcademicDrawerRow[] visibleItems, ProposalRow proposal)
    {
        var propSource = proposal.Proposal.Evidence.Source;
        if (string.IsNullOrWhiteSpace(propSource.GroupId)) return null;
        var propTitle = NormalizeTopicKey(proposal.Title);
        if (propTitle.Length < 4) return null;

        AcademicDrawerRow? best = null;
        var bestScore = 0;
        foreach (var row in visibleItems)
        {
            if (row.PersistedItemId == proposal.ItemId) continue;
            var exactMessage = row.Item.Sources.Any(s =>
                string.Equals(s.GroupId, propSource.GroupId, StringComparison.Ordinal) &&
                string.Equals(s.MessageId, propSource.MessageId, StringComparison.Ordinal));
            var sameBurst = !exactMessage && propSource.SentAtUtc != default && row.Item.Sources.Any(s =>
                string.Equals(s.GroupId, propSource.GroupId, StringComparison.Ordinal) &&
                s.SentAtUtc != default &&
                Math.Abs((s.SentAtUtc - propSource.SentAtUtc).TotalMinutes) <= 2.0);
            if (!exactMessage && !sameBurst) continue;

            if (!TitlesStronglyCorrelate(row, propTitle)) continue;

            var score = (exactMessage ? 4 : 2) + (row.HasRegistration ? 3 : 0);
            if (score > bestScore)
            {
                bestScore = score;
                best = row;
            }
        }
        return best;
    }

    private static bool TitlesStronglyCorrelate(AcademicDrawerRow row, string normalizedProposalTitle)
    {
        var candidates = new[]
        {
            row.Item.Value.Registration?.ActivityTitle,
            row.Item.Value.DisplayTitle,
            row.Item.Value.Title,
            row.Title
        };
        foreach (var raw in candidates)
        {
            var key = NormalizeTopicKey(raw);
            if (key.Length < 4) continue;
            if (key.Contains(normalizedProposalTitle, StringComparison.OrdinalIgnoreCase) ||
                normalizedProposalTitle.Contains(key, StringComparison.OrdinalIgnoreCase))
                return true;
            if (LongestCommonSubstringLength(key, normalizedProposalTitle) >= 6)
                return true;
        }
        return false;
    }

    private static string NormalizeTopicKey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var chars = new char[text.Length];
        var len = 0;
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
                chars[len++] = char.ToLowerInvariant(ch);
        }
        return new string(chars, 0, len);
    }

    private static int LongestCommonSubstringLength(string a, string b)
    {
        var max = 0;
        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (var i = 1; i <= a.Length; i++)
        {
            Array.Clear(curr);
            for (var j = 1; j <= b.Length; j++)
            {
                if (a[i - 1] == b[j - 1])
                {
                    curr[j] = prev[j - 1] + 1;
                    if (curr[j] > max) max = curr[j];
                }
            }
            (prev, curr) = (curr, prev);
        }
        return max;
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
            _committedProposalResolutions.Add(row.Key);
            RemoveCommittedProposalRow(row.Key);
            var refreshed = await ReadAfterFolderSaveAsync();
            if (!refreshed && !_detached) SetActionError("建议已保存，列表暂时无法刷新。");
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
                AcademicDrawerRow itemRow => itemRow.AttachedProposals,
                _ => Array.Empty<ProposalRow>()
            }).Where(current => current.Key == row.Key))
                current.SetSaving(false);
        }
    }

    private void RemoveCommittedProposalRow((string ItemId, string ProposalId) key)
    {
        for (var index = _rows.Count - 1; index >= 0; index--)
        {
            switch (_rows[index])
            {
                case ProposalRow single when single.Key == key:
                    _rows.RemoveAt(index);
                    return;
                case ProposalGroupRow group when group.Rows.Any(entry => entry.Key == key):
                    var remaining = group.Rows.Where(entry => entry.Key != key).ToArray();
                    if (remaining.Length == 0) _rows.RemoveAt(index);
                    else if (remaining.Length == 1)
                        _rows[index] = remaining[0].Ungrouped(_resolvingProposals.Contains(remaining[0].Key));
                    else _rows[index] = new ProposalGroupRow(group.Title, remaining);
                    return;
                case AcademicDrawerRow itemRow when itemRow.AttachedProposals.Any(entry => entry.Key == key):
                    itemRow.SetAttachedProposals(itemRow.AttachedProposals.Where(entry => entry.Key != key).ToArray());
                    return;
            }
        }
    }

    internal sealed partial class ProposalGroupRow(string title, ProposalRow[] rows)
    {
        public string Title { get; } = title;
        public ProposalRow[] Rows { get; } = rows;
        public (string, string) Key => (Rows[0].ItemId, "");

        internal bool SameContent(ProposalGroupRow other) =>
            Title == other.Title && Rows.Length == other.Rows.Length &&
            Rows.Zip(other.Rows, (left, right) => left.SameContent(right)).All(equal => equal);
    }

    internal sealed partial class ProposalRow(string itemId, AcademicItemKind kind, AcademicScheduleProposal proposal, bool saving,
        string? registrationTitle = null, string? groupedHeading = null, string? modelReason = null,
        AcademicScheduleProposalConflict? conflict = null, bool canOpenOriginal = false)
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
            proposal.DateRole == AcademicDateRole.Deadline ? "报名截止" : proposal.Title, modelReason, conflict, canOpenOriginal);
        internal ProposalRow Ungrouped(bool isSaving) => new(ItemId, Kind, Proposal, isSaving, RegistrationTitle,
            modelReason: modelReason, conflict: conflict, canOpenOriginal: canOpenOriginal);
        internal AcademicScheduleProposalConflict? Conflict => conflict;
        public bool HasConflict => conflict is not null;
        public bool CanOpenOriginal => canOpenOriginal;
        public string Reason => conflict is { ChangedFields.Count: > 0 }
            ? $"新建议的{string.Join("、", conflict.ChangedFields)}与当前安排不同，请核对。"
            : modelReason ?? proposal.Reason;
        public string? OriginalSchedule => conflict is null ? null :
            $"当前安排：{conflict.OriginalTitle} · {DescribeSchedule(conflict.OriginalDate, conflict.OriginalTime, conflict.OriginalEndTime, conflict.OriginalLocation)}";
        public string? SuggestedSchedule => conflict is null ? null :
            $"新建议：{DescribeSchedule(proposal.Date, proposal.Time, proposal.EndTime, proposal.Location)}";
        internal bool SameContent(ProposalRow other) => Proposal == other.Proposal && Kind == other.Kind &&
            Reason == other.Reason && OriginalSchedule == other.OriginalSchedule && SuggestedSchedule == other.SuggestedSchedule &&
            Conflict?.OriginalItemId == other.Conflict?.OriginalItemId && CanOpenOriginal == other.CanOpenOriginal;

        private static string DescribeSchedule(DateOnly? date, TimeOnly? start, TimeOnly? end, string? location)
        {
            var time = start is { } startTime ? FormatInputTime(startTime) : "时刻未注明";
            if (end is { } endTime)
                time = start is null ? $"结束 {FormatInputTime(endTime)}" : $"{time}–{FormatInputTime(endTime)}";
            return $"{(date is null ? "日期未注明" : FormatDay(date))} {time} · {(string.IsNullOrWhiteSpace(location) ? "地点未注明" : location)}";
        }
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
