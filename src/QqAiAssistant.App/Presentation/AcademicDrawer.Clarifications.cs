using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    private readonly ObservableCollection<ClarificationRow> _clarificationRows = [];
    private readonly Dictionary<string, ClarificationRow> _clarificationEditors = new(StringComparer.Ordinal);
    private bool _showProcessedClarifications;

    private void PendingConfirmations_OnClick(object sender, RoutedEventArgs args) => SelectClarificationFilter(processed: false);

    private void ClarificationHistory_OnClick(object sender, RoutedEventArgs args) => SelectClarificationFilter(processed: true);

    private void SelectClarificationFilter(bool processed)
    {
        var changed = _showProcessedClarifications != processed;
        _showProcessedClarifications = processed;
        ApplySnapshot(_snapshot);
        if (changed)
        {
            ItemList.ApplyTemplate();
            if (ItemList.Template.FindName("PART_ScrollViewer", ItemList) is ScrollViewer scroll) scroll.ScrollToTop();
        }
    }

    private async void SaveClarificationAnswer_OnClick(object sender, RoutedEventArgs args)
    {
        if (_busy || sender is not FrameworkElement { DataContext: ClarificationRow row } || !row.CanSaveAnswer ||
            !VisibleClarifications(_snapshot).Any(question => question.Id == row.Id)) return;
        await SaveClarificationAnswerAsync(row, row.Answer);
    }

    private async Task SaveClarificationAnswerAsync(ClarificationRow row, string submitted)
    {
        var draft = row.Answer;
        var answer = MemoryDisplayText.Clean(submitted).Trim();
        if (answer.Length == 0) { row.SetAnswerError("请填写对这件事的回答。"); return; }
        if (answer.Length > 4000)
        {
            row.SetAnswerError("回答请控制在 4000 字以内。");
            return;
        }
        row.SetAnswerError("正在保存…");
        if (await RunAsync(() => _source.AnswerClarificationAsync(row.Id, answer), "回答未能保存，请重试。"))
            row.AcceptSavedAnswer(answer, draft);
        else row.SetAnswerError(ActionError.Text);
    }

    private void SelectClarificationOption_OnClick(object sender, RoutedEventArgs args)
    {
        if (_busy || sender is not FrameworkElement { DataContext: string option, Tag: ClarificationRow row } ||
            !VisibleClarifications(_snapshot).Any(question => question.Id == row.Id)) return;
        row.SelectOption(option);
    }

    private async void DismissClarification_OnClick(object sender, RoutedEventArgs args)
    {
        if (_busy || sender is not FrameworkElement { DataContext: ClarificationRow row } || !row.CanDismiss ||
            !VisibleClarifications(_snapshot).Any(question => question.Id == row.Id)) return;
        await RunAsync(() => _source.DismissClarificationAsync(row.Id), "暂未能收起这个问题，请重试。");
    }

    internal static AcademicClarificationQuestion[] VisibleClarifications(AcademicDrawerSnapshot snapshot)
    {
        var allowed = snapshot.AllVisibleGroups.Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
        return snapshot.Clarifications.Where(question => allowed.Contains(question.Source.GroupId))
            .GroupBy(question => question.Id, StringComparer.Ordinal)
            .Select(group => AcademicWorkflowStore.VisibleClarification(
                group.OrderByDescending(question => question.UpdatedAtUtc).First(), allowed)).ToArray();
    }

    internal static void SynchronizeClarificationRows(ObservableCollection<ClarificationRow> rows,
        IDictionary<string, ClarificationRow> editors, AcademicDrawerSnapshot snapshot, bool processed,
        IReadOnlyDictionary<string, string>? inlineOwners = null)
    {
        var visible = VisibleClarifications(snapshot);
        var visibleIds = visible.Select(question => question.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in editors.Keys.Where(id => !visibleIds.Contains(id)).ToArray()) editors.Remove(stale);
        var groups = snapshot.AllVisibleGroups.GroupBy(group => group.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.Ordinal);
        foreach (var question in visible)
        {
            var current = question with { Source = question.Source with { GroupName = groups[question.Source.GroupId] } };
            if (editors.TryGetValue(question.Id, out var row)) row.Update(current);
            else editors.Add(question.Id, new ClarificationRow(current));
        }
        var selected = visible.Where(question => processed
            ? question.Status != AcademicClarificationStatus.Pending
            : question.Status == AcademicClarificationStatus.Pending && inlineOwners?.ContainsKey(question.Id) != true);
        var ordered = processed
            ? selected.OrderByDescending(question => question.Source.SentAtUtc).ThenByDescending(question => question.UpdatedAtUtc)
            : selected.OrderByDescending(question => question.Reminders.LastOrDefault()?.Source.SentAtUtc ?? question.Source.SentAtUtc)
                .ThenByDescending(question => question.CreatedAtUtc);
        var next = ordered.ThenBy(question => question.Id, StringComparer.Ordinal).Select(question => editors[question.Id]).ToArray();
        ReconcileRows(rows, next, row => row.Id, ReferenceEquals);
    }

    internal sealed partial class ClarificationRow : INotifyPropertyChanged
    {
        private AcademicClarificationQuestion _question;
        private string _answer;
        private string _savedAnswer;
        private string? _answerMessage;

        internal ClarificationRow(AcademicClarificationQuestion question)
        {
            _question = question;
            _savedAnswer = _answer = MemoryDisplayText.Clean(question.Answer ?? "").Trim();
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        public string Id => _question.Id;
        public string Question => MemoryDisplayText.Clean(_question.Question);
        public string Reason => MemoryDisplayText.Clean(_question.Reason);
        public bool HasReason => !string.IsNullOrWhiteSpace(Reason);
        public IReadOnlyList<string> Options => (_question.Options ?? []).Select(MemoryDisplayText.Clean)
            .Where(option => !string.IsNullOrWhiteSpace(option)).Distinct(StringComparer.Ordinal).ToArray();
        public bool HasOptions => Options.Count > 0;
        public string AnswerPrompt => HasOptions ? "可选一句，也可以自己写。回答只用于这件事。" : "回答只用于这件事。";
        private AcademicClarificationReminder? Reminder => _question.Reminders.LastOrDefault();
        public bool HasReminder => Reminder is not null;
        public string ReminderDescription => Reminder is { } reminder
            ? "重新提醒 · " + MemoryDisplayText.Clean(reminder.Reason) + "\n「" +
                LinkDisplayFormatter.ReplaceRawUrlsWithCompactLabels(MemoryDisplayText.Clean(reminder.Quote)) + "」" : "";
        public string ReminderSourceLabel => Reminder is { } reminder
            ? "查看新通知 · " + MemoryDisplayText.Clean(reminder.Source.GroupName) : "";
        internal AcademicSource? CurrentReminderSource(AcademicDrawerSnapshot snapshot) => CurrentReminder(snapshot)?.Source;

        internal AcademicClarificationReminder? CurrentReminder(AcademicDrawerSnapshot snapshot)
        {
            var current = VisibleClarifications(snapshot).FirstOrDefault(question => question.Id == Id);
            return Reminder is { } displayed && current?.Reminders.LastOrDefault() == displayed ? displayed : null;
        }
        public AcademicSource Source => _question.Source;
        public string SourceLabel => "来源群 · " + Source.GroupName;
        public string Quote => MemoryDisplayText.Clean(_question.Quote);
        public string QuoteDisplay => LinkDisplayFormatter.ReplaceRawUrlsWithCompactLabels(Quote);
        public bool HasQuote => !string.IsNullOrWhiteSpace(Quote);
        public string StatusLabel => _question.Status switch
        {
            AcademicClarificationStatus.Answered => "已回答",
            AcademicClarificationStatus.Dismissed => "已暂不回答",
            AcademicClarificationStatus.Resolved => "已无需回答",
            _ => ""
        };
        public bool IsProcessed => _question.Status != AcademicClarificationStatus.Pending;
        public bool CanDismiss => _question.Status == AcademicClarificationStatus.Pending;
        public string SaveAnswerLabel => _question.Status == AcademicClarificationStatus.Answered ? "更新回答" : "保存回答";
        public string Answer
        {
            get => _answer;
            set
            {
                if (_answer == value) return;
                _answer = value ?? "";
                _answerMessage = null;
                Notify(nameof(Answer));
                NotifyAnswerState();
            }
        }
        public bool HasUnsavedAnswer => !string.Equals(_answer.Trim(), _savedAnswer, StringComparison.Ordinal);
        public bool CanSaveAnswer => !string.IsNullOrWhiteSpace(_answer) &&
            (HasUnsavedAnswer || _question.Status != AcademicClarificationStatus.Answered);
        public string AnswerStatus => _answerMessage ?? (HasUnsavedAnswer ? "尚未保存" : "");

        internal void SelectOption(string option)
        {
            if (Options.Contains(option, StringComparer.Ordinal)) Answer = option;
        }

        internal void Update(AcademicClarificationQuestion question)
        {
            // Compare the contents of arrays re-read on each snapshot.
            if (question.Options is null) question = question with { Options = [] };
            if (_question == question || (_question.Options ?? []).SequenceEqual(question.Options) &&
                _question.Reminders.SequenceEqual(question.Reminders) &&
                _question with { Options = question.Options, Reminders = question.Reminders } == question) return;
            var editing = HasUnsavedAnswer;
            _question = question;
            _savedAnswer = MemoryDisplayText.Clean(question.Answer ?? "").Trim();
            if (!editing) { _answer = _savedAnswer; Notify(nameof(Answer)); }
            _answerMessage = null;
            foreach (var property in new[] { nameof(Question), nameof(Reason), nameof(HasReason), nameof(Source), nameof(SourceLabel),
                nameof(Quote), nameof(QuoteDisplay), nameof(HasQuote), nameof(StatusLabel), nameof(IsProcessed), nameof(CanDismiss), nameof(SaveAnswerLabel),
                nameof(Options), nameof(HasOptions), nameof(AnswerPrompt), nameof(HasReminder), nameof(ReminderDescription),
                nameof(ReminderSourceLabel), nameof(CardTone), nameof(CardToneKey), nameof(IsDarkCardHeader),
                nameof(CardLeftTitle), nameof(CardLeftSub), nameof(CardKindLabel), nameof(CardMessageTimeLabel),
                nameof(InlineQuestion), nameof(InlineChoices), nameof(HasInlineChoices), nameof(UsesShortInlineChoices),
                nameof(HasInlineFreeText), nameof(InlineSavedAnswer) }) Notify(property);
            NotifyAnswerState();
        }

        internal void AcceptSavedAnswer(string submitted, string? original = null)
        {
            var unchanged = string.Equals(_answer.Trim(), (original ?? submitted).Trim(), StringComparison.Ordinal);
            _savedAnswer = submitted;
            if (unchanged) { _answer = submitted; Notify(nameof(Answer)); }
            _answerMessage = HasUnsavedAnswer ? null : "已保存";
            NotifyAnswerState();
        }

        internal void SetAnswerError(string message)
        {
            _answerMessage = message;
            Notify(nameof(AnswerStatus));
            Notify(nameof(HasInlineAnswerStatus));
        }
        private void NotifyAnswerState()
        {
            Notify(nameof(HasUnsavedAnswer)); Notify(nameof(CanSaveAnswer)); Notify(nameof(AnswerStatus));
            Notify(nameof(HasInlineAnswerStatus));
        }
        private void Notify(string property) => PropertyChanged?.Invoke(this, new(property));
    }
}
