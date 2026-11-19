using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.OneBotGateway;

public sealed partial class LoopbackOneBotClient
{
    internal const int MaximumMediaRecoveryPages = 6;
    private readonly SemaphoreSlim _mediaRecovery = new(1, 1);

    /// <summary>
    /// Rebuilds only the local source's ephemeral media index. No recovered page is
    /// persisted or returned to the model. Only the exact retained message can
    /// authorize the subsequent get_msg and download; neighbouring messages cannot.
    /// </summary>
    private async Task<bool> TryRecoverRetainedMediaCacheAsync(CanonicalMessage expected,
        string nativeMessageId, CancellationToken cancellationToken, bool allowRecoveredShare = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        try
        {
            await _mediaRecovery.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var conversation = expected.Conversation!;
                var login = await GetLoginInfoAsync(token).ConfigureAwait(false);
                if (login.UserId != conversation.AccountId) throw MediaSourceMismatch();

                // Another preview may already have reconstructed the shared source map.
                try
                {
                    var cached = await InvokeAsync(ReadAction.Message, new { message_id = nativeMessageId }, token);
                    if (JsonFields.Identifier(cached, "message_id", allowNegative: true) == nativeMessageId) return true;
                    throw MediaSourceMismatch();
                }
                catch (OneBotGatewayException failure) when (failure.Failure == OneBotGatewayFailure.ApiRejected) { }

                var pending = new Queue<string?>();
                pending.Enqueue(null);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var pageIndex = 0; pageIndex < MaximumMediaRecoveryPages && pending.Count != 0; pageIndex++)
                {
                    token.ThrowIfCancellationRequested();
                    var cursor = pending.Dequeue();
                    if (cursor is not null) seen.Add(cursor);
                    IReadOnlyList<SourceMessageEnvelope> page;
                    try
                    {
                        page = conversation.Kind == ConversationKind.Group
                            ? await ReadGroupHistoryMessagesAsync(conversation.PeerId, expected.GroupDisplayName,
                                cursor, 100, conversation, token).ConfigureAwait(false)
                            : await ReadPrivateHistoryMessagesAsync(new(conversation, expected.GroupDisplayName),
                                cursor, 100, token).ConfigureAwait(false);
                    }
                    catch (OneBotGatewayException failure) when (cursor is not null && pending.Count != 0 &&
                        failure.Failure == OneBotGatewayFailure.ApiRejected)
                    { continue; } // A rejected same-second cursor must not hide other verified candidates.
                    token.ThrowIfCancellationRequested();
                    var exact = page.FirstOrDefault(item => item.Message.MessageId == expected.MessageId);
                    if (exact is not null)
                    {
                        ValidateRetainedMediaMessage(expected, exact.Message, allowRecoveredShare: allowRecoveredShare);
                        return true;
                    }
                    if (page.Count == 0 || page.Min(item => item.Message.ServerTimestampUtc) < expected.ServerTimestampUtc)
                        return false;
                    // Only use a cursor supplied by this verified page of the same peer.
                    var oldest = page.Min(item => item.Message.ServerTimestampUtc);
                    var candidates = page.Where(item => item.Message.ServerTimestampUtc == oldest)
                        .Select(item => item.Observation.ExternalId).Concat(pending)
                        .Where(id => id is not null && id != cursor && !seen.Contains(id))
                        .Distinct(StringComparer.Ordinal).ToArray();
                    pending.Clear();
                    foreach (var candidate in candidates) pending.Enqueue(candidate);
                }
                return false;
            }
            finally { _mediaRecovery.Release(); }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new OneBotGatewayException("The bounded media cache recovery timed out.", OneBotGatewayFailure.Timeout);
        }
    }
}
