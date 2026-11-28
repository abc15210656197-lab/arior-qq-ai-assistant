using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using static QqAiAssistant.App.Presentation.AcademicDrawer;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicEventThreadPage : UserControl
{
    private const int MaxProgressColumns = 4;
    private ActivityThreadView? _model;
    private DispatcherOperation? _pendingAnchor;

    public AcademicEventThreadPage() => InitializeComponent();

    public event RoutedEventHandler? CloseRequested;

    internal void Show(AcademicDrawer owner, ActivityThreadView model)
    {
        if (ReferenceEquals(_model, model)) return;
        var previous = _model;
        var sameRoute = previous is not null &&
            previous.AnchorItemId == model.AnchorItemId && previous.AnchorVersionKey == model.AnchorVersionKey;
        _model = model;
        DataContext = model;
        ThreadTitle.Text = model.Title;
        var primary = model.Cards.FirstOrDefault();
        CurrentCard.ContentTemplate = primary is null ? null : owner.ActivityThreadCardTemplate;
        CurrentCard.Content = primary?.Current;
        AdditionalEvidence.ItemsSource = primary?.AdditionalEvidence.Select(message => new ThreadSource(message)).ToArray();
        RelatedCards.ItemsSource = model.Cards.Skip(1).Select(card => new ThreadTrack(card.Current,
            owner.ActivityThreadCardTemplate, card.AdditionalEvidence.Select(message => new ThreadSource(message)).ToArray())).ToArray();
        RelatedQuestions.ItemsSource = model.Questions.Select(question =>
            new ThreadQuestion(question.Question, new(question.Evidence))).ToArray();
        RefreshProgress();

        if (sameRoute)
        {
            var anchorAppeared = !HasAnchor(previous!) && HasAnchor(model);
            if (_pendingAnchor is not null || previous!.Id == model.Id && !anchorAppeared) return;
        }
        else
        {
            ThreadScroll.ScrollToTop();
            _pendingAnchor?.Abort();
        }
        _pendingAnchor = Dispatcher.InvokeAsync(() => ShowAnchor(focusBack: !sameRoute), DispatcherPriority.Loaded);
    }

    internal void Clear()
    {
        _pendingAnchor?.Abort();
        _pendingAnchor = null;
        _model = null;
        DataContext = null;
        ThreadTitle.Text = "";
        CurrentCard.Content = null;
        CurrentCard.ContentTemplate = null;
        ProgressSteps.ItemsSource = null;
        ProgressSteps.Tag = 1;
        AdditionalEvidence.ItemsSource = null;
        RelatedCards.ItemsSource = null;
        RelatedQuestions.ItemsSource = null;
        ThreadScroll.ScrollToTop();
    }

    private static bool HasAnchor(ActivityThreadView model) =>
        model.Cards.Any(card => card.Current.Item.Id == model.AnchorItemId &&
            (model.AnchorVersionKey is null || card.Current.CardVersions.Any(version => version.Key == model.AnchorVersionKey)));

    private void ShowAnchor(bool focusBack)
    {
        _pendingAnchor = null;
        if (_model is not { } model || !IsVisible) return;
        if (focusBack) BackButton.Focus();
        if (CurrentCard.Content is AcademicDrawerRow primary && primary.Item.Id == model.AnchorItemId)
        {
            ScrollTo(FindVersion(CurrentCard, primary, model.AnchorVersionKey));
            return;
        }

        var related = RelatedCards.Items.OfType<ThreadTrack>().FirstOrDefault(track => track.Current.Item.Id == model.AnchorItemId);
        if (related is null ||
            RelatedCards.ItemContainerGenerator.ContainerFromItem(related) is not ContentPresenter container)
            return;
        ScrollTo(FindVersion(container, related.Current, model.AnchorVersionKey) ?? container);
    }

    private static FrameworkElement? FindVersion(DependencyObject card, AcademicDrawerRow row, string? key)
    {
        if (key is null || key == row.LatestVersion?.Key) return null;
        return FindActivityHistory(card, row)?.FindVersion(key);
    }

    private void ScrollTo(FrameworkElement? entry)
    {
        if (entry is not null)
            ThreadScroll.ScrollToVerticalOffset(entry.TranslatePoint(new Point(), ThreadContent).Y);
    }

    internal void RefreshProgress()
    {
        var current = _model?.Cards.FirstOrDefault()?.Current;
        IReadOnlyList<ProgressStep> steps = current is null ? [] : BuildProgress(current.Item, DateTimeOffset.UtcNow, current.EvidenceNumbers);
        if (ProgressSteps.ItemsSource is not IReadOnlyList<ProgressStep> previous || !previous.SequenceEqual(steps))
        {
            ProgressSteps.Tag = Math.Clamp(steps.Count, 1, MaxProgressColumns);
            ProgressSteps.ItemsSource = steps;
        }
    }

    internal static IReadOnlyList<ProgressStep> BuildProgress(AcademicItem item, DateTimeOffset instant,
        AcademicEvidenceSourceNumbers? sourceNumbers = null)
    {
        var value = item.Value;
        var registration = value.Registration;
        var role = value.DateRole ?? (value.Kind == AcademicItemKind.Task ? AcademicDateRole.Deadline : AcademicDateRole.Start);
        var now = BeijingTime.Of(instant);
        var milestones = new List<Milestone>();
        var published = item.Sources.Where(source => source.SentAtUtc != default).MinBy(source => source.SentAtUtc);
        if (published is not null)
        {
            var original = value.SubjectEvidence is { } subject && AcademicEvidenceSourceNumbers.Key(subject.Source) ==
                AcademicEvidenceSourceNumbers.Key(published) ? subject : new AcademicScheduleEvidence(published, "");
            milestones.Add(new(registration is null ? "通知发布" : "报名通知", BeijingTime.Of(published.SentAtUtc),
                ShowTime: true, Evidence: original));
        }

        if (item.Status == AcademicItemStatus.Cancelled || value.Change == AcademicChange.Cancel)
        {
            milestones.Add(new("已取消", now, ShowTime: false, ShowDate: false));
        }
        else
        {
            if (value.HasSingleDayCalendarSchedule && value.Date is { } date)
            {
                if (value.Kind == AcademicItemKind.Task && role == AcademicDateRole.Deadline)
                    milestones.Add(At(registration is null ? "截止" : "报名截止", date, value.Time, AcademicClockTime.EndOfDay,
                        value.ScheduleEvidence));
                else if (value.Kind == AcademicItemKind.Event && registration?.GetSessions().Count is not > 0 &&
                         role is AcademicDateRole.Start or AcademicDateRole.ExamStartCutoff)
                    milestones.Add(At(role == AcademicDateRole.ExamStartCutoff ? "考试开始" : "活动开始", date, value.Time,
                        TimeOnly.MinValue, value.ScheduleEvidence));
            }
            var firstSession = registration?.GetSessions().Where(session => session.Date != default)
                .OrderBy(session => session.Date).ThenBy(session => session.Time).FirstOrDefault();
            if (firstSession is not null)
                milestones.Add(At("活动开始", firstSession.Date, firstSession.Time, TimeOnly.MinValue, firstSession.Evidence));

            if (!item.IsManual && item.Timetable is null && value.LayeredText is { KeyDates.IsDefaultOrEmpty: false } layered)
                foreach (var keyDate in layered.KeyDates.DistinctBy(entry => (entry.Label, entry.Date)))
                    milestones.Add(At(keyDate.Label, keyDate.Date, null, TimeOnly.MinValue, keyDate.Evidence));
        }

        var ordered = milestones.OrderBy(step => step.At).ToArray();
        var current = Array.FindIndex(ordered, step => !HasPassed(step));
        if (current < 0) current = ordered.Length - 1;
        return ordered.Select((step, index) => new ProgressStep(step.Label, DateLabel(step, now.Year),
            IsPast: HasPassed(step), IsCurrent: index == current, ConnectsFromPrevious: index % MaxProgressColumns > 0,
            ConnectsToNext: index + 1 < ordered.Length && (index + 1) % MaxProgressColumns != 0,
            step.Evidence, sourceNumbers?.LabelFor(step.Evidence?.Source))).ToArray();

        bool HasPassed(Milestone step) => step.ShowTime ? step.At < now : step.At.Date < now.Date;

        static Milestone At(string label, DateOnly date, TimeOnly? time, TimeOnly fallback, AcademicScheduleEvidence? evidence) =>
            new(label, new DateTimeOffset(date.ToDateTime(time ?? fallback), BeijingTime.Offset), time is not null, Evidence: evidence);

        static string DateLabel(Milestone step, int year)
        {
            if (!step.ShowDate) return "";
            var day = step.At.Year == year ? "MM-dd" : "yyyy-MM-dd";
            return step.At.ToString(step.ShowTime ? day + " HH:mm" : day, CultureInfo.InvariantCulture);
        }
    }

    private void Back_OnClick(object sender, RoutedEventArgs args) => CloseRequested?.Invoke(this, args);

    private sealed record Milestone(string Label, DateTimeOffset At, bool ShowTime, bool ShowDate = true,
        AcademicScheduleEvidence? Evidence = null);

    internal sealed record ProgressStep(string Label, string DateLabel, bool IsPast, bool IsCurrent,
        bool ConnectsFromPrevious, bool ConnectsToNext, AcademicScheduleEvidence? Evidence, string? EvidenceNumber)
    {
        public string AccessibleLabel => $"{(IsCurrent ? "现在 · " : "")}{Label} {DateLabel}".TrimEnd();
        public AcademicEvidenceBadgeEntry? EvidenceBadge => Evidence is { } evidence && EvidenceNumber is { } number
            ? new(number, Label, [new(number, evidence.Source, evidence.Quote, Material: evidence.LinkedMaterial)])
            : null;
    }

    private sealed record ThreadTrack(AcademicDrawerRow Current, DataTemplate CardTemplate, IReadOnlyList<ThreadSource> AdditionalEvidence);

    private sealed record ThreadSource(RelatedMessage Message)
    {
        public string? Summary => Message.Summary;
        public AcademicEvidenceBadgeEntry Original => AcademicEvidenceBadgeEntry.Related(Message.Heading, Message.Original.Source,
            Message.Quote ?? Message.Original.RawQuote);
        public string SourceLabel => string.Join(" · ", new[] { Message.SentAtLabel, Message.SourceLabel }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    private sealed record ThreadQuestion(AcademicClarificationQuestion Question, ThreadSource Source)
    {
        public AcademicCardTone Tone => Question.Source.IsCommunity ? AcademicCardTone.Community : AcademicCardTone.Official;
        public string? Answer => string.IsNullOrWhiteSpace(Question.Answer) ? null : "答复 · " + Question.Answer;
    }
}
