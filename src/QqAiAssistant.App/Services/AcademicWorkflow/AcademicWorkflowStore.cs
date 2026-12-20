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
    private const int CurrentScheduleRepairVersion = 14;
    public const int MaximumPreviewSources = 20000;
    public const int MaximumPendingJobs = 25000;
    private const int MaximumProcessedJobs = 30000;
    private const int MaximumItems = 10000;
    private const int MaximumSourcesPerItem = 20;
    internal const int MaximumRevisionsPerItem = 20;
    private const int MaximumAuthorizedGroups = 256;
    internal const int MaximumResultsPerMessage = 128;
    private const int MaximumAttempts = 3;
    private static readonly IReadOnlyDictionary<string, DateTimeOffset> NoHandledJobs = new Dictionary<string, DateTimeOffset>();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // This is an encrypted archive record, never a JSON script or HTML fragment.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        MaxDepth = 24
    };

    private readonly Lock _sync = new();
    private readonly Lock _examQuoteCacheSync = new();
    private readonly EncryptedMessageArchive _archive;
    private readonly string _accountId;
    private readonly Dictionary<string, AcademicJob> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _processed = new(StringComparer.Ordinal);
    private readonly HashSet<(string GroupId, string MessageId, long SentTicks, string Quote)> _verifiedExamScheduleQuotes = [];
    private readonly Queue<(string GroupId, string MessageId, long SentTicks, string Quote)> _verifiedExamScheduleQuoteOrder = [];
    private AcademicWorkflowState _state;
    private string? _previousPayload;
    private string _currentRecipient = CodexRecipient;
    private DateTimeOffset? _startupBackfillCoalesceCutoffUtc;

    public AcademicWorkflowStore(EncryptedMessageArchive archive, string accountId)
    {
        _archive = archive ?? throw new ArgumentNullException(nameof(archive));
        _accountId = accountId;
        var (payload, jobs) = archive.ReadAcademicWorkflowState(accountId);
        _state = payload is null ? new() : ReadState(payload);
        _advancedOptions = CurrentAdvancedOptions;
        _timetableItems = ProjectTimetables(_state.Timetables);
        _previousPayload = payload;
        var recoveredJobs = new List<AcademicJob>();
        var historicalAttempts = HistoricalOfficialFailures(_state.ProcessingLedger ?? []);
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
                    job.Attempts < 0 || job.Attempts > (job.TracksAttempts ? MaximumAttempts : 4) || job.RetryAtUtc == default || job.Source.IsCommunity ||
                    (job.QuietBatchId is { } batchId && !ValidIdentifier(batchId)) ||
                    !_state.GroupIds.Contains(job.Source.GroupId))
                    throw new InvalidDataException("Invalid academic workflow job identity.");
                var recovered = RecoverOfficialJob(job, historicalAttempts);
                _pending.Add(row.MessageId, recovered);
                if (recovered != job) recoveredJobs.Add(recovered);
            }
        }
        if (_pending.Count > MaximumPendingJobs || _processed.Count > MaximumProcessedJobs)
            throw new InvalidDataException("Academic workflow jobs exceed their storage limit.");
        // Record recovered budgets once, even if the visible ledger is later cleared.
        if (recoveredJobs.Count > 0) Persist(_state, recoveredJobs, NoHandledJobs, []);
        RecoverCommunityAttempts();
    }

    public AcademicWorkflowSnapshot Snapshot(bool includeTimetableItems = true, IReadOnlySet<string>? availableGroupIds = null)
    {
        bool enabled;
        DateTimeOffset? enabledAtUtc;
        string[] groupIds;
        AcademicItem[] items;
        AcademicItem[] timetableItems;
        int pendingCount;
        int previewPendingCount;
        bool previewConfirmed;
        bool previewSeeded;
        DateTimeOffset? nextRetryAtUtc;
        long authorizationVersion;
        int failedCount;
        int failedPreviewCount;
        bool requiresProviderAuthorization;
        AcademicTimetable[]? timetables;
        string[] communityGroupIds;
        DateTimeOffset? communityThroughUtc;
        long communityAuthorizationVersion;
        DateTimeOffset? serviceRetryAtUtc;
        AcademicUndoState undoState;
        lock (_sync)
        {
            // Hiding a conversation changes the current view, never the saved schedule or its queue.
            items = (availableGroupIds is null ? _state.Items : AuthorizedItemViews(availableGroupIds))
                .Where(item => !item.RemovedFromUnrelated).ToArray();
            var pending = _pending.Values.Where(job => availableGroupIds is null || availableGroupIds.Contains(job.Source.GroupId)).ToArray();
            enabled = _state.Enabled;
            enabledAtUtc = _state.EnabledAtUtc;
            groupIds = _state.GroupIds.ToArray();
            timetableItems = includeTimetableItems ? _timetableItems : [];
            pendingCount = pending.Length;
            previewPendingCount = pending.Count(job => job.IsPreview);
            previewConfirmed = _state.PreviewConfirmed;
            previewSeeded = _state.PreviewSeeded;
            nextRetryAtUtc = CanSendToCurrentRecipient
                ? pending.Where(job => !IsFailed(job) && !job.AttemptInProgress).Select(job => (DateTimeOffset?)job.RetryAtUtc).Min()
                : null;
            authorizationVersion = _state.AuthorizationVersion;
            failedCount = pending.Count(IsFailed);
            failedPreviewCount = pending.Count(job => job.IsPreview && IsFailed(job));
            requiresProviderAuthorization = _state.EnabledAtUtc is not null && _state.Recipient != _currentRecipient;
            timetables = includeTimetableItems ? _state.Timetables : null;
            communityGroupIds = _state.CommunityGroupIds;
            communityThroughUtc = _state.CommunityThroughUtc;
            communityAuthorizationVersion = _state.CommunityAuthorizationVersion;
            serviceRetryAtUtc = ReadAcademicServiceHoldUtc(DateTimeOffset.UtcNow);
            undoState = GetUndoState();
        }
        // Keep synchronous SQLCipher quote verification outside lock (_sync) so Snapshot does not stall writers or UI refreshes.
        var projectedItems = includeTimetableItems
            ? [.. AcademicExamPreparation.Project(items, HasExamScheduleQuote).Select(CopyItem), .. timetableItems]
            : items.Select(CopyItem).ToArray();
        return new AcademicWorkflowSnapshot(enabled, enabledAtUtc, Array.AsReadOnly(groupIds),
            projectedItems, pendingCount, previewPendingCount, previewConfirmed, previewSeeded,
            nextRetryAtUtc, authorizationVersion, failedCount, failedPreviewCount,
            requiresProviderAuthorization, timetables is null ? null : Array.AsReadOnly(timetables))
        {
            CommunityGroupIds = Array.AsReadOnly(communityGroupIds),
            CommunityThroughUtc = communityThroughUtc,
            CommunityAuthorizationVersion = communityAuthorizationVersion,
            ServiceRetryAtUtc = serviceRetryAtUtc,
            UndoState = undoState
        };
    }

    internal IReadOnlyList<string> ReadQueuedMessageIds(IReadOnlySet<string>? availableGroupIds = null)
    {
        lock (_sync)
        {
            return _pending.Values
                .Where(job => !IsFailed(job) && (availableGroupIds is null || availableGroupIds.Contains(job.Source.GroupId)))
                .Select(job => job.Source.MessageId)
                .ToArray();
        }
    }

    private bool HasExamScheduleQuote(AcademicSource source, string quote)
    {
        if (source.SentAtUtc == DateTimeOffset.MaxValue) return false;
        var key = (source.GroupId, source.MessageId, source.SentAtUtc.UtcTicks, quote);
        lock (_examQuoteCacheSync)
            if (_verifiedExamScheduleQuotes.Contains(key)) return true;
        var scope = new QueryScope([source.GroupId], source.SentAtUtc, source.SentAtUtc.AddTicks(1), allowContext: true);
        var message = _archive.ReadAcademicContextReply(_accountId, scope, source.MessageId);
        if (!AcademicNoticeContextSelector.PlainText(message).Contains(quote, StringComparison.Ordinal)) return false;
        lock (_examQuoteCacheSync)
        {
            if (_verifiedExamScheduleQuotes.Add(key))
            {
                _verifiedExamScheduleQuoteOrder.Enqueue(key);
                while (_verifiedExamScheduleQuotes.Count > 1024 && _verifiedExamScheduleQuoteOrder.TryDequeue(out var oldest))
                    _verifiedExamScheduleQuotes.Remove(oldest);
            }
        }
        return true;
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
            }, [], NoHandledJobs, removed);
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
                    !HasSeen(source.MessageId) && RestoreSourceBudget(new(source, true, 0, enabledAt, 0) { TracksAttempts = true }) is { } preview)
                    jobs.TryAdd(source.MessageId, preview);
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

    public int EnqueueBatch(IReadOnlyList<AcademicSource> sources, bool respectPreviewBoundary = false,
        DateTimeOffset? receivedAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return EnqueueBatch(sources.Select(source => (Source: source, ReceivedAtUtc: receivedAtUtc)), respectPreviewBoundary);
    }

    internal int EnqueueRealtimeBatch(IEnumerable<(AcademicSource Source, DateTimeOffset? ReceivedAtUtc)> sources) =>
        EnqueueBatch(sources, respectPreviewBoundary: true);

    internal int OfficialQueueCapacity(int limit)
    {
        lock (_sync) return CanSendToCurrentRecipient ? Math.Min(limit, MaximumPendingJobs - _pending.Count) : 0;
    }

    private int EnqueueBatch(IEnumerable<(AcademicSource Source, DateTimeOffset? ReceivedAtUtc)> sources,
        bool respectPreviewBoundary)
    {
        lock (_sync)
        {
            if (!_state.Enabled || _state.EnabledAtUtc is not { } enabledAt) return 0;
            var jobs = new Dictionary<string, AcademicJob>(StringComparer.Ordinal);
            foreach (var (source, receivedAt) in sources)
            {
                ValidateSource(source);
                var arrivedAt = receivedAt?.ToUniversalTime();
                if (source.IsCommunity || !IsAuthorized(source.GroupId) || _processed.ContainsKey(source.MessageId)) continue;
                if (_pending.TryGetValue(source.MessageId, out var pending))
                {
                    if (pending.IsPreview && !respectPreviewBoundary && !pending.AttemptInProgress)
                        jobs.TryAdd(source.MessageId, pending with { IsPreview = false, ReceivedAtUtc = arrivedAt });
                    else if (!pending.IsPreview && pending.Attempts == 0 && !pending.AttemptInProgress &&
                        pending.QuietBatchId is null && pending.ReceivedAtUtc is null && arrivedAt is not null)
                        jobs.TryAdd(source.MessageId, pending with { ReceivedAtUtc = arrivedAt });
                    continue;
                }
                var isPreview = respectPreviewBoundary && !_state.PreviewConfirmed && source.SentAtUtc < enabledAt;
                if (RestoreSourceBudget(new(source, isPreview, 0, enabledAt, 0)
                {
                    TracksAttempts = true, ReceivedAtUtc = isPreview ? null : arrivedAt
                }) is { } queued) jobs.TryAdd(source.MessageId, queued);
            }
            if (jobs.Count == 0) return 0;
            RequirePendingCapacity(jobs.Keys.Count(id => !_pending.ContainsKey(id)));
            Persist(_state, jobs.Values.ToArray(), NoHandledJobs, []);
            return jobs.Count;
        }
    }

    public IReadOnlyList<AcademicJob> GetDueJobs(DateTimeOffset now, int maximum, IReadOnlySet<string>? availableGroupIds = null) =>
        EvaluateOfficialQueue(now, maximum, availableGroupIds, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero,
            bypassQuietWindow: true, sealDue: false).DueJobs;

    internal IReadOnlyList<AcademicJob> GetDueJobsWithQuietWindow(DateTimeOffset now, int maximum,
        IReadOnlySet<string>? availableGroupIds, TimeSpan quietWindow, bool bypassQuietWindow,
        out DateTimeOffset? nextWakeUtc, out int waitingCount) =>
        GetDueJobsWithQuietWindow(now, maximum, availableGroupIds, quietWindow,
            TimeSpan.FromMinutes(AcademicLearningSettings.DefaultOfficialGroupMaxAgeMinutes),
            bypassQuietWindow, out nextWakeUtc, out waitingCount, out _);

    internal IReadOnlyList<AcademicJob> GetDueJobsWithQuietWindow(DateTimeOffset now, int maximum,
        IReadOnlySet<string>? availableGroupIds, TimeSpan quietWindow, TimeSpan maxAgeWindow, bool bypassQuietWindow,
        out DateTimeOffset? nextWakeUtc, out int waitingCount, out IReadOnlyList<AcademicQuietWaitingGroup> waitingGroups) =>
        GetDueJobsWithQuietWindow(now, maximum, availableGroupIds, quietWindow, maxAgeWindow, bypassQuietWindow,
            out nextWakeUtc, out waitingCount, out waitingGroups, out _);

    internal IReadOnlyList<AcademicJob> GetDueJobsWithQuietWindow(DateTimeOffset now, int maximum,
        IReadOnlySet<string>? availableGroupIds, TimeSpan quietWindow, TimeSpan maxAgeWindow, bool bypassQuietWindow,
        out DateTimeOffset? nextWakeUtc, out int waitingCount, out IReadOnlyList<AcademicQuietWaitingGroup> waitingGroups,
        out IReadOnlyList<AcademicJob> waitingJobs) =>
        GetDueJobsWithQuietWindow(now, maximum, availableGroupIds, quietWindow,
            TimeSpan.FromSeconds(AcademicLearningSettings.DefaultOfficialQuietSettleSeconds),
            maxAgeWindow, bypassQuietWindow, out nextWakeUtc, out waitingCount, out waitingGroups, out waitingJobs, out _);

    internal IReadOnlyList<AcademicJob> GetDueJobsWithQuietWindow(DateTimeOffset now, int maximum,
        IReadOnlySet<string>? availableGroupIds, TimeSpan cooldownWindow, TimeSpan quietSettleWindow,
        TimeSpan maxAgeWindow, bool bypassQuietWindow,
        out DateTimeOffset? nextWakeUtc, out int waitingCount, out IReadOnlyList<AcademicQuietWaitingGroup> waitingGroups,
        out IReadOnlyList<AcademicJob> waitingJobs, out AcademicOfficialBufferState? bufferState)
    {
        var queue = EvaluateOfficialQueue(now, maximum, availableGroupIds, cooldownWindow, quietSettleWindow,
            maxAgeWindow, bypassQuietWindow, sealDue: false);
        nextWakeUtc = queue.NextQuietWakeUtc;
        waitingGroups = queue.QuietGroups;
        waitingCount = waitingGroups.Sum(group => group.MessageCount);
        waitingJobs = queue.QuietJobs;
        bufferState = queue.OfficialBuffer;
        return queue.DueJobs;
    }

    internal AcademicOfficialQueue AdvanceOfficialQuietWindow(DateTimeOffset now, int maximum,
        IReadOnlySet<string> availableGroupIds, bool bypassQuietWindow, bool archiveRefreshPending = false,
        IReadOnlyList<DateTimeOffset>? manualFlushTimesUtc = null, IReadOnlySet<string>? deferDispatchGroupIds = null,
        bool startupBackfillRunning = false)
    {
        lock (_sync)
        {
            var settings = _state.Learning?.Settings ?? new AcademicLearningSettings();
            return EvaluateOfficialQueue(now, maximum, availableGroupIds,
                TimeSpan.FromMinutes(settings.OfficialGroupQuietWindowMinutes),
                TimeSpan.FromSeconds(settings.OfficialQuietSettleSeconds),
                TimeSpan.FromMinutes(settings.OfficialGroupMaxAgeMinutes), bypassQuietWindow, sealDue: true,
                archiveRefreshPending, manualFlushTimesUtc, deferDispatchGroupIds, startupBackfillRunning);
        }
    }

    private AcademicOfficialQueue EvaluateOfficialQueue(DateTimeOffset now, int maximum,
        IReadOnlySet<string>? availableGroupIds, TimeSpan cooldownWindow, TimeSpan quietSettleWindow, TimeSpan maxAgeWindow,
        bool bypassQuietWindow, bool sealDue, bool archiveRefreshPending = false,
        IReadOnlyList<DateTimeOffset>? manualFlushTimesUtc = null, IReadOnlySet<string>? deferDispatchGroupIds = null,
        bool startupBackfillRunning = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximum, 1);
        lock (_sync)
        {
            if (!CanSendToCurrentRecipient) return new([], null, [], [], [], 0, null);
            var serviceHeld = ReadAcademicServiceHoldUtc(now) is not null;
            if (serviceHeld && !sealDue) return new([], null, [], [], [], 0, null);

            var eligible = _pending.Values.Where(job => !job.AttemptInProgress && !IsFailed(job) &&
                (availableGroupIds is null || availableGroupIds.Contains(job.Source.GroupId))).ToArray();
            var ready = new List<AcademicJob>(eligible.Length);
            var updates = new List<AcademicJob>();
            var retries = eligible.Where(job => job.Attempts > 0 || job.ManualRetryGranted).ToArray();
            var manualFlushes = manualFlushTimesUtc?.Order().ToArray() ?? [];
            var deferArchiveRefresh = archiveRefreshPending && _pending.Count < MaximumPendingJobs;
            var deferStartupBackfill = ShouldDeferStartupBackfill(availableGroupIds, deferDispatchGroupIds, startupBackfillRunning);
            bool IsDeferredArchiveRefresh(AcademicJob job) =>
                deferArchiveRefresh && NeedsQuietWindow(job) && job.ReceivedAtUtc is null &&
                job.RetryAtUtc <= now && !(job.NotBeforeUtc > now);
            bool IsBufferEligible(AcademicJob job) =>
                UsesSharedOfficialBuffer(job) &&
                job.RetryAtUtc <= now && !(job.NotBeforeUtc > now) && !IsDeferredArchiveRefresh(job);
            var effectiveCooldown = cooldownWindow > TimeSpan.Zero ? cooldownWindow : TimeSpan.Zero;
            var effectiveSettle = quietSettleWindow > TimeSpan.Zero ? quietSettleWindow : TimeSpan.Zero;
            var baseMaxAge = maxAgeWindow > TimeSpan.Zero ? maxAgeWindow
                : TimeSpan.FromMinutes(AcademicLearningSettings.DefaultOfficialGroupMaxAgeMinutes);
            var effectiveMaxAge = baseMaxAge >= effectiveCooldown ? baseMaxAge : effectiveCooldown;

            AcademicQuietWaitingGroup[] waitingGroups = [];
            AcademicJob[] waitingJobs = [];
            AcademicOfficialBufferState? officialBuffer = null;
            DateTimeOffset? nextQuietWakeUtc = null;

            // Preview, retry, delayed, manually-flushed, and replacement jobs bypass the shared buffer.
            ready.AddRange(eligible.Where(job => !IsDeferredArchiveRefresh(job) && !IsBufferEligible(job)));
            var bufferMembers = eligible.Where(IsBufferEligible).ToArray();
            var existingSealed = bufferMembers.Where(job => job.QuietBatchId is not null).ToArray();
            var unsealedList = bufferMembers.Where(job => job.QuietBatchId is null).ToList();

            // Reference ba32422: during active startup backfill, fold pre-existing unstarted natural sealed leftovers
            // back into the shared buffer alongside newly backfilled messages so startup doesn't emit a small extra batch.
            // Once a batch is sealed outside startup backfill, newly arriving messages ALWAYS start a fresh buffer.
            if (deferStartupBackfill && unsealedList.Count > 0 && existingSealed.Length > 0)
            {
                unsealedList.AddRange(existingSealed);
                existingSealed = [];
            }

            ready.AddRange(existingSealed);

            var openBatch = new List<AcademicJob>();
            DateTimeOffset firstAnchor = default;
            DateTimeOffset lastAnchor = default;
            DateTimeOffset earliestPackAt = default;
            DateTimeOffset latestPackAt = default;
            DateTimeOffset expectedPackAt = default;
            var flushIndex = 0;
            var effectiveSettleSeconds = (int)Math.Round(effectiveSettle.TotalSeconds);

            AcademicOfficialSealReason NaturalSealReason() =>
                lastAnchor + effectiveSettle > latestPackAt
                    ? AcademicOfficialSealReason.MaxSpanReached
                    : AcademicOfficialSealReason.QuietSettled;

            void UpdateBufferSchedule(DateTimeOffset anchor)
            {
                if (openBatch.Count == 1)
                {
                    firstAnchor = anchor;
                    earliestPackAt = firstAnchor + effectiveCooldown;
                    latestPackAt = firstAnchor + effectiveMaxAge;
                }
                lastAnchor = anchor;
                var quietReadyAt = lastAnchor + effectiveSettle;
                var gated = quietReadyAt >= earliestPackAt ? quietReadyAt : earliestPackAt;
                expectedPackAt = gated <= latestPackAt ? gated : latestPackAt;
            }

            void SealOpenBatch(bool manual, DateTimeOffset sealedAtUtc, AcademicOfficialSealReason reason)
            {
                if (openBatch.Count == 0) return;
                var batchId = openBatch[0].Source.MessageId;
                foreach (var job in openBatch)
                {
                    var sealedJob = sealDue && (job.QuietBatchId != batchId || job.ManuallyFlushedQuietBatch != manual ||
                            job.SealedAtUtc != sealedAtUtc || job.SealReason != reason ||
                            job.SealedQuietSettleSeconds != effectiveSettleSeconds)
                        ? job with
                        {
                            QuietBatchId = batchId,
                            ManuallyFlushedQuietBatch = manual,
                            SealedAtUtc = sealedAtUtc,
                            SealReason = reason,
                            SealedQuietSettleSeconds = effectiveSettleSeconds
                        }
                        : job;
                    ready.Add(sealedJob);
                    if (sealDue && sealedJob != job) updates.Add(sealedJob);
                }
                openBatch.Clear();
                if (sealDue) _startupBackfillCoalesceCutoffUtc = null;
            }

            foreach (var entry in unsealedList
                .Select(job => (Job: job, Anchor: QuietArrival(job, now)))
                .OrderBy(entry => entry.Anchor)
                .ThenBy(entry => entry.Job.Source.SentAtUtc)
                .ThenBy(entry => entry.Job.Source.MessageId, StringComparer.Ordinal))
            {
                while (flushIndex < manualFlushes.Length && entry.Anchor > manualFlushes[flushIndex])
                {
                    if (openBatch.Count > 0)
                    {
                        var isManual = manualFlushes[flushIndex] < expectedPackAt || deferStartupBackfill;
                        SealOpenBatch(isManual,
                            isManual ? manualFlushes[flushIndex] : expectedPackAt,
                            isManual ? AcademicOfficialSealReason.ManualFlush : NaturalSealReason());
                    }
                    flushIndex++;
                }
                var coalescedWithBackfill = deferStartupBackfill ||
                    (_startupBackfillCoalesceCutoffUtc is { } coalesceCutoff && entry.Anchor <= coalesceCutoff);
                if (!coalescedWithBackfill && openBatch.Count > 0 && entry.Anchor >= expectedPackAt)
                    SealOpenBatch(manual: false, expectedPackAt, NaturalSealReason());

                openBatch.Add(entry.Job);
                UpdateBufferSchedule(entry.Anchor);
            }

            if (openBatch.Count == 0)
            {
                if (sealDue && !deferStartupBackfill)
                    _startupBackfillCoalesceCutoffUtc = null;
            }
            else
            {
                if (flushIndex < manualFlushes.Length)
                {
                    var isManual = manualFlushes[flushIndex] < expectedPackAt || deferStartupBackfill;
                    SealOpenBatch(isManual,
                        isManual ? manualFlushes[flushIndex] : expectedPackAt,
                        isManual ? AcademicOfficialSealReason.ManualFlush : NaturalSealReason());
                }
                else if (!deferStartupBackfill && (bypassQuietWindow || now >= expectedPackAt))
                {
                    if (now >= expectedPackAt)
                    {
                        // Live timer usually fires right on expectedPackAt; after a longer hold (e.g. startup backfill end), record actual seal time.
                        var sealedAt = now - expectedPackAt > TimeSpan.FromSeconds(5) ? now : expectedPackAt;
                        SealOpenBatch(manual: false, sealedAt, NaturalSealReason());
                    }
                    else
                    {
                        SealOpenBatch(manual: false, now, AcademicOfficialSealReason.BypassRefresh);
                    }
                }
                else
                {
                    if (sealDue)
                    {
                        for (var index = 0; index < openBatch.Count; index++)
                        {
                            var job = openBatch[index];
                            if (job.QuietBatchId is not null || job.ManuallyFlushedQuietBatch ||
                                job.SealedAtUtc is not null || job.SealReason is not null || job.SealedQuietSettleSeconds != 0)
                            {
                                var reopened = job with
                                {
                                    QuietBatchId = null,
                                    ManuallyFlushedQuietBatch = false,
                                    SealedAtUtc = null,
                                    SealReason = null,
                                    SealedQuietSettleSeconds = 0
                                };
                                openBatch[index] = reopened;
                                updates.Add(reopened);
                            }
                        }
                        if (deferStartupBackfill)
                            _startupBackfillCoalesceCutoffUtc = _startupBackfillCoalesceCutoffUtc is { } prev && prev > lastAnchor
                                ? prev : lastAnchor;
                    }
                    waitingGroups = openBatch
                        .GroupBy(job => job.Source.GroupId, StringComparer.Ordinal)
                        .Select(group => new AcademicQuietWaitingGroup(
                            group.Key, group.Last().Source.GroupName, group.Count(), expectedPackAt))
                        .OrderBy(group => group.GroupName, StringComparer.CurrentCulture)
                        .ToArray();
                    waitingJobs = openBatch.ToArray();
                    officialBuffer = new AcademicOfficialBufferState(
                        openBatch.Count,
                        waitingGroups.Length,
                        firstAnchor,
                        lastAnchor,
                        earliestPackAt,
                        latestPackAt,
                        expectedPackAt,
                        effectiveSettleSeconds,
                        IsDeferred: deferStartupBackfill);
                    nextQuietWakeUtc = !deferStartupBackfill || expectedPackAt > now ? expectedPackAt : null;
                }
            }

            if (updates.Count > 0)
                Persist(_state, updates, NoHandledJobs, [], refreshItemDerivedState: false, updateAttemptHistory: false);

            var sealedJobs = sealDue ? ready.Where(job => !job.IsPreview && job.QuietBatchId is not null &&
                    job.Attempts == 0 && !job.ManualRetryGranted).ToArray() : [];
            var sealedGroups = sealedJobs
                .GroupBy(job => job.Source.GroupId, StringComparer.Ordinal)
                .Select(group => new AcademicSealedWaitingGroup(group.Key, group.Last().Source.GroupName, group.Count()))
                .OrderBy(group => group.GroupName, StringComparer.CurrentCulture).ToArray();
            AcademicOfficialSealedState? officialSealed = null;
            if (sealedJobs.Length > 0)
            {
                var representative = sealedJobs
                    .OrderByDescending(job => job.SealedAtUtc ?? DateTimeOffset.MinValue)
                    .ThenByDescending(job => job.ManuallyFlushedQuietBatch)
                    .First();
                var reason = representative.SealReason
                    ?? (representative.ManuallyFlushedQuietBatch
                        ? AcademicOfficialSealReason.ManualFlush
                        : AcademicOfficialSealReason.Unknown);
                var settleSec = representative.SealedQuietSettleSeconds > 0
                    ? representative.SealedQuietSettleSeconds
                    : effectiveSettleSeconds;
                officialSealed = new AcademicOfficialSealedState(
                    sealedJobs.Length,
                    sealedGroups.Length,
                    representative.SealedAtUtc,
                    reason,
                    settleSec);
            }
            var dispatchable = serviceHeld ? [] : ready.Where(job => CanDispatchOfficial(job, now) &&
                !(deferStartupBackfill && IsBufferEligible(job))).ToArray();
            Dictionary<(bool Manual, string BatchId), (DateTimeOffset SortTime, int Rank)>? waveOrdering = null;
            Dictionary<(bool Manual, string BatchId, string GroupId), DateTimeOffset>? groupOrdering = null;
            if (sealDue)
            {
                waveOrdering = [];
                groupOrdering = [];
                var orderedWaves = dispatchable.Where(job => !job.IsPreview && job.QuietBatchId is not null &&
                        job.Attempts == 0 && !job.ManualRetryGranted)
                    .GroupBy(job => (job.ManuallyFlushedQuietBatch, BatchId: job.QuietBatchId!))
                    .Select(wave => (WaveKey: wave.Key,
                        Jobs: wave.ToArray(),
                        MinAnchor: wave.Min(job => QuietArrival(job, now)),
                        MinSent: wave.Min(job => job.Source.SentAtUtc)))
                    .OrderByDescending(entry => entry.WaveKey.ManuallyFlushedQuietBatch)
                    .ThenBy(entry => entry.MinAnchor)
                    .ThenBy(entry => entry.MinSent)
                    .ThenBy(entry => entry.WaveKey.BatchId, StringComparer.Ordinal)
                    .ToArray();
                DateTimeOffset prevSortTime = default;
                for (var index = 0; index < orderedWaves.Length; index++)
                {
                    var item = orderedWaves[index];
                    var sortTime = index == 0 || item.MinSent > prevSortTime ? item.MinSent : prevSortTime;
                    waveOrdering[item.WaveKey] = (sortTime, index);
                    prevSortTime = sortTime;
                    foreach (var group in item.Jobs.GroupBy(job => job.Source.GroupId, StringComparer.Ordinal))
                        groupOrdering[(item.WaveKey.ManuallyFlushedQuietBatch, item.WaveKey.BatchId, group.Key)] =
                            group.Min(job => job.Source.SentAtUtc);
                }
            }
            DateTimeOffset WaveSortTime(AcademicJob job) =>
                waveOrdering is not null && job.QuietBatchId is { } batchId &&
                waveOrdering.TryGetValue((job.ManuallyFlushedQuietBatch, batchId), out var order)
                    ? order.SortTime : job.Source.SentAtUtc;
            int WaveRank(AcademicJob job) =>
                waveOrdering is not null && job.QuietBatchId is { } batchId &&
                waveOrdering.TryGetValue((job.ManuallyFlushedQuietBatch, batchId), out var order)
                    ? order.Rank : 0;
            DateTimeOffset GroupSortTime(AcademicJob job) =>
                groupOrdering is not null && job.QuietBatchId is { } batchId &&
                groupOrdering.TryGetValue((job.ManuallyFlushedQuietBatch, batchId, job.Source.GroupId), out var groupMin)
                    ? groupMin : job.Source.SentAtUtc;
            return new(
                dispatchable.OrderBy(job => job.IsPreview)
                    .ThenByDescending(job => sealDue && job.IsFirstManualQuietDispatch)
                    .ThenBy(WaveSortTime)
                    .ThenBy(WaveRank)
                    .ThenBy(GroupSortTime)
                    .ThenBy(job => job.Source.GroupId, StringComparer.Ordinal)
                    .ThenBy(job => job.Source.SentAtUtc)
                    .ThenBy(job => job.Source.MessageId, StringComparer.Ordinal).Take(maximum)
                    .Select(job => job with { AuthorizationVersion = _state.AuthorizationVersion }).ToArray(),
                nextQuietWakeUtc,
                waitingGroups,
                waitingJobs,
                sealedGroups,
                retries.Length,
                retries.Select(job => job.NotBeforeUtc > job.RetryAtUtc ? job.NotBeforeUtc : job.RetryAtUtc)
                    .Where(retryAt => retryAt > now).Min())
            {
                OfficialBuffer = officialBuffer,
                OfficialSealed = officialSealed
            };
        }
    }

    internal static bool UsesSharedOfficialBuffer(AcademicJob job) =>
        !job.IsPreview && !job.ManualRetryGranted && job.Attempts == 0 &&
        !job.ManuallyFlushedQuietBatch && !job.ReplacesEarlierResults;

    internal bool ShouldDeferStartupBackfill(IReadOnlySet<string>? availableGroupIds,
        IReadOnlySet<string>? deferDispatchGroupIds, bool startupBackfillRunning) =>
        (startupBackfillRunning || deferDispatchGroupIds is { Count: > 0 } &&
            (availableGroupIds is null || deferDispatchGroupIds.Any(availableGroupIds.Contains))) &&
        OfficialQueueCapacity(1) > 0;

    internal bool HasAdditionalUnstartedBatchMembers(IReadOnlyList<AcademicJob> selected, DateTimeOffset now)
    {
        lock (_sync)
        {
            var selectedIds = selected.Select(job => job.Source.MessageId).ToHashSet(StringComparer.Ordinal);
            var batches = selected.Where(job => job.QuietBatchId is not null && !job.IsPreview &&
                    job.Attempts == 0 && !job.ManualRetryGranted && !job.ManuallyFlushedQuietBatch)
                .Select(job => (job.Source.GroupId, BatchId: job.QuietBatchId!))
                .ToHashSet();
            if (batches.Count == 0) return false;
            return _pending.Values.Any(job => !job.AttemptInProgress && !IsFailed(job) && !job.IsPreview &&
                job.Attempts == 0 && !job.ManualRetryGranted && !job.ManuallyFlushedQuietBatch && !job.ReplacesEarlierResults &&
                job.QuietBatchId is { } batchId && CanDispatchOfficial(job, now) &&
                batches.Contains((job.Source.GroupId, batchId)) && !selectedIds.Contains(job.Source.MessageId));
        }
    }

    private static bool NeedsQuietWindow(AcademicJob job) =>
        !job.IsPreview && !job.ManualRetryGranted && job.Attempts == 0 && job.QuietBatchId is null;

    private static DateTimeOffset QuietArrival(AcademicJob job, DateTimeOffset now)
    {
        var anchor = job.ReceivedAtUtc ?? job.Source.SentAtUtc;
        return anchor > now.AddMinutes(1) ? now : anchor;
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

    private static bool IsModelContextItem(AcademicItem item) => (!item.IsManual || CanReceiveSourceSchedule(item)) && !item.IsCompleted &&
        (item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review || IsLegacyReadEvent(item)) &&
        item.Value.Change == AcademicChange.Create;

    private static IEnumerable<AcademicSource> ModelContextSources(AcademicItem item, AcademicSource trigger,
        DateTimeOffset start) => item.ContentSources().Where(source => !source.IsCommunity && source.GroupId == trigger.GroupId &&
        source.SentAtUtc >= start && (source.SentAtUtc < trigger.SentAtUtc ||
            source.SentAtUtc == trigger.SentAtUtc && StringComparer.Ordinal.Compare(source.MessageId, trigger.MessageId) < 0));

    public IReadOnlyList<AcademicSource> ApplyBatch(IReadOnlyList<(AcademicJob Job, IReadOnlyList<AcademicCandidate> Candidates)> results, DateTimeOffset now,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicItem>>? modelContextItems = null,
        IReadOnlyList<AcademicNotice>? learningNotices = null) =>
        ApplyBatchCore(results, now, modelContextItems, learningNotices, null);

    internal sealed record OfficialBatchSave(
        IReadOnlyList<(AcademicJob Job, string? RetryFeedback)> FailedAttempts,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>> Extraction,
        IReadOnlySet<string> LearningGroups, IReadOnlyList<AcademicProcessingRunRecord> LedgerRuns);

    internal IReadOnlyList<AcademicSource> ApplyOfficialBatch(
        IReadOnlyList<(AcademicJob Job, IReadOnlyList<AcademicCandidate> Candidates)> results, DateTimeOffset now,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicItem>> modelContextItems,
        IReadOnlyList<AcademicNotice> learningNotices, OfficialBatchSave save) =>
        ApplyBatchCore(results, now, modelContextItems, learningNotices, save);

    private IReadOnlyList<AcademicSource> ApplyBatchCore(
        IReadOnlyList<(AcademicJob Job, IReadOnlyList<AcademicCandidate> Candidates)> results, DateTimeOffset now,
        IReadOnlyDictionary<string, IReadOnlyList<AcademicItem>>? modelContextItems,
        IReadOnlyList<AcademicNotice>? learningNotices, OfficialBatchSave? save)
    {
        ArgumentNullException.ThrowIfNull(results);
        lock (_sync)
        {
            var items = _state.Items.ToList();
            // A re-run the user asked to replace drops what the earlier reading of its messages left untouched first,
            // so the items read again now take their place.
            var replaced = results.Select(result => result.Job)
                .Where(job => job is { ReplacesEarlierResults: true, IsPreview: false } && IsCurrentJob(job))
                .Select(job => (job.Source.GroupId, job.Source.MessageId)).ToHashSet();
            if (replaced.Count > 0)
                RemoveUntouchedResults(items, saved => !saved.IsCommunity && replaced.Contains((saved.GroupId, saved.MessageId)));
            var handled = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            var acceptedSources = new List<AcademicSource>();
            var reposts = new Dictionary<string, (int Count, int Total, bool UnverifiedFace)>(StringComparer.Ordinal);
            foreach (var (job, candidates) in results.OrderBy(result => result.Job.Source.SentAtUtc))
            {
                if (!IsCurrentJob(job) || handled.ContainsKey(job.Source.MessageId)) continue;
                if (candidates.Count > MaximumResultsPerMessage)
                    throw new ArgumentException("Too many academic candidates for one message.", nameof(results));
                var repeatCount = 0;
                var unverifiedFace = false;
                Action<AcademicRepostProof>? recordRepost = save?.LedgerRuns.Count is null or 0 ? null : proof =>
                {
                    repeatCount++;
                    unverifiedFace |= proof == AcademicRepostProof.SameTextWithUnverifiedFace;
                };
                foreach (var candidate in candidates)
                {
                    if (job.IsPreview && candidate.SourceOnly) continue;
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
                            if (!job.IsPreview && TryAttachRepeatedReadSchedule(items, item, targetId, captured, now)) continue;
                            if (!job.IsPreview && TryAttachRepeatedUserSchedule(items, item, targetId, captured, now)) continue;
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
                    else Integrate(items, item, false, now, recordRepost);
                }
                if (repeatCount > 0) reposts.Add(job.Source.MessageId, (repeatCount, candidates.Count, unverifiedFace));
                handled.Add(job.Source.MessageId, job.Source.SentAtUtc);
                acceptedSources.Add(job.Source);
            }
            if (handled.Count == 0 && save is null) return [];
            if (results.Any(result => result.Candidates.Any(candidate => candidate.Kind == AcademicItemKind.Task)))
                MergeAdjacentAssignments(items, acceptedSources.Select(source => source.GroupId).ToHashSet(StringComparer.Ordinal), handled);
            var overflow = Math.Max(0, _processed.Count + handled.Count - MaximumProcessedJobs);
            var removed = _processed.OrderBy(pair => pair.Value).Take(overflow).Select(pair => pair.Key).ToArray();
            var next = handled.Count == 0 ? _state : WithLearningSummaries(_state with { Items = items.ToArray() }, learningNotices,
                results.Where(result => handled.ContainsKey(result.Job.Source.MessageId))
                    .DistinctBy(result => result.Job.Source.MessageId)
                    .ToDictionary(result => result.Job.Source.MessageId, result => result.Candidates, StringComparer.Ordinal), now,
                checkArchiveBudget: save is null);
            if (save is null)
            {
                Persist(next, [], handled, removed);
                return acceptedSources;
            }

            var (settled, updates) = WithFinishedOfficialAttempts(next, save.FailedAttempts, now);
            var clarification = PrepareBatchClarifications(settled, save.Extraction, save.LearningGroups, acceptedSources, now);
            var cards = AcademicExtractionResult.ProposedKnowledge(save.Extraction)
                .Where(proposal => acceptedSources.Contains(proposal.Source)).ToArray();
            if (cards.Length > 0)
                settled = WithProposedKnowledge(settled, cards, save.LearningGroups, now, fitAvailableCapacity: true).State;

            var fragmentSources = results.Where(result => !result.Job.IsPreview && handled.ContainsKey(result.Job.Source.MessageId))
                .Select(result => result.Job.Source).DistinctBy(source => source.MessageId).ToArray();
            next = WithOfficialBatchExtras(settled, save, fragmentSources, reposts, now);
            if (!ReferenceEquals(next, _state) || updates.Count > 0 || clarification is not null)
                Persist(next, updates, handled, removed, clarificationChange: clarification, fitOptionalModelOutput: true);
            return acceptedSources;
        }
    }

    private static AcademicWorkflowState WithOfficialBatchExtras(AcademicWorkflowState state, OfficialBatchSave save,
        IReadOnlyList<AcademicSource> accepted,
        IReadOnlyDictionary<string, (int Count, int Total, bool UnverifiedFace)> reposts, DateTimeOffset now)
    {
        foreach (var run in save.LedgerRuns.Reverse().Where(ValidProcessingRun))
            state = state with { ProcessingLedger = BuildProcessingLedger(state, AcademicProcessingLedgerBuilder.WithCommittedReposts(run, reposts)) };

        if (accepted.Count == 0) return state;
        var sources = accepted.ToDictionary(source => source.MessageId, StringComparer.Ordinal);
        var closed = AcademicExtractionResult.CompletedFragments(save.Extraction)
            .Where(pair => sources.ContainsKey(pair.Key)).SelectMany(pair => pair.Value);
        state = WithClosedFragments(state, closed);
        try
        {
            var open = AcademicExtractionResult.LeftFragments(save.Extraction)
                .Where(pair => sources.ContainsKey(pair.Key))
                .Select(pair => (sources[pair.Key], pair.Value.Quote, pair.Value.Missing)).ToArray();
            return WithRecordedFragments(state, open, now);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException)
        {
            return state;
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
            !ModelContextSources(current, job.Source, enabledAt.AddDays(-7)).Any(source => MayFollowPublisher(source, job.Source)))
            return null;
        return current;
    }

    internal AcademicItem[]? GetScheduleRepairItems(string[] groups)
    {
        lock (_sync)
        {
            if (_state.ScheduleRepairVersion >= CurrentScheduleRepairVersion) return null;
            var sameGroups = _state.ScheduleRepairGroups.SequenceEqual(groups, StringComparer.Ordinal);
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
        item.Value is { Time: null, ReviewReasonOrigin: AcademicReviewReasonOrigin.Rule } &&
        item.Value.ReviewReason switch
        {
            AcademicCandidate.UngroundedTimeReviewReason =>
                item.GetDisposition() is AcademicItemDisposition.Pending or AcademicItemDisposition.Held,
            AcademicNoticeExtractor.UngroundedUpdateReviewReason => item.TargetItemId is not null &&
                item.GetDisposition() == AcademicItemDisposition.Pending &&
                item.Value is { Kind: AcademicItemKind.Event, Change: AcademicChange.Update },
            _ => false
        };

    internal bool ApplyScheduleRepairs(string[] groups, IReadOnlyList<(AcademicItem Original, AcademicCandidate Value)> repairs)
    {
        lock (_sync)
        {
            if (_state.ScheduleRepairVersion >= CurrentScheduleRepairVersion) return false;
            var sameGroups = _state.ScheduleRepairGroups.SequenceEqual(groups, StringComparer.Ordinal);
            // A concurrent edit or review takes precedence over the local repair.
            var changed = false;
            var items = _state.Items.ToList();
            var legacyDismissed = LegacyDismissedItemIds();
            var indexes = items.Select((item, index) => (item.Id, index)).ToDictionary(entry => entry.Id, entry => entry.index);
            foreach (var (original, candidate) in repairs)
            {
                if (!indexes.TryGetValue(original.Id, out var index) || items[index] != original) continue;
                var value = PreserveHistoricalUserTiming(original, candidate);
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
                var safeValue = value.ModelUnrelated is { } mark && !AcademicNoticeRelevance.IsValidModelUnrelated(mark)
                    ? value with { ModelUnrelated = null } : value;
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
            var officialGroups = groups.ToHashSet(StringComparer.Ordinal);
            changed |= RepairSavedOfficialRepeats(items, officialGroups);
            changed |= MergeAdjacentAssignments(items, officialGroups);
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
                items.Add(new(NewId(), normalized with { Evidence = string.Empty, ScheduleWording = null }, AcademicItemStatus.Active, [], IsManual: true)
                    { UserSetPrimaryTime = normalized.Date is not null });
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
                    LocationEvidence = normalized.Location == item.Value.Location ? item.Value.LocationEvidence : null,
                    Registration = normalized.Kind == item.Value.Kind ? item.Value.Registration : null,
                    ScheduleProposals = normalized.Kind == item.Value.Kind ? item.Value.ScheduleProposals : null };
                items[index] = UpdateValue(item, edited, item.Sources, DateTimeOffset.UtcNow) with
                {
                    IsManual = true,
                    UserSetPrimaryTime = (item.Value.Date, item.Value.Time, item.Value.EndTime) !=
                        (edited.Date, edited.Time, edited.EndTime) ? edited.Date is not null : item.UserSetPrimaryTime,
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

    private void Integrate(List<AcademicItem> items, AcademicItem incoming, bool approved, DateTimeOffset now,
        Action<AcademicRepostProof>? recordRepost = null)
    {
        if (!approved && WasRemovedFromUnrelated(items, incoming)) return;
        if (incoming.Value.SourceOnly)
        {
            TryMergeModelMatchedSource(items, incoming, now);
            return;
        }
        if (!approved && (TryMergeModelMatchedSource(items, incoming, now, recordRepost) ||
                TryApplyVenueCorrection(items, incoming, now) || TryAttachVenueReminder(items, incoming)))
            return;
        if (incoming.Value.SameSavedItemId is not null)
            incoming = incoming with { Value = incoming.Value with { SameSavedItemId = null } };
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
            if (!approved && value.NeedsReview)
            {
                AddReview(items, incoming, null);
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
                    value.Change == AcademicChange.Update && (item.Status == AcademicItemStatus.Review || IsLegacyReadEvent(item)))
                : item.Status == AcademicItemStatus.Active && SameSubject(item, incoming))).ToArray();
        var target = matching.Length == 1 ? matching[0] : null;
        if (target is not null && TryIntegrateRescheduledUserTime(items, incoming, now, target)) return;
        if (value.Change == AcademicChange.Cancel && target is not null &&
            ProtectCalendarFromLegacyCancellation(items, target, incoming, approved)) return;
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
                changeReviewRule = CurrentAdvancedOptions.ChangePublisher == AcademicChangePublisher.AnyoneInSameGroup
                    ? "这条变更不是从原安排所在的群发出的，需要你确认。"
                    : "这条变更的发布者与原安排无法核对为同一来源。";
            else if (target.ContentSources().Any(source => !source.IsCommunity &&
                source.SentAtUtc > incoming.Sources.Where(other => !other.IsCommunity).Max(other => other.SentAtUtc)))
                changeReviewRule = "原事项有更新的来源消息，不能直接应用这条较早的变更。";
            else if (KeepsHeldSchedule(target))
                changeReviewRule = value.Change == AcademicChange.Cancel
                    ? "这项安排已放进周历；按高级选项的设置，取消也需要你确认。"
                    : "这项安排已放进周历；按高级选项的设置，变更只作为建议，需要你确认。";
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
                ModelUnrelated = null, LearnedRelevance = null, ScheduleWording = null }
            : ApplyUpdate(target.Value, value);
        var resolvedReview = target.Status == AcademicItemStatus.Review && value.Change != AcademicChange.Cancel &&
            value.ResolvedSavedReviewConcern && !value.NeedsReview && !value.EvidenceUnverified;
        var reviveDismissed = target.Status == AcademicItemStatus.Dismissed && !target.RemovedFromUnrelated &&
            !target.IsManual && !target.IsCompleted && value.Change == AcademicChange.Update &&
            !value.NeedsReview && !value.EvidenceUnverified &&
            (HasNoTiming(target.Value) || target.Value.NeedsReview) &&
            (!HasNoTiming(updatedValue) || value.ResolvedSavedReviewConcern);
        if (target.Status == AcademicItemStatus.Review && value.Change != AcademicChange.Cancel)
            updatedValue = resolvedReview
                ? updatedValue.ClearReview()
                : updatedValue.RequireReview("这条消息补充了原事项的信息，原事项仍需确认后采用。");
        else if (reviveDismissed)
            updatedValue = updatedValue.ClearReview();
        if (value.Change != AcademicChange.Cancel)
        {
            if (incoming.Sources.FirstOrDefault() is { } source) updatedValue = RetainUserSchedule(target, updatedValue, source);
            updatedValue = MergeProposalReview(target, updatedValue, value);
        }
        var saved = value.HasLayeredModelOutput && incoming.Sources.FirstOrDefault() is { } updateSource
            ? ApplyModelFollowUp(target, updatedValue, incoming, updateSource, now)
            : UpdateValue(target, updatedValue, MergeSources(target.Sources, incoming.Sources), now);
        var updated = saved with
        {
            Status = value.Change == AcademicChange.Cancel ? AcademicItemStatus.Cancelled
                : resolvedReview || reviveDismissed ? AcademicItemStatus.Active
                : target.Status,
            Disposition = reviveDismissed ? null : saved.Disposition,
            ReadReturnDisposition = reviveDismissed ? null : saved.ReadReturnDisposition,
            IsAdopted = target.IsAdopted || approved
        };
        items[items.IndexOf(target)] = value.Change == AcademicChange.Update && !reviveDismissed && incoming.Sources.FirstOrDefault() is { } changeSource
            ? TrackReadScheduleUpdate(target, updated, value, changeSource) : updated;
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
                ReviewReasonOrigin = incoming.Value.ReviewReasonOrigin, PendingModelReason = incoming.Value.PendingModelReason };
        else if (merged.ModelReason is null && incoming.Value.ModelReason is { } reason)
            merged = merged with { PendingModelReason = reason, NeedsReview = true };
        items[index] = existing with { Value = merged,
            Sources = MergeSources(existing.Sources, incoming.Sources) };
    }

    private static AcademicCandidate MergeDuplicateRelevance(AcademicItem retained, AcademicCandidate incoming)
    {
        var existing = MergeProposalReview(retained, retained.Value, incoming);
        existing = existing with { Registration = MergeRegistration(existing.Registration, incoming.Registration),
            LocationEvidence = existing.LocationEvidence ?? (existing.Location == incoming.Location ? incoming.LocationEvidence : null) };
        // The same original read again replaces the model's earlier judgment; another reading that finds the card
        // addressed to the user keeps it visible.
        if (existing.Evidence == incoming.Evidence) return existing with { ModelUnrelated = incoming.ModelUnrelated };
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
        value.ModelUnrelated is not null && alternative.ModelUnrelated is null ? value with { ModelUnrelated = null } : value;

    private static AcademicCandidate ApplyUpdate(AcademicCandidate previous, AcademicCandidate change) => change.ClearReview() with
    {
        Course = change.Course ?? previous.Course,
        GroupCourse = change.GroupCourse ?? previous.GroupCourse,
        Date = change.UnrepresentableRange is null && change.DateOptions is null ? change.Date ?? previous.Date : null,
        Time = change.UnrepresentableRange is null && change.DateOptions is null && change.ScheduleWording is null ? change.Time ?? previous.Time : null,
        EndTime = change.UnrepresentableRange is null && change.DateOptions is null && change.ScheduleWording is null
            ? change.EndTime ?? (change.Time is null || change.Time == previous.Time && change.Date == previous.Date ? previous.EndTime : null) : null,
        DateOptions = change.UnrepresentableRange is null && change.Date is null ? change.DateOptions ?? previous.DateOptions : null,
        DateRole = change.UnrepresentableRange is null ? change.DateRole ?? previous.DateRole : null,
        DisplayTitle = change.DisplayTitle ?? previous.DisplayTitle,
        Location = change.Location ?? previous.Location,
        LocationEvidence = change.Location is null ? previous.LocationEvidence : change.LocationEvidence,
        ScheduleEvidence = HasNoTiming(change) ? previous.ScheduleEvidence : change.ScheduleEvidence,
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
            RetainAcademicRevisions(new[] { new AcademicRevision(item.Value, item.Sources.FirstOrDefault(), now) }
                .Concat(item.PreviousValues ?? []))
    };

    private static IReadOnlyList<AcademicSource> MergeSources(IReadOnlyList<AcademicSource> existing, IReadOnlyList<AcademicSource> incoming) =>
        incoming.Concat(existing).DistinctBy(source => (source.GroupId, source.MessageId)).Take(MaximumSourcesPerItem).ToArray();

    /// <summary>
    /// A separate activity item for a session that a saved registration already lists (the same activity on the same
    /// day, at the same time when both state one, from the same group) is the same arrangement: its source joins that
    /// registration instead of a second item. Only a single unambiguous registration qualifies.
    /// </summary>
    private static bool TryAttachToRegistrationSession(List<AcademicItem> items, AcademicItem incoming)
    {
        var value = incoming.Value;
        if (value.Kind != AcademicItemKind.Event || value.Registration is not null || value.Date is not { } date ||
            value.LearnedRelevance is not null || value.ModelUnrelated is not null || value.NeedsReview) return false;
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

    private bool HasMatchingPublisher(AcademicItem target, AcademicItem incoming) =>
        incoming.Sources.Any(source => !source.IsCommunity &&
            target.ContentSources().Any(previous => MayFollowPublisher(previous, source)));

    /// <summary>
    /// Whether the sender of <paramref name="source"/> may change what <paramref name="previous"/> published, as the
    /// advanced option says. By default a message of any official notice group may, whoever sent it, while in another
    /// group chat only the publisher may; the other choices are "the publisher only" and "anyone in that same group".
    /// A publisher is known per group (its key hashes the group and the sender), so "the publisher" is also that group.
    /// </summary>
    private bool MayFollowPublisher(AcademicSource previous, AcademicSource source) =>
        previous.IsCommunity == source.IsCommunity && CurrentAdvancedOptions.ChangePublisher switch
        {
            AcademicChangePublisher.AnyoneInOfficialGroup when !source.IsCommunity => true,
            AcademicChangePublisher.AnyoneInSameGroup => previous.GroupId == source.GroupId,
            _ => previous.GroupId == source.GroupId && source.PublisherKey is not null && previous.PublisherKey == source.PublisherKey
        };

    /// <summary>
    /// Whether a change to an item the user keeps in the week calendar stays a suggestion instead of moving it, as the
    /// advanced option asks.
    /// </summary>
    private bool KeepsHeldSchedule(AcademicItem item) =>
        CurrentAdvancedOptions.HeldItemChange == AcademicHeldItemChange.SuggestOnly &&
        item.GetDisposition() == AcademicItemDisposition.Held;

    private static string Normalize(string? value) => value is null ? string.Empty :
        string.Concat(value.Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private void Persist(AcademicWorkflowState next) => Persist(next, [], NoHandledJobs, []);

    private void Persist(AcademicWorkflowState next, IReadOnlyList<AcademicJob> jobs,
        IReadOnlyDictionary<string, DateTimeOffset> handled, IReadOnlyList<string> removed, bool refreshItemDerivedState = true,
        bool updateAttemptHistory = true, ArchiveAcademicClarificationChange? clarificationChange = null,
        bool fitOptionalModelOutput = false)
    {
        if (next.Items.Length > MaximumItems)
            throw new InvalidOperationException("The academic workflow has reached its item limit.");
        if (updateAttemptHistory) next = WithOfficialAttemptHistory(next, jobs, handled, removed);
        if (refreshItemDerivedState)
        {
            next = PreserveExactDuplicateSources(next);
            next = PruneRegistrationSessionSelections(next);
            next = RefreshUserScheduleComparisons(next);
        }
        next = next with { Revision = _state.Revision + 1 };
        var payload = JsonSerializer.Serialize(next, JsonOptions);
        if (fitOptionalModelOutput && Encoding.UTF8.GetByteCount(payload) > EncryptedMessageArchive.MaximumAcademicWorkflowBytes)
        {
            // Optional outputs cannot consume the space needed to save the academic results.
            if (!ReferenceEquals(next.ProcessingLedger, _state.ProcessingLedger) || !ReferenceEquals(next.OpenFragments, _state.OpenFragments))
            {
                next = next with { ProcessingLedger = _state.ProcessingLedger, OpenFragments = _state.OpenFragments };
                payload = JsonSerializer.Serialize(next, JsonOptions);
            }
            if (!ReferenceEquals(next.KnowledgeCards, _state.KnowledgeCards) &&
                Encoding.UTF8.GetByteCount(payload) > EncryptedMessageArchive.MaximumAcademicWorkflowBytes)
            {
                next = next with { KnowledgeCards = _state.KnowledgeCards };
                payload = JsonSerializer.Serialize(next, JsonOptions);
            }
            if (!ReferenceEquals(next.Learning, _state.Learning) &&
                Encoding.UTF8.GetByteCount(payload) > EncryptedMessageArchive.MaximumAcademicWorkflowBytes)
            {
                next = WithLearningCapacityNotice(next, _state.Learning);
                payload = JsonSerializer.Serialize(next, JsonOptions);
                if (Encoding.UTF8.GetByteCount(payload) > EncryptedMessageArchive.MaximumAcademicWorkflowBytes)
                {
                    next = next with { Learning = _state.Learning };
                    payload = JsonSerializer.Serialize(next, JsonOptions);
                }
            }
        }
        if (Encoding.UTF8.GetByteCount(payload) > EncryptedMessageArchive.MaximumAcademicWorkflowBytes)
        {
            // Diagnostic ledger history and replaced knowledge cards must never block user edits, Disable(), or Undo/Redo.
            if (next.KnowledgeCards is { Length: > 0 } cards && cards.Any(card => card.Status == AcademicKnowledgeStatus.Replaced))
            {
                var activeCards = cards.Where(card => card.Status != AcademicKnowledgeStatus.Replaced).ToArray();
                next = next with { KnowledgeCards = activeCards.Length == 0 ? null : activeCards };
                payload = JsonSerializer.Serialize(next, JsonOptions);
            }
            if (next.ProcessingLedger is { Length: > 0 } ledger &&
                Encoding.UTF8.GetByteCount(payload) > EncryptedMessageArchive.MaximumAcademicWorkflowBytes)
            {
                var keep = ledger.Length;
                while (keep > 0 && Encoding.UTF8.GetByteCount(payload) > EncryptedMessageArchive.MaximumAcademicWorkflowBytes)
                {
                    keep = keep > 1 ? keep / 2 : 0;
                    next = next with { ProcessingLedger = keep == 0 ? null : ledger[..keep] };
                    payload = JsonSerializer.Serialize(next, JsonOptions);
                }
            }
        }
        var rows = jobs.Select(job => new ArchiveAcademicWorkflowJob(job.Source.MessageId, job.Source.SentAtUtc.UtcTicks,
                JsonSerializer.Serialize(job, JsonOptions)))
            .Concat(handled.Select(pair => new ArchiveAcademicWorkflowJob(pair.Key, pair.Value.UtcTicks, null))).ToArray();
        _archive.WriteAcademicWorkflowState(_accountId, _previousPayload, payload, rows, removed, clarificationChange);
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
        Volatile.Write(ref _advancedOptions, CurrentAdvancedOptions);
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
        SameOfficialAttempt(pending, job);

    private static AcademicWorkflowState ReadState(string payload)
    {
        var state = JsonSerializer.Deserialize<AcademicWorkflowState>(payload, JsonOptions)
            ?? throw new InvalidDataException("Invalid academic workflow state.");
        var normalizedLearning = WithCurrentSettingsDefaults(state.Learning);
        if (state.Revision < 1 || state.GroupIds is null || state.Items is null || state.ScheduleRepairGroups is null ||
            state.GroupIds.Length > MaximumAuthorizedGroups || state.GroupIds.Any(group => !ValidGroupId(group)) ||
            state.ScheduleRepairGroups.Length > MaximumAuthorizedGroups ||
            state.ScheduleRepairGroups.Any(group => !ValidGroupId(group)) ||
            state.Items.Length > MaximumItems || state.Items.Any(item => !ValidItemDisposition(item) || !ValidRegistration(item.Value) ||
                !ValidStoredProposalReview(item) ||
                !ValidStandaloneReview(item.StandaloneReview)) ||
            !ValidCommunityScope(state) || !ValidFeedback(state.Feedback) || !ValidLearning(normalizedLearning) ||
            state.Enabled && (state.EnabledAtUtc is null || state.GroupIds.Length + state.CommunityGroupIds.Length == 0) ||
            state.PreviewConfirmed && !state.PreviewSeeded || !ValidResummary(state.Resummary) || !ValidArchiveRefresh(state.ArchiveRefresh) ||
            !ValidArchiveReconciliation(state.ArchiveReconciliation) || !ValidReadingRules(state.ReadingRules) ||
            !ValidCommunityAttempts(state.CommunityAttempts) || !ValidProcessingLedger(state.ProcessingLedger) || !ValidOpenFragments(state.OpenFragments))
            throw new InvalidDataException("Invalid academic workflow state.");
        return state with
        {
            Items = RestoreLegacyUserTimes(state, RestoreLegacyAdoptions(state)).Select(RestoreDeclinedRegistrationFolder).ToArray(),
            Timetables = ReadTimetables(state.Timetables),
            Learning = normalizedLearning,
            KnowledgeCards = ReadableKnowledge(state.KnowledgeCards),
            KnowledgeMigrations = state.KnowledgeMigrations?.Where(migration => migration is not null && ValidGroupId(migration.GroupId))
                .DistinctBy(migration => migration.GroupId, StringComparer.Ordinal).ToArray()
        };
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
            candidate.DisplayTitle is { } displayTitle && (string.IsNullOrWhiteSpace(displayTitle) || displayTitle.Length > 180 || displayTitle.Any(char.IsControl)) ||
            candidate.DateRole is { } role && (!Enum.IsDefined(role) || role is AcademicDateRole.ExamStartCutoff or AcademicDateRole.PublishedDeadlinePending) ||
            candidate.DateOptions is { } options && (options.IsDefaultOrEmpty || options.Length is < 2 or > 12 ||
                candidate.Date is not null || !options.SequenceEqual(options.Where(date => date != default).Distinct().Order())) ||
            candidate.Evidence is null || candidate.Evidence.Length > 2400 ||
            requireEvidence && string.IsNullOrWhiteSpace(candidate.Evidence) ||
            candidate.ScheduleWording is { } wording && (candidate.Time is not null || candidate.DateOptions is not null ||
                !AcademicNoticeExtractor.IsGroundedScheduleWording(wording, candidate.Evidence) &&
                (candidate.ScheduleEvidence is null || !AcademicNoticeExtractor.IsGroundedScheduleWording(wording, candidate.ScheduleEvidence.Quote))) ||
            candidate.UnrepresentableRange is { } range && (candidate.Date is not null || candidate.Time is not null ||
                candidate.EndTime is not null || candidate.DateRole is not (null or AcademicDateRole.Unspecified) || candidate.DateOptions is not null ||
                candidate.ScheduleWording is not null || range.EndsAtUtc is { } rangeEnd &&
                    (rangeEnd == default || rangeEnd.Offset != TimeSpan.Zero)) ||
            candidate.ModelUnrelated is { } mark && (!requireEvidence || !AcademicNoticeRelevance.IsValidModelUnrelated(mark)) ||
            candidate.LearnedRelevance is { } routing && (!requireEvidence || !AcademicNoticeRelevance.IsValidLearnedHint(candidate, routing)) ||
            (candidate.ReviewReason is null) != (candidate.ReviewReasonOrigin is null) ||
            candidate.ReviewReason is { } reviewReason && (!candidate.NeedsReview ||
                string.IsNullOrWhiteSpace(reviewReason) || reviewReason.Length > AcademicCandidate.MaximumReviewReasonLength ||
                reviewReason.Any(char.IsControl) || !Enum.IsDefined(candidate.ReviewReasonOrigin!.Value)) ||
            candidate.PendingModelReason is { } modelReason && (!candidate.NeedsReview ||
                string.IsNullOrWhiteSpace(modelReason) || modelReason.Length > AcademicCandidate.MaximumReviewReasonLength ||
                modelReason.Any(char.IsControl)) ||
            candidate.Course is { Length: > 150 } || candidate.Location is { Length: > 200 } ||
            candidate.LocationEvidence is { } venueEvidence && (candidate.Location is not { Length: > 0 } venue ||
                !venueEvidence.Quote.Contains(venue, StringComparison.Ordinal) && !venueEvidence.IsUserCorrected) ||
            candidate.GroupCourse is { } groupCourse && (string.IsNullOrWhiteSpace(groupCourse) || groupCourse.Length > 150 ||
                groupCourse.Any(char.IsControl)) ||
            candidate.Details is { Length: > 1600 } || candidate.Audience is { Length: > 300 } ||
            candidate.Time is not null && candidate.Date is null ||
            candidate.Kind == AcademicItemKind.Notice && candidate.DateRole == AcademicDateRole.Deadline ||
            candidate.Time == AcademicClockTime.EndOfDay && (candidate.Kind != AcademicItemKind.Task ||
                candidate.DateRole is not (null or AcademicDateRole.Deadline) || candidate.EndTime is not null) ||
            candidate.EndTime is { } end && (candidate.Time is not { } start || end <= start))
            throw new ArgumentException("Invalid academic candidate.", nameof(candidate));
    }

    private static bool ValidIdentifier(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 160 && !value.Any(char.IsControl);

    private static bool ValidGroupId(string value) => ValidIdentifier(value) && !value.StartsWith("qqdm:", StringComparison.Ordinal);

    private static string NewId() => Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);

    private sealed partial record AcademicWorkflowState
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
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public AcademicProcessingRunRecord[]? ProcessingLedger { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public AcademicOpenFragment[]? OpenFragments { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public AcademicKnowledgeCard[]? KnowledgeCards { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public AcademicKnowledgeMigration[]? KnowledgeMigrations { get; init; }
    }
}
