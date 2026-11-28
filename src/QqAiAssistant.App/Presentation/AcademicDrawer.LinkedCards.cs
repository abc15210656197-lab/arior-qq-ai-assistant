using System.ComponentModel;
using System.Windows.Controls;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    internal sealed record RelatedMessage(string Heading, string? Quote, AcademicDrawerEvidence Original)
    {
        internal string? Summary { get; init; }
        public int ReferenceNumber { get; init; }
        public bool IsSupplement => Heading == "补充通知";
        public string SourceLabel => Original.Source.GroupName;
        public string SentAtLabel => BeijingTime.DateTimeWithWeekday(Original.Source.SentAtUtc);
        public string? Text => SupplementText(Summary) ?? SupplementText(Quote);

        private static string? SupplementText(string? text)
        {
            var display = text?.Trim();
            return display is null or "" or "[图片]" or "［图片］" or "【图片】" ? null : display;
        }
    }

    internal sealed record RelatedQuestion(AcademicClarificationQuestion Value)
    {
        public string Text => Value.Question;
        public string? Answer => Value.Status == AcademicClarificationStatus.Answered ? Value.Answer : null;
        public bool HasAnswer => !string.IsNullOrWhiteSpace(Answer);
        public string Action => Value.Status == AcademicClarificationStatus.Pending ? "去回答" : "查看补充记录";
    }

    internal sealed record RelatedThread(string RootItemId, IReadOnlyList<RelatedMessage> Messages,
        IReadOnlyList<RelatedQuestion> Questions)
    {
        public RelatedMessage? OriginalNotice { get; } = Messages.FirstOrDefault(message => message.Heading == "原通知");
        public IReadOnlyList<RelatedMessage> Supplements { get; } = Messages.Where(message => message.IsSupplement).ToArray();
        public string? OriginalSignupId { get; init; }
        public bool CanOpenOriginalSignup => OriginalSignupId is not null;
    }

    internal sealed class CardLinks : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public RelatedThread? Thread { get; private set; }
        public bool HasThread => Thread is not null;
        internal void Update(RelatedThread? thread)
        {
            if (ReferenceEquals(thread, Thread)) return;
            var previouslyHadThread = HasThread;
            Thread = thread;
            PropertyChanged?.Invoke(this, new(nameof(Thread)));
            if (previouslyHadThread != HasThread) PropertyChanged?.Invoke(this, new(nameof(HasThread)));
        }
    }

    internal sealed partial class AcademicDrawerRow { public CardLinks Links { get; } = new(); }
    internal sealed partial class ClarificationRow { public CardLinks Links { get; } = new(); }

    internal sealed record RelatedIndex(Dictionary<string, RelatedThread> Items, Dictionary<string, RelatedThread> Questions);
    private AcademicDrawerSnapshot? _linksSnapshot;
    private RelatedIndex? _linkIndex;
    private HashSet<string> _relatedOfficialGroups = new(StringComparer.Ordinal);
    private HashSet<string> _relatedCommunityGroups = new(StringComparer.Ordinal);

    private void RefreshLinkedCards(AcademicDrawerSnapshot snapshot)
    {
        if (ReferenceEquals(snapshot, _linksSnapshot))
        {
            if (_linkIndex is not null) ApplyLinkedIndex(_linkIndex);
            return;
        }
        _linksSnapshot = snapshot;
        _linkIndex = null;
        var workflow = snapshot.Workflow;
        var replayGroups = _source is AcademicReplayDrawerSource ? snapshot.AllVisibleGroups.Select(group => group.Id) : null;
        var official = (replayGroups ?? snapshot.EligibleGroups.Select(group => group.Id)
            .Intersect(workflow?.GroupIds ?? [], StringComparer.Ordinal)).ToHashSet(StringComparer.Ordinal);
        var community = (replayGroups ?? snapshot.EligibleCommunityGroups.Select(group => group.Id)
            .Intersect(workflow?.CommunityGroupIds ?? [], StringComparer.Ordinal)).ToHashSet(StringComparer.Ordinal);
        if (!_relatedOfficialGroups.SetEquals(official) || !_relatedCommunityGroups.SetEquals(community))
            ApplyLinkedIndex(new([], []));
        _relatedOfficialGroups = official;
        _relatedCommunityGroups = community;
        _ = LoadLinkedIndexAsync(snapshot, official, community);
    }

    private async Task LoadLinkedIndexAsync(AcademicDrawerSnapshot snapshot, IReadOnlySet<string> official,
        IReadOnlySet<string> community)
    {
        var index = await Task.Run(() =>
        {
            var items = snapshot.Workflow?.Items ?? [];
            var runs = snapshot.ProcessingLedger.Where(run => IsRelatedRunAllowed(run, official, community)).ToArray();
            return BuildRelatedIndex(items, VisibleClarifications(snapshot), runs, official,
                AcademicHistoricalItemLinks.Build(items, runs), community);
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
        IReadOnlySet<string> allowedGroups, IReadOnlyDictionary<string, string> parents,
        IReadOnlySet<string>? allowedCommunityGroups = null)
    {
        var community = allowedCommunityGroups ?? allowedGroups;
        bool Allowed(AcademicSource source) => (source.IsCommunity ? community : allowedGroups).Contains(source.GroupId);
        var index = new RelatedIndex([], []);
        var visible = items.Where(item => item.Sources.Count == 0 || item.Sources.Any(Allowed)).ToArray();
        var visibleIds = visible.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var groups = visible.GroupBy(item => RootOf(item.Id)).ToDictionary(group => group.Key, group => group.ToArray());
        var sourcesByGroup = groups.ToDictionary(entry => entry.Key, entry => entry.Value
            .SelectMany(item => RelatedSources(item, item.Id == entry.Key))
            .Where(message => Allowed(message.Original.Source)).ToArray());
        var owners = sourcesByGroup.SelectMany(entry => entry.Value.Select(message => (entry.Key, message.Original.Source)))
            .ToLookup(entry => RelatedMessageKey(entry.Source), entry => entry.Key);
        var questionsByRoot = questions
            .Select(question => (question, roots: owners[RelatedMessageKey(question.Source)].Distinct().Take(2).ToArray()))
            .Where(match => match.roots.Length == 1)
            .ToLookup(match => match.roots[0], match => new RelatedQuestion(match.question));
        // A ledger excerpt can enrich an existing link, never introduce a message into the card.
        var previews = runs.Where(run => IsRelatedRunAllowed(run, allowedGroups, community))
            .OrderByDescending(run => run.FinishedAtUtc)
            .SelectMany(run => run.Entries.Select(entry => (run.GroupId, run.Mode, entry)))
            .Where(pair => pair.entry.Outcome is AcademicProcessingEntryOutcome.Created or AcademicProcessingEntryOutcome.Updated
                or AcademicProcessingEntryOutcome.Cancelled or AcademicProcessingEntryOutcome.Notice)
            .ToLookup(pair => (pair.GroupId, pair.entry.MessageId, pair.entry.SentAtUtc,
                pair.Mode == AcademicProcessingRunMode.Community), pair => pair.entry.TextPreview);

        foreach (var (rootId, related) in groups)
        {
            var main = related.FirstOrDefault(item => item.Id == rootId);
            if (main is null) continue;
            var sources = sourcesByGroup[rootId];
            var personal = questionsByRoot[rootId].ToArray();
            var messages = sources.GroupBy(message => RelatedSourceKey(message.Original.Source))
                .Select(group =>
                {
                    var first = group.OrderBy(message => message.Heading != "原通知")
                        .ThenBy(message => !message.IsSupplement).First();
                    var source = first.Original.Source;
                    var quote = previews[group.Key].FirstOrDefault(text => !string.IsNullOrWhiteSpace(text))
                        ?? group.Select(message => message.Quote).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));
                    var summary = group.Select(message => message.Summary).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));
                    return new RelatedMessage(first.Heading, quote, new(source, quote)) { Summary = summary };
                }).OrderBy(message => message.Heading != "原通知").ThenBy(message => message.Original.Source.SentAtUtc)
                .ThenBy(message => message.Original.Source.GroupId, StringComparer.Ordinal)
                .ThenBy(message => message.Original.Source.MessageId, StringComparer.Ordinal)
                .ThenBy(message => message.Original.Source.IsCommunity)
                .Select((message, offset) => message with { ReferenceNumber = offset + 1 }).ToArray();
            if (messages.Length == 0 || (messages.Length == 1 && personal.Length == 0 && related.Length == 1)) continue;
            var thread = new RelatedThread(rootId, messages, personal);
            foreach (var item in related)
                index.Items[item.Id] = item.RelatedDeclinedRegistrationId == rootId && item.Id != rootId &&
                    main.Sources.Any(Allowed)
                    ? thread with { OriginalSignupId = rootId } : thread;
            foreach (var question in personal) index.Questions[question.Value.Id] = thread;
        }
        return index;

        string RootOf(string id)
        {
            var current = id;
            if (!parents.ContainsKey(current)) return current;
            var visited = new HashSet<string>();
            while (parents.TryGetValue(current, out var parent) && visibleIds.Contains(parent))
            {
                if (!visited.Add(current)) return id;
                current = parent;
            }
            return current;
        }
    }

    private static bool IsRelatedRunAllowed(AcademicProcessingRunRecord run, IReadOnlySet<string> official,
        IReadOnlySet<string> community) => run.Status == AcademicProcessingRunStatus.Succeeded && (run.Mode switch
    {
        AcademicProcessingRunMode.Official => official.Contains(run.GroupId),
        AcademicProcessingRunMode.Community => community.Contains(run.GroupId),
        _ => false
    });

    private static (string GroupId, string MessageId, DateTimeOffset SentAtUtc, bool IsCommunity) RelatedSourceKey(AcademicSource source) =>
        (source.GroupId, source.MessageId, source.SentAtUtc, source.IsCommunity);

    private static (string GroupId, string MessageId, DateTimeOffset SentAtUtc) RelatedMessageKey(AcademicSource source) =>
        (source.GroupId, source.MessageId, source.SentAtUtc);

    internal void OpenRelatedSignup(RelatedThread thread)
    {
        if (!_detached && thread.OriginalSignupId is { } id &&
            _snapshot.Workflow?.Items.Any(item => item.Id == id && InboxFolder(_snapshot, item) is not null) == true)
            FocusItem(id);
    }

    private static IEnumerable<RelatedMessage> RelatedSources(AcademicItem item, bool isMain)
    {
        var updates = (item.PreviousValues ?? []).Select(revision => revision.FollowUp).OfType<AcademicSourceFollowUp>().ToArray();
        var primary = item.Sources.FirstOrDefault();
        if (primary is not null)
        {
            var key = RelatedSourceKey(primary);
            var prior = updates.Select(update => update.Previous).FirstOrDefault(evidence => evidence is not null &&
                RelatedSourceKey(evidence.Source) == key && !string.IsNullOrWhiteSpace(evidence.Quote));
            var isOriginal = isMain && !updates.Any(update => RelatedSourceKey(update.Current.Source) == key);
            var quote = prior?.Quote ?? (item.Sources.Count == 1 && !item.Value.EvidenceUnverified ? item.Value.Evidence : null);
            yield return new(isOriginal ? "原通知" : "补充通知", quote, new(primary));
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

    private bool CanReadRelatedSource(AcademicSource source) =>
        !_detached && (source.IsCommunity ? _relatedCommunityGroups : _relatedOfficialGroups).Contains(source.GroupId);

    internal Task OpenRelatedEvidenceAsync(RelatedMessage message)
    {
        var source = message.Original.Source;
        return CanReadRelatedSource(source)
            ? RunAsync(() => _source.OpenEvidenceAsync(source), "暂时无法打开收件会话，请重试。")
            : Task.CompletedTask;
    }

    internal async Task<IReadOnlyList<AcademicEvidenceMediaItem>?> GetRelatedPictureAttachmentsAsync(RelatedMessage message)
    {
        var source = message.Original.Source;
        if (!CanReadRelatedSource(source)) return [];
        try
        {
            var attachments = await Task.Run(() => _source.ReadEvidenceAttachmentsAsync(source));
            return CanReadRelatedSource(source) ? attachments.Where(item => item.Kind == AcademicMediaKind.Image).ToArray() : [];
        }
        catch (Exception) { return null; }
    }

    internal async Task<AcademicEvidenceImages> ReadRelatedPictureAsync(RelatedMessage message, int position,
        CancellationToken cancellationToken)
    {
        var source = message.Original.Source;
        if (!CanReadRelatedSource(source)) return AcademicEvidenceImages.None;
        var picture = await Task.Run(() => _source.ReadEvidenceImageAsync(source, position, cancellationToken), cancellationToken);
        return CanReadRelatedSource(source) ? picture : AcademicEvidenceImages.None;
    }

    internal void OpenRelatedQuestion(RelatedQuestion question)
    {
        if (_detached || !_clarificationEditors.TryGetValue(question.Value.Id, out var row)) return;
        SelectPage(DrawerPage.Agenda);
        if (row.IsProcessed) SelectClarificationFilter(processed: true);
        ItemList.ScrollIntoView(row);
        ItemList.UpdateLayout();
        if (ItemList.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem container) container.Focus();
    }
}
