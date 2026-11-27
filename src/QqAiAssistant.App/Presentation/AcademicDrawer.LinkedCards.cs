using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    internal sealed record RelatedMessage(string Heading, string? Quote, AcademicDrawerEvidence Original)
    {
        public AcademicEvidencePictures Pictures { get; } = new(Original.Source);
        internal string? Summary { get; init; }
        public string Caption => string.IsNullOrWhiteSpace(Summary) ? Heading : Heading + " · " + Summary;
    }

    internal sealed record RelatedQuestion(AcademicClarificationQuestion Value)
    {
        public string Text => Value.Question;
        public string? Answer => Value.Status == AcademicClarificationStatus.Answered ? Value.Answer : null;
        public bool HasAnswer => !string.IsNullOrWhiteSpace(Answer);
        public string Action => Value.Status == AcademicClarificationStatus.Pending ? "去回答" : "查看补充记录";
    }

    internal sealed record RelatedThread(string Title, IReadOnlyList<RelatedMessage> Messages,
        IReadOnlyList<RelatedQuestion> Questions)
    {
        public string? OriginalSignupId { get; init; }
        public bool CanOpenOriginalSignup => OriginalSignupId is not null;
    }

    internal sealed class CardLinks : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public RelatedThread? Thread { get; private set; }
        public bool HasThread => Thread is not null;
        private bool _expanded;
        public bool IsExpanded
        {
            get => _expanded;
            set
            {
                if (_expanded == value) return;
                _expanded = value;
                PropertyChanged?.Invoke(this, new(nameof(IsExpanded)));
            }
        }
        internal void Update(RelatedThread? thread)
        {
            if (ReferenceEquals(thread, Thread)) return;
            Thread = thread;
            if (thread is null) IsExpanded = false;
            PropertyChanged?.Invoke(this, new(nameof(Thread)));
            PropertyChanged?.Invoke(this, new(nameof(HasThread)));
        }
    }

    internal sealed partial class AcademicDrawerRow { public CardLinks Links { get; } = new(); }
    internal sealed partial class ClarificationRow { public CardLinks Links { get; } = new(); }

    internal sealed record RelatedIndex(Dictionary<string, RelatedThread> Items, Dictionary<string, RelatedThread> Questions);
    private AcademicDrawerSnapshot? _linksSnapshot;
    private RelatedIndex? _linkIndex;

    private void RefreshLinkedCards(AcademicDrawerSnapshot snapshot)
    {
        if (ReferenceEquals(snapshot, _linksSnapshot))
        {
            if (_linkIndex is not null) ApplyLinkedIndex(_linkIndex);
            return;
        }
        _linksSnapshot = snapshot;
        _linkIndex = null;
        _ = LoadLinkedIndexAsync(snapshot);
    }

    private async Task LoadLinkedIndexAsync(AcademicDrawerSnapshot snapshot)
    {
        var index = await Task.Run(() =>
        {
            var items = snapshot.Workflow?.Items ?? [];
            var groups = _source is AcademicReplayDrawerSource ? snapshot.AllVisibleGroups :
                snapshot.EligibleGroups.Concat(snapshot.EligibleCommunityGroups);
            return BuildRelatedIndex(items, VisibleClarifications(snapshot), snapshot.ProcessingLedger,
                groups.Select(group => group.Id).ToHashSet(),
                AcademicHistoricalItemLinks.Build(items, snapshot.ProcessingLedger));
        }).ConfigureAwait(false);
        if (Dispatcher.HasShutdownStarted) return;
        await Dispatcher.InvokeAsync(() =>
        {
            if (_detached || !ReferenceEquals(snapshot, _snapshot)) return;
            _linkIndex = index;
            ApplyLinkedIndex(index);
        });
    }

    private void ApplyLinkedIndex(RelatedIndex index)
    {
        foreach (var row in _rows)
        {
            if (row is AcademicDrawerRow item) item.Links.Update(index.Items.GetValueOrDefault(item.Item.Id));
            else if (row is ClarificationRow question) question.Links.Update(index.Questions.GetValueOrDefault(question.Id));
        }
    }

    internal static RelatedIndex BuildRelatedIndex(IReadOnlyList<AcademicItem> items,
        IReadOnlyList<AcademicClarificationQuestion> questions, IReadOnlyList<AcademicProcessingRunRecord> runs,
        IReadOnlySet<string> allowedGroups, IReadOnlyDictionary<string, string> parents)
    {
        var index = new RelatedIndex([], []);
        var groups = items.GroupBy(item => RootOf(item.Id)).ToDictionary(group => group.Key, group => group.ToArray());
        var sourcesByGroup = groups.ToDictionary(entry => entry.Key, entry => entry.Value
            .SelectMany(item => RelatedSources(item, item.Id == entry.Key))
            .Where(message => allowedGroups.Contains(message.Original.Source.GroupId)).ToArray());
        var owners = sourcesByGroup.SelectMany(entry => entry.Value.Select(message =>
            (entry.Key, Source: message.Original.Source))).ToLookup(entry => (entry.Source.GroupId, entry.Source.MessageId), entry => entry.Key);
        var questionsByRoot = questions.Select(question => (question, roots: owners[(question.Source.GroupId, question.Source.MessageId)]
            .Distinct().Take(2).ToArray())).Where(match => match.roots.Length == 1)
            .ToLookup(match => match.roots[0], match => new RelatedQuestion(match.question));
        var previews = runs.Where(run => allowedGroups.Contains(run.GroupId) &&
                run.Mode is AcademicProcessingRunMode.Official or AcademicProcessingRunMode.Community)
            .SelectMany(run => run.Entries.Select(entry => (run.GroupId, entry)))
            .Where(pair => !string.IsNullOrWhiteSpace(pair.entry.TextPreview))
            .ToLookup(pair => (pair.GroupId, pair.entry.MessageId, pair.entry.SentAtUtc), pair => pair.entry.TextPreview);

        foreach (var (rootId, related) in groups)
        {
            var main = related.FirstOrDefault(item => item.Id == rootId);
            if (main is null) continue;
            var sources = sourcesByGroup[rootId];
            var personal = questionsByRoot[rootId].ToArray();
            var messages = sources.OrderBy(message => message.Heading != "原通知")
                .GroupBy(message => (message.Original.Source.GroupId, message.Original.Source.MessageId))
                .Select(group =>
                {
                    var first = group.First();
                    var source = first.Original.Source;
                    var quote = previews[(source.GroupId, source.MessageId, source.SentAtUtc)].LastOrDefault()
                        ?? group.Select(message => message.Quote).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));
                    return new RelatedMessage(first.Heading, quote, first.Original) { Summary = first.Summary };
                }).OrderBy(message => message.Heading != "原通知").ThenBy(message => message.Original.Source.SentAtUtc).ToArray();
            if (messages.Length == 0 || (messages.Length == 1 && personal.Length == 0 && related.Length == 1)) continue;
            var thread = new RelatedThread(main.Value.Title, messages, personal);
            foreach (var item in related)
                index.Items[item.Id] = item.RelatedDeclinedRegistrationId == rootId && item.Id != rootId &&
                    main.Sources.Any(source => allowedGroups.Contains(source.GroupId))
                    ? thread with { OriginalSignupId = rootId } : thread;
            foreach (var question in personal) index.Questions[question.Value.Id] = thread;
        }
        return index;

        string RootOf(string id)
        {
            var current = id;
            if (!parents.ContainsKey(current)) return current;
            var visited = new HashSet<string>();
            while (parents.TryGetValue(current, out var parent))
            {
                if (!visited.Add(current)) return id;
                current = parent;
            }
            return current;
        }
    }

    private void OpenRelatedSignup_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: RelatedThread { OriginalSignupId: { } id } } &&
            _snapshot.Workflow?.Items.Any(item => item.Id == id && InboxFolder(_snapshot, item) is not null) == true)
            FocusItem(id);
    }

    private static IEnumerable<RelatedMessage> RelatedSources(AcademicItem item, bool isMain)
    {
        var updates = (item.PreviousValues ?? []).Select(revision => revision.FollowUp).OfType<AcademicSourceFollowUp>().ToArray();
        var primary = item.Sources.FirstOrDefault();
        if (primary is not null)
        {
            var prior = updates.Select(update => update.Previous).FirstOrDefault(evidence => evidence is not null &&
                evidence.Source.GroupId == primary.GroupId && evidence.Source.MessageId == primary.MessageId);
            var isOriginal = isMain && !updates.Any(update => update.Current.Source.GroupId == primary.GroupId &&
                update.Current.Source.MessageId == primary.MessageId);
            var quote = prior?.Quote ?? (item.Sources.Count == 1 && !item.Value.EvidenceUnverified ? item.Value.Evidence : null);
            yield return new(isOriginal ? "原通知" : "补充通知", quote, new(primary)) { Summary = isMain ? null : item.Value.Title };
        }
        foreach (var update in updates)
        {
            if (update.Previous is { } prior) yield return new("此前通知", prior.Quote, new(prior.Source));
            yield return new("补充通知", update.Current.Quote, new(update.Current.Source)) { Summary = update.Summary };
        }
        foreach (var source in item.Sources) yield return new("关联消息", null, new(source));
        var cited = new List<AcademicScheduleEvidence?>
            { item.Value.SubjectEvidence, item.Value.ScheduleEvidence, item.Value.LocationEvidence };
        if (item.Value.Registration is { } registration)
            foreach (var session in registration.GetSessions())
            {
                cited.Add(session.Evidence);
                cited.Add(session.LocationEvidence);
            }
        foreach (var evidence in cited.OfType<AcademicScheduleEvidence>())
            yield return new("关联消息", evidence.Quote, new(evidence.Source));
    }

    private void RelatedMessage_OnLoaded(object sender, RoutedEventArgs args) => LoadRelatedPictures(sender);
    private void RelatedMessage_OnContextChanged(object sender, DependencyPropertyChangedEventArgs args) => LoadRelatedPictures(sender);

    private async void LoadRelatedPictures(object sender)
    {
        if (sender is not FrameworkElement { IsVisible: true, DataContext: RelatedMessage message } ||
            message.Pictures.Requested || _detached) return;
        var pictures = message.Pictures;
        pictures.Requested = true;
        try
        {
            var images = await ReadEvidencePicturesAsync(pictures.Source);
            if (!_detached) pictures.Apply(images);
        }
        catch (Exception) { pictures.Requested = false; }
    }

    private void OpenRelatedQuestion_OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: RelatedQuestion question } ||
            !_clarificationEditors.TryGetValue(question.Value.Id, out var row)) return;
        SelectPage(DrawerPage.Agenda);
        if (row.IsProcessed) SelectClarificationFilter(processed: true);
        ItemList.ScrollIntoView(row);
        ItemList.UpdateLayout();
        if (ItemList.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem container) container.Focus();
    }
}
