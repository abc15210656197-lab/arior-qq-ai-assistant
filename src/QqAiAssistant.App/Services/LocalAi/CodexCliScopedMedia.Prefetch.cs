using QqAiAssistant.App.Services.Harness;

namespace QqAiAssistant.App.Services.LocalAi;

internal sealed partial class CodexCliScopedMedia
{
    // The head occupies one slot until it has been fully staged. Each additional slot can hold one
    // normalized image or a file lease inside the existing media limits, never a stack of PDF pages.
    internal const int MaximumPrefetchedAttachments = 3;
    private MediaPrefetch? _prefetch;

    internal IAsyncDisposable BeginPrefetch(IReadOnlyList<AiEvidence> messages, CancellationToken token)
    {
        if (_prefetch is not null) throw new InvalidOperationException("Media preparation is already running.");
        token.ThrowIfCancellationRequested();
        return _prefetch = new(this, messages, token);
    }

    private sealed record PreparedCatalogRead(HarnessImageAsset? Image, HarnessFileReadLease? File, string? FailureCode)
        : IDisposable
    {
        public void Dispose()
        {
            Image?.Dispose();
            File?.Dispose();
        }
    }

    private async Task<PreparedCatalogRead> ReadCatalogMaterialAsync(CatalogItem item, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (item.Image is { } image)
        {
            var read = await TryReadMaterialAsync(() => _streamImageSource!.ReadAsync(image.Id, token)).ConfigureAwait(false);
            return new(read.Value, null, read.FailureCode);
        }
        var opened = await TryReadMaterialAsync(() => _streamFileSource!.OpenFullReadAsync(item.File!.Id, token,
            preferPdfPageImages: _streamSupportsImages))
            .ConfigureAwait(false);
        return new(null, opened.Value, opened.FailureCode);
    }

    private bool NeedsCatalogRead(CatalogItem item) => item.File is not null || item.Image is not null && _streamSupportsImages;

    private sealed class MediaPrefetch(CodexCliScopedMedia owner, IReadOnlyList<AiEvidence> messages, CancellationToken token)
        : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        private readonly Dictionary<CatalogItem, Task<PreparedCatalogRead>> _pending = new(ReferenceEqualityComparer.Instance);
        private int _currentMessage = -1;
        private int _nextMessage;
        private CatalogItem[]? _nextItems;
        private int _nextItem;

        internal void BeginMessage(AiEvidence message)
        {
            _currentMessage++;
            if (_currentMessage >= messages.Count || !ReferenceEquals(messages[_currentMessage], message))
                throw new InvalidOperationException("Media preparation must follow the planner's message order.");
            Fill();
        }

        internal Task<PreparedCatalogRead>? Take(CatalogItem item) =>
            _pending.Remove(item, out var pending) ? pending : null;

        internal void Fill()
        {
            var group = messages[_currentMessage].Metadata?.GroupId;
            // Plain messages need no slot. Keep the scan cursor so widely spaced attachments can
            // still overlap without repeatedly inspecting the intervening messages.
            while (_pending.Count < MaximumPrefetchedAttachments && _nextMessage < messages.Count &&
                !_cancellation.IsCancellationRequested && messages[_nextMessage].Metadata?.GroupId == group)
            {
                _nextItems ??= owner.GetMessageMaterials(messages[_nextMessage], remove: false);
                if (_nextItem >= _nextItems.Length)
                {
                    _nextMessage++;
                    _nextItems = null;
                    _nextItem = 0;
                    continue;
                }
                var item = _nextItems[_nextItem++];
                if (!owner.NeedsCatalogRead(item)) continue;
                _pending.Add(item, Task.Run(() => owner.ReadCatalogMaterialAsync(item, _cancellation.Token), _cancellation.Token));
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { await _cancellation.CancelAsync().ConfigureAwait(false); }
            finally
            {
                await Task.WhenAll(_pending.Values.Select(DiscardAsync)).ConfigureAwait(false);
                _pending.Clear();
                owner._prefetch = null;
                _cancellation.Dispose();
            }
        }

        private static async Task DiscardAsync(Task<PreparedCatalogRead> pending)
        {
            try { (await pending.ConfigureAwait(false)).Dispose(); }
            catch (Exception) { /* A speculative read that was never consumed cannot change the producer outcome. */ }
        }
    }
}
