using QqAiAssistant.App.Presentation;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Platform.Windows.Storage;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services;

internal sealed record AcademicContextSearchHit(CanonicalMessage Message, AcademicSource Source);
internal sealed record AcademicContextSearchResult(IReadOnlyList<AcademicContextSearchHit> Hits, bool Truncated);

public sealed partial class LiveDesktopSession
{
    private const int AcademicSearchPageSize = 32;

    internal AcademicContextSearchResult SearchAcademicContext(string account, CanonicalMessage anchor,
        IReadOnlyList<AcademicDrawerGroup> allowedGroups, IReadOnlySet<string> communityGroupIds,
        IReadOnlyList<string> queryTerms, DateTimeOffset authorizedStart, DateTimeOffset authorizedEnd,
        bool includeRelatedGroups, CancellationToken token, IReadOnlySet<string>? excludedMessageIds = null, int maximumHits = 16)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        ArgumentNullException.ThrowIfNull(allowedGroups);
        ArgumentNullException.ThrowIfNull(communityGroupIds);
        ArgumentNullException.ThrowIfNull(queryTerms);
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumHits);
        if (authorizedStart == default || authorizedEnd == default || authorizedStart >= authorizedEnd)
            throw new ArgumentException("Academic search needs an explicit authorized time interval.");
        if (!AccountMatches() || !IsGroupMessage(anchor) || anchor.ServerTimestampUtc < authorizedStart ||
            anchor.ServerTimestampUtc >= authorizedEnd) return new([], false);

        // The caller supplies the currently visible, authorized directory. Group names are
        // labels only: neither a matching name nor a keyword creates another authorization.
        var groups = allowedGroups.Where(group => !string.IsNullOrWhiteSpace(group.Id) &&
                !group.Id.StartsWith("qqdm:", StringComparison.Ordinal) && group.Id.Length <= 160 &&
                !group.Id.Any(char.IsControl) && !string.IsNullOrWhiteSpace(group.Name) &&
                group.Name.Length <= 256 && !group.Name.Any(char.IsControl))
            .DistinctBy(group => group.Id, StringComparer.Ordinal).ToDictionary(group => group.Id, StringComparer.Ordinal);
        if (!groups.ContainsKey(anchor.GroupId)) return new([], false);
        var terms = queryTerms.Where(term => !string.IsNullOrWhiteSpace(term))
            .Select(term => term.Trim()).Where(term => term.Length <= AcademicLookupReply.MaximumTermLength && !term.Any(char.IsControl))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (terms.Length == 0) return new([], false);
        var truncated = false;
        var start = Later(authorizedStart, Before(anchor.ServerTimestampUtc, TimeSpan.FromDays(60)));
        var end = anchor.ServerTimestampUtc.AddTicks(1); // The anchor is inside the caller's exclusive end.
        var cuts = new[]
        {
            end,
            Later(start, Before(anchor.ServerTimestampUtc, TimeSpan.FromDays(1))),
            Later(start, Before(anchor.ServerTimestampUtc, TimeSpan.FromDays(14))),
            start
        }.Distinct().OrderDescending().ToArray();
        var windows = Enumerable.Range(0, cuts.Length - 1).Select(index => (Start: cuts[index + 1], End: cuts[index])).ToArray();
        var phases = new List<string[]> { new[] { anchor.GroupId } };
        if (includeRelatedGroups)
            phases.AddRange(groups.Keys.Where(id => id != anchor.GroupId).Order(StringComparer.Ordinal)
                .Chunk(ConversationLimits.MaximumSelected));
        var hits = new List<AcademicContextSearchHit>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { anchor.MessageId };
        if (excludedMessageIds is not null) seen.UnionWith(excludedMessageIds);
        var characters = 0;

        foreach (var phase in phases)
        {
            foreach (var window in windows)
            {
                var scope = new QueryScope(phase, window.Start, window.End, allowContext: true);
                foreach (var term in terms)
                {
                    // The archive also searches file names and other non-body elements. A rejected
                    // candidate advances only this term's cursor and may still match a later term.
                    CanonicalMessage? resumeAfter = null;
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!AccountMatches()) return new([], truncated);
                        var found = _archive.SearchRecentCandidates(scope, term, AcademicSearchPageSize, seen, resumeAfter);
                        token.ThrowIfCancellationRequested();
                        foreach (var message in found)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!IsGroupMessage(message) ||
                                !scope.Contains(message.GroupId, message.ServerTimestampUtc) ||
                                !groups.TryGetValue(message.GroupId, out var group)) continue;
                            var text = AcademicNoticeContextSelector.PlainText(message);
                            if (string.IsNullOrWhiteSpace(text) || !text.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
                            if (text.Length > AcademicNoticeExtractor.MaximumBatchCharacters - characters)
                            {
                                truncated = true;
                                continue;
                            }
                            if (!seen.Add(message.MessageId)) continue;
                            var row = new AcademicArchiveMessageIndex(message.MessageId, message.GroupId,
                                message.ServerTimestampUtc, message.SenderId);
                            hits.Add(new(message, ToAcademicSource(row, group.Name) with
                                { IsCommunity = communityGroupIds.Contains(message.GroupId) }));
                            characters += text.Length;
                            if (hits.Count == maximumHits || characters == AcademicNoticeExtractor.MaximumBatchCharacters)
                                return Finish(true);
                        }
                        if (found.Count < AcademicSearchPageSize) break;
                        resumeAfter = found[^1];
                    }
                }
            }
        }
        return Finish(truncated);

        bool AccountMatches() => !string.IsNullOrWhiteSpace(account) &&
            string.Equals(_archive.BoundAccountId, account, StringComparison.Ordinal);
        bool IsGroupMessage(CanonicalMessage message) => !message.GroupId.StartsWith("qqdm:", StringComparison.Ordinal) &&
            (message.Conversation is null || message.Conversation.Kind == ConversationKind.Group &&
                message.Conversation.AccountId == account);
        AcademicContextSearchResult Finish(bool limited)
        {
            token.ThrowIfCancellationRequested();
            return AccountMatches() ? new(hits.ToArray(), limited) : new([], limited);
        }
    }

    private static DateTimeOffset Later(DateTimeOffset first, DateTimeOffset second) => first >= second ? first : second;
    private static DateTimeOffset Before(DateTimeOffset instant, TimeSpan duration) =>
        instant.UtcTicks - DateTimeOffset.MinValue.UtcTicks < duration.Ticks ? DateTimeOffset.MinValue : instant - duration;
}
