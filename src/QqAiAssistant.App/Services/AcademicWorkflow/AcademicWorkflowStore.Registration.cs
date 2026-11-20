using System.Collections.Immutable;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    internal void SetParticipation(string itemId, bool participate, bool autoUnrelated = false)
    {
        lock (_sync)
        {
            var (items, index) = FindDispositionItem(itemId);
            var item = items[index];
            var decision = participate ? AcademicParticipationDecision.Participating : AcademicParticipationDecision.Declined;
            var disposition = participate ? AcademicItemDisposition.Held : AcademicItemDisposition.Read;
            if (item.Participation == decision && item.Disposition == disposition) return;
            var previous = item.GetDisposition(autoUnrelated);
            if (item.Value is not { Registration: not null, Change: AcademicChange.Create } ||
                item.Status is not (AcademicItemStatus.Active or AcademicItemStatus.Review) ||
                item.IsCompleted || item.Participation is not null ||
                previous is not (AcademicItemDisposition.Pending or AcademicItemDisposition.Held))
                throw new InvalidOperationException("这条活动的报名事项已变化，请刷新后再操作。");

            // Deciding on this event does not say whether the user wants future notices of this kind.
            items[index] = item with
            {
                Participation = decision,
                ConfirmedRegistrationSessionIds = null,
                Disposition = disposition,
                ReadReturnDisposition = participate ? null : previous,
                // Keep a prior manual placement. Unplaced items use the current verified source timing.
                CalendarPlacement = previous == AcademicItemDisposition.Held ? CaptureCalendarPlacement(item) : null
            };
            Persist(_state with { Items = items });
        }
    }

    internal void SetRegistrationSession(string itemId, AcademicRegistrationSession session, bool selected,
        IReadOnlySet<string>? availableGroups = null)
    {
        lock (_sync)
        {
            var (items, index) = FindDispositionItem(itemId);
            var item = items[index];
            if (item.Participation != AcademicParticipationDecision.Participating ||
                item.GetDisposition() != AcademicItemDisposition.Held ||
                item.Status is not (AcademicItemStatus.Active or AcademicItemStatus.Review) ||
                item.Value.Registration is not { } registration || item.Value.Change != AcademicChange.Create ||
                availableGroups is not null && !item.Sources.Any(source => availableGroups.Contains(source.GroupId)))
                throw new InvalidOperationException("这条报名事项已变化，请刷新后再选择场次。");

            var key = item.RegistrationSessionId(session);
            var current = item.GetRegistrationSessions().Where(candidate =>
                candidate.TitleIdentity(registration.ActivityTitle) == session.TitleIdentity(registration.ActivityTitle) &&
                item.RegistrationSessionId(candidate) == key).Take(2).ToArray();
            if (current is not [var occurrence] || availableGroups is not null && !availableGroups.Contains(occurrence.Evidence.Source.GroupId))
                throw new InvalidOperationException("这个场次的安排已变化，请核对后重新选择。");

            var confirmed = item.ConfirmedRegistrationSessionIds ?? [];
            if (confirmed.Contains(key, StringComparer.Ordinal) == selected) return;
            var updated = selected ? confirmed.Add(key) : confirmed.Remove(key);
            items[index] = item with { ConfirmedRegistrationSessionIds = updated.IsEmpty ? null : updated };
            Persist(_state with { Items = items });
        }
    }

    private AcademicWorkflowState PruneRegistrationSessionSelections(AcademicWorkflowState next)
    {
        if (ReferenceEquals(next.Items, _state.Items)) return next;
        AcademicItem[]? updated = null;
        for (var index = 0; index < next.Items.Length; index++)
        {
            var item = next.Items[index];
            if (item.ConfirmedRegistrationSessionIds is not { IsDefaultOrEmpty: false } confirmed ||
                index < _state.Items.Length && ReferenceEquals(item, _state.Items[index])) continue;
            var current = item.Participation == AcademicParticipationDecision.Participating
                ? item.GetRegistrationSessions().Select(item.RegistrationSessionId).Where(confirmed.Contains).Distinct().ToImmutableArray()
                : [];
            if (current.Length == confirmed.Length) continue;
            updated ??= next.Items.ToArray();
            updated[index] = item with { ConfirmedRegistrationSessionIds = current.IsEmpty ? null : current };
        }
        return updated is null ? next : next with { Items = updated };
    }

    private static AcademicRegistration? MergeRegistration(AcademicRegistration? existing, AcademicRegistration? incoming,
        bool replaceMatchingSchedule = false)
    {
        if (incoming is null || !CompatibleRegistrationSubjects(existing, incoming)) return existing;
        var prior = existing?.GetSessions();
        if (existing is null || prior is not { Count: > 0 }) return incoming;
        var next = incoming.GetSessions();
        if (next.Count == 0) return existing;
        var matches = MatchRegistrationSessions(existing, incoming);
        var merged = prior.ToList();
        for (var index = 0; index < next.Count; index++)
        {
            if (matches[index] is { } match)
                merged[match] = replaceMatchingSchedule && SessionSchedulesConflict(prior[match], next[index])
                    ? next[index] : MergeRegistrationSession(prior[match], next[index]);
            else if (merged.Count < AcademicRegistration.MaximumSessions)
                merged.Add(next[index]);
        }
        if (merged.SequenceEqual(prior)) return existing;
        return existing.Sessions is null && incoming.Sessions is null && merged is [var single]
            ? existing with { Session = single }
            : existing with
            {
                Sessions = merged.Select(session => session.Title is null ? session with { Title = existing.ActivityTitle } : session)
                    .ToImmutableArray()
            };
    }

    private static AcademicRegistrationSession MergeRegistrationSession(AcademicRegistrationSession old, AcademicRegistrationSession next)
    {
        if (SessionSchedulesConflict(old, next)) return old;
        var time = old.Time ?? next.Time;
        var endTime = old.EndTime ?? next.EndTime;
        var wording = time is null ? old.ScheduleWording ?? next.ScheduleWording : null;
        var location = !string.IsNullOrWhiteSpace(next.Location) &&
            (string.IsNullOrWhiteSpace(old.Location) || next.Location.Contains(old.Location, StringComparison.Ordinal))
                ? next.Location : old.Location;
        var hasNewTiming = time != old.Time || endTime != old.EndTime || wording != old.ScheduleWording;
        if (old.Evidence.Source.GroupId != next.Evidence.Source.GroupId)
            return hasNewTiming && time == next.Time && endTime == next.EndTime && wording == next.ScheduleWording &&
                location == next.Location ? next : old;
        return old with
        {
            Title = old.Title ?? next.Title,
            Time = time,
            EndTime = endTime,
            ScheduleWording = wording,
            Location = location,
            Evidence = hasNewTiming ? next.Evidence : old.Evidence
        };
    }

    private static bool CompatibleRegistrationSubjects(AcademicRegistration? left, AcademicRegistration? right) =>
        left is null || right is null || Normalize(left.ActivityTitle) == Normalize(right.ActivityTitle);

    private static bool RegistrationSchedulesConflict(AcademicRegistration? previous, AcademicRegistration? candidate)
    {
        if (previous is null || candidate is null) return false;
        var old = previous.GetSessions();
        var next = candidate.GetSessions();
        return MatchRegistrationSessions(previous, candidate).Select((match, index) => (match, index))
            .Any(pair => pair.match is { } prior && SessionSchedulesConflict(old[prior], next[pair.index]));
    }

    private static bool SessionSchedulesConflict(AcademicRegistrationSession old, AcademicRegistrationSession next) =>
        old.Date != next.Date || old.Time is { } start && next.Time is { } nextStart && start != nextStart ||
        old.EndTime is { } end && next.EndTime is { } nextEnd && end != nextEnd ||
        !RecheckLocationsCompatible(old.Location, next.Location);

    private static int?[] MatchRegistrationSessions(AcademicRegistration previous, AcademicRegistration candidate)
    {
        var old = previous.GetSessions();
        var next = candidate.GetSessions();
        if (previous.Sessions is null && candidate.Sessions is null && old.Count == 1 && next.Count == 1) return [0];
        var matches = new int?[next.Count];
        var used = new HashSet<int>();
        for (var index = 0; index < next.Count; index++)
        {
            var session = next[index];
            var title = session.TitleIdentity(candidate.ActivityTitle);
            var labels = Enumerable.Range(0, old.Count)
                .Where(prior => old[prior].Title is not null && session.Title is not null &&
                    old[prior].TitleIdentity(previous.ActivityTitle) == title).ToArray();
            var exact = labels.Where(prior => old[prior].MatchesLegacyOccurrence(session)).Take(2).ToArray();
            var legacy = Enumerable.Range(0, old.Count).Where(prior => (old[prior].Title is null || session.Title is null) &&
                old[prior].MatchesLegacyOccurrence(session) && next.Count(old[prior].MatchesLegacyOccurrence) == 1).Take(2).ToArray();
            var found = exact is [var certain] ? certain : labels is [var named] &&
                next.Count(other => other.TitleIdentity(candidate.ActivityTitle) == title) == 1 ? named :
                legacy is [var occurrence] ? occurrence : -1;
            if (found >= 0 && used.Add(found)) matches[index] = found;
        }
        return matches;
    }

    private static bool ValidRegistration(AcademicCandidate? value)
    {
        if (value is null) return false;
        if (value.Registration is not { } registration) return true;
        if (string.IsNullOrWhiteSpace(registration.ActivityTitle) || registration.ActivityTitle.Length > 160 ||
            registration.ActivityTitle.Any(char.IsControl)) return false;
        if (registration.Sessions is { } sessions && (sessions.IsDefaultOrEmpty || sessions.Length > AcademicRegistration.MaximumSessions ||
            sessions.Any(session => session is null || string.IsNullOrWhiteSpace(session.Title)) ||
            sessions.Select(session => (Title: session.TitleIdentity(registration.ActivityTitle), session.Date, session.Time,
                Location: Normalize(session.Location))).Distinct().Count() != sessions.Length)) return false;
        return (registration.Session is null || ValidRegistrationSession(registration.Session)) &&
            registration.GetSessions().All(ValidRegistrationSession) &&
            (value.Kind == AcademicItemKind.Task || registration.GetSessions().Count == 0);
    }

    private static bool ValidRegistrationSession(AcademicRegistrationSession session) =>
        (session.Title is null || session.Title is { Length: <= 160 } title && title.Any(char.IsLetterOrDigit) &&
            !title.Any(char.IsControl)) &&
            session.Date != default && session.Time != AcademicClockTime.EndOfDay &&
            (session.EndTime is not { } end || session.Time is { } start && end > start) &&
            session.Location is not { Length: > 200 } && IsScheduleEvidenceValid(session.Evidence) &&
            (session.ScheduleWording is null || session.Time is null &&
                AcademicNoticeExtractor.IsGroundedScheduleWording(session.ScheduleWording, session.Evidence.Quote));

    private static bool IsScheduleEvidenceValid(AcademicScheduleEvidence? evidence) =>
        evidence is { Source: not null } && !string.IsNullOrWhiteSpace(evidence.Quote) && evidence.Quote.Length <= 1600 &&
        (evidence.LinkedMaterial is not { } material || material is { Url.Length: <= 4096, Title.Length: <= 240 } &&
            Uri.TryCreate(material.Url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" &&
            uri.UserInfo.Length == 0);

    private static IEnumerable<AcademicScheduleEvidence> CandidateScheduleEvidence(AcademicCandidate candidate)
    {
        if (candidate.SubjectEvidence is { } subject) yield return subject;
        if (candidate.ScheduleEvidence is { } own) yield return own;
        foreach (var session in candidate.Registration?.GetSessions() ?? [])
            if (session?.Evidence is { } evidence) yield return evidence;
    }

    private static AcademicRegistration? MarkCommunityRegistration(AcademicRegistration? registration)
    {
        static AcademicRegistrationSession CommunitySession(AcademicRegistrationSession session) => session with
        { Evidence = session.Evidence with { Source = session.Evidence.Source with { IsCommunity = true } } };
        return registration is null ? null : registration with
        {
            Session = registration.Session is { } legacy ? CommunitySession(legacy) : null,
            Sessions = registration.Sessions?.Select(CommunitySession).ToImmutableArray()
        };
    }

    private static AcademicItem ScopeRegistrationEvidence(AcademicItem item, IReadOnlySet<string>? groups)
    {
        if (groups is null || item.Value.Registration is not { } registration) return item;
        var session = registration.Session is { } legacy && groups.Contains(legacy.Evidence.Source.GroupId) ? legacy : null;
        var canonical = registration.GetSessions();
        if (session == registration.Session && canonical.All(leg => groups.Contains(leg.Evidence.Source.GroupId))) return item;
        var visible = canonical.Where(leg => groups.Contains(leg.Evidence.Source.GroupId)).ToImmutableArray();
        return item with { Value = item.Value with { Registration = registration with
        {
            Session = visible.IsDefaultOrEmpty ? null : session,
            Sessions = registration.Sessions is not null && !visible.IsDefaultOrEmpty ? visible : null
        } } };
    }
}
