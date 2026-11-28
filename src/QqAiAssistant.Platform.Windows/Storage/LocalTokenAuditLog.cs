using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using QqAiAssistant.Core.Storage;
using QqAiAssistant.Platform.Windows.Security;

namespace QqAiAssistant.Platform.Windows.Storage;

public enum TokenAuditProvider { Unknown, CodexCli, QwenApi, LocalProxy, Harness }

public enum TokenAuditCallKind
{
    Unknown,
    AcademicOfficial,
    AcademicOfficialLookup,
    AcademicOfficialRepair,
    AcademicOfficialRecheck,
    AcademicCommunity,
    AcademicCommunityLookup,
    AcademicCommunityRepair,
    AcademicCommunityChronological,
    AcademicScheduleReview,
    AcademicKnowledgeReview,
    AcademicKnowledgeMigration,
    AcademicGroupBackground,
    AcademicMemoryLearning,
    ChatRouting,
    ChatFullReadExtraction,
    ChatFullReadReview,
    ChatFullReadQuoteRepair,
    ChatFullReadArrangement,
    ChatPublicWeb,
    ChatAcademicImport,
    ChatDirect,
    MemoryEdit,
    AcademicCardMigration
}

/// <summary>
/// Closed numeric/enum token audit entry for one model request. Deliberately holds no group names,
/// message text, memory contents, file paths or exception text.
/// </summary>
public sealed record LocalTokenAuditEvent(
    TokenAuditProvider Provider,
    TokenAuditCallKind CallKind,
    DiagnosticOutcome Outcome,
    DiagnosticFailure Failure = DiagnosticFailure.None,
    string ModelId = "",
    string ReasoningEffort = "",
    long ElapsedMilliseconds = 0)
{
    public DateTimeOffset ObservedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public Guid OperationId { get; init; }
    public bool Streaming { get; init; }
    public bool HasMaterialTools { get; init; }

    public long? InputTokens { get; init; }
    public long? CachedInputTokens { get; init; }
    public long? UncachedInputTokens { get; init; }
    public long? OutputTokens { get; init; }
    public long? TotalTokens { get; init; }

    public long WireInputBytes { get; init; }
    public long SystemInstructionBytes { get; init; }
    public long SystemInstructionChars { get; init; }
    public long QuestionBytes { get; init; }
    public long QuestionChars { get; init; }
    public long WorkspaceMemoryBytes { get; init; }
    public long WorkspaceMemoryChars { get; init; }
    public long WorkspaceFeedbackBytes { get; init; }
    public long DynamicMemoryBytes { get; init; }
    public long DynamicMemoryChars { get; init; }
    public long DynamicManualRejectBytes { get; init; }
    public long DynamicReadingRulesBytes { get; init; }
    public long DynamicClarificationsBytes { get; init; }
    public long DynamicGroupBackgroundBytes { get; init; }
    public long DynamicScheduleBytes { get; init; }
    public long DynamicRelevanceRulesBytes { get; init; }
    public long DynamicOtherBytes { get; init; }
    public long ComparisonBytes { get; init; }
    public int ComparisonCount { get; init; }
    public long OpenFragmentsBytes { get; init; }
    public int OpenFragmentsCount { get; init; }
    public long EvidenceBytes { get; init; }
    public long EvidenceChars { get; init; }
    public int EvidenceAnchorCount { get; init; }
    public int EvidenceContextCount { get; init; }
    public int EvidenceTranscriptCount { get; init; }
    public int EvidenceLinkedMaterialCount { get; init; }
    public int ConversationTurnsCount { get; init; }
    public long ConversationTurnsBytes { get; init; }
    public int ImagesCount { get; init; }
    public long ImagesEncodedBytes { get; init; }
    public long ImagesTokenUpperBound { get; init; }
}

/// <summary>
/// Best-effort, bounded, privacy-safe per-call token audit log under Logs\Diagnostics\token-audit-00.ndjson.
/// Follows the diagnostics enable toggle and never backpressures AI requests.
/// </summary>
public sealed class LocalTokenAuditLog : IAsyncDisposable
{
    public const int MaximumFileBytes = 1024 * 1024;
    public const int MaximumFiles = 5;
    private const string Schema = "qq-ai-token-audit/v1";
    private readonly VerifiedRuntimeLayout _runtime;
    private readonly StorageWriteGate _gate;
    private readonly string _directory;
    private readonly Func<bool>? _externalEnabled;
    private sealed record QueuedEvent(LocalTokenAuditEvent Event, long Epoch);
    private readonly Channel<QueuedEvent> _queue = Channel.CreateBounded<QueuedEvent>(
        new BoundedChannelOptions(256) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Guid _run = Guid.NewGuid();
    private readonly Lock _fileLock = LocalDiagnosticLog.LogMutationLock;
    private readonly Task _writer;
    private volatile bool _enabled = true;
    private long _dropped;
    private long _epoch;
    private DateTime _lastPrunedUtc;
    private bool _disposed;
    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public LocalTokenAuditLog(VerifiedRuntimeLayout runtime, Func<bool>? isEnabled = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _directory = Path.Combine(runtime.Logs, "Diagnostics");
        _externalEnabled = isEnabled;
        _enabled = isEnabled?.Invoke() ?? true;
        _gate = new StorageWriteGate(new WindowsStorageCapacityProbe(runtime.Root, runtime.DataVolumeId));
        _writer = Task.Run(WriteLoopAsync);
    }

    public bool Enabled => _enabled && (_externalEnabled?.Invoke() ?? true);
    public long DroppedEvents => Interlocked.Read(ref _dropped);

    public void SyncEnabled(bool enabled)
    {
        if (!enabled)
        {
            _enabled = false;
            Interlocked.Increment(ref _epoch);
            return;
        }
        _enabled = true;
    }

    public bool TryRecord(LocalTokenAuditEvent item)
    {
        if (!Enabled || _disposed || !IsValid(item)) return false;
        if (_queue.Writer.TryWrite(new(item, Interlocked.Read(ref _epoch)))) return true;
        Interlocked.Increment(ref _dropped);
        return false;
    }

    public static bool IsValid(LocalTokenAuditEvent? item)
    {
        if (item is null ||
            !Enum.IsDefined(item.Provider) ||
            !Enum.IsDefined(item.CallKind) ||
            !Enum.IsDefined(item.Outcome) ||
            !Enum.IsDefined(item.Failure) ||
            !IsValidModelId(item.ModelId) ||
            !IsValidEffort(item.ReasoningEffort) ||
            item.ElapsedMilliseconds < 0)
            return false;

        if (item.InputTokens is < 0 or > 1_000_000_000_000 ||
            item.CachedInputTokens is < 0 or > 1_000_000_000_000 ||
            item.UncachedInputTokens is < 0 or > 1_000_000_000_000 ||
            item.OutputTokens is < 0 or > 1_000_000_000_000 ||
            item.TotalTokens is < 0 or > 1_000_000_000_000)
            return false;

        if (item.CachedInputTokens is { } cached && item.InputTokens is { } input && cached > input)
            return false;

        return item.WireInputBytes >= 0 &&
            item.SystemInstructionBytes >= 0 && item.SystemInstructionChars >= 0 &&
            item.QuestionBytes >= 0 && item.QuestionChars >= 0 &&
            item.WorkspaceMemoryBytes >= 0 && item.WorkspaceMemoryChars >= 0 &&
            item.WorkspaceFeedbackBytes >= 0 &&
            item.DynamicMemoryBytes >= 0 && item.DynamicMemoryChars >= 0 &&
            item.DynamicManualRejectBytes >= 0 && item.DynamicReadingRulesBytes >= 0 &&
            item.DynamicClarificationsBytes >= 0 && item.DynamicGroupBackgroundBytes >= 0 &&
            item.DynamicScheduleBytes >= 0 && item.DynamicRelevanceRulesBytes >= 0 &&
            item.DynamicOtherBytes >= 0 &&
            item.ComparisonBytes >= 0 && item.ComparisonCount >= 0 &&
            item.OpenFragmentsBytes >= 0 && item.OpenFragmentsCount >= 0 &&
            item.EvidenceBytes >= 0 && item.EvidenceChars >= 0 &&
            item.EvidenceAnchorCount >= 0 && item.EvidenceContextCount >= 0 &&
            item.EvidenceTranscriptCount >= 0 && item.EvidenceLinkedMaterialCount >= 0 &&
            item.ConversationTurnsCount >= 0 && item.ConversationTurnsBytes >= 0 &&
            item.ImagesCount >= 0 && item.ImagesEncodedBytes >= 0 && item.ImagesTokenUpperBound >= 0;
    }

    public static bool IsValidModelId(string? modelId)
    {
        if (modelId is null || modelId.Length > 80) return false;
        foreach (var ch in modelId)
            if (!(ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '_' or '-' or ':' or '/'))
                return false;
        return true;
    }

    public static bool IsValidEffort(string? effort) =>
        effort is "" or "none" or "minimal" or "low" or "medium" or "high" or "xhigh";

    private async Task WriteLoopAsync()
    {
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            await Task.Delay(250).ConfigureAwait(false);
            var batch = new List<QueuedEvent>(64);
            while (batch.Count < 64 && _queue.Reader.TryRead(out var item)) batch.Add(item);
            if (!Enabled) continue;
            try
            {
                var epoch = Interlocked.Read(ref _epoch);
                var currentBatch = batch.Where(item => item.Epoch == epoch).Select(item => item.Event).ToArray();
                if (currentBatch.Length == 0) continue;
                var lines = currentBatch.Select(item => JsonSerializer.Serialize(new
                {
                    schema = Schema,
                    utc = item.ObservedAtUtc,
                    run = _run,
                    item.OperationId,
                    item.Provider,
                    item.CallKind,
                    item.Outcome,
                    item.Failure,
                    item.ModelId,
                    item.ReasoningEffort,
                    item.Streaming,
                    item.HasMaterialTools,
                    item.ElapsedMilliseconds,
                    item.InputTokens,
                    item.CachedInputTokens,
                    item.UncachedInputTokens,
                    item.OutputTokens,
                    item.TotalTokens,
                    item.WireInputBytes,
                    item.SystemInstructionBytes,
                    item.SystemInstructionChars,
                    item.QuestionBytes,
                    item.QuestionChars,
                    item.WorkspaceMemoryBytes,
                    item.WorkspaceMemoryChars,
                    item.WorkspaceFeedbackBytes,
                    item.DynamicMemoryBytes,
                    item.DynamicMemoryChars,
                    item.DynamicManualRejectBytes,
                    item.DynamicReadingRulesBytes,
                    item.DynamicClarificationsBytes,
                    item.DynamicGroupBackgroundBytes,
                    item.DynamicScheduleBytes,
                    item.DynamicRelevanceRulesBytes,
                    item.DynamicOtherBytes,
                    item.ComparisonBytes,
                    item.ComparisonCount,
                    item.OpenFragmentsBytes,
                    item.OpenFragmentsCount,
                    item.EvidenceBytes,
                    item.EvidenceChars,
                    item.EvidenceAnchorCount,
                    item.EvidenceContextCount,
                    item.EvidenceTranscriptCount,
                    item.EvidenceLinkedMaterialCount,
                    item.ConversationTurnsCount,
                    item.ConversationTurnsBytes,
                    item.ImagesCount,
                    item.ImagesEncodedBytes,
                    item.ImagesTokenUpperBound,
                    dropped = DroppedEvents
                }, Options) + "\n");
                var bytes = Encoding.UTF8.GetBytes(string.Concat(lines));
                lock (_fileLock)
                {
                    if (!Enabled || epoch != Interlocked.Read(ref _epoch)) continue;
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
                        using var file = LocalDiagnosticLog.TryOpenAppend(() => new FileStream(current, FileMode.Append, FileAccess.Write,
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

    private string Slot(int index) => Path.Combine(_directory, $"token-audit-{index:D2}.ndjson");

    private void Rotate()
    {
        for (var i = MaximumFiles - 1; i >= 0; i--)
        {
            var source = Slot(i);
            Check(source);
            if (!File.Exists(source)) continue;
            if (i == MaximumFiles - 1 || File.GetCreationTimeUtc(source) < DateTime.UtcNow.AddDays(-7))
                File.Delete(source);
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
