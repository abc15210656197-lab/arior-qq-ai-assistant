namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private sealed partial record AcademicWorkflowState
    {
        public DateTimeOffset? CodexAcademicRetryAtUtc { get; init; }
        public DateTimeOffset? QwenAcademicRetryAtUtc { get; init; }
        public Dictionary<string, DateTimeOffset>? AcademicAccountHolds { get; init; }
    }

    private string? _codexAcademicAccount, _qwenAcademicAccount;
    private string? CurrentAcademicAccount => _currentRecipient == QwenRecipient ? _qwenAcademicAccount : _codexAcademicAccount;

    internal void SelectAcademicAccountStamp(bool useQwen, string stamp)
    {
        if (stamp.Length is < 1 or > 128 || !stamp.All(char.IsAsciiHexDigit)) return;
        lock (_sync)
        {
            var key = (useQwen ? "qwen:" : "codex:") + stamp;
            if (useQwen) _qwenAcademicAccount = key;
            else _codexAcademicAccount = key;
            // Bind a hold from an older release, which only knew the service, once an account is identified.
            var legacy = useQwen ? _state.QwenAcademicRetryAtUtc : _state.CodexAcademicRetryAtUtc;
            if (legacy is not { } until) return;
            var active = AccountHolds(DateTimeOffset.UtcNow);
            if (until > DateTimeOffset.UtcNow && until > active.GetValueOrDefault(key)) active[key] = until;
            Persist(useQwen ? _state with { QwenAcademicRetryAtUtc = null, AcademicAccountHolds = active }
                : _state with { CodexAcademicRetryAtUtc = null, AcademicAccountHolds = active });
        }
    }

    private Dictionary<string, DateTimeOffset> AccountHolds(DateTimeOffset now) =>
        (_state.AcademicAccountHolds ?? []).Where(pair => pair.Value > now).ToDictionary();

    internal DateTimeOffset? ReadAcademicServiceHoldUtc(DateTimeOffset now)
    {
        lock (_sync)
        {
            var until = _currentRecipient == QwenRecipient ? _state.QwenAcademicRetryAtUtc : _state.CodexAcademicRetryAtUtc;
            if (CurrentAcademicAccount is { } key)
                until = _state.AcademicAccountHolds?.GetValueOrDefault(key) is { } bound && (until is null || bound > until) ? bound : until;
            else if (_state.AcademicAccountHolds is { Count: > 0 } holds)
            {
                // Before the login is confirmed, wait only for holds belonging to this provider.
                var prefix = _currentRecipient == QwenRecipient ? "qwen:" : "codex:";
                var known = holds.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(pair => pair.Value).DefaultIfEmpty().Max();
                if (until is null || known > until) until = known;
            }
            return until > now ? until : null;
        }
    }

    internal string? CaptureAcademicAccount()
    {
        lock (_sync) return CurrentAcademicAccount;
    }

    internal void ObserveAcademicServiceHold(DateTimeOffset retryAtUtc, string? dispatchedAccount = null)
    {
        lock (_sync)
        {
            var now = DateTimeOffset.UtcNow;
            if (retryAtUtc <= now) return;
            if ((dispatchedAccount ?? CurrentAcademicAccount) is { } key)
            {
                var holds = AccountHolds(now);
                if (holds.GetValueOrDefault(key) >= retryAtUtc) return;
                holds[key] = retryAtUtc;
                Persist(_state with { AcademicAccountHolds = holds });
                return;
            }
            if (ReadAcademicServiceHoldUtc(now) >= retryAtUtc) return;
            Persist(_currentRecipient == QwenRecipient
                ? _state with { QwenAcademicRetryAtUtc = retryAtUtc }
                : _state with { CodexAcademicRetryAtUtc = retryAtUtc });
        }
    }

    private static Dictionary<(string, string, DateTimeOffset), int> HistoricalOfficialFailures(AcademicProcessingRunRecord[] runs)
    {
        var counts = new Dictionary<(string, string, DateTimeOffset), int>();
        foreach (var run in runs.Where(run => run.Mode == AcademicProcessingRunMode.Official).OrderBy(run => run.FinishedAtUtc))
            foreach (var entry in run.Entries.DistinctBy(entry => entry.MessageId))
            {
                var key = (run.GroupId, entry.MessageId, entry.SentAtUtc);
                if (entry.Outcome == AcademicProcessingEntryOutcome.Failed)
                    counts[key] = Math.Min(MaximumAttempts, counts.GetValueOrDefault(key) + 1);
                else if (run.Status == AcademicProcessingRunStatus.Succeeded) counts[key] = 0;
            }
        return counts;
    }

    private static AcademicJob RecoverOfficialJob(AcademicJob job, Dictionary<(string, string, DateTimeOffset), int> counts)
    {
        if (job.TracksAttempts && !job.AttemptInProgress) return job;
        var attempts = job.TracksAttempts ? job.Attempts : Math.Min(MaximumAttempts, Math.Max(job.Attempts,
            counts.GetValueOrDefault((job.Source.GroupId, job.Source.MessageId, job.Source.SentAtUtc))));
        return job with { TracksAttempts = true, Attempts = attempts, AttemptInProgress = false, AuthorizationVersion = 0,
            RetryAtUtc = !job.ManualRetryGranted && (attempts >= MaximumAttempts || job.AutomaticClosed) ? DateTimeOffset.MaxValue : job.RetryAtUtc };
    }

    private AcademicJob? RestoreSourceBudget(AcademicJob job, bool manual = false)
    {
        var prior = ReadSourceAttemptState(job.Source);
        if (prior is null) return job;
        if (prior.Succeeded && !manual && !prior.ManualQueued) return null;
        var granted = manual || prior.ManualQueued;
        var closed = job.AutomaticClosed || prior.AutomaticClosed;
        var retryAt = !granted && (closed || prior.AutomaticAttempts >= MaximumAttempts) ? DateTimeOffset.MaxValue
            : !manual && prior.RetryAtUtc > job.RetryAtUtc ? prior.RetryAtUtc.Value : job.RetryAtUtc;
        if (prior.NotBeforeUtc > retryAt) retryAt = prior.NotBeforeUtc.Value;
        return job with { Attempts = Math.Max(job.Attempts, prior.AutomaticAttempts), ManualRetryGranted = granted,
            AutomaticClosed = closed, NotBeforeUtc = prior.NotBeforeUtc, RetryAtUtc = retryAt,
            ReplacesEarlierResults = job.ReplacesEarlierResults || prior.ReplacesEarlierResults };
    }

    private bool CanDispatchOfficial(AcademicJob job, DateTimeOffset now)
    {
        if (job.AttemptInProgress || job.RetryAtUtc > now) return false;
        var prior = ReadSourceAttemptState(job.Source);
        if (prior?.InFlight == true || prior?.NotBeforeUtc > now) return false;
        return job.ManualRetryGranted || (!job.AutomaticClosed && job.Attempts < MaximumAttempts &&
            prior?.Succeeded != true && prior?.AutomaticClosed != true && !(prior?.AutomaticAttempts >= MaximumAttempts));
    }

    internal AcademicJob[] BeginOfficialAttempts(IReadOnlyList<AcademicJob> jobs, DateTimeOffset now)
    {
        lock (_sync)
        {
            if (jobs.Count == 0 || ReadAcademicServiceHoldUtc(now) is not null || jobs.Any(job => !IsCurrentJob(job) || !CanDispatchOfficial(job, now))) return [];
            var started = jobs.Select(job => job with { Attempts = job.ManualRetryGranted ? job.Attempts : Math.Min(MaximumAttempts, job.Attempts + 1),
                TracksAttempts = true, ManualRetryGranted = false, AttemptInProgress = true, AuthorizationVersion = 0 }).ToArray();
            Persist(_state, started, NoHandledJobs, []);
            return started.Select(job => job with { AuthorizationVersion = _state.AuthorizationVersion }).ToArray();
        }
    }

    public void Retry(AcademicJob job, DateTimeOffset now) => FinishOfficialAttempts([job], now);

    internal void FinishOfficialAttempts(IEnumerable<AcademicJob> jobs, DateTimeOffset now, DateTimeOffset? notBefore = null, string? retryFeedback = null, bool waitingForAccount = false)
    {
        FinishOfficialAttempts(jobs.Select(job => (job, retryFeedback)), now, notBefore, waitingForAccount);
    }

    private void FinishOfficialAttempts(IEnumerable<(AcademicJob Job, string? RetryFeedback)> jobs, DateTimeOffset now,
        DateTimeOffset? notBefore, bool waitingForAccount)
    {
        lock (_sync)
        {
            var (next, updates) = WithFinishedOfficialAttempts(_state, jobs, now, notBefore, waitingForAccount);
            if (updates.Count > 0 || !ReferenceEquals(next, _state)) Persist(next, updates, NoHandledJobs, []);
        }
    }

    private (AcademicWorkflowState State, IReadOnlyList<AcademicJob> Updates) WithFinishedOfficialAttempts(AcademicWorkflowState state,
        IEnumerable<(AcademicJob Job, string? RetryFeedback)> jobs, DateTimeOffset now, DateTimeOffset? notBefore = null,
        bool waitingForAccount = false)
    {
        var updates = new List<AcademicJob>();
        var orphaned = new HashSet<(string GroupId, string MessageId, DateTimeOffset SentAtUtc)>();
        foreach (var (job, retryFeedback) in jobs)
        {
            // A revoked scope may cancel a call already sent. Release its reservation even after that change,
            // provided it is still the exact same job and has not been removed or replaced.
            if (!_pending.TryGetValue(job.Source.MessageId, out var active) || job.AttemptInProgress && !active.AttemptInProgress)
            {
                if (job.AttemptInProgress) orphaned.Add(CommunityAttemptKey(job.Source));
                continue;
            }
            if (!SameOfficialAttempt(active, job) ||
                !job.AttemptInProgress && (!IsCurrentJob(job) || IsFailed(job))) continue;
            var attempts = job.AttemptInProgress || job.ManualRetryGranted ? job.Attempts : Math.Min(MaximumAttempts, job.Attempts + 1);
            var manualQueued = job.AttemptInProgress && active.ManualRetryGranted;
            var retry = manualQueued || waitingForAccount ? now : now.AddSeconds(10 * (1 << Math.Max(0, attempts - 1)));
            if (notBefore > retry) retry = notBefore.Value;
            updates.Add(active with { Attempts = attempts, AttemptInProgress = false, TracksAttempts = true,
                NotBeforeUtc = notBefore, RetryFeedback = retryFeedback ?? active.RetryFeedback, ManualRetryGranted = manualQueued, AuthorizationVersion = 0,
                RetryAtUtc = !manualQueued && (attempts >= MaximumAttempts || active.AutomaticClosed) ? DateTimeOffset.MaxValue : retry });
        }
        return (WithEndedOrphanedOfficialAttempts(state, orphaned), updates);
    }

    public void RetryPending(DateTimeOffset now)
    {
        lock (_sync)
        {
            var jobs = _pending.Values.Where(job => (job.Attempts > 0 || IsFailed(job)) && !(job.AttemptInProgress && job.AutomaticClosed) && !job.ManualRetryGranted)
                .Select(job => GrantManualAttempt(job, now)).ToArray();
            if (jobs.Length != 0) Persist(_state, jobs, NoHandledJobs, []);
        }
    }

    internal int QueueFailedNotificationRetries(IReadOnlySet<string> visibleGroups, DateTimeOffset now)
    {
        lock (_sync)
        {
            if (!CanSendToCurrentRecipient) return 0;
            var jobs = _pending.Values.Where(job => IsFailed(job) && !job.AttemptInProgress && !job.ManualRetryGranted &&
                    visibleGroups.Contains(job.Source.GroupId) && IsAuthorized(job.Source.GroupId))
                .Select(job => GrantManualAttempt(job, now)).ToArray();
            if (jobs.Length > 0) Persist(_state, jobs, NoHandledJobs, []);
            return jobs.Length;
        }
    }

    private static bool SameOfficialAttempt(AcademicJob pending, AcademicJob dispatched)
    {
        var active = pending with { AuthorizationVersion = dispatched.AuthorizationVersion };
        if (dispatched.AttemptInProgress && active.AttemptInProgress && active.ManualRetryGranted)
            active = active with { ManualRetryGranted = dispatched.ManualRetryGranted, AutomaticClosed = dispatched.AutomaticClosed };
        return active == dispatched;
    }

    private static AcademicJob GrantManualAttempt(AcademicJob job, DateTimeOffset now) => job with
    {
        RetryAtUtc = job.AttemptInProgress ? job.RetryAtUtc : job.NotBeforeUtc > now ? job.NotBeforeUtc.Value : now,
        ManualRetryGranted = true, AutomaticClosed = true, TracksAttempts = true, AuthorizationVersion = 0
    };
}
