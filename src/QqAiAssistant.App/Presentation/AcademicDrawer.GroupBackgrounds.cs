using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    private readonly ObservableCollection<GroupBackgroundRow> _groupBackgroundRows = [];
    private bool _groupBackgroundBuildStarting;
    private bool _groupBackgroundPauseRequested;
    private string? _groupBackgroundError;

    private void RefreshGroupBackgroundAvailability()
    {
        var running = _groupBackgroundBuildStarting || _snapshot.IsBuildingGroupBackgrounds;
        BuildGroupBackgroundsButton.IsEnabled = !_busy && !running && _snapshot.Workflow is not null &&
            _snapshot.AllVisibleGroups.Count > 0;
        BuildGroupBackgroundsButton.Content = running ? "正在整理背景…" : "更新群聊背景";
        ClearGeneratedGroupBackgroundsButton.IsEnabled = !_busy && _snapshot.Workflow is not null &&
            (running || _snapshot.GroupBackgrounds.Count > 0);
        PauseGroupBackgroundsButton.Visibility = Visible(running);
        PauseGroupBackgroundsButton.IsEnabled = running && !_groupBackgroundPauseRequested;
        PauseGroupBackgroundsButton.Content = _groupBackgroundPauseRequested ? "正在暂停…" : "暂停阅读";
        GroupBackgroundStatus.Text = _groupBackgroundError ?? _snapshot.GroupBackgroundStatus ??
            (_snapshot.Workflow is null ? "连接 QQ 并打开本机归档后，即可阅读群聊背景。" :
                $"{_snapshot.AllVisibleGroups.Count} 个未隐藏群聊。已有背景从上次成功的位置续读。");
        GroupBackgroundRows.IsEnabled = !_busy;
        if (_page != DrawerPage.GroupBackgrounds) return;
        GroupBackgroundRows.ItemsSource ??= _groupBackgroundRows;
        SynchronizeGroupBackgroundRows(_groupBackgroundRows, _snapshot);
        EmptyGroupBackgrounds.Visibility = Visible(_groupBackgroundRows.Count == 0);
    }

    private async void BuildGroupBackgrounds_OnClick(object sender, RoutedEventArgs args)
    {
        if (_busy || _groupBackgroundBuildStarting || _snapshot.IsBuildingGroupBackgrounds ||
            _snapshot.Workflow is null || _snapshot.AllVisibleGroups.Count == 0) return;
        _groupBackgroundBuildStarting = true;
        _groupBackgroundError = null;
        SetActionError(null);
        RefreshGroupBackgroundAvailability();
        try
        {
            using var monitorTrigger = ModelActivityHub.PushTriggerReason(ModelPlanetKind.Memory, "学业面板更新群聊背景");
            await _source.BuildGroupBackgroundsAsync();
        }
        catch (OperationCanceledException) { /* A pause preserves the source's recorded progress. */ }
        catch (InvalidOperationException error)
        {
            _groupBackgroundError = error.Message;
            SetActionError(_groupBackgroundError);
        }
        catch (Exception)
        {
            _groupBackgroundError = "群聊背景未能更新，已有背景已保留。请查看读取状态后重试。";
            SetActionError(_groupBackgroundError);
        }
        finally
        {
            _groupBackgroundBuildStarting = false;
            Refresh();
        }
    }

    private async void PauseGroupBackgrounds_OnClick(object sender, RoutedEventArgs args)
    {
        if (_groupBackgroundPauseRequested || !(_groupBackgroundBuildStarting || _snapshot.IsBuildingGroupBackgrounds)) return;
        _groupBackgroundPauseRequested = true;
        RefreshGroupBackgroundAvailability();
        try { await _source.PauseGroupBackgroundsAsync(); }
        catch (Exception)
        {
            _groupBackgroundError = "暂时未能暂停阅读，请重试。";
            SetActionError(_groupBackgroundError);
        }
        finally
        {
            _groupBackgroundPauseRequested = false;
            Refresh();
        }
    }

    private async void SaveGroupBackgroundNote_OnClick(object sender, RoutedEventArgs args)
    {
        if (_busy || sender is not FrameworkElement { DataContext: GroupBackgroundRow row } || !row.HasUnsavedNote ||
            !_snapshot.AllVisibleGroups.Any(group => group.Id == row.GroupId)) return;
        var draft = row.Note;
        var note = MemoryDisplayText.Clean(draft).Trim();
        if (note.Length > 4000)
        {
            row.SetNoteError("群背景请控制在 4000 字以内。");
            return;
        }
        if (await RunAsync(() => _source.SaveGroupBackgroundNoteAsync(row.GroupId, note), "群聊背景未能保存，请重试。"))
            row.AcceptSavedNote(note, draft);
        else row.SetNoteError(ActionError.Text);
    }

    private async void ClearGeneratedGroupBackgrounds_OnClick(object sender, RoutedEventArgs args)
    {
        if (_busy || _snapshot.Workflow is null) return;
        _groupBackgroundError = null;
        await RunAsync(() => _source.ClearGeneratedGroupBackgroundsAsync(), "自动整理参考未能清除，请重试。");
    }

    internal static void SynchronizeGroupBackgroundRows(ObservableCollection<GroupBackgroundRow> rows,
        AcademicDrawerSnapshot snapshot)
    {
        // This explicit list is the display boundary. A stored result or note never makes a
        // newly hidden group visible again, even when it was read in an earlier run.
        var groups = snapshot.AllVisibleGroups.DistinctBy(group => group.Id)
            .OrderBy(group => group.Name, StringComparer.CurrentCulture).ThenBy(group => group.Id, StringComparer.Ordinal).ToArray();
        var backgrounds = snapshot.GroupBackgrounds.GroupBy(background => background.GroupId)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(background => background.UpdatedAtUtc).First(), StringComparer.Ordinal);
        var recentContexts = snapshot.RecentGroupContexts.GroupBy(context => context.GroupId)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(context => context.UpdatedAtUtc).First(), StringComparer.Ordinal);
        var official = snapshot.EligibleGroups.Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
        var knowledge = snapshot.KnowledgeCards.Where(card => card.IsInUse && card.GroupId is not null)
            .ToLookup(card => card.GroupId!, StringComparer.Ordinal);
        var previous = rows.ToDictionary(row => row.GroupId, StringComparer.Ordinal);
        var next = groups.Select(group =>
        {
            var background = backgrounds.GetValueOrDefault(group.Id);
            var recent = recentContexts.GetValueOrDefault(group.Id);
            var note = snapshot.GroupBackgroundNotes.GetValueOrDefault(group.Id) ?? "";
            if (!previous.TryGetValue(group.Id, out var row))
                row = new GroupBackgroundRow(group.Id, group.Name, background, note, !official.Contains(group.Id), recent);
            else row.Update(group.Name, background, note, !official.Contains(group.Id), recent);
            row.UpdateKnowledge(knowledge[group.Id], snapshot.KnowledgeMigratedGroups.Contains(group.Id));
            return row;
        }).ToArray();
        ReconcileRows(rows, next, row => row.GroupId, ReferenceEquals);
    }

    internal sealed class GroupBackgroundRow : INotifyPropertyChanged
    {
        private AcademicGroupBackground? _background;
        private AcademicGroupRecentContext? _recentContext;
        private string _savedNote;
        private string _note;
        private string? _noteMessage;
        private bool _isCommunity;

        internal GroupBackgroundRow(string groupId, string groupName, AcademicGroupBackground? background, string note, bool isCommunity,
            AcademicGroupRecentContext? recentContext = null)
        {
            GroupId = groupId;
            GroupName = groupName;
            _background = background;
            _recentContext = recentContext;
            _savedNote = _note = MemoryDisplayText.Clean(note).Trim();
            _isCommunity = isCommunity;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        public string GroupId { get; }
        public string GroupName { get; private set; }
        public bool HasConfirmedBackground => !string.IsNullOrWhiteSpace(_savedNote);
        public string ConfirmedBackground => HasConfirmedBackground ? _savedNote : "尚未确认";
        public string BackgroundEditorLabel => HasConfirmedBackground ? "修改说明" : "补充说明";
        public string Overview => MemoryDisplayText.Clean(_recentContext?.Overview ?? "").Trim();
        public bool HasOverview => !string.IsNullOrWhiteSpace(Overview);
        public GroupRecentUpdateRow[] RecentUpdates => _recentContext?.RecentUpdates
            .Where(update => update.Source.GroupId == GroupId && !string.IsNullOrWhiteSpace(update.Text))
            .OrderByDescending(update => update.Source.SentAtUtc)
            .Select(update => new GroupRecentUpdateRow(MemoryDisplayText.Clean(update.Text).Trim(), update.Source with { GroupName = GroupName },
                update.Quote, update.NeedsReview))
            .Where(update => !string.IsNullOrWhiteSpace(update.Text))
            .DistinctBy(update => update.Text, StringComparer.Ordinal).Take(3).ToArray() ?? [];
        public bool HasRecentUpdates => RecentUpdates.Length > 0;
        public string? RecentUpdatedLabel => _recentContext is { UpdatedAtUtc: var time } && time != default
            ? "更新于 " + TimeLabel(time) : null;
        public bool HasRecentUpdatedLabel => RecentUpdatedLabel is not null && (HasOverview || HasRecentUpdates);
        public bool HasAutomaticReference => _background is not null;
        public string ReferenceSummary => _background is { IsComplete: true } ? Summary : "自动整理尚未完成。";
        public string ReadCountLabel => _background is not { } background ? "尚未统计本机归档" :
            background.LastUpdateNewMessages is { } added
                ? $"累计已整理 {background.ReadMessageCount:N0} 条 · 上次更新新增 {added:N0} 条"
                : background.CoverageStartUtc is not null
                ? $"近一周已读 {background.ReadMessageCount:N0} / {background.ArchivedMessageCount:N0} 条（仅本轮范围）"
                : $"已读 {background.ReadMessageCount:N0} 条 / 本机归档 {background.ArchivedMessageCount:N0} 条";
        public string CompletionLabel => _background is null ? "尚未生成背景" :
            _background.LastUpdateNewMessages is not null ? "已整理新增消息" :
            _background.CoverageStartUtc is not null
                ? _background.IsComplete ? "近一周整理完成" : "近一周整理尚未完成"
                : _background.IsComplete ? "本轮本机归档已读完" : "本机归档尚未读完";
        public string RangeLabel => _background is { CoverageStartUtc: { } start, CoverageEndUtc: { } end }
            ? _background.LastUpdateNewMessages is not null
                ? $"已覆盖范围 · {TimeLabel(start)} — {TimeLabel(end)}"
                : $"本轮范围 · {TimeLabel(start)} — {TimeLabel(end)}（仅近一周）"
            : (_background?.EarliestAtUtc, _background?.LatestAtUtc) switch
        {
            ({ } first, { } last) => $"归档时间 · {TimeLabel(first)} — {TimeLabel(last)}",
            ({ } first, null) => $"最早归档 · {TimeLabel(first)}",
            (null, { } last) => $"最新归档 · {TimeLabel(last)}",
            _ => "归档时间范围尚未记录"
        };
        public string? UpdatedLabel => _background is { UpdatedAtUtc: var time } && time != default
            ? "背景更新于 " + TimeLabel(time) : null;
        public bool HasUpdatedLabel => UpdatedLabel is not null;
        public string ModelLabel => _background?.ModelId is { Length: > 0 } model
            ? "生成模型 · " + (model == "gpt-6-astra" ? "Astra" : model) +
                (_background.ReasoningEffort is { Length: > 0 } effort ? " · " + effort : "") : "";
        public string Summary => _background?.Summary is { } summary && !string.IsNullOrWhiteSpace(summary)
            ? MemoryDisplayText.Clean(summary) : "尚无可展示的背景结论。";
        public string[] Questions => _background?.Questions.Select(MemoryDisplayText.Clean)
            .Where(question => !string.IsNullOrWhiteSpace(question)).Select(question => "• " + question).ToArray() ?? [];
        public bool HasQuestions => _background?.Questions.Length > 0;
        public GroupBackgroundCitationRow[] Citations => _background?.Citations.Select(citation =>
            new GroupBackgroundCitationRow(new(citation.MessageId, GroupId, GroupName, citation.SentAtUtc, IsCommunity: _isCommunity), citation.Quote)).ToArray() ?? [];
        public bool HasCitations => _background?.Citations.Length > 0;
        public string CitationsLabel => $"原文依据 · {_background?.Citations.Length ?? 0} 条";
        public string Note
        {
            get => _note;
            set
            {
                if (_note == value) return;
                _note = value ?? "";
                _noteMessage = null;
                Notify(nameof(Note));
                NotifyNoteState();
            }
        }
        public bool HasUnsavedNote => !string.Equals(_note.Trim(), _savedNote, StringComparison.Ordinal);
        /// <summary>The group's cards in use, read-only here; they are edited in memory management.</summary>
        public string[] Knowledge { get; private set; } = [];
        public bool HasKnowledge => Knowledge.Length > 0;
        /// <summary>
        /// Whether the old note is still in use and editable here. Once the group is taken into cards the note lives on as
        /// a card, edited in memory management, so two places never edit the same text.
        /// </summary>
        public bool ShowsNoteEditor { get; private set; } = true;

        internal void UpdateKnowledge(IEnumerable<AcademicKnowledgeCard> cards, bool migrated = false)
        {
            if (ShowsNoteEditor == migrated)
            {
                ShowsNoteEditor = !migrated;
                Notify(nameof(ShowsNoteEditor));
            }
            var lines = cards.OrderBy(card => card.IsUsers ? 0 : 1).ThenByDescending(card => card.LastSeenUtc)
                .ThenBy(card => card.Id, StringComparer.Ordinal)
                .Select(card => KnowledgeCardsView.KindLabel(card.Kind) + " · " + MemoryDisplayText.Clean(card.Text).Trim()).ToArray();
            if (lines.SequenceEqual(Knowledge, StringComparer.Ordinal)) return;
            Knowledge = lines;
            Notify(nameof(Knowledge));
            Notify(nameof(HasKnowledge));
        }
        public string NoteStatus => _noteMessage ?? (HasUnsavedNote ? "尚未保存" : _savedNote.Length > 0 ? "已保存" : "");

        internal void Update(string groupName, AcademicGroupBackground? background, string savedNote, bool isCommunity,
            AcademicGroupRecentContext? recentContext = null)
        {
            savedNote = MemoryDisplayText.Clean(savedNote).Trim();
            var changed = GroupName != groupName || _isCommunity != isCommunity || !SameBackground(_background, background);
            var recentChanged = GroupName != groupName || !SameRecentContext(_recentContext, recentContext);
            GroupName = groupName;
            _isCommunity = isCommunity;
            _background = background;
            _recentContext = recentContext;
            if (recentChanged)
                foreach (var name in new[] { nameof(Overview), nameof(HasOverview), nameof(RecentUpdates), nameof(HasRecentUpdates),
                    nameof(RecentUpdatedLabel), nameof(HasRecentUpdatedLabel) }) Notify(name);
            if (changed)
                foreach (var name in new[] { nameof(GroupName), nameof(ReadCountLabel), nameof(CompletionLabel), nameof(RangeLabel),
                    nameof(UpdatedLabel), nameof(HasUpdatedLabel), nameof(Summary), nameof(Questions), nameof(HasQuestions),
                    nameof(Citations), nameof(HasCitations), nameof(CitationsLabel), nameof(HasAutomaticReference), nameof(ReferenceSummary), nameof(ModelLabel) }) Notify(name);
            if (_savedNote == savedNote) return;
            var editing = HasUnsavedNote;
            _savedNote = savedNote;
            if (!editing)
            {
                _note = savedNote;
                Notify(nameof(Note));
            }
            _noteMessage = null;
            NotifyNoteState();
        }

        internal void AcceptSavedNote(string submitted, string? original = null)
        {
            var unchanged = string.Equals(_note.Trim(), (original ?? submitted).Trim(), StringComparison.Ordinal);
            _savedNote = submitted;
            if (unchanged) { _note = submitted; Notify(nameof(Note)); }
            _noteMessage = HasUnsavedNote ? null : "已保存";
            NotifyNoteState();
        }

        internal void SetNoteError(string message) { _noteMessage = message; Notify(nameof(NoteStatus)); }
        private void NotifyNoteState()
        {
            Notify(nameof(HasUnsavedNote)); Notify(nameof(NoteStatus));
            Notify(nameof(HasConfirmedBackground)); Notify(nameof(ConfirmedBackground)); Notify(nameof(BackgroundEditorLabel));
        }
        private void Notify(string property) => PropertyChanged?.Invoke(this, new(property));
        private static string TimeLabel(DateTimeOffset time) => BeijingTime.Of(time).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        private static bool SameRecentContext(AcademicGroupRecentContext? first, AcademicGroupRecentContext? second) =>
            first is null ? second is null : second is not null && first.GroupId == second.GroupId && first.Overview == second.Overview &&
            first.UpdatedAtUtc == second.UpdatedAtUtc && first.RecentUpdates.SequenceEqual(second.RecentUpdates);
        private static bool SameBackground(AcademicGroupBackground? first, AcademicGroupBackground? second) =>
            first is null ? second is null : second is not null && first.GroupId == second.GroupId && first.GroupName == second.GroupName &&
            first.Summary == second.Summary && first.ArchivedMessageCount == second.ArchivedMessageCount &&
            first.ReadMessageCount == second.ReadMessageCount && first.EarliestAtUtc == second.EarliestAtUtc &&
            first.LatestAtUtc == second.LatestAtUtc && first.UpdatedAtUtc == second.UpdatedAtUtc && first.IsComplete == second.IsComplete &&
            first.ModelId == second.ModelId && first.ReasoningEffort == second.ReasoningEffort && first.RunId == second.RunId &&
            first.CoverageStartUtc == second.CoverageStartUtc && first.CoverageEndUtc == second.CoverageEndUtc &&
            first.LastUpdateNewMessages == second.LastUpdateNewMessages && first.LastUpdateContextMessages == second.LastUpdateContextMessages &&
            first.Questions.SequenceEqual(second.Questions) && first.Citations.SequenceEqual(second.Citations);
    }

    internal sealed record GroupRecentUpdateRow(string Text, AcademicSource Source, string Quote, bool NeedsReview)
    {
        public string DateLabel => BeijingTime.Of(Source.SentAtUtc).ToString("MM-dd", CultureInfo.InvariantCulture);
        public string DetailLabel => NeedsReview ? "查看依据 · 有待核实" : "查看依据";
        public GroupBackgroundCitationRow Citation => new(Source, Quote);
    }

    internal sealed record GroupBackgroundCitationRow(AcademicSource Source, string OriginalQuote)
    {
        public string Quote => MemoryDisplayText.Clean(OriginalQuote);
        public string Label => BeijingTime.DateTimeWithWeekday(Source.SentAtUtc) + " · 查看原文";
    }
}
