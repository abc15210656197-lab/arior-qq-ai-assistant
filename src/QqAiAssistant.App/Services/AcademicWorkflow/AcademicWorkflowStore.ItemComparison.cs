using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private const int MaximumComparisonItemsPerNotice = 6;

    internal void AttachSavedItemComparisons(List<AcademicNotice> notices, IReadOnlySet<string> visibleAuthorizedGroups)
    {
        for (var index = 0; index < notices.Count; index++)
        {
            var notice = notices[index];
            if (notice.SavedItemsForComparison.Count != 0 || notice.AttachedMaterials.Any(IsSavedWebExcerpt))
                notices[index] = notice with { SavedItemsForComparison = [],
                    AttachedMaterials = notice.AttachedMaterials.Where(material => !IsSavedWebExcerpt(material)).ToArray() };
        }
        (AcademicSavedItemComparison Value, string[] SearchTerms, DateTimeOffset SentAt)[] pool;
        HashSet<string> authorized;
        lock (_sync)
        {
            if (!CanSendToCurrentRecipient) return;
            authorized = LearningGroups(_state);
            authorized.IntersectWith(visibleAuthorizedGroups);
            if (authorized.Count == 0 || notices.Count == 0) return;
            AttachReplyWebExcerpts(notices, authorized);
            // A merged item's chosen title and time can derive from any contributing source. Require
            // the whole current derivation to be in scope rather than sending a hidden group's words.
            pool = _state.Items.Where(item => IsSavedComparisonItem(item, authorized))
                .Select(item => (Value: ComparisonValue(item), SearchTerms: ComparisonSearchTerms(item.Value),
                    SentAt: item.Sources.Max(source => source.SentAtUtc)))
                .Where(row => row.Value is not null).Select(row => (row.Value!, row.SearchTerms, row.SentAt)).ToArray();
        }
        if (pool.Length == 0) return;

        var byTerm = pool.SelectMany((row, index) => row.SearchTerms.Select(term => (Term: term, Index: index)))
            .ToLookup(entry => entry.Term, entry => entry.Index, StringComparer.Ordinal);
        for (var index = 0; index < notices.Count; index++)
        {
            var notice = notices[index];
            if (!authorized.Contains(notice.Source.GroupId) || string.IsNullOrWhiteSpace(notice.Text)) continue;
            var scores = new Dictionary<int, int>();
            foreach (var term in ComparisonTerms(Normalize(notice.Text)).Distinct(StringComparer.Ordinal))
                foreach (var match in byTerm[term]) scores[match] = scores.GetValueOrDefault(match) + 1;
            var matched = scores.OrderByDescending(entry => entry.Value)
                .ThenBy(entry => (pool[entry.Key].SentAt - notice.Source.SentAtUtc).Duration())
                .Select(entry => pool[entry.Key].Value).Distinct().Take(MaximumComparisonItemsPerNotice).ToArray();
            if (matched.Length == 0)
            {
                // A publisher may paraphrase the entire title. A small recent fallback still gives
                // the model a chance to recognize it without sending the user's backlog.
                matched = pool.Where(entry => (entry.SentAt - notice.Source.SentAtUtc).Duration() <= TimeSpan.FromDays(3))
                    .OrderBy(entry => (entry.SentAt - notice.Source.SentAtUtc).Duration())
                    .Select(entry => entry.Value).Distinct().Take(2).ToArray();
            }
            notices[index] = notice with { SavedItemsForComparison = matched };
        }
    }

    private static bool IsSavedWebExcerpt(AcademicNotice material) =>
        material.IsExcerpt && material.LinkedMaterial is { Origin: AcademicMaterialOrigin.Web };

    private void AttachReplyWebExcerpts(List<AcademicNotice> notices, IReadOnlySet<string> authorized)
    {
        // Only an actual reply target or its resolved ancestor can reuse its archived web passages.
        // A match on title, room, time, group name or another post of the same URL is insufficient.
        var carriersByNotice = notices.Select((notice, index) => (Notice: notice, Index: index))
            .Where(row => row.Notice.ReadsWebLinks && authorized.Contains(row.Notice.Source.GroupId))
            .Select(row => (row.Index, Carriers: (row.Notice.Context ?? [])
                .Where(context => AcademicNoticeMaterialReader.IsBoundReplyWebSource(row.Notice, context))
                .Select(context => context.Source).ToArray()))
            .Where(row => row.Carriers.Length != 0).ToArray();
        if (carriersByNotice.Length == 0) return;

        var keys = carriersByNotice.SelectMany(row => row.Carriers).Select(Key).ToHashSet();
        var quotes = _state.Items.Where(item => !item.IsManual && item.Timetable is null &&
                item.Sources.Count > 0 && item.Sources.All(source => authorized.Contains(source.GroupId)))
            .SelectMany(item => CandidateScheduleEvidence(item.Value))
            .Where(evidence => evidence.LinkedMaterial is { Origin: AcademicMaterialOrigin.Web } && keys.Contains(Key(evidence.Source)))
            .Distinct().ToLookup(evidence => Key(evidence.Source));
        foreach (var (index, carriers) in carriersByNotice)
        {
            var notice = notices[index];
            var material = carriers.SelectMany(source => quotes[Key(source)].Select(evidence =>
                new AcademicNotice(source, evidence.Quote)
                {
                    LinkedMaterial = evidence.LinkedMaterial,
                    LinkedMaterialAnchorId = notice.Source.MessageId,
                    IsExcerpt = true
                })).ToArray();
            if (material.Length != 0)
                notices[index] = notice with { AttachedMaterials = notice.AttachedMaterials.Concat(material).ToArray() };
        }

        static (string Group, string Message, DateTimeOffset Sent) Key(AcademicSource source) =>
            (source.GroupId, source.MessageId, source.SentAtUtc);
    }

    private static AcademicSavedItemComparison? ComparisonValue(AcademicItem item)
    {
        var value = item.Value;
        var title = AcademicExtractionWire.CleanName(value.DisplayTitle ?? value.Title, 96);
        if (title is null) return null;
        var registration = value.Registration;
        var session = registration?.Session is { } original ? new AcademicSavedSessionComparison(original.Date, original.Time,
            original.EndTime, AcademicExtractionWire.CleanName(original.Location, 96)) : null;
        var scheduled = item.GetDisposition() == AcademicItemDisposition.Held
            ? item.GetRegistrationSessions().Where(item.IsRegistrationSessionSelected)
                .Select(slot => new AcademicSavedSessionComparison(slot.Date, slot.Time, slot.EndTime,
                    AcademicExtractionWire.CleanName(slot.Location, 96))
                    { Title = AcademicExtractionWire.CleanName(slot.Title ?? registration?.ActivityTitle, 160) }).ToArray()
            : [];
        return new(title, value.Kind, AcademicExtractionWire.CleanName(value.Course ?? value.GroupCourse, 64),
            AcademicExtractionWire.CleanName(value.Audience, 96), value.DateRole, value.Date, value.Time, value.EndTime,
            AcademicExtractionWire.CleanName(value.Location, 96), AcademicExtractionWire.CleanName(value.ScheduleWording, 40),
            AcademicExtractionWire.CleanName(registration?.ActivityTitle, 80), session,
            item.Sources.Any(source => !source.IsCommunity), item.IsCompleted)
            { ItemId = item.Id, ScheduledSessions = scheduled };
    }

    private static string[] ComparisonSearchTerms(AcademicCandidate value) =>
        new[] { value.Title, value.DisplayTitle, value.Registration?.ActivityTitle }.Select(Normalize)
            .SelectMany(ComparisonTerms).Distinct(StringComparer.Ordinal).ToArray();

    private static IEnumerable<string> ComparisonTerms(string text)
    {
        const int termLength = 4;
        for (var index = 0; index <= text.Length - termLength; index++) yield return text.Substring(index, termLength);
    }
}
