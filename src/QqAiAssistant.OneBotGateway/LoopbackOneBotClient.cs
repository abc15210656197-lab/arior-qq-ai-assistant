using System.Net;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;

namespace QqAiAssistant.OneBotGateway;

public sealed partial class LoopbackOneBotClient : IReadOnlyOneBotClient, IDisposable
{
    private readonly LoopbackOneBotOptions _options;
    private readonly HttpClient _http;
    private readonly HttpClient _fileStreamHttp;
    private readonly TimeProvider _timeProvider;
    private volatile bool _disposed;

    /// <summary>Transport metadata only: no account, peer, body or credential leaves these hooks.</summary>
    public event Action? EventStreamConnected;
    public event Action? UnknownConversationObserved;
    public event Action? GroupNameChangeObserved;
    /// <summary>A realtime message rejected by validation; the exception carries only closed categories.</summary>
    public event Action<OneBotGatewayException>? InvalidEventRejected;

    public LoopbackOneBotClient(LoopbackOneBotOptions options, TimeProvider? timeProvider = null)
        : this(options, CreateHandler(options), timeProvider, CreateHandler(options))
    {
    }

    internal LoopbackOneBotClient(
        LoopbackOneBotOptions options, HttpMessageHandler handler, TimeProvider? timeProvider = null,
        HttpMessageHandler? fileStreamHandler = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _serverRequestSpacingTicks = options.ServerRequestSpacing.Ticks;
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        // File bodies hold their connection until EOF. Keep the short RPCs, including live
        // account/source checks, on an independent pool while the file slots are occupied.
        _fileStreamHttp = new HttpClient(fileStreamHandler ?? handler, disposeHandler: fileStreamHandler is not null)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public OneBotSourceDialect Dialect => _options.Dialect;
    private bool SnowLuma => _options.Dialect == OneBotSourceDialect.SnowLuma;
    // SnowLuma fetches group/private history in 30-sequence server windows; 50 cost two
    // requests and re-read 10 messages on the next page.
    public int PreferredHistoryPageSize => SnowLuma ? 30 : 50;
    private readonly SemaphoreSlim _serverPacer = new(1, 1);
    private long _lastServerRequestTimestamp;
    private long _serverRequestSpacingTicks;

    public TimeSpan CurrentServerRequestSpacing =>
        TimeSpan.FromTicks(Interlocked.Read(ref _serverRequestSpacingTicks));

    /// <summary>Updates the minimum pacing between requests that contact QQ servers, taking effect immediately.</summary>
    public void SetServerRequestSpacing(TimeSpan spacing)
    {
        if (spacing < TimeSpan.Zero || spacing > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(spacing));
        Interlocked.Exchange(ref _serverRequestSpacingTicks, spacing.Ticks);
    }
    private MessageSourceType BackfillSource => SnowLuma ? MessageSourceType.SnowLumaBackfill : MessageSourceType.NapCatBackfill;
    private MessageSourceType RealtimeSource => SnowLuma ? MessageSourceType.SnowLumaRealtime : MessageSourceType.NapCatRealtime;

    private const string SnowLumaForwardCursorPrefix = "sl:forward:";

    /// <summary>A stored cursor from another kernel (e.g. a NapCat checkpoint) is not an anchor here.</summary>
    public bool AcceptsHistoryCursor(string cursor) =>
        SnowLuma
            ? SourceNativeIdentity.TryParseSnowLuma(cursor, out _, out _) || ParseSnowLumaForwardCursor(cursor) is not null
            : !cursor.StartsWith(SourceNativeIdentity.SnowLumaPrefix, StringComparison.Ordinal);

    /// <summary>Reads the current account directly for login and source verification.</summary>
    public async Task<OneBotLoginInfo> GetLoginInfoAsync(CancellationToken cancellationToken = default)
    {
        var data = await InvokeAsync(ReadAction.LoginInfo, new { }, cancellationToken);
        // Account verification uses user_id only. NapCat starts with an empty nickname
        // and fills it asynchronously, so an empty one must not fail the connection.
        var userId = JsonFields.Digits(data, "user_id");
        return new OneBotLoginInfo(userId, OptionalDisplayName(data, "nickname", userId));
    }

    public Task<IReadOnlyList<OneBotGroup>> GetGroupsAsync(CancellationToken cancellationToken = default) =>
        GetGroupsAsync(noCache: false, cancellationToken);

    public async Task<IReadOnlyList<OneBotGroup>> GetGroupsAsync(bool noCache, CancellationToken cancellationToken)
    {
        var data = await InvokeAsync(ReadAction.Groups, new { no_cache = noCache }, cancellationToken,
            forceServerPacing: noCache);
        RequireArray(data, ConversationLimits.MaximumSelected);
        var groups = data.EnumerateArray().Select(value => new OneBotGroup(
            JsonFields.Digits(value, "group_id"),
            JsonFields.DisplayName(JsonFields.Text(value, "group_name", 256)),
            OptionalCount(value, "member_count"), OptionalCount(value, "max_member_count"))).ToArray();
        if (groups.Select(group => group.GroupId).Distinct(StringComparer.Ordinal).Count() != groups.Length)
        {
            throw new OneBotGatewayException("OneBot returned duplicate group identifiers.", OneBotGatewayFailure.InvalidShape);
        }
        return Array.AsReadOnly(groups);
    }

    public async Task<IReadOnlyList<OneBotFriend>> GetFriendsAsync(CancellationToken cancellationToken = default)
    {
        var data = await InvokeAsync(ReadAction.Friends, new { no_cache = false }, cancellationToken);
        RequireArray(data, ConversationLimits.MaximumSelected);
        var friends = data.EnumerateArray().Select(value =>
        {
            var userId = JsonFields.Digits(value, "user_id");
            var nickname = OptionalDisplayName(value, "nickname", userId);
            var remark = JsonFields.OptionalText(value, "remark");
            return new OneBotFriend(userId, nickname,
                string.IsNullOrWhiteSpace(remark) ? string.Empty : JsonFields.DisplayName(remark));
        }).ToArray();
        if (friends.Select(friend => friend.UserId).Distinct(StringComparer.Ordinal).Count() != friends.Length)
            throw new OneBotGatewayException("OneBot returned duplicate friend identifiers.", OneBotGatewayFailure.InvalidShape);
        return Array.AsReadOnly(friends);
    }

    public async Task<IReadOnlyList<OneBotRecentContact>> GetRecentContactsAsync(
        int count = 200, CancellationToken cancellationToken = default)
    {
        if (count is < 1 or > ConversationLimits.MaximumSelected)
            throw new ArgumentOutOfRangeException(nameof(count));
        // SnowLuma 2.3.2 marks get_recent_contact as a placeholder that always returns [];
        // an empty list there means "unknown", never "no recent activity".
        if (SnowLuma)
            throw new OneBotGatewayException("The kernel does not provide recent contacts.", OneBotGatewayFailure.UnsupportedOperation);
        var data = await InvokeAsync(ReadAction.RecentContacts, new { count }, cancellationToken);
        RequireArray(data, count);
        var contacts = new Dictionary<(ConversationKind, string), OneBotRecentContact>();
        foreach (var value in data.EnumerateArray())
        {
            // The pinned NapCat contract uses QQ chat types 1=C2C, 2=group.
            // Other channels (including temporary/unknown sessions) are not silently reclassified.
            var chatType = JsonFields.Integer(value, "chatType");
            if (chatType is not 1 and not 2) continue;
            var kind = chatType == 1 ? ConversationKind.Private : ConversationKind.Group;
            var peerId = JsonFields.Digits(value, "peerUin");
            var name = OptionalDisplayName(value, "remark", OptionalDisplayName(value, "peerName", peerId));
            DateTimeOffset? activity = null;
            if (JsonFields.OptionalText(value, "msgTime") is { Length: > 0 } time)
            {
                if (!long.TryParse(time, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var seconds) || seconds < 0)
                    throw new OneBotGatewayException("OneBot returned an invalid recent-contact timestamp.", OneBotGatewayFailure.InvalidShape);
                try { activity = DateTimeOffset.FromUnixTimeSeconds(seconds); }
                catch (ArgumentOutOfRangeException)
                { throw new OneBotGatewayException("OneBot returned an invalid recent-contact timestamp.", OneBotGatewayFailure.InvalidShape); }
            }
            var contact = new OneBotRecentContact(kind, peerId, name, activity);
            if (!contacts.TryGetValue((kind, peerId), out var prior) ||
                prior.LastActivityUtc is null || activity > prior.LastActivityUtc)
                contacts[(kind, peerId)] = contact;
        }
        return Array.AsReadOnly(contacts.Values.ToArray());
    }

    public async Task<OneBotHistoryPage> GetConversationHistoryPageAsync(
        ConversationDescriptor conversation, string? olderCursor = null, int count = 50,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        if (conversation.Identity.Kind == ConversationKind.Group)
        {
            if (SnowLuma && ParseSnowLumaForwardCursor(olderCursor) is { } continuation)
                return await ReadNewerGroupPageAsync(conversation, continuation.Newest, continuation.Oldest, count, cancellationToken);
            var page = await GetGroupHistoryPageCoreAsync(conversation.Identity.PeerId, conversation.DisplayName,
                olderCursor, count, conversation.Identity, cancellationToken);
            return SnowLuma && olderCursor is null
                ? await CheckForNewerGroupMessagesAsync(conversation, page, count, cancellationToken)
                : page;
        }
        var envelopes = await ReadPrivateHistoryMessagesAsync(conversation, olderCursor, count, cancellationToken);
        var (cursor, probedEarliest) = await ChooseOlderCursorAsync(envelopes, olderCursor,
            (candidate, token) => ReadPrivateHistoryMessagesAsync(conversation, candidate, count, token, SourceReadPhase.CursorProbe), cancellationToken);
        return new OneBotHistoryPage(envelopes, cursor) { SourceEarliestReached = probedEarliest || IsAnchorOnly(envelopes, olderCursor) };
    }

    private async Task<OneBotHistoryPage> CheckForNewerGroupMessagesAsync(ConversationDescriptor conversation,
        OneBotHistoryPage page, int count, CancellationToken cancellationToken)
    {
        // SnowLuma starts at a locally known sequence. The server can have a
        // backlog beyond it, and rereading by local recency can return the same batch.
        var newest = page.Messages.MaxBy(SnowLumaSequence)!.Observation.ExternalId!;
        var oldest = page.OlderCursor!;
        try
        {
            var forward = await ReadNewerGroupPageAsync(conversation, newest, oldest, count, cancellationToken);
            return page with
            {
                Messages = page.Messages.Concat(forward.Messages).ToArray(),
                ForwardContinuationCursor = forward.ForwardContinuationCursor
            };
        }
        catch (OneBotGatewayException error) when (!cancellationToken.IsCancellationRequested &&
            error.Failure is OneBotGatewayFailure.Timeout or OneBotGatewayFailure.Transport or
                OneBotGatewayFailure.HttpRejected or OneBotGatewayFailure.ApiRejected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Keep the already validated older page and resume at the failed forward anchor.
            return page with
            {
                ForwardContinuationCursor = SnowLumaForwardCursor(newest, oldest),
                ForwardReadFailure = error
            };
        }
    }

    private async Task<OneBotHistoryPage> ReadNewerGroupPageAsync(ConversationDescriptor conversation, string newest,
        string oldest, int count, CancellationToken cancellationToken)
    {
        var forwardCount = Math.Max(2, count);
        var forward = await ReadGroupHistoryMessagesAsync(conversation.Identity.PeerId, conversation.DisplayName,
            newest, forwardCount, conversation.Identity, cancellationToken, reverseOrder: false);
        var newestSequence = ParseSnowLumaGroupSequence(newest);
        var newer = forward.Where(item => SnowLumaSequence(item) > newestSequence).ToArray();
        var continuation = newer.Length != 0 && forward.Count == forwardCount
            ? SnowLumaForwardCursor(newer.MaxBy(SnowLumaSequence)!.Observation.ExternalId!, oldest)
            : null;
        return new(newer, oldest) { ForwardContinuationCursor = continuation };
    }

    private static string SnowLumaForwardCursor(string newest, string oldest) =>
        SnowLumaForwardCursorPrefix + newest + "|" + oldest;

    private static (string Newest, string Oldest)? ParseSnowLumaForwardCursor(string? cursor)
    {
        if (cursor is null || !cursor.StartsWith(SnowLumaForwardCursorPrefix, StringComparison.Ordinal)) return null;
        var parts = cursor[SnowLumaForwardCursorPrefix.Length..].Split('|');
        if (parts is not [var newest, var oldest] ||
            !TryParseSnowLumaGroupSequence(newest, out var newestSequence) ||
            !TryParseSnowLumaGroupSequence(oldest, out var oldestSequence) || newestSequence < oldestSequence) return null;
        // A one-message page can supply both bounds, but two distinct IDs cannot identify the same group sequence.
        if (newestSequence == oldestSequence && !string.Equals(newest, oldest, StringComparison.Ordinal)) return null;
        return (newest, oldest);
    }


    private async Task<IReadOnlyList<SourceMessageEnvelope>> ReadPrivateHistoryMessagesAsync(
        ConversationDescriptor conversation, string? olderCursor, int count, CancellationToken cancellationToken,
        SourceReadPhase phase = SourceReadPhase.InitialPage, bool reverseOrder = true)
    {
        try
        {
        if (count is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(count));
        RequireReference(olderCursor ?? "0", nameof(olderCursor));
        var data = SnowLuma
            ? await InvokeAsync(ReadAction.FriendHistory, new
            {
                user_id = conversation.Identity.PeerId, message_id = SnowLumaAnchor(olderCursor), count, reverse_order = reverseOrder
            }, cancellationToken)
            : await InvokeAsync(ReadAction.FriendHistory, new
            {
                user_id = conversation.Identity.PeerId,
                message_seq = olderCursor ?? "0", count,
                reverse_order = reverseOrder, reverseOrder,
                disable_get_url = true, parse_mult_msg = false, quick_reply = false
            }, cancellationToken);
        var messages = RequiredProperty(data, "messages");
        RequireArray(messages, count);
        var batchId = "batch_" + Guid.NewGuid().ToString("N");
        var observedAt = _timeProvider.GetUtcNow();
        var envelopes = messages.EnumerateArray().Select(value =>
            OneBotMessageNormalizer.NormalizePrivateMessage(value, conversation, observedAt,
                BackfillSource, batchId)).ToArray();
        // SnowLuma answers an anchor it does not know with an empty list; that is not "no older record".
        if (SnowLuma && olderCursor is not null && envelopes.Length == 0) throw AnchorUnavailable();
        return Array.AsReadOnly(envelopes);
        }
        catch (OneBotGatewayException exception) { throw exception.WithDiagnostics(readPhase: phase); }
    }

    /// <summary>One fixed page for local diagnostics; no cursor candidates, fallback or persistence.</summary>
    public Task<IReadOnlyList<SourceMessageEnvelope>> GetConversationHistoryDiagnosticPageAsync(
        ConversationDescriptor conversation, string? olderCursor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        return conversation.Identity.Kind == ConversationKind.Group
            ? ReadGroupHistoryMessagesAsync(conversation.Identity.PeerId, conversation.DisplayName,
                olderCursor, 50, conversation.Identity, cancellationToken)
            : ReadPrivateHistoryMessagesAsync(conversation, olderCursor, 50, cancellationToken);
    }

    /// <summary>One explicitly directed read for local comparison; no probes, persistence or automatic fallback.</summary>
    public Task<IReadOnlyList<SourceMessageEnvelope>> GetConversationHistoryDirectionDiagnosticPageAsync(
        ConversationDescriptor conversation, string? olderCursor, bool reverseOrder,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        return conversation.Identity.Kind == ConversationKind.Group
            ? ReadGroupHistoryMessagesAsync(conversation.Identity.PeerId, conversation.DisplayName,
                olderCursor, 50, conversation.Identity, cancellationToken, SourceReadPhase.InitialPage, reverseOrder)
            : ReadPrivateHistoryMessagesAsync(conversation, olderCursor, 50, cancellationToken, SourceReadPhase.InitialPage, reverseOrder);
    }

    public Task<OneBotHistoryPage> GetGroupHistoryPageAsync(
        string groupId, string groupName, string? olderCursor = null, int count = 50,
        CancellationToken cancellationToken = default) =>
        GetGroupHistoryPageCoreAsync(groupId, groupName, olderCursor, count, null, cancellationToken);

    private async Task<OneBotHistoryPage> GetGroupHistoryPageCoreAsync(
        string groupId, string groupName, string? olderCursor, int count, ConversationRef? conversation,
        CancellationToken cancellationToken)
    {
        var envelopes = await ReadGroupHistoryMessagesAsync(groupId, groupName, olderCursor, count, conversation, cancellationToken);
        if (SnowLuma)
        {
            // Sequence order is authoritative here; the anchored read includes the anchor itself.
            var oldest = envelopes.MinBy(envelope => SnowLumaSequence(envelope));
            return new OneBotHistoryPage(envelopes, oldest?.Observation.ExternalId)
            { SourceEarliestReached = IsAnchorOnly(envelopes, olderCursor) };
        }
        var (cursor, probedEarliest) = await ChooseOlderCursorAsync(envelopes, olderCursor,
            (candidate, token) => ReadGroupHistoryMessagesAsync(groupId, groupName, candidate, count, conversation, token, SourceReadPhase.CursorProbe), cancellationToken);
        return new OneBotHistoryPage(envelopes, cursor) { SourceEarliestReached = probedEarliest || IsAnchorOnly(envelopes, olderCursor) };
    }

    private async Task<IReadOnlyList<SourceMessageEnvelope>> ReadGroupHistoryMessagesAsync(
        string groupId, string groupName, string? olderCursor, int count, ConversationRef? conversation,
        CancellationToken cancellationToken, SourceReadPhase phase = SourceReadPhase.InitialPage, bool reverseOrder = true)
    {
        try
        {
        groupId = JsonFields.RequireDigits(groupId);
        groupName = JsonFields.DisplayName(groupName);
        if (count is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(count));
        RequireReference(olderCursor ?? "0", nameof(olderCursor));
        var data = SnowLuma
            ? await InvokeAsync(ReadAction.GroupHistory, new
            {
                group_id = groupId, message_id = SnowLumaAnchor(olderCursor), count, reverse_order = reverseOrder
            }, cancellationToken, requestTimeout: reverseOrder ? null : _options.SnowLumaForwardHistoryTimeout)
            : await InvokeAsync(ReadAction.GroupHistory, new
            {
                group_id = groupId,
                message_seq = olderCursor ?? "0",
                count,
                reverse_order = reverseOrder,
                reverseOrder,
                disable_get_url = true,
                parse_mult_msg = false,
                quick_reply = false
            }, cancellationToken);
        var messages = RequiredProperty(data, "messages");
        RequireArray(messages, count);
        var batchId = "batch_" + Guid.NewGuid().ToString("N");
        var observedAt = _timeProvider.GetUtcNow();
        var envelopes = new List<SourceMessageEnvelope>();
        foreach (var value in messages.EnumerateArray())
        {
            if (JsonFields.Digits(value, "group_id") != groupId)
            {
                throw new OneBotGatewayException("OneBot returned a message from another group.", OneBotGatewayFailure.IdentityMismatch);
            }
            envelopes.Add(OneBotMessageNormalizer.NormalizeGroupMessage(
                value, groupName, observedAt, BackfillSource, batchId, conversation));
        }
        // SnowLuma pages a group only from a sequence it has stored (a live message or its
        // own login sync). Without one it returns [] even for an active group, and an
        // unknown anchor also yields []. Neither is a source end, so never complete on it.
        if (SnowLuma && envelopes.Count == 0) throw AnchorUnavailable();
        return envelopes.AsReadOnly();
        }
        catch (OneBotGatewayException exception) { throw exception.WithDiagnostics(readPhase: phase); }
    }

    private static string SnowLumaAnchor(string? cursor)
    {
        if (cursor is null) return "0";
        return SourceNativeIdentity.TryParseSnowLuma(cursor, out var messageId, out _) ? messageId
            : throw new ArgumentException("The cursor was not issued by this kernel.", nameof(cursor));
    }

    private static ulong SnowLumaSequence(SourceMessageEnvelope envelope) =>
        ParseSnowLumaGroupSequence(envelope.Observation.ExternalId);

    private static ulong ParseSnowLumaGroupSequence(string? externalId) =>
        TryParseSnowLumaGroupSequence(externalId, out var value) ? value
            : throw new OneBotGatewayException("A group message has no QQ sequence.", OneBotGatewayFailure.InvalidShape);

    private static bool TryParseSnowLumaGroupSequence(string? externalId, out ulong value)
    {
        value = 0;
        return SourceNativeIdentity.TryParseSnowLuma(externalId, out _, out var sequence) &&
            ulong.TryParse(sequence, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static OneBotGatewayException AnchorUnavailable() => new(
        "The kernel has no stored paging anchor for this conversation yet.", OneBotGatewayFailure.HistoryAnchorUnavailable);

    // NapCat's anchored read (getMsgsIncludeSelf) returns the anchor plus older
    // messages. Exactly the requested anchor and nothing else means the source
    // has no older record. Any other single message is not this signal.
    private static bool IsAnchorOnly(IReadOnlyList<SourceMessageEnvelope> messages, string? requestedCursor) =>
        requestedCursor is not null && messages.Count == 1 &&
        string.Equals(messages[0].Observation.ExternalId, requestedCursor, StringComparison.Ordinal);

    // SourceEarliest: a probed page-local anchor echoed only itself, so nothing older
    // than this page's oldest second exists (same signal as IsAnchorOnly). The cursor
    // stays the requested one; the caller ends the request as "no older record".
    private static async Task<(string? Cursor, bool SourceEarliest)> ChooseOlderCursorAsync(IReadOnlyList<SourceMessageEnvelope> messages,
        string? requestedCursor, Func<string, CancellationToken, Task<IReadOnlyList<SourceMessageEnvelope>>> readCandidate,
        CancellationToken cancellationToken)
    {
        if (messages.Count == 0) return (null, false);
        var oldestTime = messages.Min(envelope => envelope.Message.ServerTimestampUtc);
        // NapCat short IDs are hashes, not an ordering key. Preserve the native
        // page order for ties and never infer chronology from their numeric value.
        var candidates = messages.Where(envelope => envelope.Message.ServerTimestampUtc == oldestTime)
            .Select(envelope => envelope.Observation.ExternalId)
            .Where(id => id is not null).Select(id => id!)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (candidates.Length == 0) return (requestedCursor, false);
        // A newest-page request remains exactly one request (also used by the
        // separately authorized latest-50 diagnostic). Do not probe outside it.
        if (requestedCursor is null || candidates.Length == 1 || !candidates.Contains(requestedCursor, StringComparer.Ordinal))
            return (candidates[0], false);

        var knownIds = messages.Select(envelope => envelope.Message.MessageId).ToHashSet(StringComparer.Ordinal);
        // The source includes the requested anchor. If the oldest second still
        // contains it, try at most three other page-local anchors. Only choose
        // one whose actual reply demonstrates older/new same-second messages.
        foreach (var candidate in candidates.Where(id => id != requestedCursor).Take(3))
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<SourceMessageEnvelope> next;
            try
            {
                next = await readCandidate(candidate, cancellationToken);
            }
            catch (OneBotGatewayException exception) when (exception.Failure == OneBotGatewayFailure.ApiRejected)
            {
                // A failed probe must not discard an already validated source page.
                // Other page-local anchors may still be usable. Never swallow
                // identity/format/transport errors, or caller cancellation.
                cancellationToken.ThrowIfCancellationRequested();
                continue;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (next.Any(envelope => envelope.Message.ServerTimestampUtc < oldestTime ||
                    envelope.Message.ServerTimestampUtc == oldestTime && !knownIds.Contains(envelope.Message.MessageId)))
                return (candidate, false);
            if (next.Count == 1 && string.Equals(next[0].Observation.ExternalId, candidate, StringComparison.Ordinal))
                return (requestedCursor, true);
        }
        // Returning the repeated cursor preserves the caller's explicit
        // incomplete/pause outcome. A repeated source is never completion.
        return (requestedCursor, false);
    }

    public async Task<OneBotHistoryRead> ReadGroupHistoryAsync(
        string groupId, string groupName, DateTimeOffset startUtcInclusive, DateTimeOffset endUtcExclusive,
        CancellationToken cancellationToken = default)
    {
        if (startUtcInclusive == default || endUtcExclusive <= startUtcInclusive)
        {
            throw new ArgumentException("History requires a positive half-open time range.");
        }
        var result = new List<SourceMessageEnvelope>();
        var messageIds = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var pageNumber = 1; pageNumber <= _options.MaximumHistoryPages; pageNumber++)
        {
            var page = await GetGroupHistoryPageAsync(groupId, groupName, cursor,
                _options.HistoryPageSize, cancellationToken);
            if (page.Messages.Count == 0)
            {
                return new OneBotHistoryRead(result.AsReadOnly(), pageNumber, false, false,
                    "QQ 当前未提供更多历史；历史完整性无法保证。");
            }
            var added = 0;
            foreach (var envelope in page.Messages)
            {
                if (!messageIds.Add(envelope.Message.MessageId)) continue;
                added++;
                if (envelope.Message.ServerTimestampUtc >= startUtcInclusive &&
                    envelope.Message.ServerTimestampUtc < endUtcExclusive)
                {
                    result.Add(envelope);
                }
            }
            // Multiple pages can contain messages in the inclusive start second.
            if (page.Messages.Any(envelope => envelope.Message.ServerTimestampUtc < startUtcInclusive))
            {
                return new OneBotHistoryRead(result.AsReadOnly(), pageNumber, true, false,
                    "已到指定起始时间；QQ 可用历史仍可能存在缺口。");
            }
            if (added == 0 || page.OlderCursor is null || !cursors.Add(page.OlderCursor))
            {
                return new OneBotHistoryRead(result.AsReadOnly(), pageNumber, false, false,
                    "历史游标未前进，已停止补查；已加载消息可继续查询。");
            }
            cursor = page.OlderCursor;
        }
        return new OneBotHistoryRead(result.AsReadOnly(), _options.MaximumHistoryPages, false, true,
            "已达到本次补查页数上限；可用历史可能尚未全部加载。");
    }

    public async Task<IReadOnlyList<OneBotForwardNode>> GetForwardMessagesAsync(
        string forwardId, CancellationToken cancellationToken = default)
    {
        RequireReference(forwardId, nameof(forwardId));
        var data = await InvokeAsync(ReadAction.Forward, new { message_id = forwardId, id = forwardId }, cancellationToken);
        var messages = data.TryGetProperty("messages", out var array)
            ? array : RequiredProperty(data, "message");
        RequireArray(messages, 100);
        var result = new List<OneBotForwardNode>();
        foreach (var node in messages.EnumerateArray())
        {
            // NapCat returns OB11Message nodes; OneBot 11 also permits {type:node,data:{...}}.
            var value = node.TryGetProperty("type", out var type) && type.GetString() == "node"
                ? RequiredProperty(node, "data") : node;
            var sender = value.TryGetProperty("sender", out var senderValue) ? senderValue : value;
            var senderId = JsonFields.Digits(sender, "user_id");
            var name = JsonFields.OptionalText(sender, "card") ?? JsonFields.OptionalText(sender, "nickname") ?? senderId;
            var content = value.TryGetProperty("content", out var contentValue)
                ? contentValue : RequiredProperty(value, "message");
            var elements = OneBotMessageNormalizer.ParseElements(content, groupId: null, []);
            DateTimeOffset? timestamp = value.TryGetProperty("time", out _) ?
                DateTimeOffset.FromUnixTimeSeconds(JsonFields.Integer(value, "time")) : null;
            result.Add(new OneBotForwardNode(senderId, JsonFields.DisplayName(name), timestamp, elements));
        }
        return result.AsReadOnly();
    }

    public async Task<OneBotGroupFiles> GetGroupRootFilesAsync(
        string groupId, CancellationToken cancellationToken = default)
    {
        groupId = JsonFields.RequireDigits(groupId);
        var data = await InvokeAsync(ReadAction.RootFiles, new { group_id = groupId, file_count = 100 }, cancellationToken);
        var files = RequiredProperty(data, "files");
        var folders = RequiredProperty(data, "folders");
        RequireArray(files, 100);
        RequireArray(folders, 100);
        var parsedFiles = files.EnumerateArray().Select(file =>
        {
            var size = JsonFields.Integer(file, "file_size");
            if (size < 0) throw new OneBotGatewayException("OneBot returned a negative file size.");
            return new OneBotGroupFile(JsonFields.Text(file, "file_id", 2048),
                JsonFields.Text(file, "file_name", 256), size, OptionalCount(file, "busid"));
        }).ToArray();
        var parsedFolders = folders.EnumerateArray().Select(folder => new OneBotGroupFolder(
            JsonFields.Text(folder, "folder_id", 2048), JsonFields.Text(folder, "folder_name", 256))).ToArray();
        return new OneBotGroupFiles(Array.AsReadOnly(parsedFiles), Array.AsReadOnly(parsedFolders));
    }

    public async Task<Uri> GetGroupFileUrlAsync(
        string groupId, string fileId, CancellationToken cancellationToken = default)
    {
        groupId = JsonFields.RequireDigits(groupId);
        RequireReference(fileId, nameof(fileId), 2048);
        var data = await InvokeAsync(ReadAction.FileUrl, new { group_id = groupId, file_id = fileId }, cancellationToken);
        var text = JsonFields.Text(data, "url", 2048);
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) ||
            url.Scheme is not "http" and not "https" || url.UserInfo.Length != 0)
        {
            throw new OneBotGatewayException("OneBot returned an unsupported download URL.");
        }
        return url;
    }

    public Task<Uri> GetPrivateFileUrlAsync(string fileId, CancellationToken cancellationToken = default) =>
        GetPrivateFileUrlAsync(fileId, null, null, cancellationToken);

    /// <summary>
    /// SnowLuma builds a private-file URL only from the file hash (and peer); without it the
    /// request fails. Both values come from the exact retained message, never from a caller path.
    /// </summary>
    public async Task<Uri> GetPrivateFileUrlAsync(string fileId, string? fileHash, string? peerId,
        CancellationToken cancellationToken = default)
    {
        RequireReference(fileId, nameof(fileId), 2048);
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["file_id"] = fileId };
        if (fileHash is not null) parameters["file_hash"] = RequireFileHash(fileHash);
        if (peerId is not null) parameters["user_id"] = JsonFields.RequireDigits(peerId);
        var data = await InvokeAsync(ReadAction.PrivateFileUrl, parameters, cancellationToken);
        var text = JsonFields.Text(data, "url", 2048);
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme is not "http" and not "https" || url.UserInfo.Length != 0)
            throw new OneBotGatewayException("OneBot returned an unsupported download URL.");
        return url;
    }

    /// <summary>Resolves a native QQ image identifier, never an arbitrary path/URL supplied as a download instruction.</summary>
    public async Task<Uri> GetImageUrlAsync(string fileReference, CancellationToken cancellationToken = default)
    {
        if (!IsNativeImageReference(fileReference)) throw new ArgumentException("Invalid native image reference.", nameof(fileReference));
        var data = await InvokeAsync(ReadAction.Image, new { file = fileReference }, cancellationToken);
        var text = JsonFields.Text(data, "url", 2048);
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.UserInfo.Length != 0)
            throw new OneBotGatewayException("OneBot returned an unsupported image URL.");
        return url;
    }

    public static bool IsNativeImageReference(string? value)
    {
        if (value is not { Length: >= 32 and <= 40 }) return false;
        if (!value[..32].All(char.IsAsciiHexDigit)) return false;
        return value[32..].ToLowerInvariant() is "" or ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp";
    }

    /// <summary>
    /// Refreshes one exact retained message's image metadata. The fixed get_msg route
    /// converts image URLs with disableGetUrl=false; get_image may return a local path.
    /// Neither returned local paths nor a changed message are a download capability.
    /// </summary>
    public async Task<Uri> GetMessageImageUrlAsync(CanonicalMessage expected, string nativeMessageId,
        int elementPosition, CancellationToken cancellationToken = default)
    {
        var image = await ReadExactMessageElementAsync(expected, nativeMessageId, elementPosition,
            MessageElementKind.Image, cancellationToken);
        if (!TryWebUrl(image.Attributes.GetValueOrDefault("url"), out var url))
            throw new OneBotGatewayException("The image metadata has no supported web address.", OneBotGatewayFailure.InvalidShape,
                validationField: SourceValidationField.Url, validationReason: SourceValidationReason.InvalidLink);
        cancellationToken.ThrowIfCancellationRequested();
        return url!;
    }

    /// <summary>
    /// Reading get_msg reconstructs the fixed NapCat file UUID cache after a restart.
    /// The UUID remains exact; only a source URL may vary. Missing or unsafe URLs never
    /// become local-file capabilities, but the verified UUID can use the bounded file-URL APIs.
    /// </summary>
    public async Task<OneBotMessageFileReference> GetMessageFileReferenceAsync(CanonicalMessage expected,
        string nativeMessageId, int elementPosition, CancellationToken cancellationToken = default)
    {
        string? fileHash = null;
        // SnowLuma's normalized file element omits file_hash (it would change the content hash);
        // read it from the same raw segment, matched by ordinal and exact file_id.
        Action<JsonElement>? rawHash = SnowLuma && expected.Conversation?.Kind == ConversationKind.Private
            ? raw => fileHash = RawFileHash(raw, expected, elementPosition) : null;
        var file = await ReadExactMessageElementAsync(expected, nativeMessageId, elementPosition,
            MessageElementKind.File, cancellationToken, rawHash);
        _ = TryWebUrl(file.Attributes.GetValueOrDefault("url"), out var url);
        cancellationToken.ThrowIfCancellationRequested();
        return new(file.Attributes["file_id"], url, fileHash);
    }

    private static string? RawFileHash(JsonElement raw, CanonicalMessage expected, int elementPosition)
    {
        if (!raw.TryGetProperty("message", out var segments) || segments.ValueKind != JsonValueKind.Array) throw MediaSourceMismatch();
        var ordinal = expected.Elements.Take(elementPosition).Count(element => element.Kind == MessageElementKind.File);
        var files = segments.EnumerateArray().Where(segment => segment.ValueKind == JsonValueKind.Object &&
            segment.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "file").ToArray();
        if (ordinal >= files.Length || !files[ordinal].TryGetProperty("data", out var data) ||
            JsonFields.Text(data, "file_id", 2048) != expected.Elements[elementPosition].Attributes.GetValueOrDefault("file_id"))
            throw MediaSourceMismatch();
        // A missing or unusable hash only loses SnowLuma's private URL route; it never discards the refresh.
        var hash = data.TryGetProperty("file_hash", out var hashValue) && hashValue.ValueKind == JsonValueKind.String ? hashValue.GetString() : null;
        return hash is { Length: > 0 and <= 128 } && hash.All(char.IsAsciiLetterOrDigit) ? hash : null;
    }

    private static string RequireFileHash(string value) =>
        value.Length is > 0 and <= 128 && value.All(char.IsAsciiLetterOrDigit) ? value
            : throw new OneBotGatewayException("The file hash is invalid.", OneBotGatewayFailure.InvalidShape);

    private async Task<MessageElement> ReadExactMessageElementAsync(CanonicalMessage expected, string nativeMessageId,
        int elementPosition, MessageElementKind requiredKind, CancellationToken cancellationToken,
        Action<JsonElement>? verifyRaw = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        cancellationToken.ThrowIfCancellationRequested();
        var conversation = expected.Conversation ?? throw new ArgumentException(
            "A verified account-qualified conversation is required.", nameof(expected));
        var apiMessageId = RetainedApiMessageId(expected, nativeMessageId);
        if (elementPosition < 0 || elementPosition >= expected.Elements.Count)
            throw new ArgumentOutOfRangeException(nameof(elementPosition));
        var selected = expected.Elements[elementPosition];
        var identityAttribute = requiredKind == MessageElementKind.Image ? "file" : "file_id";
        if (selected.Kind != requiredKind ||
            !selected.Attributes.TryGetValue(identityAttribute, out var expectedFile) || string.IsNullOrWhiteSpace(expectedFile))
            throw new ArgumentException("The retained position must identify the expected media.", nameof(elementPosition));
        if (requiredKind == MessageElementKind.File)
            RequireReference(expectedFile, nameof(expected), 2048);

        var data = await ReadRetainedMessagePayloadAsync(expected, conversation, apiMessageId, cancellationToken);
        verifyRaw?.Invoke(data);
        var observed = _timeProvider.GetUtcNow();
        var fresh = conversation.Kind == ConversationKind.Group
            ? OneBotMessageNormalizer.NormalizeGroupMessage(data, expected.GroupDisplayName, observed,
                BackfillSource, "media_url_refresh", conversation).Message
            : OneBotMessageNormalizer.NormalizePrivateMessage(data,
                new ConversationDescriptor(conversation, expected.GroupDisplayName), observed,
                BackfillSource, "media_url_refresh").Message;
        ValidateRetainedMediaMessage(expected, fresh, allowMergedIdentity: SnowLuma);
        var media = fresh.Elements[elementPosition];
        if (!media.Attributes.TryGetValue(identityAttribute, out var file) || file != expectedFile)
            throw MediaSourceMismatch();
        cancellationToken.ThrowIfCancellationRequested();
        return media;
    }

    private static void ValidateRetainedMediaMessage(CanonicalMessage expected, CanonicalMessage fresh,
        bool allowMergedIdentity = false, bool allowRecoveredShare = false)
    {
        // A conservatively merged message keeps its older NapCat identity; every other field must match exactly.
        if (fresh.Conversation != expected.Conversation || (!allowMergedIdentity && fresh.MessageId != expected.MessageId) || fresh.GroupId != expected.GroupId ||
            fresh.SenderId != expected.SenderId || fresh.ServerTimestampUtc != expected.ServerTimestampUtc ||
            fresh.Elements.Count != expected.Elements.Count)
            throw MediaSourceMismatch();
        for (var index = 0; index < expected.Elements.Count; index++)
        {
            var retained = expected.Elements[index]; var incoming = fresh.Elements[index];
            if (allowRecoveredShare && IsRecoveredShareCard(retained, incoming)) continue;
            if (retained.Position != incoming.Position || retained.Kind != incoming.Kind || retained.Text != incoming.Text)
                throw MediaSourceMismatch();
            var retainedAttributes = retained.Attributes.Where(pair => !VolatileUrl(retained, pair.Key)).ToArray();
            var incomingAttributes = incoming.Attributes.Where(pair => !VolatileUrl(incoming, pair.Key)).ToArray();
            if (retainedAttributes.Length != incomingAttributes.Length || retainedAttributes.Any(pair =>
                    !incoming.Attributes.TryGetValue(pair.Key, out var value) || value != pair.Value))
                throw MediaSourceMismatch();
        }
        static bool VolatileUrl(MessageElement element, string key) =>
            key == "url" && element.Kind is MessageElementKind.Image or MessageElementKind.File;
    }

    private static bool TryWebUrl(string? link, out Uri? url)
    {
        if (Uri.TryCreate(link, UriKind.Absolute, out var parsed) &&
            parsed.Scheme is "http" or "https" && parsed.UserInfo.Length == 0 && parsed.Fragment.Length == 0)
        { url = parsed; return true; }
        url = null; return false;
    }

    private static OneBotGatewayException MediaSourceMismatch() => new(
        "The media source does not match the retained message.", OneBotGatewayFailure.IdentityMismatch);

    public async IAsyncEnumerable<SourceMessageEnvelope> ReadGroupEventsAsync(
        IReadOnlyDictionary<string, string> selectedGroups,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(selectedGroups);
        if (selectedGroups.Count is < 1 or > ConversationLimits.MaximumSelected)
        {
            throw new ArgumentException("Select a bounded non-empty group set before collecting events.", nameof(selectedGroups));
        }
        var capturedGroups = selectedGroups.ToDictionary(
            pair => JsonFields.RequireDigits(pair.Key), pair => JsonFields.DisplayName(pair.Value), StringComparer.Ordinal);
        var batchId = "realtime_" + Guid.NewGuid().ToString("N");
        await foreach (var payload in ReadEventPayloadsAsync(cancellationToken))
        {
            using var document = ParseDocument(payload);
            var envelope = NormalizeSelectedGroupEvent(
                document.RootElement, capturedGroups, _timeProvider.GetUtcNow(), batchId, RealtimeSource);
            if (envelope is not null) yield return envelope;
        }
    }

    public IAsyncEnumerable<SourceMessageEnvelope> ReadConversationEventsAsync(
        string accountId, IReadOnlyDictionary<string, ConversationDescriptor> selectedConversations,
        CancellationToken cancellationToken = default) =>
        ReadConversationEventsAsync(accountId, selectedConversations, null, cancellationToken);

    public async IAsyncEnumerable<SourceMessageEnvelope> ReadConversationEventsAsync(
        string accountId, IReadOnlyDictionary<string, ConversationDescriptor> selectedConversations,
        Func<string, string?>? currentGroupName,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        accountId = JsonFields.RequireDigits(accountId);
        ArgumentNullException.ThrowIfNull(selectedConversations);
        if (selectedConversations.Count is < 1 or > ConversationLimits.MaximumSelected)
            throw new ArgumentException("Select a bounded non-empty conversation set before collecting events.", nameof(selectedConversations));
        var captured = selectedConversations.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (captured.Any(pair => pair.Value is null || pair.Key != pair.Value.Identity.ScopeKey ||
            pair.Value.Identity.AccountId != accountId))
            throw new ArgumentException("Selected conversations must belong to the verified account.", nameof(selectedConversations));
        var batchId = "realtime_" + Guid.NewGuid().ToString("N");
        await foreach (var payload in ReadEventPayloadsAsync(cancellationToken))
        {
            SourceMessageEnvelope? envelope;
            try
            {
                using var document = ParseDocument(payload);
                envelope = ObserveSelectedConversationEvent(document.RootElement, accountId, captured,
                    _timeProvider.GetUtcNow(), batchId, currentGroupName);
            }
            catch (OneBotGatewayException exception) when (exception.Failure == OneBotGatewayFailure.InvalidMessage)
            {
                // One message failing content validation (e.g. too many segments) must not
                // tear down a healthy socket: it is rejected, never archived, and reported by
                // closed categories only. Identity, JSON and shape failures still end the stream.
                InvalidEventRejected?.Invoke(exception);
                continue;
            }
            if (envelope is not null) yield return envelope;
        }
    }

    private async IAsyncEnumerable<byte[]> ReadEventPayloadsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + _options.AccessToken);
        socket.Options.Proxy = null;
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        using var invoker = new HttpMessageInvoker(CreateHandler(_options), disposeHandler: true);
        using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            connectTimeout.CancelAfter(_options.RequestTimeout);
            try
            {
                await socket.ConnectAsync(_options.EventEndpoint, invoker, connectTimeout.Token);
                EventStreamConnected?.Invoke();
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                exception is WebSocketException or HttpRequestException or OperationCanceledException)
            {
                throw new OneBotGatewayException("Cannot connect to the local OneBot event endpoint.");
            }
        }
        while (!cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            var payload = await ReadSocketMessageAsync(socket, _options.MaximumPayloadBytes,
                _options.EventIdleTimeout, cancellationToken);
            if (payload is null) yield break;
            yield return payload;
        }
    }

    internal SourceMessageEnvelope? ObserveSelectedConversationEvent(JsonElement value, string accountId,
        IReadOnlyDictionary<string, ConversationDescriptor> selectedConversations, DateTimeOffset observedAt, string batchId,
        Func<string, string?>? currentGroupName = null)
    {
        if (IsUnknownConversationEvent(value, accountId, selectedConversations))
            UnknownConversationObserved?.Invoke();
        if (IsKnownGroupNameChange(value, accountId, selectedConversations))
            GroupNameChangeObserved?.Invoke();
        return NormalizeSelectedConversationEvent(value, accountId, selectedConversations, observedAt, batchId, RealtimeSource,
            currentGroupName);
    }

    private static bool IsKnownGroupNameChange(JsonElement value, string accountId,
        IReadOnlyDictionary<string, ConversationDescriptor> selectedConversations)
    {
        // NapCat and SnowLuma both emit this notice. It is a wake signal only:
        // read the verified directory to learn the new name, never take it from a message.
        if (value.ValueKind != JsonValueKind.Object ||
            TextField(value, "post_type") != "notice" ||
            TextField(value, "notice_type") != "notify" ||
            TextField(value, "sub_type") != "group_name" ||
            TextField(value, "self_id") != accountId ||
            TextField(value, "group_id") is not { } groupId ||
            !selectedConversations.TryGetValue(groupId, out var group) ||
            group.Identity.Kind != ConversationKind.Group || group.Identity.AccountId != accountId ||
            group.Identity.ScopeKey != groupId || !group.IsCurrent)
            return false;
        return value.TryGetProperty("name_new", out var name) && name.ValueKind == JsonValueKind.String &&
            name.GetString() is { Length: > 0 and <= 256 } newName &&
            !string.IsNullOrWhiteSpace(newName) && !newName.Any(char.IsControl);

        static string? TextField(JsonElement element, string field) =>
            element.TryGetProperty(field, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
                ? JsonFields.OptionalText(element, field) : null;
    }

    private static bool IsUnknownConversationEvent(JsonElement value, string accountId,
        IReadOnlyDictionary<string, ConversationDescriptor> selectedConversations)
    {
        // Validate identity metadata before notifying. Unknown bodies are never parsed,
        // cached, emitted, or promoted into the captured subscription.
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("post_type", out var postType) || postType.ValueKind != JsonValueKind.String ||
            postType.GetString() is not "message" and not "message_sent" ||
            !value.TryGetProperty("message_type", out var kind) || kind.ValueKind != JsonValueKind.String ||
            !value.TryGetProperty("self_id", out _) || JsonFields.Digits(value, "self_id") != accountId) return false;
        if (kind.GetString() == "group")
            return !selectedConversations.ContainsKey(JsonFields.Digits(value, "group_id"));
        if (kind.GetString() != "private") return false;
        string peer;
        if (postType.GetString() == "message_sent")
        {
            if (!value.TryGetProperty("target_id", out _) || JsonFields.Digits(value, "user_id") != accountId) return false;
            peer = JsonFields.Digits(value, "target_id");
        }
        else peer = JsonFields.Digits(value, "user_id");
        return !selectedConversations.ContainsKey(new ConversationRef(accountId, ConversationKind.Private, peer).ScopeKey);
    }

    internal static SourceMessageEnvelope? NormalizeSelectedConversationEvent(
        JsonElement value, string accountId, IReadOnlyDictionary<string, ConversationDescriptor> selectedConversations,
        DateTimeOffset observedAt, string batchId, MessageSourceType sourceType = MessageSourceType.NapCatRealtime,
        Func<string, string?>? currentGroupName = null)
    {
        accountId = JsonFields.RequireDigits(accountId);
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("post_type", out var postType) || postType.ValueKind != JsonValueKind.String ||
            postType.GetString() is not "message" and not "message_sent" ||
            !value.TryGetProperty("message_type", out var messageType) || messageType.ValueKind != JsonValueKind.String)
            return null;
        // Verify the event's local account before looking up a selected peer or parsing its body.
        if (!value.TryGetProperty("self_id", out _) || JsonFields.Digits(value, "self_id") != accountId)
            return null;
        if (messageType.GetString() == "group")
        {
            var groupId = JsonFields.Digits(value, "group_id");
            if (!selectedConversations.TryGetValue(groupId, out var group) ||
                group.Identity.Kind != ConversationKind.Group || group.Identity.AccountId != accountId ||
                group.Identity.ScopeKey != groupId) return null;
            return OneBotMessageNormalizer.NormalizeGroupMessage(value, currentGroupName?.Invoke(groupId) ?? group.DisplayName, observedAt,
                sourceType, batchId, group.Identity);
        }
        if (messageType.GetString() != "private") return null;
        string peerId;
        if (postType.GetString() == "message_sent")
        {
            // NapCat 4.18.38 outgoing private events use target_id, never user_id as peer.
            if (!value.TryGetProperty("target_id", out _) || JsonFields.Digits(value, "user_id") != accountId)
                return null;
            peerId = JsonFields.Digits(value, "target_id");
        }
        else peerId = JsonFields.Digits(value, "user_id");
        var identity = new ConversationRef(accountId, ConversationKind.Private, peerId);
        if (!selectedConversations.TryGetValue(identity.ScopeKey, out var conversation) ||
            conversation.Identity != identity) return null;
        return OneBotMessageNormalizer.NormalizePrivateMessage(value, conversation, observedAt,
            sourceType, batchId);
    }

    internal static SourceMessageEnvelope? NormalizeSelectedGroupEvent(
        JsonElement value, IReadOnlyDictionary<string, string> selectedGroups,
        DateTimeOffset observedAt, string batchId, MessageSourceType sourceType = MessageSourceType.NapCatRealtime)
    {
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("post_type", out var postType) || postType.ValueKind != JsonValueKind.String ||
            postType.GetString() is not "message" and not "message_sent" ||
            !value.TryGetProperty("message_type", out var messageType) ||
            messageType.ValueKind != JsonValueKind.String || messageType.GetString() != "group")
        {
            return null;
        }
        var groupId = JsonFields.Digits(value, "group_id");
        if (!selectedGroups.TryGetValue(groupId, out var groupName)) return null;
        return OneBotMessageNormalizer.NormalizeGroupMessage(
            value, groupName, observedAt, sourceType, batchId);
    }

    internal static async Task<byte[]?> ReadSocketMessageAsync(
        WebSocket socket, int maximumPayloadBytes, TimeSpan idleTimeout, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(idleTimeout);
        using var payload = new MemoryStream();
        var buffer = new byte[Math.Min(maximumPayloadBytes + 1, 8192)];
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                if (result.MessageType != WebSocketMessageType.Text)
                {
                    throw new OneBotGatewayException("OneBot event must be a text frame.");
                }
                if (payload.Length + result.Count > maximumPayloadBytes)
                {
                    throw new OneBotGatewayException("OneBot event exceeds the payload limit.");
                }
                payload.Write(buffer, 0, result.Count);
                if (result.EndOfMessage) return payload.ToArray();
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is WebSocketException or OperationCanceledException)
        {
            throw new OneBotGatewayException("The local OneBot event connection was interrupted or timed out.");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _fileStreamHttp.Dispose();
        _http.Dispose();
    }

    // Actions that make the kernel contact QQ servers (SnowLuma: friend list always, history with an
    // anchor, file URLs). Kernel-local reads such as get_msg, get_image or the cached group list are not paced.
    private static bool ReachesQqServer(ReadAction action) => action is ReadAction.Friends or ReadAction.GroupHistory or
        ReadAction.FriendHistory or ReadAction.Forward or ReadAction.RootFiles or ReadAction.FileUrl or ReadAction.PrivateFileUrl or
        ReadAction.GroupMemberCard;

    private async Task PaceServerRequestAsync(ReadAction action, CancellationToken cancellationToken, bool forceServerPacing)
    {
        var spacing = CurrentServerRequestSpacing;
        if (spacing <= TimeSpan.Zero || !(forceServerPacing || ReachesQqServer(action))) return;
        await _serverPacer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var activeSpacing = CurrentServerRequestSpacing;
            if (_lastServerRequestTimestamp != 0 && activeSpacing > TimeSpan.Zero)
            {
                var wait = activeSpacing - _timeProvider.GetElapsedTime(_lastServerRequestTimestamp);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, _timeProvider, cancellationToken).ConfigureAwait(false);
            }
            _lastServerRequestTimestamp = _timeProvider.GetTimestamp();
        }
        finally { _serverPacer.Release(); }
    }

    private async Task<JsonElement> InvokeAsync(ReadAction action, object parameters, CancellationToken cancellationToken,
        bool forceServerPacing = false, TimeSpan? requestTimeout = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Spacing is waited before the request timeout starts.
        await PaceServerRequestAsync(action, cancellationToken, forceServerPacing).ConfigureAwait(false);
        // The private closed enum is the complete allowlist. There is no string-action API.
        var route = action switch
        {
            ReadAction.LoginInfo => "get_login_info",
            ReadAction.Groups => "get_group_list",
            ReadAction.GroupMemberCard => "get_group_member_info",
            ReadAction.Friends => "get_friend_list",
            ReadAction.RecentContacts => "get_recent_contact",
            ReadAction.GroupHistory => "get_group_msg_history",
            ReadAction.FriendHistory => "get_friend_msg_history",
            ReadAction.Forward => "get_forward_msg",
            ReadAction.RootFiles => "get_group_root_files",
            ReadAction.FileUrl => "get_group_file_url",
            ReadAction.PrivateFileUrl => "get_private_file_url",
            ReadAction.Image => "get_image",
            ReadAction.Message => "get_msg",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(requestTimeout ?? _options.RequestTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_options.HttpEndpoint, route));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.AccessToken);
        request.Content = new StringContent(JsonSerializer.Serialize(parameters), Encoding.UTF8, "application/json");
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                throw new OneBotGatewayException("The local OneBot API rejected the request.",
                    OneBotGatewayFailure.HttpRejected, httpStatusCode: (int)response.StatusCode);
            }
            if (response.Content.Headers.ContentLength > _options.MaximumPayloadBytes)
            {
                throw new OneBotGatewayException("OneBot response exceeds the payload limit.", OneBotGatewayFailure.PayloadTooLarge);
            }
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var payload = await ReadBoundedAsync(stream, _options.MaximumPayloadBytes, timeout.Token);
            using var document = ParseDocument(payload);
            var root = document.RootElement;
            var status = JsonFields.Text(root, "status", 16);
            var returnCode = JsonFields.Integer(root, "retcode");
            if (returnCode is < int.MinValue or > int.MaxValue)
                throw new OneBotGatewayException("OneBot returned an invalid return code.", OneBotGatewayFailure.InvalidShape);
            if (status != "ok" || returnCode != 0)
            {
                throw new OneBotGatewayException("The local OneBot API could not complete the read request.",
                    OneBotGatewayFailure.ApiRejected, apiReturnCode: (int)returnCode);
            }
            return RequiredProperty(root, "data").Clone();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new OneBotGatewayException("The local OneBot read did not complete.",
                timeout.IsCancellationRequested ? OneBotGatewayFailure.Timeout : OneBotGatewayFailure.Transport);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is HttpRequestException or IOException)
        {
            throw new OneBotGatewayException("Cannot read from the local OneBot API.", OneBotGatewayFailure.Transport);
        }
    }

    private static SocketsHttpHandler CreateHandler(LoopbackOneBotOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = options.RequestTimeout,
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 2
        };
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream input, int limit, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[Math.Min(limit + 1, 8192)];
        while (true)
        {
            var count = await input.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (count == 0) return output.ToArray();
            if (output.Length + count > limit)
            {
                throw new OneBotGatewayException("OneBot response exceeds the payload limit.", OneBotGatewayFailure.PayloadTooLarge);
            }
            output.Write(buffer, 0, count);
        }
    }

    private static JsonDocument ParseDocument(byte[] payload)
    {
        try
        {
            return JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException)
        {
            throw new OneBotGatewayException("OneBot returned malformed JSON.", OneBotGatewayFailure.InvalidJson);
        }
    }

    private static JsonElement RequiredProperty(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out var property))
        {
            throw new OneBotGatewayException("OneBot response is missing a required field.", OneBotGatewayFailure.InvalidShape);
        }
        return property;
    }

    private static void RequireArray(JsonElement value, int maximumLength)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > maximumLength)
        {
            throw new OneBotGatewayException("OneBot response contains an invalid or oversized array.", OneBotGatewayFailure.InvalidShape);
        }
    }

    private static int OptionalCount(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out _)) return 0;
        var count = JsonFields.Integer(value, name);
        if (count is < 0 or > int.MaxValue) throw new OneBotGatewayException("OneBot returned an invalid count.", OneBotGatewayFailure.InvalidShape);
        return (int)count;
    }

    private static string OptionalDisplayName(JsonElement value, string name, string fallback)
    {
        var text = JsonFields.OptionalText(value, name);
        return string.IsNullOrWhiteSpace(text) ? fallback : JsonFields.DisplayName(text);
    }

    private static void RequireReference(string value, string name, int maximumLength = 160)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, name);
        if (value.Length > maximumLength || value.Any(character => character < '!' || character > '~'))
        {
            throw new ArgumentException("A bounded opaque reference is required.", name);
        }
    }

    private enum ReadAction { LoginInfo, Groups, GroupMemberCard, Friends, RecentContacts, GroupHistory, FriendHistory, Forward, RootFiles, FileUrl, PrivateFileUrl, Image, Message }
}
