using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using static QqAiAssistant.App.Presentation.AcademicDrawer;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicEventThreadPage : UserControl
{
    private AcademicDrawer? _owner;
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
        _owner = owner;
        _model = model;
        DataContext = model;
        ThreadTitle.Text = model.Title;
        var template = owner.ActivityThreadCardTemplate;
        var cards = model.Cards.Select(card => ToTrack(card, template)).ToArray();
        var primary = cards.FirstOrDefault();
        CurrentCard.Content = primary?.Latest;
        HistoryEntries.ItemsSource = primary?.History;
        AdditionalEvidence.ItemsSource = primary?.AdditionalEvidence;
        RelatedCards.ItemsSource = cards.Skip(1).ToArray();
        RelatedQuestions.ItemsSource = model.Questions.Select(question =>
            new ThreadQuestion(question.Question, new(question.Evidence))).ToArray();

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
        _owner = null;
        _model = null;
        DataContext = null;
        ThreadTitle.Text = "";
        CurrentCard.Content = null;
        HistoryEntries.ItemsSource = null;
        AdditionalEvidence.ItemsSource = null;
        RelatedCards.ItemsSource = null;
        RelatedQuestions.ItemsSource = null;
        ThreadScroll.ScrollToTop();
    }

    private static bool HasAnchor(ActivityThreadView model) =>
        model.Cards.Any(card => card.Current.Item.Id == model.AnchorItemId &&
            (model.AnchorVersionKey is null || card.Versions.Any(version => version.Key == model.AnchorVersionKey)));

    private void ShowAnchor(bool focusBack)
    {
        _pendingAnchor = null;
        if (_model is not { } model || !IsVisible) return;
        if (focusBack) BackButton.Focus();
        if (CurrentCard.Content is ThreadEntry primary && primary.Card?.Item.Id == model.AnchorItemId)
        {
            ScrollTo(FindVersion(HistoryEntries, model.AnchorVersionKey));
            return;
        }

        var related = RelatedCards.Items.OfType<ThreadTrack>().FirstOrDefault(track => track.ItemId == model.AnchorItemId);
        if (related is null ||
            RelatedCards.ItemContainerGenerator.ContainerFromItem(related) is not ContentPresenter container)
            return;
        var relatedHistory = RelatedCards.ItemTemplate.FindName("RelatedHistoryEntries", container) as ItemsControl;
        ScrollTo(FindVersion(relatedHistory, model.AnchorVersionKey) ?? container);
    }

    private static FrameworkElement? FindVersion(ItemsControl? control, string? key)
    {
        if (control is null || key is null) return null;
        var version = control.Items.OfType<ThreadEntry>().FirstOrDefault(entry => entry.Version?.Key == key);
        return version is null ? null : control.ItemContainerGenerator.ContainerFromItem(version) as FrameworkElement;
    }

    private void ScrollTo(FrameworkElement? entry)
    {
        if (entry is not null)
            ThreadScroll.ScrollToVerticalOffset(entry.TranslatePoint(new Point(), ThreadContent).Y);
    }

    private static ThreadTrack ToTrack(ActivityThreadCard card, DataTemplate? template)
    {
        var latest = new ThreadEntry(card.Current, template, card.Versions.FirstOrDefault(version => version.IsLatest));
        var history = card.Versions.Where(version => !version.IsLatest)
            .Select(version => new ThreadEntry(CreateActivityThreadVersionRow(card.Current, version), template, version)).ToArray();
        return new(card.Current.Item.Id, latest, history, AdditionalSources(card));
    }

    private static ThreadSource[] AdditionalSources(ActivityThreadCard card)
    {
        var published = card.Versions.Select(version => version.Source).OfType<AcademicSource>()
            .Select(SourceKey).ToHashSet();
        return card.AdditionalEvidence
            .Where(message => published.Add(SourceKey(message.Original.Source)))
            .Select(message => new ThreadSource(message)).ToArray();
    }

    private static (string Group, string Message, DateTimeOffset SentAt, bool IsCommunity) SourceKey(AcademicSource source) =>
        (source.GroupId, source.MessageId, source.SentAtUtc, source.IsCommunity);

    private void Back_OnClick(object sender, RoutedEventArgs args) => CloseRequested?.Invoke(this, args);

    private async void Source_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: RelatedMessage message } && _owner is { } owner)
            await owner.OpenRelatedEvidenceAsync(message);
    }

    private sealed record ThreadEntry(AcademicDrawerRow? Card, DataTemplate? NativeTemplate, AcademicCardVersion? Version)
    {
        public bool HasCard => Card is not null;
        public bool MissingCard => Card is null;
        public bool HasUpdateHeading => Version is not null;
        public string? Label => Version switch
        {
            { IsOriginal: true } => "原始卡片",
            { IsLatest: true } => "最新更新",
            not null => "补充通知",
            _ => null
        };
        public string? Summary => Version is { IsSupplement: true } version && string.IsNullOrWhiteSpace(version.Summary)
            ? "本次补充未留存可显示的整理摘要" : Version?.Summary;
        public string SourceLabel => string.Join(" · ", new[]
        {
            Version?.PublishedAt is { } published ? BeijingTime.DateTimeWithWeekday(published) : null,
            Version?.Source?.GroupName
        }.Where(part => !string.IsNullOrWhiteSpace(part)));
        public bool HasVersionSource => Version?.Source is { } source && !CardShowsSource(source);
        public RelatedMessage? Message => Version?.Source is { } source ? new("版本来源", null, new(source)) : null;

        private bool CardShowsSource(AcademicSource source)
        {
            if (Card is null) return false;
            var key = SourceKey(source);
            return Card.Sources.Any(evidence => SourceKey(evidence.Source) == key) ||
                Card.ScheduleEvidence is { } schedule && SourceKey(schedule.Source) == key ||
                Card.LinkedScheduleEvidence.Any(evidence =>
                    evidence.HasOriginal && evidence.Source is { } original && SourceKey(original) == key);
        }
    }

    private sealed record ThreadTrack(string ItemId, ThreadEntry Latest, IReadOnlyList<ThreadEntry> History,
        IReadOnlyList<ThreadSource> AdditionalEvidence);

    private sealed record ThreadSource(RelatedMessage Message)
    {
        public string? Summary => Message.Summary;
        public string SourceLabel => string.Join(" · ", new[] { Message.SentAtLabel, Message.SourceLabel }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    private sealed record ThreadQuestion(AcademicClarificationQuestion Question, ThreadSource Source)
    {
        public AcademicCardTone Tone => Question.Source.IsCommunity ? AcademicCardTone.Community : AcademicCardTone.Official;
        public string? Answer => string.IsNullOrWhiteSpace(Question.Answer) ? null : "答复 · " + Question.Answer;
    }
}
