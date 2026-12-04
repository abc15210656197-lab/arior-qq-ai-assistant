using System.Text.Json;
using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed record AcademicCommunityAttempt(AcademicSource Source, int AutomaticAttempts = 0, long TotalAttempts = 0,
    bool ManualQueued = false, bool InFlight = false, bool Succeeded = false, DateTimeOffset? RetryAtUtc = null,
    bool ReplacesEarlierResults = false, DateTimeOffset? NotBeforeUtc = null, bool AutomaticClosed = false,
    bool InFlightAsOfficial = false);

public sealed partial class AcademicWorkflowStore
{
    private const int MaximumCommunityAutomaticAttempts = 3;
    private AcademicCommunityAttempt[]? _indexedCommunityAttempts;
    private HashSet<(string, string, DateTimeOffset)> _pendingCommunityAttemptKeys = [];
    private Dictionary<(string, string, DateTimeOffset), AcademicCommunityAttempt> _sourceAttemptIndex = [];

    private sealed partial record AcademicWorkflowState
    {
        [JsonConverter(typeof(AcademicCommunityAttemptArrayConverter))]
        public AcademicCommunityAttempt[]? CommunityAttempts { get; init; }
    }

    private static bool ValidCommunityAttempts(AcademicCommunityAttempt[]? attempts) => attempts is null ||
        attempts.All(row => row is not null && row.Source is not null && HasValidSourceMetadata(row.Source) &&
            ValidCommunityGroupId(row.Source.GroupId) && row.Source.IsCommunity &&
            row.AutomaticAttempts is >= 0 and <= MaximumCommunityAutomaticAttempts && row.TotalAttempts >= row.AutomaticAttempts &&
            row.TotalAttempts < long.MaxValue && row.RetryAtUtc != default(DateTimeOffset) && row.NotBeforeUtc != default(DateTimeOffset)) &&
        attempts.DistinctBy(row => (row.Source.GroupId, row.Source.MessageId, row.Source.SentAtUtc)).Count() == attempts.Length;

    private static (string, string, DateTimeOffset) CommunityAttemptKey(AcademicSource source) =>
        (source.GroupId, source.MessageId, source.SentAtUtc);

    // Seed old failures once. Clearing diagnostic history must never reset a source's retry budget.
    private AcademicCommunityAttempt[] CommunityAttempts()
    {
        if (_state.CommunityAttempts is { } existing) return existing;
        Persist(_state with { CommunityAttempts = InitialSourceAttempts(_state) });
        return _state.CommunityAttempts!;
    }

    private AcademicCommunityAttempt[] InitialSourceAttempts(AcademicWorkflowState state)
    {
        var rows = new Dictionary<(string, string, DateTimeOffset), AcademicCommunityAttempt>();
        foreach (var run in (state.ProcessingLedger ?? []).Where(run => run.Mode is AcademicProcessingRunMode.Community or AcademicProcessingRunMode.Official)
                     .OrderBy(run => run.FinishedAtUtc))
        foreach (var entry in run.Entries)
        {
            var source = new AcademicSource(entry.MessageId, run.GroupId, run.GroupName, entry.SentAtUtc, IsCommunity: true);
            var key = CommunityAttemptKey(source);
            var previous = rows.GetValueOrDefault(key) ?? new AcademicCommunityAttempt(source);
            var succeeded = run.Status == AcademicProcessingRunStatus.Succeeded && entry.Outcome != AcademicProcessingEntryOutcome.Failed;
            var manual = run.TriggerReason is "手动重跑批次" or "手动重试一次";
            var row = previous with { AutomaticAttempts = Math.Min(MaximumCommunityAutomaticAttempts, previous.AutomaticAttempts + (manual ? 0 : 1)),
                TotalAttempts = previous.TotalAttempts + 1, Succeeded = succeeded, RetryAtUtc = run.FinishedAtUtc,
                AutomaticClosed = previous.AutomaticClosed || manual };
            rows[key] = row;
        }
        foreach (var job in _pending.Values)
        {
            var key = CommunityAttemptKey(job.Source);
            var row = rows.GetValueOrDefault(key) ?? new AcademicCommunityAttempt(job.Source with { IsCommunity = true });
            rows[key] = row with { AutomaticAttempts = Math.Min(MaximumCommunityAutomaticAttempts, Math.Max(row.AutomaticAttempts, job.Attempts)),
                TotalAttempts = Math.Max(row.TotalAttempts, job.Attempts), Succeeded = false,
                InFlight = job.AttemptInProgress, InFlightAsOfficial = job.AttemptInProgress, ManualQueued = job.ManualRetryGranted,
                AutomaticClosed = row.AutomaticClosed || job.AutomaticClosed || job.ManualRetryGranted,
                RetryAtUtc = job.RetryAtUtc, NotBeforeUtc = job.NotBeforeUtc, ReplacesEarlierResults = job.ReplacesEarlierResults };
        }
        return rows.Values.ToArray();
    }

    private void RecoverCommunityAttempts()
    {
        if (_state.CommunityAttempts is null && _pending.Count == 0 &&
            _state.ProcessingLedger?.Any(run => run.Mode is AcademicProcessingRunMode.Community or AcademicProcessingRunMode.Official) != true) return;
        var rows = CommunityAttempts();
        if (rows.Any(row => row.InFlight))
            Persist(_state with { CommunityAttempts = rows.Select(row => row with { InFlight = false, InFlightAsOfficial = false }).ToArray() });
    }

    private bool AuthorizedCommunityAttempt(AcademicSource source) => CanSendToCurrentRecipient &&
        _state.EnabledAtUtc is { } enabled && source.SentAtUtc >= enabled.AddDays(-7) &&
        _state.CommunityGroupIds.Contains(source.GroupId, StringComparer.Ordinal) && !IsAuthorized(source.GroupId);

    /// <summary>Save every newly observed source before moving coverage; a restart can resume even an empty result.</summary>
    internal bool RegisterCommunityWindow(long authorization, DateTimeOffset cursor, DateTimeOffset through,
        IReadOnlyList<AcademicSource> sources, bool advanceCursor)
    {
        lock (_sync)
        {
            if (!CanSendToCurrentRecipient || _state.CommunityAuthorizationVersion != authorization ||
                _state.CommunityThroughUtc != cursor || through <= cursor) return false;
            var rows = CommunityAttempts().ToList();
            var seen = rows.Select(row => CommunityAttemptKey(row.Source)).ToHashSet();
            foreach (var source in sources)
            {
                ValidateSource(source);
                if (!AuthorizedCommunityAttempt(source) || source.SentAtUtc < cursor || source.SentAtUtc >= through)
                    throw new ArgumentException("A community source is outside the authorized window.", nameof(sources));
                if (seen.Add(CommunityAttemptKey(source)))
                    rows.Add(new(source with { IsCommunity = true }));
            }
            Persist(_state with { CommunityAttempts = rows.ToArray(),
                CommunityThroughUtc = advanceCursor ? through.ToUniversalTime() : cursor });
            return true;
        }
    }

    internal IReadOnlySet<string> ReadCommunityCompletedOrWaiting(DateTimeOffset now)
    {
        lock (_sync)
            return CommunityAttempts().Where(row => row.Succeeded || row.AutomaticAttempts > 0 || row.ManualQueued ||
                    row.RetryAtUtc > now).Select(row => row.Source.MessageId).ToHashSet(StringComparer.Ordinal);
    }

    internal int ReadUnfinishedCommunityCount(DateTimeOffset through)
    {
        lock (_sync) return CommunityAttempts().Count(row => !row.Succeeded && row.Source.SentAtUtc < through &&
            AuthorizedCommunityAttempt(row.Source));
    }

    internal bool IsCommunityAttemptPending(AcademicSource source)
    {
        lock (_sync)
        {
            var rows = CommunityAttempts();
            IndexSourceAttempts(rows);
            return _pendingCommunityAttemptKeys.Contains(CommunityAttemptKey(source));
        }
    }

    private void IndexSourceAttempts(AcademicCommunityAttempt[] rows)
    {
        if (ReferenceEquals(rows, _indexedCommunityAttempts)) return;
        _sourceAttemptIndex = rows.ToDictionary(row => CommunityAttemptKey(row.Source));
        _pendingCommunityAttemptKeys = rows.Where(row => !row.Succeeded).Select(row => CommunityAttemptKey(row.Source)).ToHashSet();
        _indexedCommunityAttempts = rows;
    }

    internal AcademicCommunityAttempt? ReadSourceAttemptState(AcademicSource source)
    {
        lock (_sync)
        {
            // This getter is also used while creating jobs; do not recursively write from Persist.
            if (_state.CommunityAttempts is not { } rows)
                return InitialSourceAttempts(_state).FirstOrDefault(row => CommunityAttemptKey(row.Source) == CommunityAttemptKey(source));
            IndexSourceAttempts(rows);
            return _sourceAttemptIndex.GetValueOrDefault(CommunityAttemptKey(source));
        }
    }

    private AcademicWorkflowState WithOfficialAttemptHistory(AcademicWorkflowState next, IReadOnlyList<AcademicJob> jobs,
        IReadOnlyDictionary<string, DateTimeOffset> handled, IReadOnlyList<string> removed)
    {
        if (jobs.Count == 0 && handled.Count == 0 && removed.Count == 0) return next;
        var rows = (next.CommunityAttempts ?? InitialSourceAttempts(next)).ToDictionary(row => CommunityAttemptKey(row.Source));
        foreach (var id in removed)
        {
            if (!_pending.TryGetValue(id, out var previous)) continue;
            var key = CommunityAttemptKey(previous.Source);
            if (!rows.ContainsKey(key)) rows.Add(key, new(previous.Source with { IsCommunity = true },
                Math.Min(MaximumCommunityAutomaticAttempts, previous.Attempts), previous.Attempts,
                ManualQueued: previous.ManualRetryGranted, InFlight: previous.AttemptInProgress,
                RetryAtUtc: previous.RetryAtUtc, ReplacesEarlierResults: previous.ReplacesEarlierResults,
                NotBeforeUtc: previous.NotBeforeUtc, AutomaticClosed: previous.AutomaticClosed || previous.ManualRetryGranted,
                InFlightAsOfficial: previous.AttemptInProgress));
        }
        foreach (var job in jobs)
        {
            var key = CommunityAttemptKey(job.Source);
            var prior = rows.GetValueOrDefault(key) ?? new AcademicCommunityAttempt(job.Source with { IsCommunity = true });
            _pending.TryGetValue(job.Source.MessageId, out var old);
            if (old is not null && CommunityAttemptKey(old.Source) != key) old = null;
            var began = job.AttemptInProgress && old?.AttemptInProgress != true;
            var finished = old?.AttemptInProgress == true && !job.AttemptInProgress;
            var finishedOwn = finished && prior.InFlightAsOfficial;
            var automatic = Math.Min(MaximumCommunityAutomaticAttempts, Math.Max(prior.AutomaticAttempts, job.Attempts));
            rows[key] = prior with
            {
                AutomaticAttempts = automatic,
                TotalAttempts = Math.Max(automatic, prior.TotalAttempts + (began ? 1 : 0)),
                Succeeded = job.AttemptInProgress ? false : prior.Succeeded,
                InFlight = job.AttemptInProgress || !finishedOwn && prior.InFlight,
                InFlightAsOfficial = job.AttemptInProgress || !finishedOwn && prior.InFlight && prior.InFlightAsOfficial,
                ManualQueued = job.ManualRetryGranted || !began && prior.ManualQueued,
                AutomaticClosed = prior.AutomaticClosed || job.AutomaticClosed || job.ManualRetryGranted,
                RetryAtUtc = job.RetryAtUtc,
                NotBeforeUtc = job.NotBeforeUtc > prior.NotBeforeUtc || prior.NotBeforeUtc is null ? job.NotBeforeUtc : prior.NotBeforeUtc,
                ReplacesEarlierResults = job.ReplacesEarlierResults
            };
        }
        foreach (var (id, sent) in handled)
        {
            var source = jobs.FirstOrDefault(candidate => candidate.Source.MessageId == id)?.Source ??
                (_pending.TryGetValue(id, out var pendingJob) ? pendingJob.Source : null);
            var key = source is not null ? CommunityAttemptKey(source) :
                rows.Keys.FirstOrDefault(key => key.Item2 == id && key.Item3 == sent);
            if (!rows.TryGetValue(key, out var row)) continue;
            rows[key] = row with { Succeeded = true, InFlight = false, InFlightAsOfficial = false, ManualQueued = false,
                RetryAtUtc = null, NotBeforeUtc = null, ReplacesEarlierResults = false };
        }
        return next with { CommunityAttempts = rows.Values.ToArray() };
    }

    internal IReadOnlySet<string> ReadUnstartedCommunityIds(string groupId, DateTimeOffset now)
    {
        lock (_sync) return CommunityAttempts().Where(row => row.Source.GroupId == groupId && row.TotalAttempts == 0 &&
                !row.ManualQueued && !row.Succeeded && AuthorizedCommunityAttempt(row.Source) &&
                (row.RetryAtUtc is null || row.RetryAtUtc <= now) && (row.NotBeforeUtc is null || row.NotBeforeUtc <= now))
            .Select(row => row.Source.MessageId).ToHashSet(StringComparer.Ordinal);
    }

    internal AcademicCommunityAttempt? ReadDueCommunityAttempt(DateTimeOffset now, IReadOnlySet<string> availableGroups)
    {
        lock (_sync)
        {
            if (ReadAcademicServiceHoldUtc(now) is not null) return null;
            return CommunityAttempts().Where(row => !row.InFlight && availableGroups.Contains(row.Source.GroupId) && AuthorizedCommunityAttempt(row.Source) &&
                    (row.ManualQueued || !row.Succeeded && !row.AutomaticClosed && row.AutomaticAttempts < MaximumCommunityAutomaticAttempts) &&
                    (row.RetryAtUtc is null || row.RetryAtUtc <= now) && (row.NotBeforeUtc is null || row.NotBeforeUtc <= now))
                .OrderByDescending(row => row.ManualQueued).ThenBy(row => row.Source.SentAtUtc).FirstOrDefault();
        }
    }

    internal bool TryBeginCommunityAttempt(long authorization, IReadOnlyList<AcademicSource> sources, DateTimeOffset now) =>
        TryBeginCommunityAttempt(authorization, sources, now, out _);

    internal bool TryBeginCommunityAttempt(long authorization, IReadOnlyList<AcademicSource> sources, DateTimeOffset now,
        out AcademicCommunityAttempt[] previous)
    {
        previous = [];
        lock (_sync)
        {
            if (_state.CommunityAuthorizationVersion != authorization || ReadAcademicServiceHoldUtc(now) is not null || sources.Count == 0)
                return false;
            var rows = CommunityAttempts().ToArray();
            var byKey = rows.Select((row, index) => (Key: CommunityAttemptKey(row.Source), Index: index))
                .ToDictionary(pair => pair.Key, pair => pair.Index);
            var indexes = sources.Select(source => byKey.GetValueOrDefault(CommunityAttemptKey(source), -1)).ToArray();
            if (indexes.Any(index => index < 0) || indexes.Distinct().Count() != indexes.Length ||
                indexes.Any(index => !AuthorizedCommunityAttempt(rows[index].Source) || rows[index].InFlight ||
                    rows[index].RetryAtUtc > now || rows[index].NotBeforeUtc > now || !rows[index].ManualQueued &&
                    (rows[index].Succeeded || rows[index].AutomaticClosed || rows[index].AutomaticAttempts >= MaximumCommunityAutomaticAttempts))) return false;
            var before = indexes.Select(index => rows[index]).ToArray();
            foreach (var index in indexes)
            {
                var row = rows[index];
                rows[index] = row with { AutomaticAttempts = row.AutomaticAttempts + (row.ManualQueued ? 0 : 1),
                    TotalAttempts = row.TotalAttempts + 1, ManualQueued = false, InFlight = true, InFlightAsOfficial = false, Succeeded = false,
                    RetryAtUtc = now.ToUniversalTime().AddMinutes(15) };
            }
            Persist(_state with { CommunityAttempts = rows });
            previous = before;
            return true;
        }
    }

    internal void RefundCommunityAttempts(IReadOnlyList<AcademicCommunityAttempt> previous)
    {
        lock (_sync)
        {
            var before = previous.ToDictionary(row => CommunityAttemptKey(row.Source));
            var rows = CommunityAttempts().Select(row =>
            {
                if (!row.InFlight || row.InFlightAsOfficial || !before.TryGetValue(CommunityAttemptKey(row.Source), out var prior) ||
                    row.TotalAttempts != prior.TotalAttempts + 1) return row;

                // A manual action may have been queued while the automatic read was in flight.
                return row with
                {
                    InFlight = false,
                    AutomaticAttempts = prior.AutomaticAttempts,
                    TotalAttempts = prior.TotalAttempts,
                    Succeeded = prior.Succeeded,
                    ManualQueued = row.ManualQueued || prior.ManualQueued,
                    RetryAtUtc = row.ManualQueued ? row.RetryAtUtc : prior.RetryAtUtc
                };
            }).ToArray();
            Persist(_state with { CommunityAttempts = rows });
        }
    }

    internal void FailCommunityAttempt(IReadOnlyList<AcademicSource> sources, DateTimeOffset now, DateTimeOffset? retryAtUtc = null, bool waitingForAccount = false)
    {
        lock (_sync)
        {
            var failed = sources.Select(CommunityAttemptKey).ToHashSet();
            var rows = CommunityAttempts().Select(row => failed.Contains(CommunityAttemptKey(row.Source))
                ? row with { InFlight = false, InFlightAsOfficial = false, Succeeded = false,
                    NotBeforeUtc = retryAtUtc > now ? retryAtUtc : row.NotBeforeUtc,
                    RetryAtUtc = retryAtUtc > now ? retryAtUtc : row.ManualQueued || waitingForAccount ? now.ToUniversalTime() : now.ToUniversalTime().AddMinutes(15) } : row).ToArray();
            Persist(_state with { CommunityAttempts = rows });
        }
    }

    internal bool CloseMissingCommunityManualRetry(AcademicCommunityAttempt scheduled)
    {
        lock (_sync)
        {
            if (!scheduled.ManualQueued || scheduled.InFlight || !AuthorizedCommunityAttempt(scheduled.Source)) return false;
            var rows = CommunityAttempts().ToArray();
            var index = Array.IndexOf(rows, scheduled);
            if (index < 0) return false;
            // The archive lookup did not start a model request. End only the user's queued action.
            rows[index] = scheduled with { ManualQueued = false, AutomaticClosed = true, RetryAtUtc = null };
            Persist(_state with { CommunityAttempts = rows });
            return true;
        }
    }

    internal void EndCommunityAttempts(IReadOnlyList<AcademicSource> sources)
    {
        lock (_sync)
        {
            var keys = sources.Select(CommunityAttemptKey).ToHashSet();
            var rows = CommunityAttempts();
            if (rows.Any(row => row.InFlight && !row.InFlightAsOfficial && keys.Contains(CommunityAttemptKey(row.Source))))
                Persist(_state with { CommunityAttempts = rows.Select(row => !row.InFlightAsOfficial && keys.Contains(CommunityAttemptKey(row.Source))
                    ? row with { InFlight = false } : row).ToArray() });
        }
    }

    private static AcademicWorkflowState WithEndedOrphanedOfficialAttempts(AcademicWorkflowState state,
        IReadOnlySet<(string GroupId, string MessageId, DateTimeOffset SentAtUtc)> keys)
    {
        var rows = state.CommunityAttempts;
        if (keys.Count == 0 || rows is null ||
            !rows.Any(row => row.InFlight && row.InFlightAsOfficial && keys.Contains(CommunityAttemptKey(row.Source)))) return state;
        return state with { CommunityAttempts = rows.Select(row => row.InFlightAsOfficial && keys.Contains(CommunityAttemptKey(row.Source))
            ? row with { InFlight = false, InFlightAsOfficial = false } : row).ToArray() };
    }

    private static AcademicWorkflowState WithSuccessfulCommunityAttempts(AcademicWorkflowState state, IEnumerable<AcademicSource> sources)
    {
        var succeeded = sources.Select(CommunityAttemptKey).ToHashSet();
        return state with { CommunityAttempts = state.CommunityAttempts?.Select(row =>
            succeeded.Contains(CommunityAttemptKey(row.Source))
                ? row with { InFlight = false, InFlightAsOfficial = false, ManualQueued = false, Succeeded = true, RetryAtUtc = null,
                    NotBeforeUtc = null, ReplacesEarlierResults = false } : row).ToArray() };
    }

    internal int QueueCommunityManualRetry(string groupId, string groupName,
        IReadOnlyList<(string MessageId, DateTimeOffset SentAtUtc)> messages, DateTimeOffset now, bool replaceEarlierResults = false)
    {
        lock (_sync)
        {
            var rows = CommunityAttempts().ToList();
            var byKey = rows.Select((row, index) => (Key: CommunityAttemptKey(row.Source), Index: index))
                .ToDictionary(pair => pair.Key, pair => pair.Index);
            var queued = 0;
            foreach (var message in messages.Distinct())
            {
                var source = new AcademicSource(message.MessageId, groupId, groupName, message.SentAtUtc, IsCommunity: true);
                ValidateSource(source);
                if (!AuthorizedCommunityAttempt(source)) continue;
                var key = CommunityAttemptKey(source);
                var index = byKey.GetValueOrDefault(key, -1);
                var row = index >= 0 ? rows[index] : new AcademicCommunityAttempt(source);
                if (row.ManualQueued || row.InFlight && row.AutomaticClosed) continue;
                row = row with { ManualQueued = true, AutomaticClosed = true,
                    RetryAtUtc = row.NotBeforeUtc > now ? row.NotBeforeUtc : now.ToUniversalTime(),
                    ReplacesEarlierResults = replaceEarlierResults };
                if (index >= 0) rows[index] = row;
                else { byKey.Add(key, rows.Count); rows.Add(row); }
                queued++;
            }
            if (queued > 0) Persist(_state with { CommunityAttempts = rows.ToArray() });
            return queued;
        }
    }

    internal int QueueAllFailedCommunityRetries(DateTimeOffset now)
    {
        lock (_sync)
        {
            var rows = CommunityAttempts().ToArray();
            var queued = 0;
            for (var index = 0; index < rows.Length; index++)
            {
                var row = rows[index];
                if (row.Succeeded || row.ManualQueued || row.InFlight && row.AutomaticClosed || row.TotalAttempts == 0 || !AuthorizedCommunityAttempt(row.Source)) continue;
                rows[index] = row with { ManualQueued = true, AutomaticClosed = true,
                    RetryAtUtc = row.NotBeforeUtc > now ? row.NotBeforeUtc : now.ToUniversalTime() };
                queued++;
            }
            if (queued > 0) Persist(_state with { CommunityAttempts = rows });
            return queued;
        }
    }
}

/// <summary>Repeated group metadata is written once; per-source retry tombstones stay compact without expiry.</summary>
internal sealed class AcademicCommunityAttemptArrayConverter : JsonConverter<AcademicCommunityAttempt[]>
{
    public override AcademicCommunityAttempt[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException("Invalid community retry state.");
        var result = new List<AcademicCommunityAttempt>();
        foreach (var group in document.RootElement.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Array || group.GetArrayLength() != 3 || group[2].ValueKind != JsonValueKind.Array)
                throw new JsonException("Invalid community retry group.");
            var id = group[0].GetString() ?? throw new JsonException();
            var name = group[1].GetString() ?? throw new JsonException();
            foreach (var row in group[2].EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() is < 6 or > 8) throw new JsonException();
                var flags = row[4].GetInt32();
                if (flags is < 0 or > 63) throw new JsonException();
                var source = new AcademicSource(row[0].GetString() ?? throw new JsonException(), id, name,
                    ReadTime(row[1]), row.GetArrayLength() >= 7 ? row[6].GetString() : null, IsCommunity: true);
                result.Add(new(source, row[2].GetInt32(), row[3].GetInt64(),
                    ManualQueued: (flags & 1) != 0, InFlight: (flags & 2) != 0, Succeeded: (flags & 4) != 0,
                    RetryAtUtc: row[5].ValueKind == JsonValueKind.Null ? null : ReadTime(row[5]), ReplacesEarlierResults: (flags & 8) != 0,
                    NotBeforeUtc: row.GetArrayLength() == 8 ? ReadTime(row[7]) : null, AutomaticClosed: (flags & 16) != 0,
                    InFlightAsOfficial: (flags & 32) != 0));
            }
        }
        return result.ToArray();
    }

    private static DateTimeOffset ReadTime(JsonElement element)
    {
        var ticks = element.GetInt64();
        if (ticks is <= 0 or > 3155378975999999999) throw new JsonException("Invalid community retry timestamp.");
        return new(ticks, TimeSpan.Zero);
    }

    public override void Write(Utf8JsonWriter writer, AcademicCommunityAttempt[] value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var group in value.GroupBy(row => (row.Source.GroupId, row.Source.GroupName)))
        {
            writer.WriteStartArray();
            writer.WriteStringValue(group.Key.GroupId);
            writer.WriteStringValue(group.Key.GroupName);
            writer.WriteStartArray();
            foreach (var row in group)
            {
                writer.WriteStartArray();
                writer.WriteStringValue(row.Source.MessageId);
                writer.WriteNumberValue(row.Source.SentAtUtc.UtcTicks);
                writer.WriteNumberValue(row.AutomaticAttempts);
                writer.WriteNumberValue(row.TotalAttempts);
                writer.WriteNumberValue((row.ManualQueued ? 1 : 0) | (row.InFlight ? 2 : 0) | (row.Succeeded ? 4 : 0) |
                    (row.ReplacesEarlierResults ? 8 : 0) | (row.AutomaticClosed ? 16 : 0) | (row.InFlightAsOfficial ? 32 : 0));
                if (row.RetryAtUtc is { } retry) writer.WriteNumberValue(retry.UtcTicks); else writer.WriteNullValue();
                if (row.Source.PublisherKey is { } publisher) writer.WriteStringValue(publisher);
                else if (row.NotBeforeUtc is not null) writer.WriteNullValue();
                if (row.NotBeforeUtc is { } notBefore) writer.WriteNumberValue(notBefore.UtcTicks);
                writer.WriteEndArray();
            }
            writer.WriteEndArray();
            writer.WriteEndArray();
        }
        writer.WriteEndArray();
    }
}
