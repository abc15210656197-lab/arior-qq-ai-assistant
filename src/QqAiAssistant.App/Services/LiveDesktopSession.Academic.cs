using System.Security.Cryptography;
using System.Text;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Contracts.Sources;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    internal event Action? AcademicMessageArchived;
    internal Func<string, string, bool>? CanTrackAcademicMessage { get; set; }
    internal Func<string, string, DateTimeOffset, bool>? CanTrackAcademicHistoryMessage { get; set; }

    private IngestionReport ArchiveHistoryMessages(IReadOnlyList<SourceMessageEnvelope> messages) =>
        ArchiveHistoryBatch(messages, null);

    private IngestionReport ArchiveHistoryBatch(IReadOnlyList<SourceMessageEnvelope> messages,
        EncryptedMessageArchive.HistoryPageMergeContext? retryContext)
    {
        var account = _boundAccountId ?? _archive.BoundAccountId;
        // Capture eligibility before entering the archive transaction. The academic worker
        // takes its own gate before the archive lock and rechecks authorization on dequeue.
        HashSet<string> eligible = account is null ? [] : messages.Where(envelope =>
                envelope.Message.Conversation?.Kind != ConversationKind.Private &&
                !envelope.Message.GroupId.StartsWith("qqdm:", StringComparison.Ordinal) &&
                IsAcademicCandidate(envelope.Message) &&
                CanTrackAcademicHistoryMessage?.Invoke(account, envelope.Message.GroupId,
                    envelope.Message.ServerTimestampUtc) == true)
            .Select(envelope => envelope.Message.MessageId).ToHashSet(StringComparer.Ordinal);
        var report = _archive.IngestHistory(messages, eligible, retryContext);
        // Repeated pages create neither new receipts nor extra model work. The existing
        // wake semaphore coalesces adjacent pages; the durable receipt survives shutdown.
        if (report.NewMessages > 0 && eligible.Count > 0) AcademicMessageArchived?.Invoke();
        return report;
    }

    private IngestionReport ArchiveRealtimeMessage(string accountId, SourceMessageEnvelope envelope)
    {
        var message = envelope.Message;
        var track = message.Conversation?.Kind != ConversationKind.Private &&
            !message.GroupId.StartsWith("qqdm:", StringComparison.Ordinal) &&
            CanTrackAcademicMessage?.Invoke(accountId, message.GroupId) == true && IsAcademicCandidate(message);
        var result = track ? _archive.IngestAcademicRealtime(envelope) : _archive.Ingest([envelope]);
        if (message.Elements.Any(element => element.Kind is MessageElementKind.Image or MessageElementKind.File))
            WakeQqAttachmentDownloads();
        if (track && result.NewMessages > 0) AcademicMessageArchived?.Invoke();
        return result;
    }

    /// <summary>
    /// Whether a group's image-only messages are queued for summarizing (its rule group reads images). Without it,
    /// or when it says no, a message needs text of its own, as before.
    /// </summary>
    internal Func<string, bool>? ReadsAcademicImages { get; set; }

    private bool IsAcademicCandidate(CanonicalMessage message) =>
        message.Elements.Any(element => element.Kind is (MessageElementKind.Text or MessageElementKind.Link) &&
            !string.IsNullOrWhiteSpace(element.Text)) ||
        message.Elements.Any(element => element.Kind == MessageElementKind.Image) &&
            ReadsAcademicImages?.Invoke(message.GroupId) == true;

    internal AcademicWorkflowStore OpenAcademicWorkflow(string accountId) => new(_archive, accountId);

    internal IReadOnlyList<(AcademicArchiveMessageIndex Message, DateTimeOffset? FirstObservedAtUtc)>
        ReadAcademicRealtimeReceiptArrivals(string accountId, int count, IReadOnlyCollection<string> groupIds) =>
        _archive.ReadAcademicRealtimeReceiptArrivals(accountId, count, groupIds);

    internal void CompleteAcademicRealtimeReceipts(string accountId, IReadOnlyList<string> ids) =>
        _archive.CompleteAcademicRealtimeReceipts(accountId, ids);

    internal IReadOnlyList<AcademicSource> ReadAcademicPreviewSources(string accountId,
        IReadOnlyDictionary<string, string> groups, DateTimeOffset end, CancellationToken token)
    {
        var results = new List<AcademicSource>();
        foreach (var groupIds in groups.Keys.Chunk(ConversationLimits.MaximumSelected))
        {
            var scope = new QueryScope(groupIds, end.AddDays(-7), end);
            var rows = _archive.ReadAcademicMessageReferences(accountId, scope,
                AcademicWorkflowStore.MaximumPreviewSources - results.Count + 1, token);
            if (rows.Count + results.Count > AcademicWorkflowStore.MaximumPreviewSources)
                throw new AcademicPreviewVolumeException();
            results.AddRange(rows.Select(row => ToAcademicSource(row, groups[row.GroupId])));
        }
        return results.OrderBy(item => item.SentAtUtc).ThenBy(item => item.MessageId, StringComparer.Ordinal).ToArray();
    }

    internal static AcademicSource ToAcademicSource(AcademicArchiveMessageIndex row, string groupName)
    {
        var publisher = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.GroupId + "\0" + row.SenderId)));
        return new(row.MessageId, row.GroupId, groupName, row.SentAtUtc, publisher);
    }

    internal IReadOnlyList<AcademicSource> ReadAcademicRefreshPage(string accountId,
        IReadOnlyDictionary<string, string> groups, AcademicArchiveRefresh refresh, int maximum, CancellationToken token)
    {
        var results = new List<AcademicSource>();
        foreach (var groupIds in groups.Keys.Chunk(ConversationLimits.MaximumSelected))
        {
            token.ThrowIfCancellationRequested();
            var scope = new QueryScope(groupIds, refresh.AfterSentAtUtc ?? refresh.StartUtc, refresh.ThroughUtc);
            results.AddRange(_archive.ReadAcademicMessageReferences(accountId, scope, maximum, token, refresh.AfterMessageId)
                .Select(row => ToAcademicSource(row, groups[row.GroupId])));
        }
        return results.OrderBy(source => source.SentAtUtc).ThenBy(source => source.MessageId, StringComparer.Ordinal)
            .Take(maximum).ToArray();
    }

    internal CanonicalMessage? ReadAcademicSource(string accountId, AcademicSource source, DateTimeOffset? mentionHistoryFromUtc = null)
    {
        if (!string.Equals(_archive.BoundAccountId, accountId, StringComparison.Ordinal)) return null;
        var scope = new QueryScope([source.GroupId], source.SentAtUtc, source.SentAtUtc.AddTicks(1));
        var message = _archive.ReadScopedMessage(scope, source.MessageId);
        if (message is null || message.Conversation?.Kind == ConversationKind.Private) return null;
        return mentionHistoryFromUtc is { } from && from <= message.ServerTimestampUtc
            ? _archive.ResolveAcademicMentionDisplayNames(accountId, message, from) : message;
    }

    internal CanonicalMessage? ReadAcademicSourceForBoundAccount(AcademicSource source)
    {
        var accountId = _boundAccountId ?? _archive.BoundAccountId;
        return string.IsNullOrWhiteSpace(accountId) ? null : ReadAcademicSource(accountId, source);
    }

    internal IReadOnlyList<CanonicalMessage> ReadAcademicContextCandidates(string accountId, CanonicalMessage anchor,
        DateTimeOffset start, DateTimeOffset end, CancellationToken token, AcademicContextWindow? window = null)
    {
        if (!string.Equals(_archive.BoundAccountId, accountId, StringComparison.Ordinal) ||
            anchor.Conversation is { } conversation &&
                (conversation.Kind != ConversationKind.Group || conversation.AccountId != accountId) ||
            anchor.GroupId.StartsWith("qqdm:", StringComparison.Ordinal) ||
            anchor.ServerTimestampUtc < start || anchor.ServerTimestampUtc >= end) return [];

        var anchorText = AcademicNoticeContextSelector.PlainText(anchor);
        // Native reply handles can resolve against the authorized local neighbors even
        // when no canonical reply ID is available to fetch directly.
        var limits = window ?? AcademicContextWindow.Default;
        var lookback = anchor.Elements.Any(element => element.Kind == MessageElementKind.ReplyReference)
            ? (limits.Before > AcademicNoticeContextSelector.BackgroundWindow ? limits.Before : AcademicNoticeContextSelector.BackgroundWindow)
            : AcademicNoticeContextSelector.InitialLookback(anchorText, limits);
        var nearbyStart = anchor.ServerTimestampUtc - lookback;
        var nearbyEnd = anchor.ServerTimestampUtc + limits.After;
        var local = new QueryScope([anchor.GroupId], nearbyStart < start ? start : nearbyStart,
            nearbyEnd > end ? end : nearbyEnd, allowContext: true);
        var result = _archive.ReadAcademicNeighbors(accountId, local, anchor, 32, token).ToList();
        var authorized = new QueryScope([anchor.GroupId], start, end, allowContext: true);
        foreach (var id in AcademicReplyIds(anchor).Take(2))
        {
            token.ThrowIfCancellationRequested();
            if (id == anchor.MessageId || result.Any(item => item.MessageId == id)) continue;
            if (_archive.ReadAcademicContextReply(accountId, authorized, id) is { } replied) result.Add(replied);
        }
        if (AcademicHistoricalReference.NeedsLookup(anchorText))
        {
            // Reuse the scoped archive reader, walking backwards in bounded pages. This is
            // background retrieval only: the extractor must still prove subject and session.
            var oldest = anchor.ServerTimestampUtc - AcademicHistoricalReference.MaximumLookback;
            var history = new QueryScope([anchor.GroupId], oldest < start ? start : oldest,
                anchor.ServerTimestampUtc.AddTicks(1), allowContext: true);
            var cursor = anchor;
            var characters = 0;
            var seen = result.Select(message => message.MessageId).ToHashSet(StringComparer.Ordinal);
            for (var page = 0; page < AcademicHistoricalReference.MaximumHistoryPages &&
                characters < AcademicHistoricalReference.MaximumHistoryCharacters; page++)
            {
                token.ThrowIfCancellationRequested();
                var earlier = _archive.ReadAcademicNeighbors(accountId, history, cursor, 32, token)
                    .Where(message => message.ServerTimestampUtc < cursor.ServerTimestampUtc ||
                        message.ServerTimestampUtc == cursor.ServerTimestampUtc &&
                        StringComparer.Ordinal.Compare(message.MessageId, cursor.MessageId) < 0)
                    .OrderBy(message => message.ServerTimestampUtc).ThenBy(message => message.MessageId, StringComparer.Ordinal).ToArray();
                if (earlier.Length == 0) break;
                foreach (var message in earlier)
                {
                    characters += AcademicNoticeContextSelector.PlainText(message).Length;
                    if (seen.Add(message.MessageId)) result.Add(message);
                }
                cursor = earlier[0];
                if (earlier.Length < 32) break;
            }
        }
        return result.Where(message => message.Conversation is null ||
            message.Conversation.Kind == ConversationKind.Group && message.Conversation.AccountId == accountId).ToArray();
    }

    internal IReadOnlyList<AcademicNotice> SelectAcademicContext(string accountId, CanonicalMessage anchor,
        string groupName, IReadOnlyList<CanonicalMessage> candidates, DateTimeOffset start, DateTimeOffset end,
        int availableCharacters, CancellationToken token, AcademicContextWindow? window = null)
    {
        var scope = new QueryScope([anchor.GroupId], start, end, allowContext: true);
        return AcademicReplyContext.Select(anchor, groupName, candidates, scope, _archive, availableCharacters, Check, window);

        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (!string.Equals(_archive.BoundAccountId, accountId, StringComparison.Ordinal) ||
                anchor.Conversation is { } conversation &&
                (conversation.Kind != ConversationKind.Group || conversation.AccountId != accountId))
                throw new OperationCanceledException("The academic account changed during reply resolution.", token);
        }
    }

    internal static IEnumerable<string> AcademicReplyIds(CanonicalMessage message) =>
        message.Elements.Where(element => element.Kind == MessageElementKind.ReplyReference)
            .Select(element => element.Attributes.GetValueOrDefault("message_id"))
            .OfType<string>().Distinct(StringComparer.Ordinal);
}

internal sealed class AcademicPreviewVolumeException : InvalidOperationException;
