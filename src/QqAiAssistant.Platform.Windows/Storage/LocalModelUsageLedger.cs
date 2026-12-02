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
    private readonly Lock _dbLock = new();
    private readonly EncryptedSqliteConnection _connection;
    private readonly VerifiedRuntimeLayout? _runtime;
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
        string? legacyAuditDirectory)
    {
        _connection = connection;
        _runtime = runtime;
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
        return runtime.WriteGate.Execute(StorageWriteKind.Database, 512 * 1024, () =>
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
                    return new LocalModelUsageLedger(connection, runtime, Path.Combine(runtime.Logs, "Diagnostics"));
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
        try { return new LocalModelUsageLedger(connection, null, legacyAuditDirectory); }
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
            var argArray = args.ToArray();

            // 1. Summary KPIs + Composition
            var summaryRow = _connection.Query($"""
                SELECT
                    COUNT(*),
                    SUM(CASE WHEN outcome = {(int)DiagnosticOutcome.Succeeded} THEN 1 ELSE 0 END),
                    SUM(CASE WHEN outcome = {(int)DiagnosticOutcome.Failed} THEN 1 ELSE 0 END),
                    SUM(CASE WHEN outcome = {(int)DiagnosticOutcome.Cancelled} THEN 1 ELSE 0 END),
                    SUM(CASE WHEN input_tokens IS NOT NULL THEN 1 ELSE 0 END),
                    SUM(CASE WHEN input_tokens IS NOT NULL AND cached_input_tokens IS NOT NULL THEN 1 ELSE 0 END),
                    COALESCE(SUM(input_tokens), 0),
                    COALESCE(SUM(cached_input_tokens), 0),
                    COALESCE(SUM(CASE
                        WHEN uncached_input_tokens IS NOT NULL THEN uncached_input_tokens
                        WHEN input_tokens IS NOT NULL AND cached_input_tokens IS NOT NULL AND cached_input_tokens <= input_tokens THEN input_tokens - cached_input_tokens
                        WHEN input_tokens IS NOT NULL THEN input_tokens
                        ELSE 0 END), 0),
                    COALESCE(SUM(output_tokens), 0),
                    COALESCE(SUM(CASE
                        WHEN total_tokens IS NOT NULL THEN total_tokens
                        WHEN input_tokens IS NOT NULL OR output_tokens IS NOT NULL THEN COALESCE(input_tokens, 0) + COALESCE(output_tokens, 0)
                        ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN input_tokens IS NOT NULL AND cached_input_tokens IS NOT NULL THEN input_tokens ELSE 0 END), 0),
                    COALESCE(SUM(elapsed_ms), 0),
                    MIN(observed_utc_ticks),
                    MAX(observed_utc_ticks),
                    MAX(CASE WHEN outcome != {(int)DiagnosticOutcome.Succeeded} THEN observed_utc_ticks ELSE NULL END),
                    COALESCE(SUM(wire_input_bytes), 0),
                    COALESCE(SUM(instruction_bytes), 0),
                    COALESCE(SUM(memory_bytes), 0),
                    COALESCE(SUM(comparison_bytes), 0),
                    COALESCE(SUM(evidence_bytes), 0),
                    COALESCE(SUM(images_count), 0),
                    COALESCE(SUM(images_token_upper_bound), 0)
                FROM model_usage_events{whereSql}
                """, argArray);

            var s = summaryRow[0];
            var totalCalls = ParseLong(s[0]);
            var succeededCalls = ParseLong(s[1]);
            var failedCalls = ParseLong(s[2]);
            var cancelledCalls = ParseLong(s[3]);
            var usageReportedCalls = ParseLong(s[4]);
            var cachedReportedCalls = ParseLong(s[5]);
            var inputTokens = ParseLong(s[6]);
            var cachedInputTokens = ParseLong(s[7]);
            var uncachedInputTokens = ParseLong(s[8]);
            var outputTokens = ParseLong(s[9]);
            var totalTokens = ParseLong(s[10]);
            var cachedReportedInputTokens = ParseLong(s[11]);
            var totalElapsedMs = ParseLong(s[12]);
            var earliestUtc = ParseTicks(s[13]);
            var latestUtc = ParseTicks(s[14]);
            var lastIncidentUtc = ParseTicks(s[15]);
            var composition = new ModelUsageComposition(
                ParseLong(s[16]),
                ParseLong(s[17]),
                ParseLong(s[18]),
                ParseLong(s[19]),
                ParseLong(s[20]),
                ParseLong(s[21]),
                ParseLong(s[22]));

            // 2. Time-series bucketing (computed in C# using exact DisplayOffset for crisp Beijing-time day/hour alignment)
            var seriesRows = _connection.Query($"""
                SELECT
                    observed_utc_ticks,
                    outcome,
                    input_tokens,
                    cached_input_tokens,
                    uncached_input_tokens,
                    output_tokens
                FROM model_usage_events{whereSql}
                ORDER BY observed_utc_ticks ASC
                """, argArray);

            var series = BuildSeries(seriesRows, query, displayOffset);

            // 3. CallKind breakdown
            var kindRows = _connection.Query($"""
                SELECT
                    call_kind,
                    COUNT(*),
                    COALESCE(SUM(input_tokens), 0),
                    COALESCE(SUM(cached_input_tokens), 0),
                    COALESCE(SUM(CASE
                        WHEN uncached_input_tokens IS NOT NULL THEN uncached_input_tokens
                        WHEN input_tokens IS NOT NULL AND cached_input_tokens IS NOT NULL AND cached_input_tokens <= input_tokens THEN input_tokens - cached_input_tokens
                        WHEN input_tokens IS NOT NULL THEN input_tokens
                        ELSE 0 END), 0),
                    COALESCE(SUM(output_tokens), 0),
                    COALESCE(SUM(CASE
                        WHEN total_tokens IS NOT NULL THEN total_tokens
                        WHEN input_tokens IS NOT NULL OR output_tokens IS NOT NULL THEN COALESCE(input_tokens, 0) + COALESCE(output_tokens, 0)
                        ELSE 0 END), 0),
                    COALESCE(SUM(elapsed_ms), 0)
                FROM model_usage_events{whereSql}
                GROUP BY call_kind
                ORDER BY 7 DESC, 2 DESC
                """, argArray)
                .Select(r => new ModelUsageCallKindRow(
                    (TokenAuditCallKind)ParseInt(r[0]),
                    ParseLong(r[1]),
                    ParseLong(r[2]),
                    ParseLong(r[3]),
                    ParseLong(r[4]),
                    ParseLong(r[5]),
                    ParseLong(r[6]),
                    ParseLong(r[7])))
                .ToArray();

            // 4. Model + Effort breakdown
            var modelRows = _connection.Query($"""
                SELECT
                    provider,
                    model_id,
                    reasoning_effort,
                    COUNT(*),
                    SUM(CASE WHEN outcome = {(int)DiagnosticOutcome.Succeeded} THEN 1 ELSE 0 END),
                    COALESCE(SUM(input_tokens), 0),
                    COALESCE(SUM(cached_input_tokens), 0),
                    COALESCE(SUM(CASE
                        WHEN uncached_input_tokens IS NOT NULL THEN uncached_input_tokens
                        WHEN input_tokens IS NOT NULL AND cached_input_tokens IS NOT NULL AND cached_input_tokens <= input_tokens THEN input_tokens - cached_input_tokens
                        WHEN input_tokens IS NOT NULL THEN input_tokens
                        ELSE 0 END), 0),
                    COALESCE(SUM(output_tokens), 0),
                    COALESCE(SUM(CASE
                        WHEN total_tokens IS NOT NULL THEN total_tokens
                        WHEN input_tokens IS NOT NULL OR output_tokens IS NOT NULL THEN COALESCE(input_tokens, 0) + COALESCE(output_tokens, 0)
                        ELSE 0 END), 0),
                    SUM(CASE WHEN input_tokens IS NOT NULL AND cached_input_tokens IS NOT NULL THEN 1 ELSE 0 END),
                    COALESCE(SUM(CASE WHEN input_tokens IS NOT NULL AND cached_input_tokens IS NOT NULL THEN input_tokens ELSE 0 END), 0),
                    COALESCE(SUM(elapsed_ms), 0)
                FROM model_usage_events{whereSql}
                GROUP BY provider, model_id, reasoning_effort
                ORDER BY 10 DESC, 4 DESC
                """, argArray)
                .Select(r => new ModelUsageModelRow(
                    (TokenAuditProvider)ParseInt(r[0]),
                    r[1] ?? "",
                    r[2] ?? "",
                    ParseLong(r[3]),
                    ParseLong(r[4]),
                    ParseLong(r[5]),
                    ParseLong(r[6]),
                    ParseLong(r[7]),
                    ParseLong(r[8]),
                    ParseLong(r[9]),
                    ParseLong(r[10]),
                    ParseLong(r[11]),
                    ParseLong(r[12])))
                .ToArray();

            // 5. Recent non-succeeded incidents (capped at 20)
            var incidentWhere = where.Count == 0
                ? $" WHERE outcome != {(int)DiagnosticOutcome.Succeeded}"
                : $"{whereSql} AND outcome != {(int)DiagnosticOutcome.Succeeded}";
            var incidents = _connection.Query($"""
                SELECT observed_utc_ticks, provider, call_kind, outcome, failure, model_id, reasoning_effort, elapsed_ms
                FROM model_usage_events{incidentWhere}
                ORDER BY observed_utc_ticks DESC
                LIMIT 20
                """, argArray)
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

            // 6. Distinct providers present across the whole ledger
            var providers = _connection.Query("SELECT DISTINCT provider FROM model_usage_events ORDER BY provider")
                .Select(r => (TokenAuditProvider)ParseInt(r[0]))
                .Where(Enum.IsDefined)
                .ToArray();

            return new ModelUsageSnapshot(
                totalCalls,
                succeededCalls,
                failedCalls,
                cancelledCalls,
                usageReportedCalls,
                cachedReportedCalls,
                inputTokens,
                cachedInputTokens,
                uncachedInputTokens,
                outputTokens,
                totalTokens,
                cachedReportedInputTokens,
                totalElapsedMs,
                earliestUtc,
                latestUtc,
                lastIncidentUtc,
                composition,
                series,
                kindRows,
                modelRows,
                incidents,
                providers);
        }
    }

    private static IReadOnlyList<ModelUsageTimeBucket> BuildSeries(
        IReadOnlyList<string?[]> rows,
        ModelUsageQuery query,
        TimeSpan displayOffset)
    {
        var buckets = new Dictionary<string, MutableBucket>(StringComparer.Ordinal);
        // Pre-seed contiguous buckets for bounded hourly/short daily windows so empty hours/days are visible.
        if (query.StartUtcInclusive is { } startUtc && query.EndUtcExclusive is { } endUtc)
        {
            var localStart = startUtc.ToOffset(displayOffset);
            var localEnd = endUtc.AddTicks(-1).ToOffset(displayOffset);
            if (query.BucketKind == ModelUsageBucketKind.Hour)
            {
                var cursor = new DateTimeOffset(localStart.Year, localStart.Month, localStart.Day, localStart.Hour, 0, 0, displayOffset);
                var guard = 0;
                while (cursor <= localEnd && guard++ < 48)
                {
                    var key = cursor.ToString("yyyy-MM-dd HH", CultureInfo.InvariantCulture);
                    buckets[key] = new MutableBucket(key, cursor.ToString("HH:00", CultureInfo.InvariantCulture));
                    cursor = cursor.AddHours(1);
                }
            }
            else
            {
                var cursor = new DateTimeOffset(localStart.Year, localStart.Month, localStart.Day, 0, 0, 0, displayOffset);
                var spanDays = (localEnd.Date - localStart.Date).TotalDays;
                if (spanDays is >= 0 and <= 31)
                {
                    while (cursor.Date <= localEnd.Date)
                    {
                        var key = cursor.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        buckets[key] = new MutableBucket(key, cursor.ToString("MM-dd", CultureInfo.InvariantCulture));
                        cursor = cursor.AddDays(1);
                    }
                }
            }
        }

        foreach (var r in rows)
        {
            var ticks = ParseLong(r[0]);
            var local = new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(displayOffset);
            var (key, label) = query.BucketKind == ModelUsageBucketKind.Hour
                ? (local.ToString("yyyy-MM-dd HH", CultureInfo.InvariantCulture), local.ToString("HH:00", CultureInfo.InvariantCulture))
                : (local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), local.ToString("MM-dd", CultureInfo.InvariantCulture));

            if (!buckets.TryGetValue(key, out var b))
            {
                b = new MutableBucket(key, label);
                buckets[key] = b;
            }

            b.Calls++;
            var outcome = (DiagnosticOutcome)ParseInt(r[1]);
            if (outcome == DiagnosticOutcome.Failed) b.FailedCalls++;
            else if (outcome == DiagnosticOutcome.Cancelled) b.CancelledCalls++;

            var inp = ParseNullableLong(r[2]);
            var cached = ParseNullableLong(r[3]);
            var uncached = ParseNullableLong(r[4]);
            var output = ParseNullableLong(r[5]);

            if (inp is { } iVal)
            {
                b.InputTokens += iVal;
                if (cached is { } cVal)
                {
                    b.CachedInputTokens += cVal;
                    b.CachedReportedCalls++;
                    b.CachedReportedInputTokens += iVal;
                    b.UncachedInputTokens += uncached ?? Math.Max(0, iVal - cVal);
                }
                else
                {
                    b.UncachedInputTokens += uncached ?? iVal;
                }
            }
            if (output is { } oVal) b.OutputTokens += oVal;
        }

        return buckets.Values
            .OrderBy(b => b.Key, StringComparer.Ordinal)
            .Select(b => new ModelUsageTimeBucket(
                b.Key,
                b.Label,
                b.Calls,
                b.FailedCalls,
                b.CancelledCalls,
                b.InputTokens,
                b.CachedInputTokens,
                b.UncachedInputTokens,
                b.OutputTokens,
                b.CachedReportedCalls,
                b.CachedReportedInputTokens))
            .ToArray();
    }

    private sealed class MutableBucket(string key, string label)
    {
        public string Key { get; } = key;
        public string Label { get; } = label;
        public long Calls;
        public long FailedCalls;
        public long CancelledCalls;
        public long InputTokens;
        public long CachedInputTokens;
        public long UncachedInputTokens;
        public long OutputTokens;
        public long CachedReportedCalls;
        public long CachedReportedInputTokens;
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

        if (_runtime is null) return WriteCore();

        var count = 0;
        var ok = _runtime.WriteGate.Execute(StorageWriteKind.HistoryBackfill, estimatedBytes, () =>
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

    private static long? ParseNullableLong(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static int ParseInt(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;

    private static DateTimeOffset? ParseTicks(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)
            ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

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
