using System.Security.Cryptography;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>Session-local transcriptions for already authorized originals. Only foreground reads supply originals.</summary>
internal sealed class AcademicMediaOcrCache
{
    private const int MaximumCachedPages = 128;
    private const int MaximumPageCharacters = 32_000;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BackgroundTimeout = TimeSpan.FromSeconds(90);
    // Limit the originals held by academic OCR separately from the shared worker's queue length.
    private static readonly SemaphoreSlim BackgroundCapacity = new(2, 2);
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Document, int Page), (string Text, DateTimeOffset ExpiresAt)> _pages = [];
    private readonly Dictionary<string, TaskCompletionSource> _pending = new(StringComparer.Ordinal);

    internal Task? FindPending(string document)
    {
        lock (_gate) return _pending.GetValueOrDefault(document)?.Task;
    }

    internal string? TryRead(string document, int page)
    {
        lock (_gate)
            return _pages.TryGetValue((document, page), out var entry) && entry.ExpiresAt > DateTimeOffset.UtcNow
                ? entry.Text : null;
    }

    internal void Remember(string document, int page, string? text, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (text.Length > MaximumPageCharacters)
        {
            var cut = char.IsHighSurrogate(text[MaximumPageCharacters - 1]) ? MaximumPageCharacters - 1 : MaximumPageCharacters;
            text = text[..cut];
        }
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            var key = (document, page);
            if (_pages.Count == MaximumCachedPages && !_pages.ContainsKey(key))
                _pages.Remove(_pages.MinBy(entry => entry.Value.ExpiresAt).Key);
            _pages[key] = (text, DateTimeOffset.UtcNow + CacheLifetime);
        }
    }

    // Duplicate readers can join the same result without retaining another set of source bytes.
    internal Task? TryStart(string document, byte[] bytes, CancellationToken operation,
        Func<Guid, Func<CancellationToken, Task>, Task?> trySchedule, Func<byte[], CancellationToken, Task> recognize,
        out bool ownsBytes)
    {
        ownsBytes = false;
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (operation.IsCancellationRequested) return null;
            if (_pending.TryGetValue(document, out var existing)) return existing.Task;
            if (!BackgroundCapacity.Wait(0)) return null;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending.Add(document, completion);
        }

        Task? pending = null;
        try
        {
            pending = trySchedule(Guid.NewGuid(), async lifetime =>
            {
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(operation, lifetime);
                cancellation.CancelAfter(BackgroundTimeout);
                cancellation.Token.ThrowIfCancellationRequested();
                await recognize(bytes, cancellation.Token).ConfigureAwait(false);
            });
            if (pending is null) return null;
            ownsBytes = true;
            _ = ReleaseWhenFinishedAsync(pending, document, bytes, completion);
            return completion.Task;
        }
        finally
        {
            if (pending is null) Release(document, completion);
        }
    }

    private async Task ReleaseWhenFinishedAsync(Task pending, string document, byte[] bytes, TaskCompletionSource completion)
    {
        try { await pending.ConfigureAwait(false); }
        catch (Exception) { /* Optional OCR failures leave the already prepared visual untouched. */ }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            Release(document, completion);
        }
    }

    private void Release(string document, TaskCompletionSource completion)
    {
        lock (_gate) _pending.Remove(document);
        BackgroundCapacity.Release();
        completion.TrySetResult();
    }
}

/// <summary>Local text verification for a visual already delivered to the model.</summary>
internal sealed record AcademicMediaProof(Func<string?> ReadCompleted, Task? Pending,
    Func<CancellationToken, Task<string?>> ReadRequired, Action<CancellationToken> VerifySource)
{
    internal static async Task<string?> ResolveAsync(IReadOnlyList<AcademicMediaProof> proofs, string current,
        IReadOnlyList<string> quotes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (proofs.Count == 0) return null;
        var originalText = AcademicMediaText.WithoutVisualOnlyStatus(current);
        var text = originalText;
        foreach (var proof in proofs)
            Append(proof, proof.ReadCompleted());
        foreach (var proof in proofs)
        {
            if (quotes.All(HasQuote)) break;
            try
            {
                if (proof.Pending is { } pending)
                {
                    try { await pending.WaitAsync(token).ConfigureAwait(false); }
                    catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { }
                    Append(proof, proof.ReadCompleted());
                }
                if (!quotes.All(HasQuote)) Append(proof, await proof.ReadRequired(token).ConfigureAwait(false));
            }
            catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { }
        }
        return text == originalText ? null : text;

        bool HasQuote(string reduced) => text is not null &&
            (AcademicQuoteGrounding.Find(text, reduced, 2400) is not null ||
             AcademicQuoteGrounding.FindInRecognizedText(text, reduced, 2400) is not null);

        void Append(AcademicMediaProof proof, string? recognized)
        {
            if (string.IsNullOrWhiteSpace(recognized) || text?.Contains(recognized, StringComparison.Ordinal) == true) return;
            try { proof.VerifySource(token); }
            catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested) { return; }
            var joined = text is null || recognized.Contains(text, StringComparison.Ordinal) ? recognized : $"{text}\n{recognized}";
            var limit = Math.Min(AcademicNoticeMediaReader.MaximumFileCharacters, joined.Length);
            if (limit < joined.Length && char.IsHighSurrogate(joined[limit - 1])) limit--;
            text = joined[..limit].TrimEnd();
        }
    }
}
