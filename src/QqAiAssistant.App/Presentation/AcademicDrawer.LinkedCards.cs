using System.ComponentModel;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    internal sealed record RelatedMessage(string Heading, string? Quote, AcademicDrawerEvidence Original)
    {
        internal string? Summary { get; init; }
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

    internal sealed record RelatedCard(string Id, string Title, string KindLabel, string? Summary)
    {
        public bool IsTaskUpdateLink { get; init; }
    }

    internal sealed record RelatedThread(IReadOnlyList<RelatedCard> RelatedCards, IReadOnlyList<RelatedMessage> EvidenceMessages,
        IReadOnlyList<RelatedCard>? PendingRelatedItems = null);

    internal sealed class CardLinks : INotifyPropertyChanged
    {
        private bool _isExpanded;
        public event PropertyChangedEventHandler? PropertyChanged;
        private RelatedThread? _thread;
        public IReadOnlyList<RelatedCard> RelatedCards => _thread?.RelatedCards ?? [];
        public bool HasRelatedCards => RelatedCards.Count > 0;
        public IReadOnlyList<RelatedCard> PendingRelatedItems => _thread?.PendingRelatedItems ?? [];
        public bool HasPendingRelatedItems => PendingRelatedItems.Count > 0;
        public IReadOnlyList<RelatedCard> ArchivedRelatedItems => HasPendingRelatedItems
            ? RelatedCards.Except(PendingRelatedItems).ToArray() : RelatedCards;
        public bool HasArchivedRelatedItems => ArchivedRelatedItems.Count > 0;
        public IReadOnlyList<RelatedMessage> EvidenceMessages => _thread?.EvidenceMessages ?? [];
        public bool HasEvidenceMessages => EvidenceMessages.Count > 0;
        public IReadOnlyList<ClarificationRow> InlineClarifications { get; private set; } = [];
        public bool HasInlineClarifications => InlineClarifications.Count > 0;
        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded == value) return;
                _isExpanded = value;
                PropertyChanged?.Invoke(this, new(nameof(IsExpanded)));
            }
        }

        internal void Update(RelatedThread? thread)
        {
            if (ReferenceEquals(thread, _thread)) return;
            var previousCards = RelatedCards;
            var previousPending = PendingRelatedItems;
            var previousArchived = ArchivedRelatedItems;
            var previousEvidence = EvidenceMessages;
            _thread = thread;
            if (!HasRelatedCards) IsExpanded = false;
            if (!previousCards.SequenceEqual(RelatedCards))
                PropertyChanged?.Invoke(this, new(nameof(RelatedCards)));
            if ((previousCards.Count > 0) != HasRelatedCards)
                PropertyChanged?.Invoke(this, new(nameof(HasRelatedCards)));
            if (!previousPending.SequenceEqual(PendingRelatedItems))
                PropertyChanged?.Invoke(this, new(nameof(PendingRelatedItems)));
            if ((previousPending.Count > 0) != HasPendingRelatedItems)
                PropertyChanged?.Invoke(this, new(nameof(HasPendingRelatedItems)));
            if (!previousArchived.SequenceEqual(ArchivedRelatedItems))
                PropertyChanged?.Invoke(this, new(nameof(ArchivedRelatedItems)));
            if ((previousArchived.Count > 0) != HasArchivedRelatedItems)
                PropertyChanged?.Invoke(this, new(nameof(HasArchivedRelatedItems)));
            if (!previousEvidence.SequenceEqual(EvidenceMessages))
                PropertyChanged?.Invoke(this, new(nameof(EvidenceMessages)));
            if ((previousEvidence.Count > 0) != HasEvidenceMessages)
                PropertyChanged?.Invoke(this, new(nameof(HasEvidenceMessages)));
        }

        internal void SetInlineClarifications(IReadOnlyList<ClarificationRow> questions)
        {
            if (InlineClarifications.SequenceEqual(questions)) return;
            InlineClarifications = questions;
            PropertyChanged?.Invoke(this, new(nameof(InlineClarifications)));
            PropertyChanged?.Invoke(this, new(nameof(HasInlineClarifications)));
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
        var (official, community) = RelatedGroups(snapshot);
        if (!_relatedOfficialGroups.SetEquals(official) || !_relatedCommunityGroups.SetEquals(community))
            ApplyLinkedIndex(new([], []));
        _relatedOfficialGroups = official;
        _relatedCommunityGroups = community;
        _ = LoadLinkedIndexAsync(snapshot, official, community, _inlineClarificationOwners);
    }

    private (HashSet<string> Official, HashSet<string> Community) RelatedGroups(AcademicDrawerSnapshot snapshot)
    {
        var workflow = snapshot.Workflow;
        var replayGroups = _source is AcademicReplayDrawerSource ? snapshot.AllVisibleGroups.Select(group => group.Id) : null;
        return ((replayGroups ?? snapshot.EligibleGroups.Select(group => group.Id)
                .Intersect(workflow?.GroupIds ?? [], StringComparer.Ordinal)).ToHashSet(StringComparer.Ordinal),
            (replayGroups ?? snapshot.EligibleCommunityGroups.Select(group => group.Id)
                .Intersect(workflow?.CommunityGroupIds ?? [], StringComparer.Ordinal)).ToHashSet(StringComparer.Ordinal));
    }

    private async Task LoadLinkedIndexAsync(AcademicDrawerSnapshot snapshot, IReadOnlySet<string> official,
        IReadOnlySet<string> community, IReadOnlyDictionary<string, string> inlineOwners)
    {
        var index = await Task.Run(() =>
        {
            var items = (snapshot.Workflow?.Items ?? []).Where(item => CanNavigateRelatedItem(snapshot, item)).ToArray();
            var runs = snapshot.ProcessingLedger.Where(run => IsRelatedRunAllowed(run, official, community)).ToArray();
            var pending = items.Where(item => InboxFolder(snapshot, item) == AcademicItemDisposition.Pending)
                .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            return BuildRelatedIndex(items, VisibleClarifications(snapshot), runs, official,
                AcademicHistoricalItemLinks.Build(items, runs), community, pending, inlineOwners);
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
            if (row is AcademicDrawerRow item) item.Links.Update(index.Items.GetValueOrDefault(item.PersistedItemId));
            else if (row is AcademicCardVersionRow version) version.Links.Update(
                index.Items.GetValueOrDefault(version.PersistedItemId) is { } thread ? new(thread.RelatedCards, []) : null);
            else if (row is ClarificationRow question) question.Links.Update(index.Questions.GetValueOrDefault(question.Id));
        }
    }

    internal static RelatedIndex BuildRelatedIndex(IReadOnlyList<AcademicItem> items,
        IReadOnlyList<AcademicClarificationQuestion> questions, IReadOnlyList<AcademicProcessingRunRecord> runs,
        IReadOnlySet<string> allowedGroups, IReadOnlyDictionary<string, string> parents,
        IReadOnlySet<string>? allowedCommunityGroups = null, IReadOnlySet<string>? pendingItemIds = null,
        IReadOnlyDictionary<string, string>? inlineOwners = null)
    {
        var community = allowedCommunityGroups ?? allowedGroups;
        bool Allowed(AcademicSource source) => (source.IsCommunity ? community : allowedGroups).Contains(source.GroupId);
        bool IsPending(AcademicItem item) => pendingItemIds?.Contains(item.Id) ?? item.GetDisposition() == AcademicItemDisposition.Pending;
        var index = new RelatedIndex([], []);
        var visible = items.Where(item => !item.RemovedFromUnrelated &&
            item.Status is not (AcademicItemStatus.Cancelled or AcademicItemStatus.Preview) &&
            (item.Sources.Count == 0 || item.Sources.Any(Allowed))).ToArray();
        var cards = visible.ToDictionary(item => item.Id, ToRelatedCard, StringComparer.Ordinal);
        var links = visible.ToDictionary(item => item.Id, _ => new List<RelatedCard>(), StringComparer.Ordinal);
        var pending = visible.ToDictionary(item => item.Id, _ => new List<RelatedCard>(), StringComparer.Ordinal);
        var sources = visible.ToDictionary(item => item.Id,
            item => RelatedSources(item).Where(message => Allowed(message.Original.Source)).ToArray(), StringComparer.Ordinal);
        var tasksWithUpdates = visible.Where(item => item.Value.Kind == AcademicItemKind.Task && IsPending(item) &&
            sources[item.Id].Any(message => message.IsSupplement)).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var questionOwners = inlineOwners ?? FindClarificationOwners(visible, questions, allowedGroups, community);

        foreach (var item in visible)
        {
            var parentId = item.RelatedDeclinedRegistrationId ?? item.TargetItemId ?? parents.GetValueOrDefault(item.Id);
            if (parentId is null || parentId == item.Id || !cards.TryGetValue(parentId, out var parent)) continue;
            links[item.Id].Add(parent);
            // A targeted correction has its own evidence and actions. Keep it accessible
            // in the task's existing history without a second full-width pending row.
            if (item.RelatedDeclinedRegistrationId is null && item.TargetItemId == parentId &&
                item.Value is { Kind: AcademicItemKind.Task, Change: AcademicChange.Update } &&
                IsPending(item) && tasksWithUpdates.Contains(parentId))
            {
                links[parentId].Add(cards[item.Id] with { IsTaskUpdateLink = true });
                continue;
            }
            links[parentId].Add(cards[item.Id]);
            if (IsPending(item))
                pending[parentId].Add(cards[item.Id]);
        }

        foreach (var (questionId, ownerId) in questionOwners)
            if (cards.TryGetValue(ownerId, out var owner)) index.Questions[questionId] = new([owner], []);

        // Ledger text can enrich evidence already attributed to this card.
        var previews = runs.Where(run => IsRelatedRunAllowed(run, allowedGroups, community))
            .OrderByDescending(run => run.FinishedAtUtc)
            .SelectMany(run => run.Entries.Select(entry => (run.GroupId, run.Mode, entry)))
            .Where(pair => pair.entry.Outcome is AcademicProcessingEntryOutcome.Created or AcademicProcessingEntryOutcome.Updated
                or AcademicProcessingEntryOutcome.Cancelled or AcademicProcessingEntryOutcome.Notice)
            .ToLookup(pair => (pair.GroupId, pair.entry.MessageId, pair.entry.SentAtUtc,
                pair.Mode == AcademicProcessingRunMode.Community), pair => pair.entry.TextPreview);

        foreach (var item in visible)
        {
            var messages = sources[item.Id].GroupBy(message => RelatedSourceKey(message.Original.Source))
                .Select(group =>
                {
                    var first = group.OrderBy(message => !message.IsSupplement).First();
                    var source = first.Original.Source;
                    var quote = previews[group.Key].FirstOrDefault(text => !string.IsNullOrWhiteSpace(text))
                        ?? group.Select(message => message.Quote).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));
                    var summary = group.Select(message => message.Summary).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));
                    return new RelatedMessage(first.Heading, quote, new(source, quote)) { Summary = summary };
                }).OrderBy(message => message.Original.Source.SentAtUtc)
                .ThenBy(message => message.Original.Source.GroupId, StringComparer.Ordinal)
                .ThenBy(message => message.Original.Source.MessageId, StringComparer.Ordinal)
                .ThenBy(message => message.Original.Source.IsCommunity).ToArray();
            var related = OrderedCards(links[item.Id]);
            if (related.Length > 0 || messages.Length > 0)
                index.Items[item.Id] = new(related, messages, OrderedCards(pending[item.Id]));
        }
        return index;
    }

    internal static Dictionary<string, string> FindClarificationOwners(IReadOnlyList<AcademicItem> items,
        IReadOnlyList<AcademicClarificationQuestion> questions, IReadOnlySet<string> official, IReadOnlySet<string> community)
    {
        if (questions.Count == 0) return new(StringComparer.Ordinal);
        bool Allowed(AcademicSource source) => (source.IsCommunity ? community : official).Contains(source.GroupId);
        var visible = items.Where(item => !item.RemovedFromUnrelated &&
            item.Status is not (AcademicItemStatus.Cancelled or AcademicItemStatus.Preview) &&
            (item.Sources.Count == 0 || item.Sources.Any(Allowed))).ToDictionary(item => item.Id, StringComparer.Ordinal);
        var legacySources = questions.Where(question => question.ActivityItemId is null && Allowed(question.Source))
            .Select(question => RelatedMessageKey(question.Source)).ToHashSet();
        var owners = legacySources.Count == 0 ? null : visible.Values.SelectMany(item => item.Sources
                .Concat(RelatedSources(item).Select(message => message.Original.Source)).Where(Allowed)
                .Select(source => (item.Id, Source: RelatedMessageKey(source))).Where(entry => legacySources.Contains(entry.Source)))
            .ToLookup(entry => entry.Source, entry => entry.Id);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var question in questions)
        {
            if (!Allowed(question.Source)) continue;
            var ownerId = question.ActivityItemId;
            if (ownerId is null && owners?[RelatedMessageKey(question.Source)].Distinct().Take(2).ToArray() is [var unique])
                ownerId = unique;
            if (ownerId is not null && visible.ContainsKey(ownerId)) result[question.Id] = ownerId;
        }
        return result;
    }

    private static RelatedCard[] OrderedCards(IEnumerable<RelatedCard> cards) => cards
        .DistinctBy(card => card.Id).OrderBy(card => card.Title, StringComparer.Ordinal)
        .ThenBy(card => card.Id, StringComparer.Ordinal).ToArray();

    private static RelatedCard ToRelatedCard(AcademicItem item) =>
        new(item.Id, AcademicItemTitle.Display(item), item.Value.Kind switch
        {
            AcademicItemKind.Task => "待办",
            AcademicItemKind.Event => "日程",
            _ => "通知"
        }, AcademicItemSynopsis.WeekDetails(item, item.Value.Details));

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

    private static bool CanNavigateRelatedItem(AcademicDrawerSnapshot snapshot, AcademicItem item) =>
        InboxFolder(snapshot, item) is { } folder &&
        (folder != AcademicItemDisposition.Held || IsHeldFolderItem(item)) &&
        (folder != AcademicItemDisposition.Pending || item.Status != AcademicItemStatus.Review ||
            !item.PendingScheduleProposals.Any(proposal => !proposal.IsRegistrationSession));

    internal void OpenRelatedCard(RelatedCard card)
    {
        if (_detached) return;
        if (_snapshot.Workflow?.Items.FirstOrDefault(item => item.Id == card.Id) is { } target &&
            CanNavigateRelatedItem(_snapshot, target) && (target.Sources.Count == 0 || target.Sources.Any(CanReadRelatedSource)))
            FocusItem(target.Id);
    }

    private static IEnumerable<RelatedMessage> RelatedSources(AcademicItem item)
    {
        var updates = (item.PreviousValues ?? []).Select(revision => revision.FollowUp).OfType<AcademicSourceFollowUp>().ToArray();
        var primary = item.Sources.FirstOrDefault();
        foreach (var update in updates)
        {
            if (update.Previous is { } prior && !IsPrimary(prior.Source))
                yield return new("此前通知", prior.Quote, new(prior.Source));
            yield return new("补充通知", update.Current.Quote, new(update.Current.Source)) { Summary = update.Summary };
        }
        foreach (var source in item.Sources.Skip(1)) yield return new("关联消息", null, new(source));
        var cited = new List<AcademicScheduleEvidence?>
            { item.Value.SubjectEvidence, item.Value.ScheduleEvidence, item.Value.LocationEvidence };
        if (item.Value.Registration is { } registration)
            foreach (var session in registration.GetSessions())
            {
                cited.Add(session.Evidence);
                cited.Add(session.LocationEvidence);
            }
        foreach (var evidence in cited.OfType<AcademicScheduleEvidence>())
            if (!IsPrimary(evidence.Source))
                yield return new("关联消息", evidence.Quote, new(evidence.Source));

        bool IsPrimary(AcademicSource source) => primary is not null && RelatedSourceKey(primary) == RelatedSourceKey(source);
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

    internal Task<string?> OpenRelatedPictureAsync(RelatedMessage message, int position,
        CancellationToken cancellationToken = default)
    {
        var source = message.Original.Source;
        return CanReadRelatedSource(source)
            ? OpenArchivedImageAsync(source, position, cancellationToken)
            : Task.FromResult<string?>("当前无法查看这条消息的图片。");
    }

}
