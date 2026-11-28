using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    private static readonly Regex VenueEventEdition = new(
        @"第[0-9一二三四五六七八九十百两]+(?:期|场|次|届)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static bool IsAutomaticVenueEvent(AcademicItem item) =>
        !item.IsManual && !item.IsCompleted && !item.IsAdopted && item.Disposition is null && !item.MarkedUnrelated && item.Timetable is null &&
        item.Value.Kind == AcademicItemKind.Event && (item.Value.Change is AcademicChange.Create or AcademicChange.Update) &&
        item.Value.UnrepresentableRange is null && item.Value.DateOptions is null &&
        (item.Value.DateRole is null or AcademicDateRole.Unspecified or AcademicDateRole.Start) &&
        item.Value.Location is { Length: > 0 } location && item.Value.Evidence.Contains(location, StringComparison.Ordinal);

    private static bool TryReadVenueCorrection(AcademicItem item, out AcademicSource source, out DateOnly date)
    {
        source = null!;
        date = default;
        if (!IsAutomaticVenueEvent(item) || item.Sources.Count != 1 ||
            item.Sources[0] is not { IsCommunity: false, PublisherKey: not null } publisher ||
            AcademicNoticeExtractor.ReadConfirmedVenueChangeDate(item.Value.Evidence, item.Value.Location!, publisher.SentAtUtc) is not { } resolved ||
            item.Value.Date is { } savedDate && savedDate != resolved)
            return false;
        source = publisher;
        date = resolved;
        return true;
    }

    private static bool SameVenueEvent(AcademicItem previous, AcademicItem notice, AcademicSource publisher, DateOnly date)
    {
        if (!IsAutomaticVenueEvent(previous) || previous.Status != AcademicItemStatus.Active ||
            previous.Value.Date != date || previous.Value.Time is null ||
            !previous.Sources.Any(source => !source.IsCommunity && source.GroupId == publisher.GroupId &&
                source.PublisherKey == publisher.PublisherKey))
            return false;
        var subject = VenueSubject(previous.Value.Title);
        return subject.Length >= 4 && subject == VenueSubject(notice.Value.Title) &&
            Normalize(previous.Value.Course) == Normalize(notice.Value.Course) &&
            HasCompatibleEdition(previous.Value.Evidence, notice.Value.Evidence) &&
            Normalize(previous.Value.Evidence).Contains(subject, StringComparison.Ordinal) &&
            Normalize(notice.Value.Evidence).Contains(subject, StringComparison.Ordinal);
    }

    private static string VenueSubject(string title)
    {
        var subject = VenueEventEdition.Replace(Normalize(title), string.Empty);
        return subject.EndsWith("讲座", StringComparison.Ordinal) ? subject[..^2] : subject;
    }

    private static bool HasCompatibleEdition(string left, string right)
    {
        var leftEditions = VenueEventEdition.Matches(Normalize(left)).Select(match => match.Value).Distinct().Take(2).ToArray();
        var rightEditions = VenueEventEdition.Matches(Normalize(right)).Select(match => match.Value).Distinct().Take(2).ToArray();
        return leftEditions.Length <= 1 && rightEditions.Length <= 1 &&
            (leftEditions.Length == 0 || rightEditions.Length == 0 || leftEditions[0] == rightEditions[0]);
    }

    private static bool HasEarlierVenueSource(AcademicItem entry, AcademicSource publisher) =>
        entry.Sources.Any(source => !source.IsCommunity && source.GroupId == publisher.GroupId &&
            source.PublisherKey == publisher.PublisherKey && source.SentAtUtc < publisher.SentAtUtc) &&
        entry.Sources.Where(source => !source.IsCommunity).All(source => source.SentAtUtc < publisher.SentAtUtc);

    private bool TryApplyVenueCorrection(List<AcademicItem> items, AcademicItem incoming, DateTimeOffset now)
    {
        if (!TryReadVenueCorrection(incoming, out var source, out var date) || IsCommunityOnly(incoming) ||
            incoming.Value.ReviewReasonOrigin == AcademicReviewReasonOrigin.Model ||
            incoming.Value.Time is not null || incoming.Value.EndTime is not null)
            return false;
        var matches = items.Where(item => SameVenueEvent(item, incoming, source, date)).Take(2).ToArray();
        if (matches is not [var previous] || !HasEarlierVenueSource(previous, source) ||
            HasUserVenueDecision(previous) || Normalize(previous.Value.Location) == Normalize(incoming.Value.Location))
            return false;

        var corrected = previous.Value with
        {
            Location = incoming.Value.Location, LocationEvidence = incoming.Value.LocationEvidence,
            Evidence = incoming.Value.Evidence, MemoryRelevance = null
        };
        items[items.IndexOf(previous)] = incoming.Value.HasLayeredModelOutput
            ? ApplyModelFollowUp(previous, corrected, incoming, source, now)
            : UpdateValue(previous, corrected, MergeSources(previous.Sources, incoming.Sources), now);
        return true;
    }

    private static bool TryAttachVenueReminder(List<AcademicItem> items, AcademicItem incoming)
    {
        if (!IsAutomaticVenueEvent(incoming) || incoming.Value.NeedsReview || incoming.Value.Change != AcademicChange.Create ||
            incoming.Value.Date is not { } date || incoming.Value.Time is not { } time ||
            incoming.Sources.Count != 1 || incoming.Sources[0] is not { IsCommunity: false, PublisherKey: not null } publisher)
            return false;
        var matches = items.Where(item => SameVenueEvent(item, incoming, publisher, date) &&
            item.Value.Time == time && (item.Value.EndTime is null || incoming.Value.EndTime is null || item.Value.EndTime == incoming.Value.EndTime) &&
            Normalize(item.Value.Location) == Normalize(incoming.Value.Location) &&
            item.Sources.Any(source => !source.IsCommunity && source.GroupId == publisher.GroupId &&
                source.PublisherKey == publisher.PublisherKey && source.SentAtUtc < publisher.SentAtUtc &&
                AcademicNoticeExtractor.ReadConfirmedVenueChangeDate(item.Value.Evidence, item.Value.Location!, source.SentAtUtc) == date))
            .Take(2).ToArray();
        if (matches is not [var corrected]) return false;

        // The current venue evidence remains attached to its publication time.
        items[items.IndexOf(corrected)] = corrected with { Sources = MergeSources(incoming.Sources, corrected.Sources) };
        return true;
    }

    private bool RepairSavedVenueDuplicates(List<AcademicItem> items, IReadOnlySet<string> authorizedGroups)
    {
        var changed = false;
        var eventsByDate = items.Where(item => item.Status == AcademicItemStatus.Active && item.Value.Date is not null &&
            IsAutomaticVenueEvent(item)).ToLookup(item => item.Value.Date);
        var corrections = items.Where(item => item.Status is AcademicItemStatus.Review or AcademicItemStatus.Dismissed).ToArray();
        foreach (var correction in corrections)
        {
            if (!TryReadVenueCorrection(correction, out var source, out var date) || !authorizedGroups.Contains(source.GroupId))
                continue;

            var matches = eventsByDate[date].Where(item => SameVenueEvent(item, correction, source, date) && items.Contains(item))
                .Take(3).ToArray();
            if (matches.Length != 2) continue;
            var updates = matches.Where(item => Normalize(item.Value.Location) == Normalize(correction.Value.Location) &&
                item.Sources.Any(notice => !notice.IsCommunity && notice.GroupId == source.GroupId &&
                    notice.PublisherKey == source.PublisherKey && notice.SentAtUtc > source.SentAtUtc)).ToArray();
            if (updates is not [var latest]) continue;
            var previous = matches[0] == latest ? matches[1] : matches[0];
            if (!HasEarlierVenueSource(previous, source) || Normalize(previous.Value.Location) == Normalize(latest.Value.Location) ||
                previous.Value.Time != latest.Value.Time || previous.Value.EndTime is { } priorEnd &&
                    latest.Value.EndTime is { } latestEnd && priorEnd != latestEnd ||
                items.Any(item => item.TargetItemId == latest.Id) || HasUserVenueDecision(correction) ||
                HasUserVenueDecision(previous) || HasUserVenueDecision(latest))
                continue;

            var merged = UpdateValue(previous, latest.Value with { EndTime = latest.Value.EndTime ?? previous.Value.EndTime },
                MergeSources(previous.Sources, MergeSources(correction.Sources, latest.Sources)), source.SentAtUtc);
            items[items.IndexOf(previous)] = merged;
            items.Remove(latest);
            changed = true;
        }
        return changed;
    }

    private bool HasUserVenueDecision(AcademicItem item) =>
        (_state.Feedback ?? []).Any(entry => entry.ItemId == item.Id) || ReadProfileKeptItemIds().Contains(item.Id);
}
