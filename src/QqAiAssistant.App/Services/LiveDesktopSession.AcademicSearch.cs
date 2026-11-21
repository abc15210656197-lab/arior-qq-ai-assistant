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
    private const int AcademicSearchMaximumQueries = 12;
    private const int AcademicSearchRowsPerQuery = 32;
    private const int AcademicSearchMaximumHits = 16;
    private const int AcademicSearchMaximumCharacters = 16_000;

    internal AcademicContextSearchResult SearchAcademicContext(string account, CanonicalMessage anchor,
        IReadOnlyList<AcademicDrawerGroup> allowedGroups, IReadOnlySet<string> communityGroupIds,
        IReadOnlyList<string> queryTerms, DateTimeOffset authorizedStart, DateTimeOffset authorizedEnd,
        bool includeRelatedGroups, CancellationToken token, IReadOnlySet<string>? excludedMessageIds = null)
    {
        ArgumentNullException.ThrowIfNull(anchor);
        ArgumentNullException.ThrowIfNull(allowedGroups);
        ArgumentNullException.ThrowIfNull(communityGroupIds);
        ArgumentNullException.ThrowIfNull(queryTerms);
        token.ThrowIfCancellationRequested();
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
        var allTerms = queryTerms.Where(term => !string.IsNullOrWhiteSpace(term))
            .Select(term => term.Trim()).Where(term => term.Length <= 200 && !term.Any(char.IsControl))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var terms = allTerms.Take(4).ToArray();
        if (terms.Length == 0) return new([], false);
        var truncated = allTerms.Length > terms.Length;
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
        var related = includeRelatedGroups ? groups.Keys.Where(id => id != anchor.GroupId)
            .Order(StringComparer.Ordinal).Take(ConversationLimits.MaximumSelected).ToArray() : [];
        if (includeRelatedGroups && groups.Count - 1 > related.Length) truncated = true;
        var phases = related.Length == 0 ? new[] { new[] { anchor.GroupId } } : [new[] { anchor.GroupId }, related];
        var phaseBudget = AcademicSearchMaximumQueries / phases.Length;
        var hits = new List<AcademicContextSearchHit>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { anchor.MessageId };
        if (excludedMessageIds is not null) seen.UnionWith(excludedMessageIds);
        var characters = 0;

        foreach (var phase in phases)
        {
            var phaseQueries = 0;
            for (var index = 0; index < windows.Length; index++)
            {
                // Reserve at least the primary term for every older window. Rotate secondary
                // terms when the shared query budget cannot cover every term in every window.
                var allowance = Math.Min(terms.Length, (phaseBudget - phaseQueries) / (windows.Length - index));
                var secondary = terms.Skip(1).ToArray();
                var orderedTerms = secondary.Length == 0 ? terms : new[] { terms[0] }.Concat(
                    secondary.Skip(index % secondary.Length).Concat(secondary.Take(index % secondary.Length))).ToArray();
                if (allowance < terms.Length) truncated = true;
                var window = windows[index];
                var scope = new QueryScope(phase, window.Start, window.End, allowContext: true);
                foreach (var term in orderedTerms.Take(allowance))
                {
                    token.ThrowIfCancellationRequested();
                    if (!AccountMatches()) return new([], truncated);
                    phaseQueries++;
                    var found = _archive.SearchCandidates(scope, term, AcademicSearchRowsPerQuery, seen);
                    token.ThrowIfCancellationRequested();
                    if (!AccountMatches()) return new([], truncated);
                    if (found.Count == AcademicSearchRowsPerQuery) truncated = true;
                    foreach (var message in found.OrderByDescending(message => message.ServerTimestampUtc)
                        .ThenBy(message => message.MessageId, StringComparer.Ordinal))
                    {
                        token.ThrowIfCancellationRequested();
                        if (!IsGroupMessage(message) || !scope.Contains(message.GroupId, message.ServerTimestampUtc) ||
                            !groups.TryGetValue(message.GroupId, out var group) || seen.Contains(message.MessageId)) continue;
                        var text = AcademicNoticeContextSelector.PlainText(message);
                        if (string.IsNullOrWhiteSpace(text) || !text.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
                        seen.Add(message.MessageId);
                        if (text.Length > AcademicSearchMaximumCharacters - characters)
                        {
                            truncated = true;
                            continue;
                        }
                        if (hits.Count == AcademicSearchMaximumHits) return Finish(true);
                        var row = new AcademicArchiveMessageIndex(message.MessageId, message.GroupId,
                            message.ServerTimestampUtc, message.SenderId);
                        hits.Add(new(message, ToAcademicSource(row, group.Name) with
                            { IsCommunity = communityGroupIds.Contains(message.GroupId) }));
                        characters += text.Length;
                        if (hits.Count == AcademicSearchMaximumHits || characters == AcademicSearchMaximumCharacters)
                            return Finish(true);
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
