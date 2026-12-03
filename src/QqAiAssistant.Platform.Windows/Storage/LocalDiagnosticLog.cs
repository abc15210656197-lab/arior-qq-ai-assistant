using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.Platform.Windows.Storage;

public enum DiagnosticOperation { None, Startup, ConnectQq, AutoReceive, RefreshMessages, Backfill,
    PauseBackfill, AskAi, ConnectModel, OpenInbox, OpenChat, OpenHistory, NewChat, RestoreHistory, SaveHistory, UiFailure,
    HistorySourceRead, HistoryCursorRecovery, AcademicExtraction, AcademicCommunityExtraction,
    // One UI-thread dispatcher operation that ran too long. Count = context bits, Pages = DispatcherPriority value.
    UiStall,
    // Closed per-stage timings linked to AskAi via OperationId.
    AskAiRouting, AskAiArchiveSync, AskAiMediaPrep, AskAiPlanning,
    AskAiExtraction, AskAiQuoteRepair, AskAiReview, AskAiArrangement }
public enum DiagnosticOutcome { Started, Succeeded, Failed, Cancelled, Changed, FinishedAttempt }
public enum DiagnosticFailure { None, Cancelled, SourceUnavailable, StorageDenied, Authentication, InvalidData, Unexpected,
    CursorMissing, CursorRepeated, Incomplete, SourceTimeout, SourceTransport, SourceHttpRejected, SourceApiRejected,
    SourcePayloadTooLarge, SourceInvalidJson, SourceInvalidShape, SourceIdentityMismatch, SourceInvalidMessage, SourceUnsupported,
    SourceNoHistoryAnchor, RateLimitDeferred,
    ModelOutputLimit, ModelCitationRejected, ModelIncomplete, ModelTimeout, ModelRateLimited, ModelResourceLimit,
    // Which local check rejected an academic extraction reply. The rule only; never the reply or the notice text.
    ExtractionInvalidJson, ExtractionRowCount, ExtractionUnknownSource, ExtractionItemCount, ExtractionDisposition,
    ExtractionItemText, ExtractionQuoteNotFound, ExtractionFieldValue, ExtractionTargetItem, ExtractionCommunityShape,
    ModelUnavailable, ModelConnection, ModelProviderError, ModelRequestInvalid, WorkspaceMemoryUnavailable,
    // Same message ID, different content between the archived copy and a history page (not invalid data).
    ContentConflict,
    // The independent review of extracted dates could not be completed; the notices stay pending.
    ScheduleReviewUnavailable,
    CodexSignatureProbeTimeout, CodexLoginProbeTimeout }
public enum DiagnosticSourceKind { None, Group, Private }

/// <summary>Closed fields only. There is deliberately no arbitrary text/exception/URL field.</summary>
public sealed record LocalDiagnosticEvent(DiagnosticOperation Operation, DiagnosticOutcome Outcome,
    DiagnosticFailure Failure = DiagnosticFailure.None, long ElapsedMilliseconds = 0,
    long Count = 0, long Pages = 0, long Tokens = 0)
{
    public DateTimeOffset ObservedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public Guid OperationId { get; init; }
    public DiagnosticSourceKind SourceKind { get; init; }
    public int ConversationOrdinal { get; init; }
    public int? HttpStatusCode { get; init; }
    public int? ApiReturnCode { get; init; }
    public SourceReadPhase ReadPhase { get; init; }
    public SourceValidationStage ValidationStage { get; init; }
    public SourceValidationField ValidationField { get; init; }
    public SourceValidationReason ValidationReason { get; init; }
}

/// <summary>Best-effort, bounded, local-only diagnostics; never backpressures message intake.</summary>
public sealed class LocalDiagnosticLog : IAsyncDisposable
{
    public const int MaximumFileBytes = 1024 * 1024;
    public const int MaximumFiles = 10;
    private const string Schema = "qq-ai-diagnostics/v1";
    private readonly VerifiedRuntimeLayout _runtime;
    private readonly StorageWriteGate _gate;
    private readonly string _directory;
    private readonly string _preference;
    private sealed record QueuedEvent(LocalDiagnosticEvent Event, long Epoch);
    private readonly Channel<QueuedEvent> _queue = Channel.CreateBounded<QueuedEvent>(
        new BoundedChannelOptions(256) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Guid _run = Guid.NewGuid();
    internal static readonly Lock LogMutationLock = new();
    private readonly Lock _fileLock = LogMutationLock;
    private readonly Task _writer;
    private volatile bool _enabled = true;
    private long _dropped;
    private long _epoch;
    private DateTime _lastPrunedUtc;
    private bool _disposed;
    private static readonly JsonSerializerOptions Options = new()
    { Converters = { new JsonStringEnumConverter() } };

    public LocalDiagnosticLog(VerifiedRuntimeLayout runtime)
    {
        _runtime = runtime;
        _directory = Path.Combine(runtime.Logs, "Diagnostics");
        _preference = Path.Combine(runtime.State, "diagnostics-enabled.json");
        // Diagnostic I/O failure must not latch the archive's separate write gate.
        _gate = new StorageWriteGate(new WindowsStorageCapacityProbe(runtime.Root, runtime.DataVolumeId));
        try
        {
            Check(_preference);
            if (File.Exists(_preference))
            {
                if (new FileInfo(_preference).Length > 512) throw new InvalidDataException();
                _enabled = ParsePreference(File.ReadAllBytes(_preference));
            }
        }
        catch { _enabled = false; }
        _writer = Task.Run(WriteLoopAsync);
    }

    public bool Enabled => _enabled;
    public long DroppedEvents => Interlocked.Read(ref _dropped);
    public static bool ParsePreference(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 1 or > 512) throw new InvalidDataException();
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2 ||
            root.EnumerateObject().Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() != 2 ||
            root.GetProperty("schema").GetString() != Schema ||
            root.GetProperty("enabled").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException();
        return root.GetProperty("enabled").GetBoolean();
    }
    public bool TryRecord(LocalDiagnosticEvent item)
    {
        if (!_enabled || _disposed || !IsValid(item)) return false;
        if (_queue.Writer.TryWrite(new(item, Interlocked.Read(ref _epoch)))) return true;
        Interlocked.Increment(ref _dropped);
        return false;
    }

    public static bool IsValid(LocalDiagnosticEvent item) =>
        item is not null && Enum.IsDefined(item.Operation) && Enum.IsDefined(item.Outcome) && Enum.IsDefined(item.Failure) &&
        item.ElapsedMilliseconds >= 0 && item.Count >= 0 && item.Pages >= 0 && item.Tokens >= 0 &&
        Enum.IsDefined(item.SourceKind) && item.ConversationOrdinal is >= 0 and <= 10_000 &&
        Enum.IsDefined(item.ReadPhase) && Enum.IsDefined(item.ValidationStage) &&
        Enum.IsDefined(item.ValidationField) && Enum.IsDefined(item.ValidationReason) &&
        (item.HttpStatusCode is null or >= 100 and <= 599) &&
        !(item.HttpStatusCode is not null && item.ApiReturnCode is not null) &&
        (item.Operation is DiagnosticOperation.HistorySourceRead or DiagnosticOperation.HistoryCursorRecovery ||
            item.SourceKind == DiagnosticSourceKind.None && item.ConversationOrdinal == 0 &&
            item.HttpStatusCode is null && item.ApiReturnCode is null && item.ReadPhase == SourceReadPhase.None &&
            item.ValidationStage == SourceValidationStage.None && item.ValidationField == SourceValidationField.None &&
            item.ValidationReason == SourceValidationReason.None);

    public void SetEnabled(bool enabled)
    {
        if (!enabled)
        {
            // Privacy wins even when a disk error prevents persisting the switch.
            _enabled = false;
            Interlocked.Increment(ref _epoch);
        }
        lock (_fileLock)
        {
            Check(_preference);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schema = Schema, enabled });
            _gate.Execute(StorageWriteKind.HistoryBackfill, bytes.Length, () =>
            {
                Check(_preference);
                var pending = _preference + "." + Guid.NewGuid().ToString("N") + ".tmp";
                Check(pending);
                using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    4096, FileOptions.WriteThrough)) { file.Write(bytes); file.Flush(true); }
                Check(pending);
                if (File.Exists(_preference)) File.Replace(pending, _preference, null);
                else File.Move(pending, _preference);
                return true;
            });
            _enabled = enabled;
        }
    }

    private async Task WriteLoopAsync()
    {
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            await Task.Delay(250).ConfigureAwait(false);
            var batch = new List<QueuedEvent>(64);
            while (batch.Count < 64 && _queue.Reader.TryRead(out var item)) batch.Add(item);
            if (!_enabled) continue;
            try
            {
                var epoch = Interlocked.Read(ref _epoch);
                var currentBatch = batch.Where(item => item.Epoch == epoch).Select(item => item.Event).ToArray();
                if (currentBatch.Length == 0) continue;
                var lines = currentBatch.Select(item => JsonSerializer.Serialize(new
                {
                    schema = Schema, utc = item.ObservedAtUtc, run = _run,
                    build = typeof(LocalDiagnosticLog).Assembly.ManifestModule.ModuleVersionId, item.OperationId,
                    item.Operation, item.Outcome, item.Failure, item.ElapsedMilliseconds,
                    item.Count, item.Pages, item.Tokens, item.SourceKind, item.ConversationOrdinal,
                    item.HttpStatusCode, item.ApiReturnCode, item.ReadPhase, item.ValidationStage,
                    item.ValidationField, item.ValidationReason, dropped = DroppedEvents
                }, Options) + "\n");
                var bytes = System.Text.Encoding.UTF8.GetBytes(string.Concat(lines));
                lock (_fileLock)
                {
                    if (!_enabled || epoch != Interlocked.Read(ref _epoch)) continue;
                    var appended = _gate.Execute(StorageWriteKind.HistoryBackfill, bytes.Length, () =>
                    {
                        Check(_directory);
                        ManagedPathGuard.CreateDirectory(_runtime.Layout, _directory);
                        Check(_directory);
                        if (DateTime.UtcNow - _lastPrunedUtc > TimeSpan.FromMinutes(1))
                        {
                            for (var i = 0; i < MaximumFiles; i++)
                            {
                                var expired = Slot(i);
                                Check(expired);
                                if (File.Exists(expired) && File.GetCreationTimeUtc(expired) < DateTime.UtcNow.AddDays(-7))
                                    File.Delete(expired);
                            }
                            _lastPrunedUtc = DateTime.UtcNow;
                        }
                        var current = Slot(0);
                        if (File.Exists(current) && (new FileInfo(current).Length + bytes.Length > MaximumFileBytes ||
                            File.GetCreationTimeUtc(current).Date < DateTime.UtcNow.Date)) Rotate();
                        Check(current);
                        using var file = TryOpenAppend(() => new FileStream(current, FileMode.Append, FileAccess.Write,
                            FileShare.Read, 4096, FileOptions.WriteThrough));
                        if (file is null) return false;
                        file.Write(bytes);
                        file.Flush(true);
                        return true;
                    });
                    if (!appended) Interlocked.Add(ref _dropped, batch.Count);
                }
            }
            catch { Interlocked.Add(ref _dropped, batch.Count); }
        }
    }

    private string Slot(int index) => Path.Combine(_directory, $"diag-{index:D2}.ndjson");

    // A reader that omitted FileShare.Write may briefly deny opening this
    // diagnostic file. Treat only that open-time failure as a dropped batch;
    // it must not permanently latch the independent diagnostic write gate.
    // Actual write/flush, ACL, path and capacity failures keep existing policy.
    internal static FileStream? TryOpenAppend(Func<FileStream> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        try { return open(); }
        catch (IOException exception) when (exception.HResult == unchecked((int)0x80070020) ||
            exception.HResult == unchecked((int)0x80070021)) { return null; }
    }
    private void Rotate()
    {
        for (var i = MaximumFiles - 1; i >= 0; i--)
        {
            var source = Slot(i);
            Check(source);
            if (!File.Exists(source)) continue;
            if (i == MaximumFiles - 1 || File.GetCreationTimeUtc(source) < DateTime.UtcNow.AddDays(-7))
                File.Delete(source); // Exact generated allowlist, not user-selected or recursive paths.
            else
            {
                var target = Slot(i + 1);
                Check(target);
                File.Move(source, target);
            }
        }
    }

    private void Check(string path)
    {
        ManagedPathGuard.ValidateExistingPathChain(_runtime.Layout, path);
        if (!WindowsAcl.Inspect(_runtime.Root).IsAcceptable) throw new InvalidDataException();
        var current = _runtime.Root;
        foreach (var segment in Path.GetRelativePath(current, path).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            if (Path.Exists(current) && !WindowsAcl.InspectManagedChild(current).IsAcceptable)
                throw new InvalidDataException();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _queue.Writer.TryComplete();
        await _writer.ConfigureAwait(false);
    }
}
