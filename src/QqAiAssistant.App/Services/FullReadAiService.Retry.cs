using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services;

public sealed partial class FullReadAiService
{
    // Keep only the findings that already passed the full-read output and citation checks.
    // The retry rebuilds all original requests and media receipts from the current archive.
    internal sealed class RetryCheckpoint(Guid scopeGeneration, DateTimeOffset questionTime) : IDisposable
    {
        private static readonly TimeSpan Retention = TimeSpan.FromMinutes(30);
        private const long MaximumRetainedCharacters = 2_000_000;
        private readonly Lock _gate = new();
        private readonly Dictionary<string, (int Attempt, ConfirmedRead Read)> _reads = new(StringComparer.Ordinal);
        private Timer? _expiry;
        private DateTimeOffset _expiresAt;
        private int _attempt;
        private long _characters;
        private bool _disposed;

        internal Guid ScopeGeneration { get; } = scopeGeneration;
        internal DateTimeOffset QuestionTime { get; } = questionTime;

        internal bool RetainForRetry()
        {
            lock (_gate)
            {
                if (_reads.Count == 0) return false;
                _expiresAt = DateTimeOffset.UtcNow + Retention;
                _expiry ??= new Timer(static state => ((RetryCheckpoint)state!).Expire(), this,
                    Retention, Timeout.InfiniteTimeSpan);
                return true;
            }
        }

        internal bool TryBeginRetry(Guid generation)
        {
            lock (_gate)
            {
                if (generation != ScopeGeneration || _reads.Count == 0 || _expiry is null ||
                    DateTimeOffset.UtcNow >= _expiresAt)
                    return false;
                _expiry?.Dispose();
                _expiry = null;
                _attempt++;
                return true;
            }
        }

        internal ConfirmedRead? Find(string identity)
        {
            lock (_gate)
                return _reads.TryGetValue(identity, out var entry) && entry.Attempt < _attempt ? entry.Read : null;
        }

        internal void Save(string identity, FullReadFindingBatch draft, int correctedQuotes,
            IReadOnlyList<string> deliveredVisualSources)
        {
            long size = 256 + deliveredVisualSources.Sum(id => (long)id.Length + 24);
            foreach (var finding in draft.Findings)
            {
                size += 128 + finding.Id.Length + (long)finding.Text.Length;
                foreach (var source in finding.Sources)
                    size += 48 + source.MessageId.Length + (long)(source.Quote?.Length ?? 0);
            }
            foreach (var section in draft.Sections)
                size += 64 + section.Title.Length + section.FindingIds.Sum(id => (long)id.Length + 24);

            lock (_gate)
            {
                if (_disposed || _reads.Count >= MaximumModelRequests ||
                    size > MaximumRetainedCharacters - _characters || _reads.ContainsKey(identity))
                    return;
                _reads.Add(identity, (_attempt, new(draft, correctedQuotes, deliveredVisualSources.ToArray())));
                _characters += size;
            }
        }

        private void Expire()
        {
            lock (_gate)
            {
                if (_expiry is not null && DateTimeOffset.UtcNow >= _expiresAt)
                    Dispose();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                _expiry?.Dispose();
                _expiry = null;
                _reads.Clear();
                _characters = 0;
            }
        }
    }

    internal sealed record ConfirmedRead(FullReadFindingBatch Draft, int CorrectedQuotes,
        IReadOnlyList<string> DeliveredVisualSources);

    private sealed record RetryReadIdentity(string Key, IReadOnlyList<HarnessImageAsset> Images);

    private RetryReadIdentity? IdentifyRetryRead(
        AiRequest request, AiQuestionBudgetLedger? budget, CancellationToken token, bool rejectDuplicateCitations)
    {
        // The on-demand material tools and a prior provider thread can supply extra inputs
        // beyond the sealed request. Only independent direct inputs have a closed identity.
        if (_client is not CodexCliAiClient codex || codex.FullReadMaterialOffer(request.Evidence).Any ||
            request.AppendSession is { HasPriorTurns: true })
            return null;
        var images = codex.ImagesFor(request);
        try
        {
            var identity = ComputeRetryIdentity(ApplyBudget(request with { AppendSession = null }, budget),
                budget?.Settings, images, token, rejectDuplicateCitations);
            return new(identity, images);
        }
        catch (LocalAiException)
        {
            // The normal request owns provider rejection, including the input-size split.
            return null;
        }
    }

    internal static string ComputeRetryIdentity(AiRequest request, AiQuestionBudgetSettings? settings,
        IReadOnlyList<HarnessImageAsset> images, CancellationToken token, bool rejectDuplicateCitations = false)
    {
        token.ThrowIfCancellationRequested();
        var turn = CodexCliAiClient.Prepare(request, images);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add(turn.ModelId);
        Add(turn.Effort);
        Add(rejectDuplicateCitations ? "reject-duplicate-citations" : "merge-duplicate-citations");
        Add(turn.Prompt);
        Add(turn.OutputSchema?.Name);
        Add(turn.OutputSchema?.SchemaJson);
        Add(turn.OutputSchema?.JsonObjectOnly.ToString());
        Add(settings?.TokenLimit.ToString(CultureInfo.InvariantCulture));
        Add(request.MaximumOutputTokens?.ToString(CultureInfo.InvariantCulture));
        foreach (var item in request.Evidence)
        {
            Add(item.MessageId);
            Add(item.Metadata?.GroupId);
            Add(item.FullReadAnchorMessageId);
            Add(item.LocalAttachment?.DocumentId);
        }
        foreach (var image in images)
        {
            Add(image.SourceEvidenceId);
            Add(image.MimeType);
            Add(image.Sha256);
        }
        token.ThrowIfCancellationRequested();
        return Convert.ToHexString(hash.GetHashAndReset());

        void Add(string? value)
        {
            Span<byte> length = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(length, value?.Length ?? -1);
            hash.AppendData(length);
            if (value is not null) hash.AppendData(MemoryMarshal.AsBytes(value.AsSpan()));
        }
    }

    // Each asset's digest is computed from the actual bytes at preparation, before staging in the
    // authenticated spool. Only a prospective cache hit needs to reopen the current staged copy.
    internal static async Task<bool> RetryImagesMatchAsync(IReadOnlyList<HarnessImageAsset> images, CancellationToken token)
    {
        try
        {
            foreach (var image in images)
            {
                token.ThrowIfCancellationRequested();
                image.VerifySource?.Invoke(token);
                using var bytes = image.OpenEncodedRead();
                var current = await SHA256.HashDataAsync(bytes, token).ConfigureAwait(false);
                if (!string.Equals(Convert.ToHexString(current), image.Sha256, StringComparison.Ordinal)) return false;
            }
            token.ThrowIfCancellationRequested();
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // The normal request retains its own storage errors and source checks.
            return false;
        }
    }
}
