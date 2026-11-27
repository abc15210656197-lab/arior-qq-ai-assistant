namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed record AcademicArchiveRefresh(long AuthorizationVersion, DateTimeOffset StartUtc,
    DateTimeOffset ThroughUtc, DateTimeOffset? AfterSentAtUtc = null, string? AfterMessageId = null)
{
    public bool RevisitUnrepresented { get; init; }
}

public sealed partial class AcademicWorkflowStore
{
    // Version 2 repairs scans completed with a partial directory or community-only citations.
    private const int CurrentArchiveReconciliationVersion = 2;

    // Older versions could archive a notification without creating an academic receipt.
    // Persist the migration marker together with its cursor so shutdown resumes the same
    // scan, and bind it to the recipient and authorization that permit processing it.
    internal void EnsureArchiveReconciliation(long authorizationVersion, DateTimeOffset now,
        IReadOnlySet<string>? ignoredGroups = null)
    {
        lock (_sync)
        {
            if (!CanResummarize(authorizationVersion) || _state.EnabledAtUtc is null) return;
            var ignored = _state.GroupIds.Where(group => ignoredGroups?.Contains(group) == true)
                .Order(StringComparer.Ordinal).ToArray();
            var done = _state.ArchiveReconciliation;
            var ignoredChanged = !(done?.IgnoredOfficialGroups ?? []).SequenceEqual(ignored, StringComparer.Ordinal);
            if (done is { Version: >= CurrentArchiveReconciliationVersion } &&
                done.AuthorizationVersion == authorizationVersion && done.Recipient == _currentRecipient &&
                !ignoredChanged) return;
            // Version 1 could advance past a temporarily missing group's messages. Its
            // partial cursor is not safe to resume; repeat only the recent unseen scan.
            // Current-version resumes and pre-migration manual scans keep their cursor.
            var upgrading = _state.ArchiveReconciliation is { Version: < CurrentArchiveReconciliationVersion };
            var existing = _state.ArchiveRefresh is { } previous && previous.AuthorizationVersion == authorizationVersion
                ? previous : null;
            var refresh = !upgrading && !ignoredChanged && existing is not null
                ? existing : CreateArchiveRefresh(authorizationVersion, now);
            if (refresh is null) return;
            Persist(_state with
            {
                ArchiveRefresh = existing is { RevisitUnrepresented: true } ? refresh with { RevisitUnrepresented = true } : refresh,
                ArchiveReconciliation = new(CurrentArchiveReconciliationVersion, authorizationVersion, _currentRecipient)
                    { IgnoredOfficialGroups = ignored.Length == 0 ? null : ignored }
            });
        }
    }

    internal bool CanReceiveHistoryMessage(string groupId, DateTimeOffset sentAtUtc, DateTimeOffset now)
    {
        lock (_sync)
            return CanSendToCurrentRecipient && IsAuthorized(groupId) && _state.EnabledAtUtc is { } enabled &&
                sentAtUtc >= enabled.AddDays(-7) && sentAtUtc >= now.AddDays(-7) && sentAtUtc < now;
    }

    internal void StartArchiveRefresh(long authorizationVersion, DateTimeOffset now)
    {
        lock (_sync)
        {
            if (!CanResummarize(authorizationVersion) || CreateArchiveRefresh(authorizationVersion, now) is not { } refresh) return;
            Persist(_state with { ArchiveRefresh = refresh with { RevisitUnrepresented = true } });
        }
    }

    /// <summary>
    /// Clears all pending official extraction jobs (marking them as handled so they are not re-enqueued on resume)
    /// and cancels any in-progress archive refresh or forced resummary, without touching saved items or ledger records.
    /// </summary>
    internal int ClearPendingQueue()
    {
        lock (_sync)
        {
            var cleared = _pending.Count;
            var hasActiveRefresh = _state.ArchiveRefresh is not null;
            var hasActiveResummary = _state.Resummary is { Remaining.Length: > 0 };
            if (cleared == 0 && !hasActiveRefresh && !hasActiveResummary) return 0;
            var handled = new Dictionary<string, DateTimeOffset>(_pending.Count, StringComparer.Ordinal);
            foreach (var pair in _pending)
                handled[pair.Key] = pair.Value.Source.SentAtUtc;
            var next = _state with
            {
                ArchiveRefresh = null,
                Resummary = _state.Resummary is { } resummary ? resummary with { Remaining = [] } : null
            };
            Persist(next, [], handled, []);
            return cleared;
        }
    }

    private AcademicArchiveRefresh? CreateArchiveRefresh(long authorizationVersion, DateTimeOffset now)
    {
        if (_state.EnabledAtUtc is not { } enabled) return null;
        var authorizedStart = enabled.AddDays(-7);
        var recentStart = now.AddDays(-7);
        var start = recentStart > authorizedStart ? recentStart : authorizedStart;
        return start < now ? new(authorizationVersion, start, now) : null;
    }

    internal AcademicArchiveRefresh? ReadArchiveRefresh(long authorizationVersion, IReadOnlySet<string> availableGroups,
        IReadOnlySet<string>? ignoredGroups = null)
    {
        ArgumentNullException.ThrowIfNull(availableGroups);
        lock (_sync)
            // This cursor spans the authorized groups. An empty or partial directory must
            // not turn an unqueried group into a completed page, especially after restart.
            return _state.GroupIds.All(group => availableGroups.Contains(group) || ignoredGroups?.Contains(group) == true)
                ? ReadArchiveRefreshProgress(authorizationVersion) : null;
    }

    internal AcademicArchiveRefresh? ReadArchiveRefreshProgress(long authorizationVersion)
    {
        lock (_sync)
            return CanResummarize(authorizationVersion) && _state.ArchiveRefresh is { } refresh &&
                refresh.AuthorizationVersion == authorizationVersion ? refresh : null;
    }

    internal bool ApplyArchiveRefreshPage(AcademicArchiveRefresh expected, IReadOnlyList<AcademicSource> sources,
        bool complete, DateTimeOffset now)
    {
        lock (_sync)
        {
            if (!CanResummarize(expected.AuthorizationVersion) || _state.ArchiveRefresh != expected) return false;
            var jobs = new Dictionary<string, AcademicJob>(StringComparer.Ordinal);
            // Official item sources preserve prior handling after the bounded job ledger
            // is pruned. A community-only lead (in review or shown without confirmation) is not
            // official processing when its group is later authorized as an academic source;
            // explicit user decisions (adopted, edited, completed, ignored) still stand.
            var represented = _state.Items.SelectMany(item => item.Sources.Where(source => !source.IsCommunity ||
                    !IsCommunityOnly(item) || item.IsManual || item.IsCompleted || item.IsAdopted ||
                    item.Status is not (AcademicItemStatus.Review or AcademicItemStatus.Active)))
                .Select(source => source.MessageId)
                .ToHashSet(StringComparer.Ordinal);
            var lastTime = expected.AfterSentAtUtc;
            var lastId = expected.AfterMessageId;
            var revisitFrom = expected.ThroughUtc.AddDays(-3);
            foreach (var source in sources)
            {
                ValidateSource(source);
                if (source.IsCommunity || !IsAuthorized(source.GroupId) || source.SentAtUtc < expected.StartUtc ||
                    source.SentAtUtc >= expected.ThroughUtc || lastTime is { } after &&
                    (source.SentAtUtc < after || source.SentAtUtc == after &&
                        StringComparer.Ordinal.Compare(source.MessageId, lastId) <= 0))
                    throw new ArgumentException("The refresh page is outside its authorized range.", nameof(sources));
                lastTime = source.SentAtUtc;
                lastId = source.MessageId;
                // A manually requested refresh rereads recent messages that yielded no
                // retained item. Source records with user decisions are still represented.
                if (_pending.ContainsKey(source.MessageId) || represented.Contains(source.MessageId)) continue;
                var wasHandled = _processed.ContainsKey(source.MessageId) || ReadSourceAttemptState(source)?.Succeeded == true;
                var revisit = wasHandled && expected.RevisitUnrepresented && source.SentAtUtc >= revisitFrom;
                if (wasHandled && !revisit) continue;
                var job = new AcademicJob(source,
                    !_state.PreviewConfirmed && _state.EnabledAtUtc is { } enabled && source.SentAtUtc < enabled, 0, now, 0);
                if (RestoreSourceBudget(job, manual: revisit) is { } restored)
                    jobs.Add(source.MessageId, revisit ? GrantManualAttempt(restored, now) : restored);
            }
            RequirePendingCapacity(jobs.Count);
            Persist(_state with { ArchiveRefresh = complete ? null : expected with
            {
                AfterSentAtUtc = lastTime,
                AfterMessageId = lastId
            } }, jobs.Values.ToArray(), NoHandledJobs, []);
            return true;
        }
    }

    private static bool ValidArchiveRefresh(AcademicArchiveRefresh? refresh) => refresh is null ||
        refresh.AuthorizationVersion > 0 && refresh.StartUtc != default && refresh.ThroughUtc > refresh.StartUtc &&
        (refresh.AfterSentAtUtc is null && refresh.AfterMessageId is null ||
            refresh.AfterSentAtUtc is { } after && after >= refresh.StartUtc && after < refresh.ThroughUtc &&
            refresh.AfterMessageId is { } id && ValidIdentifier(id));

    private static bool ValidArchiveReconciliation(AcademicArchiveReconciliation? state) => state is null ||
        state.Version > 0 && state.AuthorizationVersion > 0 && ValidIdentifier(state.Recipient) &&
        (state.IgnoredOfficialGroups is null || state.IgnoredOfficialGroups.Length <= MaximumAuthorizedGroups &&
            state.IgnoredOfficialGroups.All(ValidGroupId) &&
            state.IgnoredOfficialGroups.Distinct(StringComparer.Ordinal).Count() == state.IgnoredOfficialGroups.Length);

    private sealed record AcademicArchiveReconciliation(int Version, long AuthorizationVersion, string Recipient)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string[]? IgnoredOfficialGroups { get; init; }
    }
}
