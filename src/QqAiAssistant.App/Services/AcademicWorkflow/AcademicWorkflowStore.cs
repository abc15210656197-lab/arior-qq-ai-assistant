using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private const string CodexRecipient = "openai-codex";
    private const string QwenRecipient = "aliyun-qwen";
    private const int SourceScheduleRepairVersion = 7;
    private const int CurrentScheduleRepairVersion = 11;
    public const int MaximumPreviewSources = 20000;
    public const int MaximumPendingJobs = 25000;
    private const int MaximumProcessedJobs = 30000;
    private const int MaximumItems = 10000;
    private const int MaximumSourcesPerItem = 20;
    private const int MaximumRevisionsPerItem = 20;
    private const int MaximumAuthorizedGroups = 256;
    private const int MaximumResultsPerMessage = 128;
    private const int MaximumAttempts = 4;
    private static readonly IReadOnlyDictionary<string, DateTimeOffset> NoHandledJobs = new Dictionary<string, DateTimeOffset>();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // This is an encrypted archive record, never a JSON script or HTML fragment.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        MaxDepth = 24
    };

    private readonly Lock _sync = new();
    private readonly EncryptedMessageArchive _archive;
    private readonly string _accountId;
    private readonly Dictionary<string, AcademicJob> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _processed = new(StringComparer.Ordinal);
    private AcademicWorkflowState _state;
    private string? _previousPayload;
    private string _currentRecipient = CodexRecipient;

    public AcademicWorkflowStore(EncryptedMessageArchive archive, string accountId)
    {
        _archive = archive ?? throw new ArgumentNullException(nameof(archive));
        _accountId = accountId;
        var (payload, jobs) = archive.ReadAcademicWorkflowState(accountId);
        _state = payload is null ? new() : ReadState(payload);
        _timetableItems = ProjectTimetables(_state.Timetables);
        _previousPayload = payload;
        foreach (var row in jobs)
        {
            if (row.PendingPayload is null)
                _processed.Add(row.MessageId, new(row.SentUtcTicks, TimeSpan.Zero));
            else
            {
                var job = JsonSerializer.Deserialize<AcademicJob>(row.PendingPayload, JsonOptions)
                    ?? throw new InvalidDataException("Invalid academic workflow job.");
                ValidateSource(job.Source);
                if (job.Source.MessageId != row.MessageId || job.Source.SentAtUtc.UtcTicks != row.SentUtcTicks ||
                    job.Attempts is < 0 or > MaximumAttempts || job.RetryAtUtc == default ||
                    IsFailed(job) != (job.Attempts == MaximumAttempts) || job.Source.IsCommunity ||
                    !_state.GroupIds.Contains(job.Source.GroupId))
                    throw new InvalidDataException("Invalid academic workflow job identity.");
                _pending.Add(row.MessageId, job);
            }
        }
        if (_pending.Count > MaximumPendingJobs || _processed.Count > MaximumProcessedJobs)
            throw new InvalidDataException("Academic workflow jobs exceed their storage limit.");
    }

    public AcademicWorkflowSnapshot Snapshot(bool includeTimetableItems = true, IReadOnlySet<string>? availableGroupIds = null)
    {
        lock (_sync)
        {
            // Hiding a conversation changes the current view, never the saved schedule or its queue.
            var items = _state.Items.Where(item => !item.RemovedFromUnrelated && (availableGroupIds is null ||
                item.IsManual || item.Sources.Any(source => availableGroupIds.Contains(source.GroupId))))
                .Select(item => ScopeRegistrationEvidence(item, availableGroupIds)).ToArray();
            var pending = _pending.Values.Where(job => availableGroupIds is null || availableGroupIds.Contains(job.Source.GroupId)).ToArray();
            return new AcademicWorkflowSnapshot(_state.Enabled, _state.EnabledAtUtc, Array.AsReadOnly(_state.GroupIds.ToArray()),
                includeTimetableItems ? [.. AcademicExamPreparation.Project(items, HasExamScheduleQuote)
                    .Select(CopyItem), .. _timetableItems]
                    : items.Select(CopyItem).ToArray(),
                pending.Length, pending.Count(job => job.IsPreview),
                _state.PreviewConfirmed, _state.PreviewSeeded,
                CanSendToCurrentRecipient ? pending.Where(job => !IsFailed(job)).Select(job => (DateTimeOffset?)job.RetryAtUtc).Min() : null,
                _state.AuthorizationVersion, pending.Count(IsFailed), pending.Count(job => job.IsPreview && IsFailed(job)),
                _state.EnabledAtUtc is not null && _state.Recipient != _currentRecipient,
                includeTimetableItems ? Array.AsReadOnly(_state.Timetables) : null)
            {
                CommunityGroupIds = Array.AsReadOnly(_state.CommunityGroupIds),
                CommunityThroughUtc = _state.CommunityThroughUtc,
                CommunityAuthorizationVersion = _state.CommunityAuthorizationVersion
            };
        }
    }

    private bool HasExamScheduleQuote(AcademicSource source, string quote)
    {
        if (source.SentAtUtc == DateTimeOffset.MaxValue) return false;
        var scope = new QueryScope([source.GroupId], source.SentAtUtc, source.SentAtUtc.AddTicks(1), allowContext: true);
        var message = _archive.ReadAcademicContextReply(_accountId, scope, source.MessageId);
        return AcademicNoticeContextSelector.PlainText(message).Contains(quote, StringComparison.Ordinal);
    }

    public void Enable(IReadOnlyCollection<string> groupIds, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(groupIds);
        var groups = groupIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (groups.Length is < 1 or > MaximumAuthorizedGroups || groups.Any(group => !ValidGroupId(group)) || now == default)
            throw new ArgumentException("Invalid academic workflow group scope.", nameof(groupIds));
        lock (_sync)
        {
            if (CanSendToCurrentRecipient && _state.GroupIds.SequenceEqual(groups, StringComparer.Ordinal)) return;
            var authorizedGroups = groups.ToHashSet(StringComparer.Ordinal);
            var removed = _pending.Values.Where(job => !authorizedGroups.Contains(job.Source.GroupId))
                .Select(job => job.Source.MessageId).ToArray();
            var migrated = _state.Recipient == _currentRecipient ? [] : _pending.Values
                .Where(job => authorizedGroups.Contains(job.Source.GroupId))
                .Select(job => job with { Attempts = 0, RetryAtUtc = now, AuthorizationVersion = 0 }).ToArray();
            var community = _state.CommunityGroupIds.Where(group => !authorizedGroups.Contains(group)).ToArray();
            Persist(_state with
            {
                Enabled = true,
                Recipient = _currentRecipient,
                EnabledAtUtc = _state.EnabledAtUtc ?? now.ToUniversalTime(),
                GroupIds = groups,
                AuthorizationVersion = _state.AuthorizationVersion + 1,
                CommunityGroupIds = community,
                CommunityThroughUtc = community.Length == 0 ? null : _state.CommunityThroughUtc,
                CommunityAuthorizationVersion = _state.CommunityAuthorizationVersion +
                    (community.Length != _state.CommunityGroupIds.Length || community.Length > 0 && !CanSendToCurrentRecipient ? 1 : 0)
            }, migrated, NoHandledJobs, removed);
        }
    }

    internal void SelectProviderRecipient(bool useQwen, bool authorizeExistingScope)
    {
        var recipient = useQwen ? QwenRecipient : CodexRecipient;
        lock (_sync)
        {
            if (authorizeExistingScope && _state.Recipient is CodexRecipient or QwenRecipient &&
                _state.Recipient != recipient && _state.EnabledAtUtc is not null)
            {
                // The provider switch applies to the existing confirmed groups only.
                // Their archive and learning checkpoints are also valid for the new recipient.
                Persist(_state with
                {
                    Recipient = recipient,
                    ArchiveReconciliation = _state.ArchiveReconciliation is { } reconciliation &&
                        reconciliation.Recipient == _state.Recipient
                        ? reconciliation with { Recipient = recipient } : _state.ArchiveReconciliation
                });
            }
            _currentRecipient = recipient;
        }
    }

    public void Disable()
    {
        lock (_sync)
        {
            if (_state.Enabled)
                Persist(_state with
                {
                    Enabled = false,
                    AuthorizationVersion = _state.AuthorizationVersion + 1,
                    CommunityAuthorizationVersion = _state.CommunityAuthorizationVersion + (_state.CommunityGroupIds.Length == 0 ? 0 : 1)
                });
        }
    }

    public bool SeedPreview(IReadOnlyList<AcademicSource> sources, long authorizationVersion)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Count > MaximumPreviewSources) throw new InvalidOperationException("The academic preview exceeds its source limit.");
        lock (_sync)
        {
            if (!CanSendToCurrentRecipient || _state.AuthorizationVersion != authorizationVersion || _state.PreviewSeeded ||
                _state.EnabledAtUtc is not { } enabledAt)
                return false;
            var jobs = new Dictionary<string, AcademicJob>(StringComparer.Ordinal);
            var cutoff = enabledAt.AddDays(-7);
            foreach (var source in sources)
            {
                ValidateSource(source);
                if (!source.IsCommunity && source.SentAtUtc >= cutoff && source.SentAtUtc < enabledAt && IsAuthorized(source.GroupId) &&
                    !HasSeen(source.MessageId))
                    jobs.TryAdd(source.MessageId, new(source, true, 0, enabledAt, 0));
            }
            RequirePendingCapacity(jobs.Count);
            Persist(_state with { PreviewSeeded = true }, jobs.Values.ToArray(), NoHandledJobs, []);
            return true;
        }
    }

    public bool IsEnabledFor(string groupId)
    {
        lock (_sync) return _state.Enabled && IsAuthorized(groupId);
    }

    public bool Enqueue(AcademicSource source) => EnqueueBatch([source]) > 0;

    public int EnqueueBatch(IReadOnlyList<AcademicSource> sources, bool respectPreviewBoundary = false)
    {
        ArgumentNullException.ThrowIfNull(sources);
        lock (_sync)
        {
            if (!_state.Enabled || _state.EnabledAtUtc is not { } enabledAt) return 0;
            var jobs = new Dictionary<string, AcademicJob>(StringComparer.Ordinal);
            foreach (var source in sources)
            {
                ValidateSource(source);
                if (source.IsCommunity || !IsAuthorized(source.GroupId) || _processed.ContainsKey(source.MessageId)) continue;
                if (_pending.TryGetValue(source.MessageId, out var pending) &&
                    (!pending.IsPreview || respectPreviewBoundary)) continue;
                var isPreview = respectPreviewBoundary && !_state.PreviewConfirmed && source.SentAtUtc < enabledAt;
                jobs.TryAdd(source.MessageId, new(source, isPreview, 0, enabledAt, 0));
            }
            if (jobs.Count == 0) return 0;
            RequirePendingCapacity(jobs.Keys.Count(id => !_pending.ContainsKey(id)));
            Persist(_state, jobs.Values.ToArray(), NoHandledJobs, []);
            return jobs.Count;
        }
    }

    public IReadOnlyList<AcademicJob> GetDueJobs(DateTimeOffset now, int maximum, IReadOnlySet<string>? availableGroupIds = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximum, 1);
        lock (_sync)
        {
            if (!CanSendToCurrentRecipient) return [];
            return _pending.Values.Where(job => !IsFailed(job) && job.RetryAtUtc <= now &&
                    (availableGroupIds is null || availableGroupIds.Contains(job.Source.GroupId)))
                .OrderBy(job => job.IsPreview).ThenBy(job => job.Source.SentAtUtc).ThenBy(job => job.Source.MessageId, StringComparer.Ordinal)
                .Take(maximum).Select(job => job with { AuthorizationVersion = _state.AuthorizationVersion }).ToArray();
        }
    }

    public void Apply(AcademicJob job, IReadOnlyList<AcademicCandidate> candidates, DateTimeOffset now) =>
        ApplyBatch([(job, candidates)], now);

    internal IReadOnlyList<AcademicItem> GetModelContextItems(AcademicJob job,
        IReadOnlySet<string> contextMessageIds, int maximum)
    {
        ArgumentNullException.ThrowIfNull(contextMessageIds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        lock (_sync)
        {
            if (job.IsPreview || !IsCurrentJob(job) || !IsAuthorized(job.Source.GroupId) ||
                _state.EnabledAtUtc is not { } enabledAt) return [];
            var start = enabledAt.AddDays(-7);
            return _state.Items.Where(IsModelContextItem)
                .Select(item => (Item: item, Sources: ModelContextSources(item, job.Source, start).ToArray()))
                .Where(entry => entry.Sources.Length > 0)
                .OrderByDescending(entry => entry.Sources.Any(source => contextMessageIds.Contains(source.MessageId)))
                .ThenByDescending(entry => entry.Sources.Max(source => source.SentAtUtc))
                .ThenBy(entry => entry.Item.Id, StringComparer.Ordinal)
                .Take(maximum).Select(entry => CopyItem(entry.Item)).ToArray();
        }
    }

    private static bool IsModelContextItem(AcademicItem item) => !item.IsManual && !item.IsCompleted &&
        item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review &&
        item.Value.Change == AcademicChange.Create;

    private static IEnumerable<AcademicSource> ModelContextSources(AcademicItem item, AcademicSource trigger,
        DateTimeOffset start) => item.Sources.Where(source => !source.IsCommunity && source.GroupId == trigger.GroupId &&
        source.SentAtUtc >= start && (source.SentAtUtc < trigger.SentAtUtc ||
            source.SentAtUtc == trigger.SentAtUtc && StringComparer.Ordinal.Compare(source.MessageId, trigger.MessageId) < 0));

    internal AcademicItem? GetFollowUpTarget(AcademicJob trigger, AcademicSource earlier)
    {
        lock (_sync)
        {
            if (!IsCurrentJob(trigger) || earlier.GroupId != trigger.Source.GroupId || earlier.SentAtUtc >= trigger.Source.SentAtUtc)
                return null;
            var matching = _state.Items.Where(item => IsFollowUpTarget(item) && item.Sources.Any(source =>
                !source.IsCommunity && source.GroupId == earlier.GroupId && source.MessageId == earlier.MessageId)).Take(2).ToArray();
            return matching is [var target] ? target : null;
        }
    }

    private static bool IsFollowUpTarget(AcademicItem item) => !item.IsManual && !item.IsCompleted &&
        item.Status is AcademicItemStatus.Active or AcademicItemStatus.Preview or AcademicItemStatus.Review &&
        item.Value.Change == AcademicChange.Create && item.Value.UnrepresentableRange is null &&
        (item.Value.Date is null || item.Value.Time is null);

    public IReadOnlyList<AcademicSource> ApplyBatch(IReadOnlyList<(AcademicJob Job, IReadOnlyList<AcademicCandidate> Candidates)> results, DateTimeOffset now,
        IReadOnlyList<(AcademicJob Trigger, AcademicItem Original, AcademicCandidate Value)>? followUps = null,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicItem>>? modelContextItems = null,
        IReadOnlyList<AcademicNotice>? learningNotices = null)
    {
        ArgumentNullException.ThrowIfNull(results);
        lock (_sync)
        {
            var items = _state.Items.ToList();
            var handled = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            var acceptedSources = new List<AcademicSource>();
            foreach (var (job, candidates) in results.OrderBy(result => result.Job.Source.SentAtUtc))
            {
                if (!IsCurrentJob(job) || handled.ContainsKey(job.Source.MessageId)) continue;
                if (candidates.Count > MaximumResultsPerMessage)
                    throw new ArgumentException("Too many academic candidates for one message.", nameof(results));
                foreach (var candidate in candidates)
                {
                    ValidateCandidate(candidate, requireEvidence: true);
                    if (CandidateScheduleEvidence(candidate).Any(schedule => schedule.Source.GroupId != job.Source.GroupId))
                        throw new ArgumentException("Academic schedule context must belong to the same group.", nameof(results));
                    var item = new AcademicItem(NewId(), candidate with { TargetItemId = null }, AcademicItemStatus.Active, [job.Source]);
                    if (candidate.Change != AcademicChange.Create && candidate.TargetItemId is { } targetId)
                    {
                        var captured = modelContextItems?.GetValueOrDefault(job.Source.MessageId);
                        var target = ResolveModelContextTarget(items, job, candidate, targetId, captured);
                        if (target is null)
                        {
                            item = item with { Value = item.Value.RequireReview("目前无法核实这条消息要变更的原事项，请先核对对应安排。") };
                            if (job.IsPreview) AddPreview(items, item);
                            else AddReview(items, item, null);
                            continue;
                        }
                        item = item with { TargetItemId = target.Id, Value = item.Value with
                        {
                            Title = target.Value.Title,
                            DisplayTitle = target.Value.DisplayTitle
                        } };
                    }
                    if (job.IsPreview) AddPreview(items, item);
                    else Integrate(items, item, false, now);
                }
                handled.Add(job.Source.MessageId, job.Source.SentAtUtc);
                acceptedSources.Add(job.Source);
            }
            if (handled.Count == 0) return [];
            foreach (var (trigger, original, value) in followUps ?? [])
            {
                if (!handled.ContainsKey(trigger.Source.MessageId) || !IsCurrentJob(trigger)) continue;
                // The controller withheld this message's own Create results in favour of the follow-up, and the
                // message is marked processed below. A follow-up whose schedule conflicts with the original, or
                // that the model itself flagged, is therefore kept for review rather than dropped. When the user
                // edited the original, it already has the time, or another item holds it, skipping adds no duplicate.
                if (!IsFollowUpTarget(original) ||
                    value.Kind != original.Value.Kind || value.Change != AcademicChange.Create || value.NeedsReview ||
                    value.ScheduleEvidence is not { } evidence || evidence.Source.GroupId != trigger.Source.GroupId ||
                    evidence.Source.MessageId != trigger.Source.MessageId ||
                    !original.Sources.Any(source => !source.IsCommunity && source.GroupId == trigger.Source.GroupId &&
                        source.SentAtUtc < trigger.Source.SentAtUtc))
                {
                    if (value.NeedsReview && IsFollowUpTarget(original)) KeepUnmergedFollowUp(trigger, value);
                    continue;
                }
                var index = items.FindIndex(item => item.Id == original.Id && item == original);
                if (index < 0 || value.Date is null) continue;
                if (original.Value.Date is { } oldDate && oldDate != value.Date ||
                    original.Value.DateOptions is { } oldOptions && !oldOptions.Contains(value.Date.Value))
                {
                    KeepUnmergedFollowUp(trigger, value);
                    continue;
                }
                var dated = original.Value with { Date = original.Value.Date ?? value.Date, Time = original.Value.Time ?? value.Time,
                    EndTime = original.Value.EndTime ?? value.EndTime, ScheduleEvidence = evidence,
                    // A concrete time replaces the earlier wording ("另行通知"); keeping both is invalid.
                    ScheduleWording = (original.Value.Time ?? value.Time) is null ? original.Value.ScheduleWording : null,
                    Details = value.Details ?? original.Value.Details, DateOptions = null,
                    DateRole = value.DateRole ?? original.Value.DateRole,
                    MemoryRelevance = value.MemoryRelevance is { } hint && AcademicNoticeRelevance.IsValidMemoryHint(original.Value, hint)
                        ? hint : original.Value.MemoryRelevance };
                if (dated.Date == original.Value.Date && dated.Time == original.Value.Time) continue;
                // One follow-up that cannot be merged must not reject the whole batch.
                try { ValidateCandidate(dated, requireEvidence: true); }
                catch (ArgumentException) { KeepUnmergedFollowUp(trigger, value); continue; }
                var updated = original with { Value = dated };
                if (original.Status == AcademicItemStatus.Active && items.Any(item => item.Id != original.Id &&
                    item.Status == AcademicItemStatus.Active && item.Value.Date == dated.Date && SameSubject(item, updated)))
                    continue;
                items[index] = UpdateValue(original, dated, original.Sources, now);
            }

            void KeepUnmergedFollowUp(AcademicJob trigger, AcademicCandidate value)
            {
                // Only Create results were withheld from the message; other changes were applied as usual.
                if (value.Change != AcademicChange.Create) return;
                var kept = (value with { TargetItemId = null })
                    .RequireReview(value.ReviewReason ?? "这条后续消息补充的时间未能自动合并到原事项（例如日期与原事项不一致），请核对。");
                // A value that is not a valid item on its own is not stored; the message text stays in the archive.
                try { ValidateCandidate(kept, requireEvidence: true); }
                catch (ArgumentException) { return; }
                var review = new AcademicItem(NewId(), kept, AcademicItemStatus.Review, [trigger.Source]);
                if (trigger.IsPreview) AddPreview(items, review);
                else AddReview(items, review, null);
            }
            var overflow = Math.Max(0, _processed.Count + handled.Count - MaximumProcessedJobs);
            var removed = _processed.OrderBy(pair => pair.Value).Take(overflow).Select(pair => pair.Key).ToArray();
            var learned = WithLearningSummaries(_state with { Items = items.ToArray() }, learningNotices,
                results.Where(result => handled.ContainsKey(result.Job.Source.MessageId))
                    .DistinctBy(result => result.Job.Source.MessageId)
                    .ToDictionary(result => result.Job.Source.MessageId, result => result.Candidates, StringComparer.Ordinal), now);
            Persist(learned, [], handled, removed);
            return acceptedSources;
        }
    }

    private AcademicItem? ResolveModelContextTarget(List<AcademicItem> items, AcademicJob job, AcademicCandidate change,
        string targetId, IReadOnlyList<AcademicItem>? captured)
    {
        if (job.IsPreview || !IsAuthorized(job.Source.GroupId) || _state.EnabledAtUtc is not { } enabledAt ||
            captured?.FirstOrDefault(item => item.Id == targetId) is not { } previous) return null;
        var current = items.FirstOrDefault(item => item.Id == targetId);
        if (current is null || !IsModelContextItem(current) || current.Value.Kind != change.Kind ||
            current.Status != previous.Status || current.Value != previous.Value ||
            !current.Sources.SequenceEqual(previous.Sources) ||
            !ModelContextSources(current, job.Source, enabledAt.AddDays(-7)).Any(source =>
                source.PublisherKey is not null && source.PublisherKey == job.Source.PublisherKey)) return null;
        return current;
    }

    public void Retry(AcademicJob job, DateTimeOffset now)
    {
        lock (_sync)
        {
            if (!IsCurrentJob(job)) return;
            var attempts = Math.Min(job.Attempts + 1, MaximumAttempts);
            var retryAt = attempts == MaximumAttempts ? DateTimeOffset.MaxValue : now.AddSeconds(10 * (1 << job.Attempts));
            var updated = job with { Attempts = attempts, RetryAtUtc = retryAt, AuthorizationVersion = 0 };
            Persist(_state, [updated], NoHandledJobs, []);
        }
    }

    public void RetryPending(DateTimeOffset now)
    {
        lock (_sync)
        {
            if (!CanSendToCurrentRecipient) return;
            var delayed = _pending.Values.Where(job => job.RetryAtUtc > now)
                .Select(job => job with { Attempts = 0, RetryAtUtc = now }).ToArray();
            if (delayed.Length > 0) Persist(_state, delayed, NoHandledJobs, []);
        }
    }

    internal AcademicItem[]? GetScheduleRepairItems(string[] groups)
    {
        lock (_sync)
        {
            var sameGroups = _state.ScheduleRepairGroups.SequenceEqual(groups, StringComparer.Ordinal);
            if (_state.ScheduleRepairVersion >= CurrentScheduleRepairVersion && sameGroups) return null;
            var repairAllSourceSchedules = !sameGroups || _state.ScheduleRepairVersion < SourceScheduleRepairVersion;
            var legacyDismissed = LegacyDismissedItemIds();
            return _state.Items.Where(item => !item.RemovedFromUnrelated &&
                item.Sources.Any(source => !source.IsCommunity && groups.Contains(source.GroupId, StringComparer.Ordinal)) &&
                (NeedsLegacyCalendarRepair(item, legacyDismissed) || !item.IsManual && !item.IsCompleted &&
                item.Status is AcademicItemStatus.Active or AcademicItemStatus.Preview or AcademicItemStatus.Review &&
                item.Value.Change != AcademicChange.Cancel &&
                (CanRecoverRejectedClock(item) || repairAllSourceSchedules &&
                item.Disposition is not (AcademicItemDisposition.Held or AcademicItemDisposition.Read) &&
                (item.Value.Time is null || item.Value.EndTime is null ||
                    item.Value.Title == "待核对的学业事项" || item.Sources.Any(source =>
                        AcademicNoticeExtractor.HasUnrepresentableScheduleRange(item.Value, source.SentAtUtc)))))).ToArray();
        }
    }

    private static bool CanRecoverRejectedClock(AcademicItem item) => !item.IsAdopted &&
        item.GetDisposition() is AcademicItemDisposition.Pending or AcademicItemDisposition.Held &&
        item.Value is { Time: null, ReviewReasonOrigin: AcademicReviewReasonOrigin.Rule,
            ReviewReason: AcademicCandidate.UngroundedTimeReviewReason };

    internal bool ApplyScheduleRepairs(string[] groups, IReadOnlyList<(AcademicItem Original, AcademicCandidate Value)> repairs)
    {
        lock (_sync)
        {
            var sameGroups = _state.ScheduleRepairGroups.SequenceEqual(groups, StringComparer.Ordinal);
            if (_state.ScheduleRepairVersion >= CurrentScheduleRepairVersion && sameGroups) return false;
            // A concurrent edit or review takes precedence over the local repair.
            var changed = false;
            var items = _state.Items.ToList();
            var legacyDismissed = LegacyDismissedItemIds();
            var indexes = items.Select((item, index) => (item.Id, index)).ToDictionary(entry => entry.Id, entry => entry.index);
            foreach (var (original, value) in repairs)
            {
                if (!indexes.TryGetValue(original.Id, out var index) || items[index] != original) continue;
                var restoreCalendar = NeedsLegacyCalendarRepair(original, legacyDismissed);
                var placement = restoreCalendar ? SourceCalendarPlacement(value) : original.CalendarPlacement;
                if (restoreCalendar && placement is null) continue;
                if (!restoreCalendar && CanRecoverRejectedClock(original) && value.Time is { } clock &&
                    placement is { PreserveSourceTiming: true, Time: null } && placement.Date == value.Date)
                    placement = placement with { Time = clock };
                var rangeNeedsReview = value.NeedsReview &&
                    value.ReviewReasonOrigin == AcademicReviewReasonOrigin.Rule &&
                    value.ReviewReason == AcademicNoticeExtractor.UnrepresentableRangeReviewReason;
                // A locally proven parser error may demote an automatic schedule, but a
                // recorded user adoption/edit is a decision to preserve, not a migration input.
                if (rangeNeedsReview && (original.IsManual || original.IsCompleted || original.IsAdopted || original.Disposition is not null ||
                    (_state.Feedback ?? []).Any(entry => entry.ItemId == original.Id &&
                        entry.Action is AcademicFeedbackAction.Accepted or AcademicFeedbackAction.Edited))) continue;
                var safeValue = value.MemoryRelevance is { } hint && !AcademicNoticeRelevance.IsValidMemoryHint(value, hint)
                    ? value with { MemoryRelevance = null } : value;
                ValidateCandidate(safeValue, requireEvidence: true);
                var repaired = original with { Value = safeValue, CalendarPlacement = placement,
                    Status = rangeNeedsReview && original.Status == AcademicItemStatus.Active
                        ? AcademicItemStatus.Review : original.Status };
                if (repaired.Status == AcademicItemStatus.Active && items.Any(item => item.Id != original.Id &&
                    item.Status == AcademicItemStatus.Active && item.Value.Date == value.Date && SameSubject(item, repaired)))
                    continue;
                items[index] = repaired;
                changed = true;
            }
            if (!sameGroups || _state.ScheduleRepairVersion < SourceScheduleRepairVersion)
                changed |= RepairSavedVenueDuplicates(items, groups.ToHashSet(StringComparer.Ordinal));
            changed |= RepairSavedOfficialRepeats(items, groups.ToHashSet(StringComparer.Ordinal));
            Persist(_state with { ScheduleRepairVersion = CurrentScheduleRepairVersion, ScheduleRepairGroups = groups.ToArray(), Items = items.ToArray() });
            return changed;
        }
    }

    public void ConfirmPreview()
    {
        lock (_sync)
        {
            if (_state.PreviewConfirmed) return;
            if (!_state.PreviewSeeded || _pending.Values.Any(job => job.IsPreview))
                throw new InvalidOperationException("The academic preview is still being prepared.");
            var items = _state.Items.Where(item => item.Status != AcademicItemStatus.Preview).ToList();
            foreach (var item in _state.Items.Where(item => item.Status == AcademicItemStatus.Preview)
                .OrderBy(item => item.Sources.Min(source => source.SentAtUtc)))
            {
                if (item.Disposition is not null)
                    items.Add(item with { Status = item.Value.NeedsReview ? AcademicItemStatus.Review : AcademicItemStatus.Active });
                else Integrate(items, item with { Status = AcademicItemStatus.Active }, false, DateTimeOffset.UtcNow);
            }
            Persist(_state with { Items = items.ToArray(), PreviewConfirmed = true });
        }
    }

    public void Approve(string id) => Approve(id, null);

    internal void Approve(string id, string? userReason)
    {
        lock (_sync)
        {
            var item = _state.Items.FirstOrDefault(item => item.Id == id && item.Status == AcademicItemStatus.Review);
            if (item is null) return;
            var items = _state.Items.Where(existing => existing.Id != id).ToList();
            var accepted = item with { Value = item.Value.ClearReview(), Status = AcademicItemStatus.Active, IsAdopted = true };
            if (IsCommunityOnly(item))
                items.Add(accepted with
                {
                    Status = item.Value.Change == AcademicChange.Cancel ? AcademicItemStatus.Cancelled : AcademicItemStatus.Active,
                    TargetItemId = null
                });
            else Integrate(items, accepted, true, DateTimeOffset.UtcNow);
            Persist(WithFeedback(_state with { Items = items.ToArray() }, item, AcademicFeedbackAction.Accepted, reason: userReason));
        }
    }

    public void Dismiss(string id) => Dismiss(id, null);

    internal void Dismiss(string id, string? userReason) => EditItem(id,
        item => item with { Status = AcademicItemStatus.Dismissed }, recordIgnored: true, userReason: userReason);

    public void SetCompleted(string id, bool completed) => EditItem(id,
        item => (item.Status == AcademicItemStatus.Active || item.Disposition == AcademicItemDisposition.Held &&
            item.Status is AcademicItemStatus.Review or AcademicItemStatus.Preview) && item.Value.Kind == AcademicItemKind.Task
            ? item with
            {
                IsCompleted = completed,
                IsAdopted = item.IsAdopted || item.Disposition is null && !item.IsManual && (item.IsCompleted || completed)
            } : item);

    public void SaveManual(string? id, AcademicCandidate value) => SaveManual(id, value, null);

    internal void SaveManual(string? id, AcademicCandidate value, string? userReason)
    {
        ValidateCandidate(value, requireEvidence: false);
        lock (_sync)
        {
            var items = _state.Items.ToList();
            var next = _state;
            var index = id is null ? -1 : items.FindIndex(item => item.Id == id && !item.RemovedFromUnrelated);
            if (id is not null && index < 0) throw new InvalidOperationException("The academic item is no longer available.");
            var normalized = value.ClearReview() with { Title = value.Title.Trim(), Change = AcademicChange.Create };
            if (index < 0)
                items.Add(new(NewId(), normalized with { Evidence = string.Empty, ScheduleWording = null }, AcademicItemStatus.Active, [], IsManual: true));
            else
            {
                var item = items[index];
                var displayedSchedule = item.GetCalendarItem()?.Value ?? item.Value;
                var sameSchedule = MatchesSchedule(normalized, item.Value) || MatchesSchedule(normalized, displayedSchedule);
                var edited = normalized with { Evidence = item.Value.Evidence,
                    SubjectEvidence = normalized.Title == item.Value.Title || normalized.Title == item.Value.DisplayTitle
                        ? item.Value.SubjectEvidence : null,
                    Date = sameSchedule ? item.Value.Date : normalized.Date,
                    Time = sameSchedule ? item.Value.Time : normalized.Time,
                    EndTime = sameSchedule ? item.Value.EndTime : normalized.EndTime,
                    DateOptions = sameSchedule ? item.Value.DateOptions : null,
                    DateRole = sameSchedule ? item.Value.DateRole : null,
                    ScheduleWording = sameSchedule ? item.Value.ScheduleWording : null,
                    ScheduleEvidence = sameSchedule ? item.Value.ScheduleEvidence : null,
                    Registration = normalized.Kind == item.Value.Kind ? item.Value.Registration : null,
                    ScheduleProposals = normalized.Kind == item.Value.Kind ? item.Value.ScheduleProposals : null };
                items[index] = UpdateValue(item, edited, item.Sources, DateTimeOffset.UtcNow) with
                {
                    IsManual = true,
                    Disposition = !sameSchedule && item.Disposition == AcademicItemDisposition.Held &&
                        item.Participation != AcademicParticipationDecision.Participating ? null : item.Disposition,
                    CalendarPlacement = sameSchedule ? item.CalendarPlacement : null,
                    Participation = edited.Registration is null ? null : item.Participation,
                    IsCompleted = normalized.Kind == AcademicItemKind.Task && item.IsCompleted
                };
                next = WithFeedback(next, item, AcademicFeedbackAction.Edited, edited, userReason);
            }
            Persist(next with { Items = items.ToArray() });
        }
    }

    private static bool MatchesSchedule(AcademicCandidate left, AcademicCandidate right) =>
        left.Kind == right.Kind && left.Date == right.Date && left.Time == right.Time && left.EndTime == right.EndTime;

    private void EditItem(string id, Func<AcademicItem, AcademicItem> edit, bool recordIgnored = false, string? userReason = null)
    {
        lock (_sync)
        {
            var items = _state.Items.ToArray();
            var index = Array.FindIndex(items, item => item.Id == id);
            if (index < 0) return;
            var original = items[index];
            var next = edit(original);
            if (next == original) return;
            items[index] = next;
            var state = _state with { Items = items };
            if (recordIgnored && original.Status == AcademicItemStatus.Review)
                state = WithFeedback(state, original, AcademicFeedbackAction.Ignored, reason: userReason);
            Persist(state);
        }
    }

    private static void AddPreview(List<AcademicItem> items, AcademicItem incoming)
    {
        if (WasRemovedFromUnrelated(items, incoming)) return;
        if (TryMergeOfficialRepeat(items, incoming, preview: true)) return;
        var index = items.FindIndex(item => item.Status == AcademicItemStatus.Preview &&
            item.Value.Change == incoming.Value.Change && SameOccurrence(item, incoming));
        if (index < 0)
        {
            items.Add(incoming with { Status = AcademicItemStatus.Preview });
            return;
        }
        var existing = items[index];
        items[index] = existing with
        {
            Value = existing.Value.NeedsReview && !incoming.Value.NeedsReview
                ? MergeProposalReview(existing, WithoutConflictingExclusion(incoming.Value with
                {
                    LearnedRelevance = AcademicNoticeRelevance.CarryLearnedHint(incoming.Value, existing.Value.LearnedRelevance)
                }, existing.Value), incoming.Value) : MergeDuplicateRelevance(existing, incoming.Value),
            Sources = MergeSources(existing.Sources, incoming.Sources)
        };
    }

    private void Integrate(List<AcademicItem> items, AcademicItem incoming, bool approved, DateTimeOffset now)
    {
        if (!approved && WasRemovedFromUnrelated(items, incoming)) return;
        if (!approved && (TryApplyVenueCorrection(items, incoming, now) || TryAttachVenueReminder(items, incoming)))
            return;
        var value = incoming.Value;
        if (value.Change == AcademicChange.Create)
        {
            if (!approved && TryMergeOfficialRepeat(items, incoming)) return;
            if (!approved && TryAttachToRegistrationSession(items, incoming)) return;
            if (!approved) incoming = PromoteCommunityCorroboration(items, incoming);
            var exact = items.FindIndex(item => !item.RemovedFromUnrelated && !IsCommunityOnly(item) &&
                (item.Status is AcademicItemStatus.Active or AcademicItemStatus.Dismissed or AcademicItemStatus.Cancelled) &&
                SameOccurrence(item, incoming));
            // An item may still carry its original Review status after a user has filed it.
            if (exact < 0)
                exact = items.FindIndex(item => item.Disposition is not null && !item.RemovedFromUnrelated &&
                    !IsCommunityOnly(item) && item.Status == AcademicItemStatus.Review && SameOccurrence(item, incoming));
            if (exact >= 0)
            {
                var existing = items[exact];
                if (existing.Status is AcademicItemStatus.Active or AcademicItemStatus.Review)
                    items[exact] = existing with
                    {
                        Value = existing.IsManual ? MergeProposalReview(existing, existing.Value, incoming.Value) :
                            MergeDuplicateRelevance(existing, incoming.Value),
                        Sources = MergeSources(existing.Sources, incoming.Sources),
                        IsAdopted = existing.IsAdopted || approved
                    };
                return;
            }
            var conflicts = items.Where(item => !IsCommunityOnly(item) && item.Status == AcademicItemStatus.Active &&
                item.Value.Date == value.Date && SameSubject(item, incoming)).ToArray();
            var createReviewRule = conflicts.Length > 0
                ? "已有名称和日期相同、其他安排不同的事项，请核对是重复通知还是新安排。"
                : value.Kind == AcademicItemKind.Event && value.Date is null && value.ReviewReason is null
                    ? "尚未确认日程的具体日期。"
                    : null;
            if (!approved && (value.NeedsReview || createReviewRule is not null))
            {
                if (createReviewRule is not null) incoming = incoming with { Value = value.RequireReview(createReviewRule) };
                AddReview(items, incoming, conflicts.Length == 1 ? conflicts[0].Id : null);
                return;
            }
            if (approved && incoming.TargetItemId is { } targetId &&
                items.FindIndex(item => !IsCommunityOnly(item) && item.Id == targetId && item.Status == AcademicItemStatus.Active) is var index && index >= 0)
            {
                var existing = items[index];
                items[index] = UpdateValue(existing, MergeProposalReview(existing, ApplyUpdate(existing.Value, value), value),
                    MergeSources(existing.Sources, incoming.Sources), now) with
                    { IsAdopted = true };
                return;
            }
            items.Add(incoming);
            return;
        }

        var matching = items.Where(item => !IsCommunityOnly(item) &&
            (incoming.TargetItemId is { } targetId
                ? item.Id == targetId && (item.Status == AcademicItemStatus.Active ||
                    item.Status == AcademicItemStatus.Review && value.Change == AcademicChange.Update)
                : item.Status == AcademicItemStatus.Active && SameSubject(item, incoming))).ToArray();
        var target = matching.Length == 1 ? matching[0] : null;
        if (!approved)
        {
            string? changeReviewRule = null;
            if (target is null)
                changeReviewRule = matching.Length > 1
                    ? "找到多个可能对应的事项，无法确定这条消息要变更哪一项。"
                    : "没有找到可核实的原事项，无法自动应用这次变更。";
            else if (target.IsManual)
                changeReviewRule = "原事项由你手动维护，变更需要你确认。";
            else if (!HasMatchingPublisher(target, incoming))
                changeReviewRule = "这条变更的发布者与原安排无法核对为同一来源。";
            else if (target.Sources.Any(source => !source.IsCommunity &&
                source.SentAtUtc > incoming.Sources.Where(other => !other.IsCommunity).Max(other => other.SentAtUtc)))
                changeReviewRule = "原事项有更新的来源消息，不能直接应用这条较早的变更。";
            if (changeReviewRule is not null || value.NeedsReview)
            {
                if (changeReviewRule is not null) incoming = incoming with { Value = value.RequireReview(changeReviewRule) };
                AddReview(items, incoming, target?.Id);
                return;
            }
        }
        if (target is null)
        {
            items.Add(incoming with { Status = value.Change == AcademicChange.Cancel ? AcademicItemStatus.Cancelled : AcademicItemStatus.Active });
            return;
        }
        var updatedValue = value.Change == AcademicChange.Cancel
            ? target.Value.ClearReview() with { Evidence = value.Evidence, Details = value.Details ?? target.Value.Details,
                MemoryRelevance = null, LearnedRelevance = null, ScheduleWording = null }
            : ApplyUpdate(target.Value, value);
        if (target.Status == AcademicItemStatus.Review && value.Change != AcademicChange.Cancel)
            updatedValue = updatedValue.RequireReview("这条消息补充了原事项的信息，原事项仍需确认后采用。");
        if (value.Change != AcademicChange.Cancel)
        {
            if (incoming.Sources.FirstOrDefault() is { } source) updatedValue = RetainUserSchedule(target, updatedValue, source);
            updatedValue = MergeProposalReview(target, updatedValue, value);
        }
        items[items.IndexOf(target)] = UpdateValue(target, updatedValue, MergeSources(target.Sources, incoming.Sources), now) with
        {
            Status = value.Change == AcademicChange.Cancel ? AcademicItemStatus.Cancelled : target.Status,
            IsAdopted = target.IsAdopted || approved
        };
    }

    private static void AddReview(List<AcademicItem> items, AcademicItem incoming, string? targetId)
    {
        if (WasRemovedFromUnrelated(items, incoming)) return;
        if (incoming.Value.ReviewReason is null)
            incoming = incoming with { Value = incoming.Value.RequireReview("此事项被标为待确认，但没有记录具体原因，请核对原文。") };
        var index = items.FindIndex(item => item.Status == AcademicItemStatus.Review &&
            IsCommunityOnly(item) == IsCommunityOnly(incoming) &&
            item.Value.Change == incoming.Value.Change && SameOccurrence(item, incoming));
        if (index < 0)
        {
            items.Add(incoming with { Status = AcademicItemStatus.Review, TargetItemId = targetId });
            return;
        }
        var existing = items[index];
        var merged = MergeDuplicateRelevance(existing, incoming.Value);
        if (merged.ReviewReason is null && merged.Evidence == incoming.Value.Evidence)
            merged = merged with { NeedsReview = true, ReviewReason = incoming.Value.ReviewReason,
                ReviewReasonOrigin = incoming.Value.ReviewReasonOrigin };
        items[index] = existing with { Value = merged,
            Sources = MergeSources(existing.Sources, incoming.Sources) };
    }

    private static AcademicCandidate MergeDuplicateRelevance(AcademicItem retained, AcademicCandidate incoming)
    {
        var existing = MergeProposalReview(retained, retained.Value, incoming);
        existing = existing with { Registration = MergeRegistration(existing.Registration, incoming.Registration) };
        if (incoming.MemoryRelevance is not { } hint) return existing;
        if (existing.Evidence == incoming.Evidence)
            return WithoutConflictingExclusion(existing with { MemoryRelevance = hint }, existing);
        return WithoutConflictingExclusion(existing, incoming);
    }

    private static bool WasRemovedFromUnrelated(IEnumerable<AcademicItem> items, AcademicItem incoming) =>
        items.Any(item => item.RemovedFromUnrelated && item.Value.Change == incoming.Value.Change &&
            (SameOccurrence(item, incoming) || SameCommunityOccurrence(item, incoming) || SameRemovedNotice(item, incoming)));

    private static bool SameRemovedNotice(AcademicItem removed, AcademicItem incoming)
    {
        var previous = removed.Value;
        var current = incoming.Value;
        if (previous.Kind != current.Kind || Normalize(previous.Audience) != Normalize(current.Audience) ||
            previous.Date is not null && current.Date is not null && previous.Date != current.Date ||
            previous.Time is not null && current.Time is not null && previous.Time != current.Time ||
            !removed.Sources.Any(source => incoming.Sources.Any(other => source.GroupId == other.GroupId &&
                source.MessageId == other.MessageId))) return false;
        return SameSubject(removed, incoming);
    }

    private static AcademicCandidate WithoutConflictingExclusion(AcademicCandidate value, AcademicCandidate alternative) =>
        value.MemoryRelevance is { Kind: AcademicRelevanceKind.Unrelated } hint &&
        alternative.MemoryRelevance is { Kind: not AcademicRelevanceKind.Unrelated } other &&
        hint.MemoryFingerprint == other.MemoryFingerprint ? value with
        {
            MemoryRelevance = AcademicNoticeRelevance.IsValidMemoryHint(value, other) ? other : null
        } : value;

    private static AcademicCandidate ApplyUpdate(AcademicCandidate previous, AcademicCandidate change) => change.ClearReview() with
    {
        Course = change.Course ?? previous.Course,
        GroupCourse = change.GroupCourse ?? previous.GroupCourse,
        Date = change.UnrepresentableRange is null && change.DateOptions is null ? change.Date ?? previous.Date : null,
        Time = change.UnrepresentableRange is null && change.DateOptions is null && change.ScheduleWording is null ? change.Time ?? previous.Time : null,
        EndTime = change.UnrepresentableRange is null && change.DateOptions is null && change.ScheduleWording is null
            ? change.EndTime ?? (change.Time is null ? previous.EndTime : null) : null,
        DateOptions = change.UnrepresentableRange is null && change.Date is null ? change.DateOptions ?? previous.DateOptions : null,
        DateRole = change.UnrepresentableRange is null ? change.DateRole ?? previous.DateRole : null,
        DisplayTitle = change.DisplayTitle ?? previous.DisplayTitle,
        Location = change.Location ?? previous.Location,
        Details = change.Details ?? previous.Details,
        Audience = change.Audience ?? previous.Audience,
        Registration = MergeRegistration(previous.Registration, change.Registration, replaceMatchingSchedule: true),
        // An update that brings no new timing (only details, audience, place...) keeps a saved date range or
        // whole-day wording instead of silently erasing it.
        UnrepresentableRange = change.UnrepresentableRange ??
            (HasNoTiming(change) ? previous.UnrepresentableRange : null),
        ScheduleWording = change.ScheduleWording ??
            (HasNoTiming(change) && previous.UnrepresentableRange is null ? previous.ScheduleWording : null),
        Change = AcademicChange.Create
    };

    private static bool HasNoTiming(AcademicCandidate change) => change.Date is null && change.Time is null &&
        change.EndTime is null && change.DateOptions is null && change.UnrepresentableRange is null && change.ScheduleWording is null;

    private static AcademicItem UpdateValue(AcademicItem item, AcademicCandidate value, IReadOnlyList<AcademicSource> sources,
        DateTimeOffset now) => item with
    {
        Value = value,
        Sources = sources,
        PreviousValues = item.Value == value ? item.PreviousValues :
            new[] { new AcademicRevision(item.Value, item.Sources.FirstOrDefault(), now) }
                .Concat(item.PreviousValues ?? []).Take(MaximumRevisionsPerItem).ToArray()
    };

    private static IReadOnlyList<AcademicSource> MergeSources(IReadOnlyList<AcademicSource> existing, IReadOnlyList<AcademicSource> incoming) =>
        incoming.Concat(existing).DistinctBy(source => source.MessageId, StringComparer.Ordinal).Take(MaximumSourcesPerItem).ToArray();

    /// <summary>
    /// A separate activity item for a session that a saved registration already lists (the same activity on the same
    /// day, at the same time when both state one, from the same group) is the same arrangement: its source joins that
    /// registration instead of a second item. Only a single unambiguous registration qualifies.
    /// </summary>
    private static bool TryAttachToRegistrationSession(List<AcademicItem> items, AcademicItem incoming)
    {
        var value = incoming.Value;
        if (value.Kind != AcademicItemKind.Event || value.Registration is not null || value.Date is not { } date ||
            value.LearnedRelevance is not null || value.NeedsReview) return false;
        var topic = Normalize(value.Title);
        var display = Normalize(value.DisplayTitle);
        var matches = items.Where(item => !item.RemovedFromUnrelated && !item.IsManual &&
            item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review &&
            item.Value.Registration is { } registration &&
            item.Sources.Any(source => incoming.Sources.Any(other => other.GroupId == source.GroupId && other.IsCommunity == source.IsCommunity)) &&
            SameActivity(Normalize(registration.ActivityTitle)) &&
            registration.GetSessions().Any(session => session.Date == date &&
                (session.Time is null || value.Time is null || session.Time == value.Time)))
            .Take(2).ToArray();
        if (matches is not [var match]) return false;
        items[items.IndexOf(match)] = match with { Sources = MergeSources(match.Sources, incoming.Sources) };
        return true;

        bool SameActivity(string activity) => activity.Length >= 4 &&
            (topic.Contains(activity, StringComparison.Ordinal) || display.Contains(activity, StringComparison.Ordinal) ||
                topic.Length >= 4 && activity.Contains(topic, StringComparison.Ordinal));
    }

    private static bool SameOccurrence(AcademicItem left, AcademicItem right) => SameSubject(left, right) &&
        !RegistrationSchedulesConflict(left.Value.Registration, right.Value.Registration) &&
        left.Value.Date == right.Value.Date && left.Value.Time == right.Value.Time && left.Value.EndTime == right.Value.EndTime &&
        left.Value.ScheduleWording == right.Value.ScheduleWording &&
        left.Value.UnrepresentableRange == right.Value.UnrepresentableRange &&
        left.Value.DateOptions.GetValueOrDefault().AsSpan().SequenceEqual(right.Value.DateOptions.GetValueOrDefault().AsSpan()) &&
        Normalize(left.Value.Location) == Normalize(right.Value.Location) &&
        Normalize(left.Value.Audience) == Normalize(right.Value.Audience);

    private static bool SameSubject(AcademicItem left, AcademicItem right)
    {
        var course = Normalize(left.Value.Course);
        var audience = Normalize(left.Value.Audience);
        var otherAudience = Normalize(right.Value.Audience);
        var sameTitle = left.Value.Registration is not null && right.Value.Registration is not null
            ? CompatibleRegistrationSubjects(left.Value.Registration, right.Value.Registration)
            : Normalize(left.Value.Title) == Normalize(right.Value.Title);
        return left.Value.Kind == right.Value.Kind && sameTitle &&
            course == Normalize(right.Value.Course) &&
            // Explicit audience branches are independent items, not competing arrangements. Missing
            // audience information still follows the existing ambiguity checks; an explicit target
            // remains the mechanism for a model to request an intentional audience update.
            (audience.Length == 0 || otherAudience.Length == 0 || audience == otherAudience) &&
            (course.Length > 0 || left.Sources.Any(source => right.Sources.Any(other => other.GroupId == source.GroupId)) ||
                left.Value.Evidence.Length >= 16 && Normalize(left.Value.Evidence) == Normalize(right.Value.Evidence));
    }

    private static bool HasMatchingPublisher(AcademicItem target, AcademicItem incoming) =>
        incoming.Sources.Any(source => !source.IsCommunity && source.PublisherKey is not null &&
            target.Sources.Any(previous => !previous.IsCommunity && previous.GroupId == source.GroupId &&
                previous.PublisherKey == source.PublisherKey));

    private static string Normalize(string? value) => value is null ? string.Empty :
        string.Concat(value.Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private void Persist(AcademicWorkflowState next) => Persist(next, [], NoHandledJobs, []);

    private void Persist(AcademicWorkflowState next, IReadOnlyList<AcademicJob> jobs,
        IReadOnlyDictionary<string, DateTimeOffset> handled, IReadOnlyList<string> removed)
    {
        if (next.Items.Length > MaximumItems)
            throw new InvalidOperationException("The academic workflow has reached its item limit.");
        next = PruneRegistrationSessionSelections(next);
        next = next with { Revision = _state.Revision + 1 };
        var payload = JsonSerializer.Serialize(next, JsonOptions);
        var rows = jobs.Select(job => new ArchiveAcademicWorkflowJob(job.Source.MessageId, job.Source.SentAtUtc.UtcTicks,
                JsonSerializer.Serialize(job, JsonOptions)))
            .Concat(handled.Select(pair => new ArchiveAcademicWorkflowJob(pair.Key, pair.Value.UtcTicks, null))).ToArray();
        _archive.WriteAcademicWorkflowState(_accountId, _previousPayload, payload, rows, removed);
        foreach (var id in removed)
        {
            _pending.Remove(id);
            _processed.Remove(id);
        }
        foreach (var pair in handled)
        {
            _pending.Remove(pair.Key);
            _processed[pair.Key] = pair.Value;
        }
        foreach (var job in jobs)
        {
            _processed.Remove(job.Source.MessageId);
            _pending[job.Source.MessageId] = job;
        }
        _state = next;
        _previousPayload = payload;
    }

    private void RequirePendingCapacity(int additional)
    {
        if (_pending.Count + additional > MaximumPendingJobs)
            throw new InvalidOperationException("The academic workflow has reached its pending message limit.");
    }

    private bool HasSeen(string messageId) => _pending.ContainsKey(messageId) || _processed.ContainsKey(messageId);

    private static bool IsFailed(AcademicJob job) => job.RetryAtUtc == DateTimeOffset.MaxValue;

    private bool IsAuthorized(string groupId) => _state.GroupIds.Contains(groupId, StringComparer.Ordinal);

    private bool CanSendToCurrentRecipient => _state.Enabled && _state.Recipient == _currentRecipient;

    private bool IsCurrentJob(AcademicJob job) =>
        CanSendToCurrentRecipient && job.AuthorizationVersion == _state.AuthorizationVersion &&
        _pending.TryGetValue(job.Source.MessageId, out var pending) &&
        (pending with { AuthorizationVersion = job.AuthorizationVersion }) == job;

    private static AcademicWorkflowState ReadState(string payload)
    {
        var state = JsonSerializer.Deserialize<AcademicWorkflowState>(payload, JsonOptions)
            ?? throw new InvalidDataException("Invalid academic workflow state.");
        if (state.Revision < 1 || state.GroupIds is null || state.Items is null || state.ScheduleRepairGroups is null ||
            state.GroupIds.Length > MaximumAuthorizedGroups || state.GroupIds.Any(group => !ValidGroupId(group)) ||
            state.ScheduleRepairGroups.Length > MaximumAuthorizedGroups ||
            state.ScheduleRepairGroups.Any(group => !ValidGroupId(group)) ||
            state.Items.Length > MaximumItems || state.Items.Any(item => !ValidItemDisposition(item) || !ValidRegistration(item.Value) ||
                !ValidStoredProposalReview(item) ||
                !ValidStandaloneReview(item.StandaloneReview)) ||
            !ValidCommunityScope(state) || !ValidFeedback(state.Feedback) || !ValidLearning(state.Learning) ||
            state.Enabled && (state.EnabledAtUtc is null || state.GroupIds.Length + state.CommunityGroupIds.Length == 0) ||
            state.PreviewConfirmed && !state.PreviewSeeded || !ValidResummary(state.Resummary) || !ValidArchiveRefresh(state.ArchiveRefresh) ||
            !ValidArchiveReconciliation(state.ArchiveReconciliation) || !ValidReadingRules(state.ReadingRules))
            throw new InvalidDataException("Invalid academic workflow state.");
        return state with { Items = RestoreLegacyAdoptions(state), Timetables = ReadTimetables(state.Timetables) };
    }

    private static AcademicItem CopyItem(AcademicItem item) => item with
    {
        Sources = Array.AsReadOnly(item.Sources.ToArray()),
        PreviousValues = item.PreviousValues is { } previous ? Array.AsReadOnly(previous.ToArray()) : null
    };

    private static void ValidateSource(AcademicSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!HasValidSourceMetadata(source))
            throw new ArgumentException("Invalid academic source metadata.", nameof(source));
    }

    private static bool HasValidSourceMetadata(AcademicSource source) =>
        ValidIdentifier(source.MessageId) && ValidGroupId(source.GroupId) && source.SentAtUtc != default &&
        !string.IsNullOrWhiteSpace(source.GroupName) && source.GroupName.Length <= 256 && !source.GroupName.Any(char.IsControl) &&
        (source.PublisherKey is not { } key || key.Length == 64 &&
            key.All(character => char.IsAsciiHexDigit(character) && !char.IsAsciiLetterLower(character)));

    private static void ValidateCandidate(AcademicCandidate candidate, bool requireEvidence)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!ValidScheduleProposals(candidate))
            throw new ArgumentException("Invalid academic schedule proposal.", nameof(candidate));
        foreach (var schedule in CandidateScheduleEvidence(candidate))
        {
            ValidateSource(schedule.Source);
            if (!IsScheduleEvidenceValid(schedule))
                throw new ArgumentException("Invalid academic schedule evidence.", nameof(candidate));
        }
        if (string.IsNullOrWhiteSpace(candidate.Title) || candidate.Title.Length > 200 ||
            !ValidRegistration(candidate) || candidate.ScheduleEvidence is not null &&
                candidate.Date is null && candidate.DateOptions is null && candidate.UnrepresentableRange is null ||
            candidate.Title.Any(char.IsControl) || !Enum.IsDefined(candidate.Kind) || !Enum.IsDefined(candidate.Change) ||
            candidate.DisplayTitle is { } displayTitle && (string.IsNullOrWhiteSpace(displayTitle) || displayTitle.Length > 80 || displayTitle.Any(char.IsControl)) ||
            candidate.DateRole is { } role && (!Enum.IsDefined(role) || role is AcademicDateRole.ExamStartCutoff or AcademicDateRole.PublishedDeadlinePending) ||
            candidate.DateOptions is { } options && (options.IsDefaultOrEmpty || options.Length is < 2 or > 12 ||
                candidate.Date is not null || !options.SequenceEqual(options.Where(date => date != default).Distinct().Order())) ||
            candidate.Evidence is null || candidate.Evidence.Length > 1600 ||
            requireEvidence && string.IsNullOrWhiteSpace(candidate.Evidence) ||
            candidate.ScheduleWording is { } wording && (candidate.Time is not null || candidate.DateOptions is not null ||
                !AcademicNoticeExtractor.IsGroundedScheduleWording(wording, candidate.Evidence) &&
                (candidate.ScheduleEvidence is null || !AcademicNoticeExtractor.IsGroundedScheduleWording(wording, candidate.ScheduleEvidence.Quote))) ||
            candidate.UnrepresentableRange is { } range && (candidate.Date is not null || candidate.Time is not null ||
                candidate.EndTime is not null || candidate.DateRole is not (null or AcademicDateRole.Unspecified) || candidate.DateOptions is not null ||
                candidate.ScheduleWording is not null || range.EndsAtUtc is { } rangeEnd &&
                    (rangeEnd == default || rangeEnd.Offset != TimeSpan.Zero)) ||
            candidate.MemoryRelevance is { } hint && (!requireEvidence || !AcademicNoticeRelevance.IsValidMemoryHint(candidate, hint)) ||
            candidate.LearnedRelevance is { } routing && (!requireEvidence || !AcademicNoticeRelevance.IsValidLearnedHint(candidate, routing)) ||
            (candidate.ReviewReason is null) != (candidate.ReviewReasonOrigin is null) ||
            candidate.ReviewReason is { } reviewReason && (!candidate.NeedsReview ||
                string.IsNullOrWhiteSpace(reviewReason) || reviewReason.Length > AcademicCandidate.MaximumReviewReasonLength ||
                reviewReason.Any(char.IsControl) || !Enum.IsDefined(candidate.ReviewReasonOrigin!.Value)) ||
            candidate.Course is { Length: > 150 } || candidate.Location is { Length: > 200 } ||
            candidate.GroupCourse is { } groupCourse && (string.IsNullOrWhiteSpace(groupCourse) || groupCourse.Length > 64 ||
                groupCourse.Any(char.IsControl)) ||
            candidate.Details is { Length: > 1600 } || candidate.Audience is { Length: > 300 } ||
            candidate.Time is not null && candidate.Date is null ||
            candidate.Time == AcademicClockTime.EndOfDay && (candidate.Kind != AcademicItemKind.Task ||
                candidate.DateRole is not (null or AcademicDateRole.Deadline) || candidate.EndTime is not null) ||
            candidate.EndTime is { } end && (candidate.Time is not { } start || end <= start))
            throw new ArgumentException("Invalid academic candidate.", nameof(candidate));
    }

    private static bool ValidIdentifier(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 160 && !value.Any(char.IsControl);

    private static bool ValidGroupId(string value) => ValidIdentifier(value) && !value.StartsWith("qqdm:", StringComparison.Ordinal);

    private static string NewId() => Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);

    private sealed record AcademicWorkflowState
    {
        public AcademicWorkflowState() { }

        public long Revision { get; init; }
        public long AuthorizationVersion { get; init; }
        public bool Enabled { get; init; }
        public string? Recipient { get; init; }
        public DateTimeOffset? EnabledAtUtc { get; init; }
        public bool PreviewSeeded { get; init; }
        public bool PreviewConfirmed { get; init; }
        public int ScheduleRepairVersion { get; init; }
        public string[] ScheduleRepairGroups { get; init; } = [];
        public AcademicResummaryState? Resummary { get; init; }
        public AcademicArchiveRefresh? ArchiveRefresh { get; init; }
        public AcademicArchiveReconciliation? ArchiveReconciliation { get; init; }
        public string[] GroupIds { get; init; } = [];
        public string[] CommunityGroupIds { get; init; } = [];
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public AcademicReadingRule[]? ReadingRules { get; init; }
        public DateTimeOffset? CommunityThroughUtc { get; init; }
        public DateTimeOffset? CommunityLastStartedUtc { get; init; }
        public long CommunityLastStartedAuthorization { get; init; }
        public long CommunityAuthorizationVersion { get; init; }
        public int CommunityCoverageVersion { get; init; }
        public AcademicItem[] Items { get; init; } = [];
        public AcademicTimetable[] Timetables { get; init; } = [];
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public AcademicLearningState? Learning { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public AcademicFeedbackEntry[]? Feedback { get; init; }
    }
}
