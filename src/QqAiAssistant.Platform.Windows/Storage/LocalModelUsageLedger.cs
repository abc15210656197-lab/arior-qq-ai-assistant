using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.Platform.Windows.Storage;

public enum ModelUsageBucketKind
{
    Hour,
    Day
}

public sealed record ModelUsageQuery(
    DateTimeOffset? StartUtcInclusive = null,
    DateTimeOffset? EndUtcExclusive = null,
    TokenAuditProvider? ProviderFilter = null,
    string? ModelIdFilter = null,
    TimeSpan? DisplayOffset = null,
    ModelUsageBucketKind BucketKind = ModelUsageBucketKind.Day);

public sealed record ModelUsageTimeBucket(
    string Key,
    string Label,
    long Calls,
    long FailedCalls,
    long CancelledCalls,
    long InputTokens,
    long CachedInputTokens,
    long UncachedInputTokens,
    long OutputTokens,
    long CachedReportedCalls,
    long CachedReportedInputTokens);

public sealed record ModelUsageCallKindRow(
    TokenAuditCallKind CallKind,
    long Calls,
    long InputTokens,
    long CachedInputTokens,
    long UncachedInputTokens,
    long OutputTokens,
    long TotalTokens,
    long TotalElapsedMs);

public sealed record ModelUsageModelRow(
    TokenAuditProvider Provider,
    string ModelId,
    string ReasoningEffort,
    long Calls,
    long SucceededCalls,
    long InputTokens,
    long CachedInputTokens,
    long UncachedInputTokens,
    long OutputTokens,
    long TotalTokens,
    long CachedReportedCalls,
    long CachedReportedInputTokens,
    long TotalElapsedMs);

public sealed record ModelUsageIncidentRow(
    DateTimeOffset ObservedAtUtc,
    TokenAuditProvider Provider,
    TokenAuditCallKind CallKind,
    DiagnosticOutcome Outcome,
    DiagnosticFailure Failure,
    string ModelId,
    string ReasoningEffort,
    long ElapsedMilliseconds);

public sealed record ModelUsageComposition(
    long WireInputBytes,
    long InstructionBytes,
    long MemoryBytes,
    long ComparisonBytes,
    long EvidenceBytes,
    long ImagesCount,
    long ImagesTokenUpperBound);

public sealed record ModelUsageSnapshot(
    long TotalCalls,
    long SucceededCalls,
    long FailedCalls,
    long CancelledCalls,
    long UsageReportedCalls,
    long CachedReportedCalls,
    long InputTokens,
    long CachedInputTokens,
    long UncachedInputTokens,
    long OutputTokens,
    long TotalTokens,
    long CachedReportedInputTokens,
    long TotalElapsedMs,
    DateTimeOffset? EarliestObservedUtc,
    DateTimeOffset? LatestObservedUtc,
    DateTimeOffset? LastIncidentUtc,
    ModelUsageComposition Composition,
    IReadOnlyList<ModelUsageTimeBucket> Series,
    IReadOnlyList<ModelUsageCallKindRow> CallKinds,
    IReadOnlyList<ModelUsageModelRow> Models,
    IReadOnlyList<ModelUsageIncidentRow> RecentIncidents,
    IReadOnlyList<TokenAuditProvider> AvailableProviders);

/// <summary>
/// Persistent, encrypted SQLite ledger for model token usage and call telemetry under Data\Database\model-usage.db.
/// Independent of the rolling diagnostics log toggle; holds only closed numeric/enum telemetry (zero message or group text).
/// </summary>
public sealed class LocalModelUsageLedger : IAsyncDisposable
{
    private const string SchemaVersion = "1";
    private const string LegacyAuditSchema = "qq-ai-token-audit/v1";
    private static readonly string IncidentFilter = $"outcome != {(int)DiagnosticOutcome.Succeeded}";
    private readonly Lock _dbLock = new();
    private readonly EncryptedSqliteConnection _connection;
    private readonly VerifiedRuntimeLayout? _runtime;
    private readonly StorageWriteGate? _writeGate;
    private readonly string? _legacyAuditDirectory;
    private readonly Channel<LocalTokenAuditEvent> _queue = Channel.CreateBounded<LocalTokenAuditEvent>(
        new BoundedChannelOptions(512) { FullMode = BoundedChannelFullMode.Wait });
    private readonly Task _writer;
    private long _dropped;
    private long _importedLegacy;
    private bool _disposed;

    private static readonly JsonSerializerOptions LegacyJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private LocalModelUsageLedger(
        EncryptedSqliteConnection connection,
        VerifiedRuntimeLayout? runtime,
        StorageWriteGate? writeGate,
        string? legacyAuditDirectory)
    {
        _connection = connection;
        _runtime = runtime;
        _writeGate = writeGate;
        _legacyAuditDirectory = legacyAuditDirectory;
        InitializeSchema(connection);
        _writer = Task.Run(WriteLoopAsync);
    }

    public long DroppedEvents => Interlocked.Read(ref _dropped);
    public long ImportedLegacyEvents => Interlocked.Read(ref _importedLegacy);

    public static LocalModelUsageLedger Open(VerifiedRuntimeLayout runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        new ManagedRuntimeFileSystem(runtime).CreateApplicationDirectories();
        // Best-effort telemetry ledger uses its own write gate so ledger I/O or key errors never latch the primary archive read-only.
        var writeGate = runtime.CreateIsolatedWriteGate();
        return writeGate.Execute(StorageWriteKind.Database, 512 * 1024, () =>
        {
            var databasePath = Path.Combine(runtime.Database, "model-usage.db");
            var keyPath = Path.Combine(runtime.State, "model-usage-key.dpapi");
            ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, databasePath);
            ManagedPathGuard.ValidateExistingPathChain(runtime.Layout, keyPath);
            byte[]? key = null;
            try
            {
                if (File.Exists(keyPath))
                {
                    var protectedKey = File.ReadAllBytes(keyPath);
                    if (protectedKey.Length is < 32 or > 4096)
                        throw new CryptographicException("The local model usage key file is invalid.");
                    key = WindowsProtectedSecret.Unprotect(protectedKey);
                }
                else
                {
                    if (File.Exists(databasePath))
                        throw new CryptographicException("The model usage ledger exists but its protected key is missing.");
                    key = RandomNumberGenerator.GetBytes(32);
                    var protectedKey = WindowsProtectedSecret.Protect(key);
                    using var stream = new FileStream(keyPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
                    stream.Write(protectedKey);
                    stream.Flush(true);
                }
                var connection = new EncryptedSqliteConnection(databasePath, key);
                try
                {
                    return new LocalModelUsageLedger(connection, runtime, writeGate, Path.Combine(runtime.Logs, "Diagnostics"));
                }
                catch
                {
                    connection.Dispose();
                    throw;
                }
            }
            finally
            {
                if (key is not null) CryptographicOperations.ZeroMemory(key);
            }
        });
    }

    public static LocalModelUsageLedger OpenForTests(string databasePath, byte[] key, string? legacyAuditDirectory = null)
    {
        var layout = FixedRuntimeLayout.CreateProduction();
        ManagedPathGuard.ValidateExistingPathChain(layout, databasePath);
        var connection = new EncryptedSqliteConnection(databasePath, key);
        try { return new LocalModelUsageLedger(connection, null, null, legacyAuditDirectory); }
        catch { connection.Dispose(); throw; }
    }

    private static void InitializeSchema(EncryptedSqliteConnection connection)
    {
        connection.Execute("CREATE TABLE IF NOT EXISTS ledger_meta(key TEXT PRIMARY KEY, value TEXT NOT NULL)");
        if (connection.Query("SELECT value FROM ledger_meta WHERE key = 'schema_version'").Count == 0)
            connection.Execute("INSERT INTO ledger_meta(key, value) VALUES('schema_version', ?)", SchemaVersion);

        connection.Execute("""
            CREATE TABLE IF NOT EXISTS model_usage_events(
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                dedup_key TEXT NOT NULL UNIQUE,
                observed_utc_ticks INTEGER NOT NULL,
                provider INTEGER NOT NULL,
                call_kind INTEGER NOT NULL,
                outcome INTEGER NOT NULL,
                failure INTEGER NOT NULL,
                model_id TEXT NOT NULL,
                reasoning_effort TEXT NOT NULL,
                elapsed_ms INTEGER NOT NULL,
                input_tokens INTEGER,
                cached_input_tokens INTEGER,
                uncached_input_tokens INTEGER,
                output_tokens INTEGER,
                total_tokens INTEGER,
                wire_input_bytes INTEGER NOT NULL,
                instruction_bytes INTEGER NOT NULL,
                memory_bytes INTEGER NOT NULL,
                comparison_bytes INTEGER NOT NULL,
                evidence_bytes INTEGER NOT NULL,
                images_count INTEGER NOT NULL,
                images_token_upper_bound INTEGER NOT NULL,
                operation_id TEXT NOT NULL
            )
            """);
        connection.Execute("CREATE INDEX IF NOT EXISTS idx_usage_observed ON model_usage_events(observed_utc_ticks)");
        connection.Execute("CREATE INDEX IF NOT EXISTS idx_usage_provider_observed ON model_usage_events(provider, observed_utc_ticks)");
        connection.Execute($"CREATE INDEX IF NOT EXISTS idx_usage_incident_observed ON model_usage_events(observed_utc_ticks) WHERE {IncidentFilter}");
        connection.Execute($"CREATE INDEX IF NOT EXISTS idx_usage_provider_incident_observed ON model_usage_events(provider, observed_utc_ticks) WHERE {IncidentFilter}");
    }

    public bool TryRecord(LocalTokenAuditEvent item)
    {
        if (_disposed || !LocalTokenAuditLog.IsValid(item)) return false;
        if (_queue.Writer.TryWrite(item)) return true;
        Interlocked.Increment(ref _dropped);
        return false;
    }

    public int ImportLegacyAuditLogs()
    {
        if (_disposed || string.IsNullOrWhiteSpace(_legacyAuditDirectory)) return 0;
        var parsed = new List<LocalTokenAuditEvent>();
        try
        {
            if (_runtime is not null)
                ManagedPathGuard.ValidateExistingPathChain(_runtime.Layout, _legacyAuditDirectory);
            if (!Directory.Exists(_legacyAuditDirectory)) return 0;

            for (var slot = LocalTokenAuditLog.MaximumFiles - 1; slot >= 0; slot--)
            {
                var path = Path.Combine(_legacyAuditDirectory, $"token-audit-{slot:D2}.ndjson");
                if (_runtime is not null)
                    ManagedPathGuard.ValidateExistingPathChain(_runtime.Layout, path);
                if (!File.Exists(path)) continue;

                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (reader.ReadLine() is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    if (TryParseLegacyLine(line, out var item)) parsed.Add(item!);
                }
            }
        }
        catch
        {
            return 0;
        }

        if (parsed.Count == 0) return 0;
        var inserted = InsertBatch(parsed);
        if (inserted > 0) Interlocked.Add(ref _importedLegacy, inserted);
        return inserted;
    }

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        var drained = new List<LocalTokenAuditEvent>();
        while (_queue.Reader.TryRead(out var item)) drained.Add(item);
        if (drained.Count > 0)
            await Task.Run(() => InsertBatch(drained), cancellationToken).ConfigureAwait(false);
    }

    public void ClearAll()
    {
        lock (_dbLock)
        {
            if (_disposed) return;
            _connection.Execute("BEGIN IMMEDIATE");
            try
            {
                var cutoff = Math.Max(ReadClearCutoff(), DateTimeOffset.UtcNow.UtcTicks);
                _connection.Execute("DELETE FROM model_usage_events");
                _connection.Execute("INSERT OR REPLACE INTO ledger_meta(key, value) VALUES('cleared_through_utc_ticks', ?)",
                    cutoff.ToString(CultureInfo.InvariantCulture));
                _connection.Execute("COMMIT");
            }
            catch
            {
                _connection.Execute("ROLLBACK");
                throw;
            }
        }
    }

    private long ReadClearCutoff()
    {
        var marker = _connection.Query("SELECT value FROM ledger_meta WHERE key = 'cleared_through_utc_ticks'");
        return marker.Count == 0 ? -1 : long.Parse(marker[0][0]!, CultureInfo.InvariantCulture);
    }

    public ModelUsageSnapshot ReadSnapshot(ModelUsageQuery? query = null)
    {
        query ??= new ModelUsageQuery();
        var displayOffset = query.DisplayOffset ?? TimeSpan.FromHours(8);

        // Drain any immediately queued events so freshly finished calls appear right away on refresh.
        var pending = new List<LocalTokenAuditEvent>();
        while (_queue.Reader.TryRead(out var queued)) pending.Add(queued);
        if (pending.Count > 0) InsertBatch(pending);

        lock (_dbLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            var where = new List<string>();
            var args = new List<object?>();
            if (query.StartUtcInclusive is { } start)
            {
                where.Add("observed_utc_ticks >= ?");
                args.Add(start.UtcTicks);
            }
            if (query.EndUtcExclusive is { } end)
            {
                where.Add("observed_utc_ticks < ?");
                args.Add(end.UtcTicks);
            }
            if (query.ProviderFilter is { } providerFilter)
            {
                where.Add("provider = ?");
                args.Add((int)providerFilter);
            }
            if (!string.IsNullOrWhiteSpace(query.ModelIdFilter))
            {
                where.Add("model_id = ?");
                args.Add(query.ModelIdFilter.Trim());
            }

            var whereSql = where.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", where);
            return ReadSnapshot(query, displayOffset, whereSql, args);
        }
    }

    private ModelUsageSnapshot ReadSnapshot(
        ModelUsageQuery query,
        TimeSpan displayOffset,
        string whereSql,
        List<object?> filterArgs)
    {
        var hourly = query.BucketKind == ModelUsageBucketKind.Hour;
        var bucketTicks = hourly ? TimeSpan.TicksPerHour : TimeSpan.TicksPerDay;
        var summary = new UsageTotals();
        var kinds = new Dictionary<TokenAuditCallKind, UsageTotals>();
        var models = new Dictionary<(TokenAuditProvider Provider, string ModelId, string Effort), UsageTotals>();
        var buckets = new Dictionary<long, TimeBucketTotals>();
        (long Wire, long Instructions, long Memory, long Comparison, long Evidence, long Images, long ImageTokens)
            composition = default;
        long? earliestTicks = null;
        long? latestTicks = null;

        // Group in SQLite, then combine the groups into the summary and each dashboard breakdown.
        // Bucket sums intentionally require a reported input count for cached/uncached input telemetry.
        var groups = _connection.ReadRows($"""
            SELECT
                (observed_utc_ticks + ?) / ?,
                provider, model_id, reasoning_effort, call_kind,
                count(*),
                count(CASE WHEN outcome = {(int)DiagnosticOutcome.Succeeded} THEN 1 END),
                count(CASE WHEN outcome = {(int)DiagnosticOutcome.Failed} THEN 1 END),
                count(CASE WHEN outcome = {(int)DiagnosticOutcome.Cancelled} THEN 1 END),
                count(input_tokens),
                count(CASE WHEN input_tokens IS NOT NULL THEN cached_input_tokens END),
                sum(input_tokens),
                sum(cached_input_tokens),
                sum(COALESCE(uncached_input_tokens, CASE
                    WHEN cached_input_tokens <= input_tokens THEN input_tokens - cached_input_tokens
                    ELSE input_tokens END)),
                sum(output_tokens),
                sum(COALESCE(total_tokens, COALESCE(input_tokens, 0) + COALESCE(output_tokens, 0))),
                sum(CASE WHEN cached_input_tokens IS NOT NULL THEN input_tokens END),
                sum(elapsed_ms),
                sum(CASE WHEN input_tokens IS NOT NULL THEN cached_input_tokens END),
                sum(CASE WHEN input_tokens IS NOT NULL
                    THEN COALESCE(uncached_input_tokens, CASE
                        WHEN cached_input_tokens IS NULL THEN input_tokens
                        ELSE max(0, input_tokens - cached_input_tokens) END) END),
                min(observed_utc_ticks), max(observed_utc_ticks),
                sum(wire_input_bytes), sum(instruction_bytes), sum(memory_bytes), sum(comparison_bytes),
                sum(evidence_bytes), sum(images_count), sum(images_token_upper_bound)
            FROM model_usage_events{whereSql}
            GROUP BY 1, provider, model_id, reasoning_effort, call_kind
            """, [displayOffset.Ticks, bucketTicks, .. filterArgs]);

        foreach (var row in groups)
        {
            var usage = new UsageTotals
            {
                Calls = ParseLong(row[5]),
                Succeeded = ParseLong(row[6]),
                Failed = ParseLong(row[7]),
                Cancelled = ParseLong(row[8]),
                UsageReportedCalls = ParseLong(row[9]),
                CachedReportedCalls = ParseLong(row[10]),
                Input = ParseLong(row[11]),
                Cached = ParseLong(row[12]),
                Uncached = ParseLong(row[13]),
                Output = ParseLong(row[14]),
                Total = ParseLong(row[15]),
                CachedReportedInput = ParseLong(row[16]),
                ElapsedMs = ParseLong(row[17])
            };
            summary.Add(usage);
            var kind = (TokenAuditCallKind)ParseInt(row[4]);
            var model = ((TokenAuditProvider)ParseInt(row[1]), row[2] ?? "", row[3] ?? "");
            AddUsage(kinds, kind, usage);
            AddUsage(models, model, usage);

            var bucketIndex = ParseLong(row[0]);
            var bucket = buckets.GetValueOrDefault(bucketIndex);
            bucket.Add(usage, ParseLong(row[18]), ParseLong(row[19]));
            buckets[bucketIndex] = bucket;

            var groupStart = ParseLong(row[20]);
            var groupEnd = ParseLong(row[21]);
            earliestTicks = Math.Min(earliestTicks ?? groupStart, groupStart);
            latestTicks = Math.Max(latestTicks ?? groupEnd, groupEnd);
            checked
            {
                composition.Wire += ParseLong(row[22]);
                composition.Instructions += ParseLong(row[23]);
                composition.Memory += ParseLong(row[24]);
                composition.Comparison += ParseLong(row[25]);
                composition.Evidence += ParseLong(row[26]);
                composition.Images += ParseLong(row[27]);
                composition.ImageTokens += ParseLong(row[28]);
            }
        }

        DateTimeOffset? earliestUtc = earliestTicks is { } first ? new DateTimeOffset(first, TimeSpan.Zero) : null;
        DateTimeOffset? latestUtc = latestTicks is { } last ? new DateTimeOffset(last, TimeSpan.Zero) : null;
        // Validate the offset and range exactly as when converting individual events with ToOffset.
        _ = earliestUtc?.ToOffset(displayOffset);
        _ = latestUtc?.ToOffset(displayOffset);
        SeedEmptyBuckets(buckets, query, displayOffset, hourly, bucketTicks);

        var callKinds = kinds
            .OrderByDescending(x => x.Value.Total)
            .ThenByDescending(x => x.Value.Calls)
            .ThenBy(x => x.Key)
            .Select(x => new ModelUsageCallKindRow(
                x.Key, x.Value.Calls, x.Value.Input, x.Value.Cached, x.Value.Uncached,
                x.Value.Output, x.Value.Total, x.Value.ElapsedMs))
            .ToArray();
        var modelRows = models
            .OrderByDescending(x => x.Value.Total)
            .ThenByDescending(x => x.Value.Calls)
            .ThenBy(x => x.Key.Provider)
            .ThenBy(x => x.Key.ModelId, StringComparer.Ordinal)
            .ThenBy(x => x.Key.Effort, StringComparer.Ordinal)
            .Select(x => new ModelUsageModelRow(
                x.Key.Provider, x.Key.ModelId, x.Key.Effort, x.Value.Calls, x.Value.Succeeded,
                x.Value.Input, x.Value.Cached, x.Value.Uncached, x.Value.Output, x.Value.Total,
                x.Value.CachedReportedCalls, x.Value.CachedReportedInput, x.Value.ElapsedMs))
            .ToArray();

        var incidents = ReadRecentIncidents(whereSql, filterArgs.ToArray());
        return new ModelUsageSnapshot(
            summary.Calls, summary.Succeeded, summary.Failed, summary.Cancelled,
            summary.UsageReportedCalls, summary.CachedReportedCalls, summary.Input, summary.Cached,
            summary.Uncached, summary.Output, summary.Total, summary.CachedReportedInput, summary.ElapsedMs,
            earliestUtc, latestUtc, incidents.FirstOrDefault()?.ObservedAtUtc,
            new ModelUsageComposition(
                composition.Wire, composition.Instructions, composition.Memory, composition.Comparison,
                composition.Evidence, composition.Images, composition.ImageTokens),
            buckets.OrderBy(x => x.Key).Select(x => x.Value.ToRow(x.Key * bucketTicks, hourly)).ToArray(),
            callKinds, modelRows, incidents, ReadAvailableProviders());
    }

    private ModelUsageIncidentRow[] ReadRecentIncidents(string whereSql, object?[] filterArgs)
    {
        var incidentWhere = whereSql.Length == 0 ? $" WHERE {IncidentFilter}" : $"{whereSql} AND {IncidentFilter}";
        return _connection.ReadRows($"""
            SELECT observed_utc_ticks, provider, call_kind, outcome, failure, model_id, reasoning_effort, elapsed_ms
            FROM model_usage_events{incidentWhere}
            ORDER BY observed_utc_ticks DESC
            LIMIT 20
            """, filterArgs)
            .Select(r => new ModelUsageIncidentRow(
                new DateTimeOffset(ParseLong(r[0]), TimeSpan.Zero),
                (TokenAuditProvider)ParseInt(r[1]),
                (TokenAuditCallKind)ParseInt(r[2]),
                (DiagnosticOutcome)ParseInt(r[3]),
                (DiagnosticFailure)ParseInt(r[4]),
                r[5] ?? "",
                r[6] ?? "",
                ParseLong(r[7])))
            .ToArray();
    }

    private TokenAuditProvider[] ReadAvailableProviders()
    {
        // The filter menu spans the ledger, so probe the provider index independently of the date and model filters.
        var choices = string.Join(", ", Enum.GetValues<TokenAuditProvider>().Select(provider => $"({(int)provider})"));
        return _connection.ReadRows($"""
            WITH providers(provider) AS (VALUES {choices})
            SELECT provider FROM providers
            WHERE EXISTS (
                SELECT 1 FROM model_usage_events AS events WHERE events.provider = providers.provider
            )
            ORDER BY provider
            """)
            .Select(r => (TokenAuditProvider)ParseInt(r[0]))
            .ToArray();
    }

    private static void SeedEmptyBuckets(
        Dictionary<long, TimeBucketTotals> buckets,
        ModelUsageQuery query,
        TimeSpan displayOffset,
        bool hourly,
        long bucketTicks)
    {
        if (query.StartUtcInclusive is not { } startUtc || query.EndUtcExclusive is not { } endUtc)
            return;

        var first = startUtc.ToOffset(displayOffset).Ticks / bucketTicks;
        var last = endUtc.AddTicks(-1).ToOffset(displayOffset).Ticks / bucketTicks;
        if (!hourly && last - first > 31) return;
        if (hourly) last = Math.Min(last, first + 47);
        for (var bucket = first; bucket <= last; bucket++)
            buckets.TryAdd(bucket, default);
    }

    private static void AddUsage<TKey>(Dictionary<TKey, UsageTotals> groups, TKey key, UsageTotals usage)
        where TKey : notnull
    {
        var total = groups.GetValueOrDefault(key);
        total.Add(usage);
        groups[key] = total;
    }

    private struct UsageTotals
    {
        public long Calls, Succeeded, Failed, Cancelled;
        public long UsageReportedCalls, CachedReportedCalls, CachedReportedInput;
        public long Input, Cached, Uncached, Output, Total, ElapsedMs;

        public void Add(UsageTotals usage)
        {
            checked
            {
                Calls += usage.Calls;
                Succeeded += usage.Succeeded;
                Failed += usage.Failed;
                Cancelled += usage.Cancelled;
                UsageReportedCalls += usage.UsageReportedCalls;
                CachedReportedCalls += usage.CachedReportedCalls;
                CachedReportedInput += usage.CachedReportedInput;
                Input += usage.Input;
                Cached += usage.Cached;
                Uncached += usage.Uncached;
                Output += usage.Output;
                Total += usage.Total;
                ElapsedMs += usage.ElapsedMs;
            }
        }
    }

    private struct TimeBucketTotals
    {
        private long _calls, _failed, _cancelled, _input, _cached, _uncached, _output;
        private long _cachedReportedCalls, _cachedReportedInput;

        public void Add(UsageTotals usage, long cached, long uncached)
        {
            checked
            {
                _calls += usage.Calls;
                _failed += usage.Failed;
                _cancelled += usage.Cancelled;
                _input += usage.Input;
                _cached += cached;
                _uncached += uncached;
                _output += usage.Output;
                _cachedReportedCalls += usage.CachedReportedCalls;
                _cachedReportedInput += usage.CachedReportedInput;
            }
        }

        public readonly ModelUsageTimeBucket ToRow(long localTicks, bool hourly)
        {
            var local = new DateTime(localTicks);
            return new ModelUsageTimeBucket(
                local.ToString(hourly ? "yyyy-MM-dd HH" : "yyyy-MM-dd", CultureInfo.InvariantCulture),
                local.ToString(hourly ? "HH:00" : "MM-dd", CultureInfo.InvariantCulture),
                _calls, _failed, _cancelled, _input, _cached, _uncached, _output,
                _cachedReportedCalls, _cachedReportedInput);
        }
    }

    private async Task WriteLoopAsync()
    {
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            await Task.Delay(250).ConfigureAwait(false);
            var batch = new List<LocalTokenAuditEvent>(64);
            while (batch.Count < 64 && _queue.Reader.TryRead(out var item)) batch.Add(item);
            if (batch.Count == 0 || _disposed) continue;
            try
            {
                InsertBatch(batch);
            }
            catch
            {
                Interlocked.Add(ref _dropped, batch.Count);
            }
        }
    }

    private int InsertBatch(IReadOnlyList<LocalTokenAuditEvent> batch)
    {
        if (batch.Count == 0 || _disposed) return 0;
        var estimatedBytes = Math.Max(4096, batch.Count * 256);

        int WriteCore()
        {
            lock (_dbLock)
            {
                if (_disposed) return 0;
                var inserted = 0;
                _connection.Execute("BEGIN IMMEDIATE");
                try
                {
                    var cutoff = ReadClearCutoff();
                    foreach (var item in batch)
                    {
                        // A startup import or writer batch may have read old events before ClearAll committed.
                        if (!LocalTokenAuditLog.IsValid(item) || item.ObservedAtUtc.UtcTicks <= cutoff) continue;
                        var dedupKey = ComputeDedupKey(item);
                        var instructionBytes = item.SystemInstructionBytes + item.QuestionBytes;
                        var memoryBytes = item.WorkspaceMemoryBytes + item.WorkspaceFeedbackBytes + item.DynamicMemoryBytes;
                        var evidenceBytes = item.EvidenceBytes + item.OpenFragmentsBytes + item.ConversationTurnsBytes;
                        _connection.Execute("""
                            INSERT OR IGNORE INTO model_usage_events(
                                dedup_key, observed_utc_ticks, provider, call_kind, outcome, failure,
                                model_id, reasoning_effort, elapsed_ms,
                                input_tokens, cached_input_tokens, uncached_input_tokens, output_tokens, total_tokens,
                                wire_input_bytes, instruction_bytes, memory_bytes, comparison_bytes, evidence_bytes,
                                images_count, images_token_upper_bound, operation_id)
                            VALUES(?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                            """,
                            dedupKey,
                            item.ObservedAtUtc.UtcTicks,
                            (int)item.Provider,
                            (int)item.CallKind,
                            (int)item.Outcome,
                            (int)item.Failure,
                            item.ModelId,
                            item.ReasoningEffort,
                            item.ElapsedMilliseconds,
                            item.InputTokens,
                            item.CachedInputTokens,
                            item.UncachedInputTokens,
                            item.OutputTokens,
                            item.TotalTokens,
                            item.WireInputBytes,
                            instructionBytes,
                            memoryBytes,
                            item.ComparisonBytes,
                            evidenceBytes,
                            item.ImagesCount,
                            item.ImagesTokenUpperBound,
                            item.OperationId.ToString("N"));
                        if (_connection.Changes > 0) inserted++;
                    }
                    _connection.Execute("COMMIT");
                    return inserted;
                }
                catch
                {
                    try { _connection.Execute("ROLLBACK"); } catch { /* ignore */ }
                    throw;
                }
            }
        }

        if (_writeGate is null) return WriteCore();

        var count = 0;
        var ok = _writeGate.Execute(StorageWriteKind.HistoryBackfill, estimatedBytes, () =>
        {
            count = WriteCore();
            return true;
        });
        return ok ? count : 0;
    }

    internal static string ComputeDedupKey(LocalTokenAuditEvent item)
    {
        var raw = string.Join('|',
            item.ObservedAtUtc.UtcTicks.ToString(CultureInfo.InvariantCulture),
            ((int)item.Provider).ToString(CultureInfo.InvariantCulture),
            ((int)item.CallKind).ToString(CultureInfo.InvariantCulture),
            ((int)item.Outcome).ToString(CultureInfo.InvariantCulture),
            ((int)item.Failure).ToString(CultureInfo.InvariantCulture),
            item.ModelId,
            item.ReasoningEffort,
            item.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture),
            item.InputTokens?.ToString(CultureInfo.InvariantCulture) ?? "",
            item.CachedInputTokens?.ToString(CultureInfo.InvariantCulture) ?? "",
            item.OutputTokens?.ToString(CultureInfo.InvariantCulture) ?? "",
            item.WireInputBytes.ToString(CultureInfo.InvariantCulture),
            item.OperationId.ToString("N"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    private static bool TryParseLegacyLine(string line, out LocalTokenAuditEvent? item)
    {
        item = null;
        try
        {
            var dto = JsonSerializer.Deserialize<LegacyAuditLineDto>(line, LegacyJsonOptions);
            if (dto is null || !string.Equals(dto.Schema, LegacyAuditSchema, StringComparison.Ordinal)) return false;
            var model = LocalTokenAuditLog.IsValidModelId(dto.ModelId) ? dto.ModelId! : "";
            var effort = LocalTokenAuditLog.IsValidEffort(dto.ReasoningEffort) ? dto.ReasoningEffort! : "";
            var candidate = new LocalTokenAuditEvent(
                dto.Provider,
                dto.CallKind,
                dto.Outcome,
                dto.Failure,
                model,
                effort,
                Math.Max(0, dto.ElapsedMilliseconds))
            {
                ObservedAtUtc = dto.Utc,
                OperationId = dto.OperationId,
                Streaming = dto.Streaming,
                HasMaterialTools = dto.HasMaterialTools,
                InputTokens = dto.InputTokens,
                CachedInputTokens = dto.CachedInputTokens,
                UncachedInputTokens = dto.UncachedInputTokens,
                OutputTokens = dto.OutputTokens,
                TotalTokens = dto.TotalTokens,
                WireInputBytes = Math.Max(0, dto.WireInputBytes),
                SystemInstructionBytes = Math.Max(0, dto.SystemInstructionBytes),
                SystemInstructionChars = Math.Max(0, dto.SystemInstructionChars),
                QuestionBytes = Math.Max(0, dto.QuestionBytes),
                QuestionChars = Math.Max(0, dto.QuestionChars),
                WorkspaceMemoryBytes = Math.Max(0, dto.WorkspaceMemoryBytes),
                WorkspaceMemoryChars = Math.Max(0, dto.WorkspaceMemoryChars),
                WorkspaceFeedbackBytes = Math.Max(0, dto.WorkspaceFeedbackBytes),
                DynamicMemoryBytes = Math.Max(0, dto.DynamicMemoryBytes),
                DynamicMemoryChars = Math.Max(0, dto.DynamicMemoryChars),
                DynamicManualRejectBytes = Math.Max(0, dto.DynamicManualRejectBytes),
                DynamicReadingRulesBytes = Math.Max(0, dto.DynamicReadingRulesBytes),
                DynamicClarificationsBytes = Math.Max(0, dto.DynamicClarificationsBytes),
                DynamicGroupBackgroundBytes = Math.Max(0, dto.DynamicGroupBackgroundBytes),
                DynamicScheduleBytes = Math.Max(0, dto.DynamicScheduleBytes),
                DynamicRelevanceRulesBytes = Math.Max(0, dto.DynamicRelevanceRulesBytes),
                DynamicOtherBytes = Math.Max(0, dto.DynamicOtherBytes),
                ComparisonBytes = Math.Max(0, dto.ComparisonBytes),
                ComparisonCount = Math.Max(0, dto.ComparisonCount),
                OpenFragmentsBytes = Math.Max(0, dto.OpenFragmentsBytes),
                OpenFragmentsCount = Math.Max(0, dto.OpenFragmentsCount),
                EvidenceBytes = Math.Max(0, dto.EvidenceBytes),
                EvidenceChars = Math.Max(0, dto.EvidenceChars),
                EvidenceAnchorCount = Math.Max(0, dto.EvidenceAnchorCount),
                EvidenceContextCount = Math.Max(0, dto.EvidenceContextCount),
                EvidenceTranscriptCount = Math.Max(0, dto.EvidenceTranscriptCount),
                EvidenceLinkedMaterialCount = Math.Max(0, dto.EvidenceLinkedMaterialCount),
                ConversationTurnsCount = Math.Max(0, dto.ConversationTurnsCount),
                ConversationTurnsBytes = Math.Max(0, dto.ConversationTurnsBytes),
                ImagesCount = Math.Max(0, dto.ImagesCount),
                ImagesEncodedBytes = Math.Max(0, dto.ImagesEncodedBytes),
                ImagesTokenUpperBound = Math.Max(0, dto.ImagesTokenUpperBound)
            };
            if (!LocalTokenAuditLog.IsValid(candidate)) return false;
            item = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed class LegacyAuditLineDto
    {
        public string? Schema { get; set; }
        public DateTimeOffset Utc { get; set; }
        public Guid OperationId { get; set; }
        public TokenAuditProvider Provider { get; set; }
        public TokenAuditCallKind CallKind { get; set; }
        public DiagnosticOutcome Outcome { get; set; }
        public DiagnosticFailure Failure { get; set; }
        public string? ModelId { get; set; }
        public string? ReasoningEffort { get; set; }
        public bool Streaming { get; set; }
        public bool HasMaterialTools { get; set; }
        public long ElapsedMilliseconds { get; set; }
        public long? InputTokens { get; set; }
        public long? CachedInputTokens { get; set; }
        public long? UncachedInputTokens { get; set; }
        public long? OutputTokens { get; set; }
        public long? TotalTokens { get; set; }
        public long WireInputBytes { get; set; }
        public long SystemInstructionBytes { get; set; }
        public long SystemInstructionChars { get; set; }
        public long QuestionBytes { get; set; }
        public long QuestionChars { get; set; }
        public long WorkspaceMemoryBytes { get; set; }
        public long WorkspaceMemoryChars { get; set; }
        public long WorkspaceFeedbackBytes { get; set; }
        public long DynamicMemoryBytes { get; set; }
        public long DynamicMemoryChars { get; set; }
        public long DynamicManualRejectBytes { get; set; }
        public long DynamicReadingRulesBytes { get; set; }
        public long DynamicClarificationsBytes { get; set; }
        public long DynamicGroupBackgroundBytes { get; set; }
        public long DynamicScheduleBytes { get; set; }
        public long DynamicRelevanceRulesBytes { get; set; }
        public long DynamicOtherBytes { get; set; }
        public long ComparisonBytes { get; set; }
        public int ComparisonCount { get; set; }
        public long OpenFragmentsBytes { get; set; }
        public int OpenFragmentsCount { get; set; }
        public long EvidenceBytes { get; set; }
        public long EvidenceChars { get; set; }
        public int EvidenceAnchorCount { get; set; }
        public int EvidenceContextCount { get; set; }
        public int EvidenceTranscriptCount { get; set; }
        public int EvidenceLinkedMaterialCount { get; set; }
        public int ConversationTurnsCount { get; set; }
        public long ConversationTurnsBytes { get; set; }
        public int ImagesCount { get; set; }
        public long ImagesEncodedBytes { get; set; }
        public long ImagesTokenUpperBound { get; set; }
    }

    private static long ParseLong(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;

    private static int ParseInt(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _queue.Writer.TryComplete();
        try { await _writer.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch { /* Bounded shutdown */ }
        try { await FlushAsync().ConfigureAwait(false); }
        catch { /* Bounded shutdown */ }
        lock (_dbLock)
        {
            if (_disposed) return;
            _disposed = true;
            _connection.Dispose();
        }
    }
}
