using System.IO;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.OneBotGateway;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    private const int MaximumNewMentionLookups = 8;
    private const int MaximumMentionLookupsPerMinute = 12;
    private const int MaximumCachedMentionCards = 256;
    private static readonly TimeSpan MentionLookupTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MentionCardLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MissingMentionCardLifetime = TimeSpan.FromMinutes(1);
    private readonly Lock _mentionGate = new();
    private readonly SemaphoreSlim _mentionSlots = new(2);
    private readonly Queue<DateTimeOffset> _mentionAttempts = new();
    private readonly Dictionary<MentionKey, MentionCardEntry> _mentionCards = new();

    internal Task<IReadOnlyList<CanonicalMessage>> ResolveInboxMentionNamesAsync(string scopeKey,
        IReadOnlyList<CanonicalMessage> messages, CancellationToken token) =>
        ResolveGroupMentionNamesAsync(messages, conversation => conversation.ScopeKey == scopeKey, token);

    internal async Task ResolveAcademicMentionNamesAsync(string account, List<AcademicNotice> notices,
        DateTimeOffset authorizedFromUtc, Func<string, bool> isAuthorized, CancellationToken token)
    {
        var anchors = notices.Where(notice => notice.LinkedMaterial is null && notice.Source.SentAtUtc >= authorizedFromUtc &&
                notice.QqMentions.Any(mention => mention.DisplayName is null && mention.TargetId != QqMention.All) &&
                isAuthorized(notice.Source.GroupId))
            .Take(MaximumNewMentionLookups).ToArray();
        if (anchors.Length == 0) return;

        var archiveMessages = await Task.Run(() =>
        {
            var messages = new List<CanonicalMessage>(anchors.Length);
            foreach (var notice in anchors)
            {
                token.ThrowIfCancellationRequested();
                if (isAuthorized(notice.Source.GroupId) && ReadAcademicSource(account, notice.Source, authorizedFromUtc) is { } source)
                    messages.Add(source);
            }
            return messages;
        }, token).ConfigureAwait(false);
        var resolved = await ResolveGroupMentionNamesAsync(archiveMessages,
            conversation => conversation.AccountId == account && isAuthorized(conversation.ScopeKey), token).ConfigureAwait(false);
        var byId = resolved.ToDictionary(message => message.MessageId, StringComparer.Ordinal);
        for (var index = 0; index < notices.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var notice = notices[index];
            if (isAuthorized(notice.Source.GroupId) && byId.TryGetValue(notice.Source.MessageId, out var message))
                notices[index] = notice with { QqMentions = AcademicNoticeContextSelector.MentionsOf(message) };
        }
    }

    private async Task<IReadOnlyList<CanonicalMessage>> ResolveGroupMentionNamesAsync(
        IReadOnlyList<CanonicalMessage> messages, Func<ConversationRef, bool> isAuthorized, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_disposed || _client is not { } client || _sourceBackoffUntil is { } backoff && backoff > DateTimeOffset.UtcNow)
            return messages;

        var candidates = new Dictionary<MentionKey, CanonicalMessage>();
        foreach (var message in messages)
        {
            if (message.Conversation is not { Kind: ConversationKind.Group } group || !isAuthorized(group)) continue;
            foreach (var element in message.Elements)
                if (element.QqMentionDisplayName is null && QqMention.TryGetTargetId(element, out var target) && target != QqMention.All)
                    candidates.TryAdd(new(group, target), message);
        }
        if (candidates.Count == 0) return messages;

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        HashSet<ConversationRef> currentGroups;
        try
        {
            currentGroups = await Task.Run(() => candidates.Keys.Select(key => key.Group).Distinct()
                .Where(group => isAuthorized(group) && _archive.IsCurrentGroup(group)).ToHashSet(), lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or ObjectDisposedException or OperationCanceledException)
        {
            return messages;
        }
        lifetime.CancelAfter(MentionLookupTimeout);
        var pending = new List<(MentionKey Key, Task<string?> Card)>();
        var remainingNewLookups = MaximumNewMentionLookups;
        foreach (var (key, message) in candidates)
        {
            if (lifetime.IsCancellationRequested) break;
            if (!currentGroups.Contains(key.Group)) continue;
            if (GetCurrentMentionCard(client, key, message, isAuthorized, lifetime.Token, token, ref remainingNewLookups) is { } task)
                pending.Add((key, task));
        }

        var names = new Dictionary<MentionKey, string>();
        try
        {
            await Task.WhenAll(pending.Select(item => item.Card.WaitAsync(lifetime.Token))).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        token.ThrowIfCancellationRequested();
        if (_disposed || !ReferenceEquals(_client, client)) return messages;
        foreach (var (key, task) in pending)
            if (task.IsCompletedSuccessfully && task.Result is { } name && isAuthorized(key.Group))
                names.Add(key, name);
        if (names.Count == 0) return messages;

        return Array.AsReadOnly(messages.Select(message =>
        {
            if (message.Conversation is not { } group || !isAuthorized(group)) return message;
            MessageElement[]? elements = null;
            foreach (var element in message.Elements)
            {
                if (element.QqMentionDisplayName is not null || !QqMention.TryGetTargetId(element, out var target) ||
                    !names.TryGetValue(new(group, target), out var name)) continue;
                (elements ??= message.Elements.ToArray())[element.Position] = element.WithQqMentionDisplayName(name, currentGroupCard: true);
            }
            return elements is null ? message : new CanonicalMessage(message.Identity, message.GroupId, message.GroupDisplayName,
                message.SenderId, message.SenderDisplayName, message.ServerTimestampUtc, message.FirstObservedAtUtc,
                message.LastObservedAtUtc, elements, message.Conversation);
        }).ToArray());
    }

    private Task<string?>? GetCurrentMentionCard(LoopbackOneBotClient client, MentionKey key, CanonicalMessage message,
        Func<ConversationRef, bool> isAuthorized, CancellationToken token, CancellationToken callerToken,
        ref int remainingNewLookups)
    {
        lock (_mentionGate)
        {
            var now = DateTimeOffset.UtcNow;
            if (_mentionCards.TryGetValue(key, out var entry) && ReferenceEquals(entry.Client, client) && entry.Expires > now)
                return entry.Card;
            if (remainingNewLookups <= 0) return null;
            foreach (var expired in _mentionCards.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray())
                _mentionCards.Remove(expired);
            if (_mentionCards.Count >= MaximumCachedMentionCards)
                _mentionCards.Remove(_mentionCards.MinBy(pair => pair.Value.Expires).Key);
            remainingNewLookups--;

            var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _mentionCards[key] = new(client, completion.Task, now + MentionLookupTimeout);
            _ = ReadCurrentMentionCardAsync(client, key, message, isAuthorized, completion, token, callerToken);
            return completion.Task;
        }
    }

    private async Task ReadCurrentMentionCardAsync(LoopbackOneBotClient client, MentionKey key, CanonicalMessage message,
        Func<ConversationRef, bool> isAuthorized, TaskCompletionSource<string?> completion, CancellationToken token,
        CancellationToken callerToken)
    {
        // The entry is visible before result handling, including when the transport fails synchronously.
        await Task.Yield();
        string? name = null;
        try
        {
            await _mentionSlots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_disposed || !ReferenceEquals(_client, client) || !isAuthorized(key.Group) || !_archive.IsCurrentGroup(key.Group))
                    return;
                lock (_mentionGate)
                {
                    var now = DateTimeOffset.UtcNow;
                    while (_mentionAttempts.TryPeek(out var oldest) && now - oldest >= TimeSpan.FromMinutes(1))
                        _mentionAttempts.Dequeue();
                    if (_mentionAttempts.Count >= MaximumMentionLookupsPerMinute) return;
                    _mentionAttempts.Enqueue(now);
                }
                token.ThrowIfCancellationRequested();
                name = await client.GetGroupMemberCardAsync(message, key.TargetId, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || _disposed || !ReferenceEquals(_client, client) ||
                    !isAuthorized(key.Group) || !_archive.IsCurrentGroup(key.Group))
                    name = null;
            }
            finally { _mentionSlots.Release(); }
        }
        catch (Exception error) when (error is OneBotGatewayException or OperationCanceledException or ObjectDisposedException or IOException)
        {
            // A member lookup is optional. The archived QQ number remains available.
        }
        finally
        {
            lock (_mentionGate)
            {
                if (_mentionCards.TryGetValue(key, out var entry) && ReferenceEquals(entry.Card, completion.Task))
                {
                    if (callerToken.IsCancellationRequested && name is null) _mentionCards.Remove(key);
                    else _mentionCards[key] = entry with
                    {
                        Expires = DateTimeOffset.UtcNow + (name is null ? MissingMentionCardLifetime : MentionCardLifetime)
                    };
                }
            }
            completion.TrySetResult(name);
        }
    }

    private readonly record struct MentionKey(ConversationRef Group, string TargetId);
    private sealed record MentionCardEntry(LoopbackOneBotClient Client, Task<string?> Card, DateTimeOffset Expires);
}
