using System.Text.Json;
using QqAiAssistant.App.Services.Harness;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    // OCR can corroborate material sent as a visual, but cannot make an unsent source eligible for citation.
    private sealed class MediaReplyProofs(IReadOnlyList<HarnessImageAsset> images, bool verifyQuotes)
    {
        private readonly HashSet<string> _sent = images.Select(image => image.AcademicEvidenceAlias).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        private readonly Dictionary<AcademicNotice, AcademicNotice> _resolved = new(ReferenceEqualityComparer.Instance);

        internal async Task<AcademicNotice> ResolveAsync(AcademicNotice notice, string alias, string anchor, ReplyItem[] items,
            CancellationToken token)
        {
            if (notice.MediaProofs.Count == 0 || notice.LinkedMaterialUnread || notice.IsBackgroundOnlyContext || !_sent.Contains(alias))
                return notice;
            var current = Get(notice);
            var quotes = verifyQuotes ? QuotesFor(items, alias, anchor).Where(quote => IsText(quote, 2400, multiline: true))
                .OfType<string>().Distinct(StringComparer.Ordinal).ToArray() : [];
            var resolved = await AcademicMediaProof.ResolveAsync(notice.MediaProofs, current.Text, quotes, token).ConfigureAwait(false);
            if (resolved is null) return current;
            var updated = current with { Text = resolved };
            _resolved[notice] = updated;
            return updated;
        }

        internal async Task<IReadOnlyDictionary<string, AcademicNotice>?> ResolveContextAsync(
            IReadOnlyDictionary<string, AcademicNotice>? context, string anchor, ReplyItem[] items, CancellationToken token)
        {
            if (context is null) return null;
            Dictionary<string, AcademicNotice>? verified = null;
            foreach (var (alias, source) in context)
            {
                var updated = await ResolveAsync(source, alias, anchor, items, token).ConfigureAwait(false);
                if (ReferenceEquals(source, updated)) continue;
                verified ??= new(context, StringComparer.Ordinal);
                verified[alias] = updated;
            }
            return verified ?? context;
        }

        internal AcademicNotice Get(AcademicNotice notice) => _resolved.GetValueOrDefault(notice, notice);

        internal IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>> GetMaterials(
            IReadOnlyDictionary<string, IReadOnlyList<AcademicNotice>> materials) => _resolved.Count == 0 ? materials :
                materials.ToDictionary(entry => entry.Key, entry => (IReadOnlyList<AcademicNotice>)entry.Value.Select(Get).ToArray(),
                    StringComparer.Ordinal);
    }

    private static IEnumerable<string?> QuotesFor(ReplyItem[] items, string alias, string anchor)
    {
        foreach (var item in items)
        {
            if (item is null) continue;
            if (alias == anchor)
            {
                yield return item.Evidence;
                yield return item.Unrelated?.Quote;
                yield return item.LearnedRelevance?.Quote;
            }
            if ((item.ScheduleSource ?? anchor) == alias)
            {
                yield return item.ScheduleEvidence;
                yield return item.DateQuote;
                yield return item.TimeQuote;
                yield return item.EndTimeQuote;
            }
            if ((item.LocationSource ?? anchor) == alias) yield return item.LocationQuote;
            foreach (var title in (item.DisplayTitleSources ?? []).Take(4))
                if (title?.Source == alias) yield return title.Quote;
            foreach (var date in (DeserializeLayeredReply(item.CardText)?.KeyDates ?? []).Take(MaximumDateOptions))
                if (date?.SourceMessageId == alias) yield return date.Quote;
            foreach (var session in SessionsForMediaProof(item.Registration))
            {
                if ((session.ScheduleSource ?? anchor) == alias) yield return session.ScheduleEvidence ?? session.DateQuote;
                if ((session.LocationSource ?? session.ScheduleSource ?? anchor) == alias) yield return session.LocationQuote;
            }
        }
    }

    private static IEnumerable<RegistrationSessionReply> SessionsForMediaProof(JsonElement? registration)
    {
        if (registration is not { ValueKind: JsonValueKind.Object } payload) return [];
        try
        {
            var parsed = payload.Deserialize<RegistrationReply>(JsonOptions);
            return (parsed?.Sessions ?? [parsed?.Session]).OfType<RegistrationSessionReply>().Take(MaximumDateOptions);
        }
        catch (JsonException) { return []; }
    }
}
