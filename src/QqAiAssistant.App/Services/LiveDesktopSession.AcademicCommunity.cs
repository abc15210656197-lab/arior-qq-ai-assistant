using System.IO;
using System.Text.Json;
using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Services;

public sealed partial class LiveDesktopSession
{
    internal IReadOnlyList<AcademicNotice> ReadCommunityAcademicNotices(string account,
        IReadOnlyList<AcademicDrawerGroup> groups, DateTimeOffset fromUtc, DateTimeOffset toUtc,
        DateTimeOffset authorizedContextStartUtc, CancellationToken token, out int skippedGroups)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(authorizedContextStartUtc, fromUtc);
        return ReadCommunityAcademicRows(account, groups, fromUtc, toUtc, authorizedContextStartUtc, null, token, out skippedGroups);
    }

    internal IReadOnlyList<AcademicNotice> ReadCommunityAcademicMessages(string account,
        IReadOnlyList<AcademicDrawerGroup> groups, DateTimeOffset fromUtc, DateTimeOffset toUtc,
        CancellationToken token, out int skippedGroups, DateTimeOffset? authorizedFromUtc = null,
        Func<AcademicSource, bool>? readStandaloneImages = null) =>
        ReadCommunityAcademicRows(account, groups, fromUtc, toUtc, null, authorizedFromUtc, token, out skippedGroups, readStandaloneImages);

    private IReadOnlyList<AcademicNotice> ReadCommunityAcademicRows(string account,
        IReadOnlyList<AcademicDrawerGroup> groups, DateTimeOffset fromUtc, DateTimeOffset toUtc,
        DateTimeOffset? selectedContextStart, DateTimeOffset? authorizedFromUtc, CancellationToken token, out int skippedGroups,
        Func<AcademicSource, bool>? readStandaloneImages = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(toUtc, fromUtc);
        token.ThrowIfCancellationRequested();
        var targets = groups.DistinctBy(group => group.Id, StringComparer.Ordinal).ToArray();
        skippedGroups = 0;
        var results = new List<AcademicNotice>();
        foreach (var group in targets)
        {
            token.ThrowIfCancellationRequested();
            if (group.Id.StartsWith("qqdm:", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(group.Name) || group.Name.Length > 256 || group.Name.Any(char.IsControl))
            {
                skippedGroups++;
                continue;
            }

            if (!string.Equals(_archive.BoundAccountId, account, StringComparison.Ordinal))
            {
                skippedGroups = targets.Length;
                return [];
            }

            IReadOnlyCollection<CanonicalMessage> messages;
            IReadOnlyDictionary<string, IReadOnlyList<string>>? replies = null;
            try
            {
                var scope = new QueryScope([group.Id], fromUtc, toUtc, allowContext: true);
                var scoped = selectedContextStart is null
                    ? ReadRawCommunityWindow(group.Id, fromUtc, toUtc, token)
                    : _archive.ReadFullScope(scope, token);
                messages = scoped.Where(message => message.Conversation is null ||
                        message.Conversation is { Kind: ConversationKind.Group } conversation && conversation.AccountId == account)
                    .ToArray();
                if (selectedContextStart is null)
                {
                    var groupMessages = messages.ToDictionary(message => message.MessageId, StringComparer.Ordinal);
                    replies = ScopedReplyEvidence.Resolve(groupMessages, scope, _archive, token.ThrowIfCancellationRequested);
                    if (authorizedFromUtc is { } authorizationFloor && authorizationFloor < fromUtc)
                    {
                        var older = new QueryScope([group.Id], authorizationFloor, fromUtc, allowContext: true);
                        replies = ReadOlderCanonicalReplyTargets(account, messages, older, groupMessages, replies, token);
                        messages = groupMessages.Values;
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                InvalidOperationException or ArgumentException or JsonException)
            {
                skippedGroups++;
                continue;
            }

            foreach (var message in messages)
            {
                token.ThrowIfCancellationRequested();
                var original = AcademicNoticeContextSelector.PlainText(message);
                var row = new AcademicArchiveMessageIndex(message.MessageId, message.GroupId,
                    message.ServerTimestampUtc, message.SenderId);
                var source = ToAcademicSource(row, group.Name) with { IsCommunity = true };
                if (string.IsNullOrWhiteSpace(original) && (readStandaloneImages is null ||
                    !message.Elements.Any(element => element.Kind == MessageElementKind.Image) || !readStandaloneImages(source))) continue;
                // Short answers and native replies need their question even without a historical-reference phrase.
                var needsContext = selectedContextStart is not null && (original.Length <= 160 ||
                    AcademicHistoricalReference.NeedsLookup(original) ||
                    AcademicNoticeMaterialReader.RefersToSeparateMaterial(original) ||
                    message.Elements.Any(element => element.Kind == MessageElementKind.ReplyReference));
                // Same per-request ceiling as official reading. The batch then keeps what fits its combined limit
                // (AcademicCommunityReadBatch.MaximumCombinedCharacters), as for the chronological transcript.
                var context = needsContext
                    ? SelectAcademicContext(account, message, group.Name,
                        ReadAcademicContextCandidates(account, message, selectedContextStart!.Value, toUtc, token),
                        selectedContextStart.Value, toUtc, AcademicNoticeExtractor.MaximumBatchCharacters, token) : [];
                results.Add(new(source, original, message.SenderDisplayName, Context: context.Count == 0 ? null : context)
                {
                    ArchiveReplyIds = replies?.GetValueOrDefault(message.MessageId) ?? [],
                    QqMentions = AcademicNoticeContextSelector.MentionsOf(message),
                    LinkedUrls = AcademicNoticeMaterialReader.ArchivedUrls(message),
                    IsMaterialOnlyMessage = AcademicNoticeMaterialReader.IsOnlyMaterial(message),
                    MediaReferences = AcademicNoticeContextSelector.MediaOf(message, source)
                });
            }
        }

        token.ThrowIfCancellationRequested();
        if (!string.Equals(_archive.BoundAccountId, account, StringComparison.Ordinal))
        {
            skippedGroups = targets.Length;
            return [];
        }
        return results.OrderBy(notice => notice.Source.SentAtUtc)
            .ThenBy(notice => notice.Source.MessageId, StringComparer.Ordinal).ToArray();
    }

    private IReadOnlyDictionary<string, IReadOnlyList<string>> ReadOlderCanonicalReplyTargets(string account,
        IReadOnlyCollection<CanonicalMessage> initialMessages, QueryScope olderScope,
        Dictionary<string, CanonicalMessage> messages, IReadOnlyDictionary<string, IReadOnlyList<string>> initialReplies,
        CancellationToken token)
    {
        var replies = new Dictionary<string, IReadOnlyList<string>>(initialReplies, StringComparer.Ordinal);
        var checkedTargets = new Dictionary<string, CanonicalMessage?>(StringComparer.Ordinal);
        foreach (var message in initialMessages)
        {
            foreach (var id in AcademicReplyIds(message))
            {
                token.ThrowIfCancellationRequested();
                if (!messages.TryGetValue(id, out var target) && !checkedTargets.TryGetValue(id, out target))
                {
                    target = id.Length is > 0 and <= 160 && !string.IsNullOrWhiteSpace(id) && !id.Any(char.IsControl)
                        ? _archive.ReadAcademicContextReply(account, olderScope, id) : null;
                    checkedTargets.Add(id, target);
                }
                if (target is null || target.Conversation != message.Conversation ||
                    target.GroupId != message.GroupId || !olderScope.Contains(target.GroupId, target.ServerTimestampUtc) ||
                    string.IsNullOrWhiteSpace(AcademicNoticeContextSelector.PlainText(target)))
                    continue;
                messages.TryAdd(id, target);
                replies[message.MessageId] = (replies.GetValueOrDefault(message.MessageId) ?? [])
                    .Append(id).Distinct(StringComparer.Ordinal).ToArray();
            }
        }
        return replies;
    }

    private IReadOnlyList<CanonicalMessage> ReadRawCommunityWindow(string groupId,
        DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken token)
    {
        var rows = new List<CanonicalMessage>();
        Read(fromUtc, toUtc);
        return rows;

        void Read(DateTimeOffset from, DateTimeOffset to)
        {
            try { rows.AddRange(_archive.ReadFullScope(new QueryScope([groupId], from, to), token)); }
            catch (FullScopeReadLimitException) when (to.UtcTicks - from.UtcTicks >= 2)
            {
                var middle = new DateTimeOffset(from.UtcTicks + (to.UtcTicks - from.UtcTicks) / 2, TimeSpan.Zero);
                Read(from, middle);
                Read(middle, to);
            }
        }
    }
}
