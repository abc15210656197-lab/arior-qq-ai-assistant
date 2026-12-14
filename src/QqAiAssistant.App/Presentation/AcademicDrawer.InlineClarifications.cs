using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    private AcademicDrawerSnapshot? _inlineClarificationsSnapshot;
    private Dictionary<string, string> _inlineClarificationOwners = new(StringComparer.Ordinal);
    private ILookup<string, string>? _inlineClarificationsByOwner;

    private void RefreshInlineClarificationOwners(AcademicDrawerSnapshot snapshot)
    {
        if (ReferenceEquals(_inlineClarificationsSnapshot, snapshot)) return;
        _inlineClarificationsSnapshot = snapshot;
        var (official, community) = RelatedGroups(snapshot);
        var items = (snapshot.Workflow?.Items ?? []).Where(item => CanNavigateRelatedItem(snapshot, item)).ToArray();
        _inlineClarificationOwners = FindClarificationOwners(items, VisibleClarifications(snapshot), official, community);
        _inlineClarificationsByOwner = _inlineClarificationOwners.ToLookup(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);
    }

    private void ApplyInlineClarifications()
    {
        if (_inlineClarificationsByOwner is not { } byOwner) return;
        foreach (var row in _rows.OfType<AcademicDrawerRow>())
        {
            if (!byOwner.Contains(row.PersistedItemId))
            {
                if (row.Links.HasInlineClarifications) row.Links.SetInlineClarifications([]);
                continue;
            }
            var questions = byOwner[row.PersistedItemId].Select(id => _clarificationEditors[id])
                .OrderByDescending(question => question.Source.SentAtUtc).ThenBy(question => question.Id, StringComparer.Ordinal);
            row.Links.SetInlineClarifications(questions.ToArray());
        }
    }

    private async void SaveInlineChoice_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: InlineClarificationChoice choice, Tag: ClarificationRow question } button &&
            InlineClarificationOwner(button) is { } owner)
            await SaveInlineClarificationAsync(owner, question, choice);
    }

    private async void SaveInlineText_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ClarificationRow question } button && InlineClarificationOwner(button) is { } owner)
            await SaveInlineClarificationAsync(owner, question, null);
    }

    private static AcademicDrawerRow? InlineClarificationOwner(Button button)
    {
        for (var parent = VisualTreeHelper.GetParent(button); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is AcademicCardHaloSurface { DataContext: AcademicDrawerRow row }) return row;
        return null;
    }

    private async Task SaveInlineClarificationAsync(AcademicDrawerRow owner, ClarificationRow row, InlineClarificationChoice? choice)
    {
        if (_detached || _busy || !owner.CanChangeActivity || !_rows.Contains(owner) ||
            _inlineClarificationOwners.GetValueOrDefault(row.Id) != owner.PersistedItemId ||
            !_clarificationEditors.TryGetValue(row.Id, out var current) || !ReferenceEquals(current, row) ||
            VisibleClarifications(_snapshot).All(question => question.Id != row.Id || question.Status != AcademicClarificationStatus.Pending)) return;

        if (choice is not null ? !row.InlineChoices.Contains(choice) : !row.HasInlineFreeText || !row.CanSaveAnswer) return;
        await SaveClarificationAnswerAsync(row, choice?.Answer ?? row.Answer);
    }

    internal sealed record InlineClarificationChoice(string Label, string Answer);

    internal sealed partial class ClarificationRow
    {
        private const string SaveInstruction = "选择一句写入记忆";
        private static readonly (string Affirmative, string[] Negatives)[] BinaryAnswerPrefixes =
        [
            ("是", ["不是"]),
            ("参加", ["不参加", "没有参加", "没参加"]),
            ("参与", ["不参与", "没有参与"]),
            ("选修", ["不选修", "没有选修", "没选修", "未选修"]),
            ("提交", ["没有提交", "没提交", "未提交", "尚未提交"]),
            ("交", ["没有交", "没交", "未交", "尚未交"]),
            ("有", ["没有"]),
            ("已经", ["还没有", "尚未", "还未", "没有", "未"]),
            ("已", ["尚未", "还未", "未", "没有", "没"]),
            ("会", ["不会"]),
            ("愿意", ["不愿意"]),
            ("打算", ["不打算"])
        ];
        private static readonly string[] UncertainAnswerPrefixes =
            ["我还不能确认", "我还不能确定", "我还不确定", "我暂不能确认", "我暂时无法确认", "我目前无法确认"];
        private static readonly string[] NegatedPredicates = ["不", "没", "未", "无", "非", "从不", "从未", "尚未", "还没", "还未"];
        private static readonly string[] TimePhrases =
            ["本学期", "这学期", "上一学期", "上学期", "下学期", "本学年", "这学年", "本期", "这期", "本次", "这次", "本周", "这周", "今天", "目前", "现在", "今年"];

        private string ShortQuestion
        {
            get
            {
                var question = Question.Trim();
                var statement = question.TrimEnd('。', '！', '!', ' ');
                if (statement.EndsWith(SaveInstruction, StringComparison.Ordinal))
                    question = statement[..^SaveInstruction.Length].TrimEnd().TrimEnd('。', '，', ',', '；', ';');
                if (question.StartsWith("请确认", StringComparison.Ordinal)) question = question[3..].TrimStart('：', ':', ' ');
                return question;
            }
        }

        public string InlineQuestion
        {
            get
            {
                var question = ShortQuestion;
                var (time, predicate) = SplitTimePhrase(question.StartsWith('你') ? question[1..] : question);
                return predicate.StartsWith("是否", StringComparison.Ordinal)
                    ? "你" + time + predicate[2..].TrimEnd('？', '?', '。', '吗') + "吗？" : question;
            }
        }

        public IReadOnlyList<InlineClarificationChoice> InlineChoices
        {
            get
            {
                var options = Options;
                if (TryGetBinaryAnswers(options, out var yes, out var no)) return [new("是", yes), new("不是", no)];
                return options.Select(answer => new InlineClarificationChoice(answer, answer)).ToArray();
            }
        }

        public bool HasInlineChoices => !IsProcessed && HasOptions;
        public bool UsesShortInlineChoices => TryGetBinaryAnswers(Options, out _, out _);
        public bool HasInlineFreeText => !IsProcessed && !HasOptions;
        public bool HasInlineAnswerStatus => !IsProcessed && AnswerStatus.Length > 0;
        public string InlineSavedAnswer => IsProcessed ? (_savedAnswer.Length > 0 ? "已保存：" + _savedAnswer : StatusLabel) : "";

        private bool TryGetBinaryAnswers(IReadOnlyList<string> options, out string yes, out string no)
        {
            yes = no = "";
            var predicate = PositiveYesNoQuestionPredicate();
            if (predicate is null || options.Count is < 2 or > 3) return false;
            var definitive = options.Where(option => !IsUncertainAbout(option, predicate)).ToArray();
            if (definitive.Length != 2) return false;
            foreach (var candidate in definitive)
            {
                var affirmative = TrimAnswerEnd(candidate);
                if (!affirmative.StartsWith('我') || ComparablePredicate(affirmative[1..]) != ComparablePredicate(predicate)) continue;
                var (time, proposition) = SplitTimePhrase(affirmative[1..]);
                foreach (var (prefix, negatives) in BinaryAnswerPrefixes)
                {
                    if (!proposition.StartsWith(prefix, StringComparison.Ordinal) || proposition.Length == prefix.Length) continue;
                    var subject = proposition[prefix.Length..];
                    if (prefix is "交" or "提交" && subject.StartsWith('了')) subject = subject[1..];
                    if (subject.Length == 0) continue;
                    if (NegatedPredicates.Any(negation => subject.StartsWith(negation, StringComparison.Ordinal))) continue;
                    var opposite = definitive.FirstOrDefault(option => negatives.Any(negative => TrimAnswerEnd(option) == "我" + time + negative + subject));
                    if (opposite is null) continue;
                    yes = candidate;
                    no = opposite;
                    return true;
                }
            }
            return false;

            static string TrimAnswerEnd(string answer) => answer.TrimEnd('。', '！', '!', ' ');
        }

        private string? PositiveYesNoQuestionPredicate()
        {
            var text = ShortQuestion.TrimEnd('？', '?', '。', ' ');
            if (text.StartsWith('你')) text = text[1..];
            var (time, phrase) = SplitTimePhrase(text);
            var predicate = phrase.StartsWith("是否", StringComparison.Ordinal) || phrase.StartsWith("是不是", StringComparison.Ordinal)
                ? phrase[2..] : phrase.EndsWith('吗') ? phrase[..^1] : "";
            var (_, normalized) = SplitTimePhrase(ComparablePredicate(time + predicate));
            return normalized.Length > 0 && !NegatedPredicates.Any(negation => normalized.StartsWith(negation, StringComparison.Ordinal))
                ? time + predicate : null;
        }

        private static bool IsUncertainAbout(string option, string predicate)
        {
            var prefix = UncertainAnswerPrefixes.FirstOrDefault(value => option.StartsWith(value, StringComparison.Ordinal));
            if (prefix is null) return false;
            var remaining = option[prefix.Length..].TrimStart('：', ':', ' ').TrimEnd('。', '！', '!', ' ');
            if (remaining.StartsWith('我')) remaining = remaining[1..];
            if (remaining.StartsWith("自己", StringComparison.Ordinal)) remaining = remaining[2..];
            var (time, phrase) = SplitTimePhrase(remaining);
            if (phrase.StartsWith("是否", StringComparison.Ordinal) || phrase.StartsWith("是不是", StringComparison.Ordinal)) phrase = phrase[2..];
            return remaining.Length == 0 || ComparablePredicate(time + phrase) == ComparablePredicate(predicate);
        }

        private static string ComparablePredicate(string text)
        {
            var (time, predicate) = SplitTimePhrase(text);
            if (predicate.StartsWith("已经", StringComparison.Ordinal)) predicate = predicate[2..];
            else if (predicate.StartsWith('已')) predicate = predicate[1..];
            if (predicate.StartsWith("交了", StringComparison.Ordinal)) predicate = "交" + predicate[2..];
            else if (predicate.StartsWith("提交了", StringComparison.Ordinal)) predicate = "提交" + predicate[3..];
            return time + predicate.TrimEnd('了');
        }

        private static (string Time, string Predicate) SplitTimePhrase(string text)
        {
            var time = TimePhrases.FirstOrDefault(phrase => text.StartsWith(phrase, StringComparison.Ordinal)) ?? "";
            return (time, text[time.Length..]);
        }
    }
}
