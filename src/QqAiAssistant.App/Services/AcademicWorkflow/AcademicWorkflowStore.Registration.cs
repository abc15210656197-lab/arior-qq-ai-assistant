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
            var disposition = participate ? AcademicItemDisposition.Held : AcademicItemDisposition.Unrelated;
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
                ReadReturnDisposition = null,
                // Keep a prior manual placement. Unplaced items use the current verified source timing.
                CalendarPlacement = participate && previous == AcademicItemDisposition.Held ? CaptureCalendarPlacement(item) : null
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
            var previous = index < _state.Items.Length && _state.Items[index].Id == item.Id
                ? _state.Items[index] : _state.Items.FirstOrDefault(prior => prior.Id == item.Id);
            var current = ReconcileSessionSelections(previous, item, confirmed);
            if (current.SequenceEqual(confirmed)) continue;
            updated ??= next.Items.ToArray();
            updated[index] = item with { ConfirmedRegistrationSessionIds = current.IsEmpty ? null : current };
        }
        return updated is null ? next : next with { Items = updated };
    }

    private static ImmutableArray<string> ReconcileSessionSelections(AcademicItem? previous, AcademicItem item,
        ImmutableArray<string> confirmed)
    {
        if (item.Participation != AcademicParticipationDecision.Participating) return [];
        var sessions = item.GetRegistrationSessions();
        var valid = sessions.Select(item.RegistrationSessionId).ToHashSet(StringComparer.Ordinal);
        if (confirmed.All(valid.Contains)) return confirmed;
        var selected = confirmed.Where(valid.Contains).ToHashSet(StringComparer.Ordinal);
        if (previous?.Value.Registration is { } oldRegistration && item.Value.Registration is { } registration)
        {
            var old = previous.GetRegistrationSessions();
            int?[]? matched = null;
            for (var priorIndex = 0; priorIndex < old.Count; priorIndex++)
            {
                var prior = old[priorIndex];
                var priorId = previous.RegistrationSessionId(prior);
                if (!previous.IsRegistrationSessionSelected(prior) || !confirmed.Contains(priorId) || valid.Contains(priorId))
                    continue;
                // A corrected caption can keep a choice only if the same source identifies the exact same slot both ways.
                var replacements = sessions.Where(session => IsSessionTitleCorrection(prior, session, oldRegistration, registration)).Take(2).ToArray();
                if (replacements is [var replacement] &&
                    old.Count(session => IsSessionTitleCorrection(session, replacement, oldRegistration, registration)) == 1)
                {
                    selected.Add(item.RegistrationSessionId(replacement));
                    continue;
                }
                // A rescheduled slot whose user did not set a manual time follows its uniquely matched replacement.
                if (previous.UserTimeFor(priorId) is not null || !CompatibleRegistrationSubjects(oldRegistration, registration))
                    continue;
                matched ??= MatchRegistrationSessions(oldRegistration, registration);
                var mapped = Enumerable.Range(0, matched.Length).Where(idx => matched[idx] == priorIndex).Take(2).ToArray();
                if (mapped is [var replacementIndex])
                {
                    var rescheduled = sessions[replacementIndex];
                    var priorIdentity = prior.TitleIdentity(oldRegistration.ActivityTitle);
                    var rescheduledIdentity = rescheduled.TitleIdentity(registration.ActivityTitle);
                    if (priorIdentity == rescheduledIdentity &&
                        old.Count(session => session.TitleIdentity(oldRegistration.ActivityTitle) == priorIdentity) == 1 &&
                        sessions.Count(session => session.TitleIdentity(registration.ActivityTitle) == rescheduledIdentity) == 1)
                        selected.Add(item.RegistrationSessionId(rescheduled));
                }
            }
        }
        return sessions.Select(item.RegistrationSessionId).Where(selected.Contains).Distinct().ToImmutableArray();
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
                    ? next[index] : MergeRegistrationSession(prior[match], next[index], existing, incoming);
            else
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

    private static AcademicRegistrationSession MergeRegistrationSession(AcademicRegistrationSession old, AcademicRegistrationSession next,
        AcademicRegistration previous, AcademicRegistration incoming)
    {
        if (SessionSchedulesConflict(old, next)) return old;
        var time = old.Time ?? next.Time;
        var endTime = old.EndTime ?? next.EndTime;
        var wording = time is null ? old.ScheduleWording ?? next.ScheduleWording : null;
        var location = old.Location ?? next.Location;
        var hasNewTiming = time != old.Time || endTime != old.EndTime || wording != old.ScheduleWording;
        var hasNewLocation = old.Location is null && location is not null;
        if (old.Evidence.Source.GroupId != next.Evidence.Source.GroupId)
        {
            if (hasNewTiming && time == next.Time && endTime == next.EndTime && wording == next.ScheduleWording &&
                location == next.Location)
                return next;
            if (!hasNewTiming && hasNewLocation && next.LocationEvidence is not null)
                return old with { Location = location, LocationEvidence = next.LocationEvidence };
            return old;
        }
        var improvedTitle = IsSessionTitleCorrection(old, next, previous, incoming);
        return old with
        {
            Title = improvedTitle ? next.Title : old.Title ?? next.Title,
            Time = time,
            EndTime = endTime,
            ScheduleWording = wording,
            Location = location,
            LocationEvidence = location == old.Location
                ? old.LocationEvidence ?? (location == next.Location ? next.LocationEvidence : null)
                : next.LocationEvidence,
            Evidence = hasNewTiming || improvedTitle ? next.Evidence : old.Evidence
        };
    }

    private static bool CompatibleRegistrationSubjects(AcademicRegistration? left, AcademicRegistration? right)
    {
        if (left is null || right is null) return true;
        var a = Normalize(left.ActivityTitle);
        var b = Normalize(right.ActivityTitle);
        if (a == b) return true;
        return (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal)) &&
            left.GetSessions().Any(old => right.GetSessions().Any(next => SameVerifiedSlot(old, next)));
    }

    private static bool SameVerifiedSlot(AcademicRegistrationSession old, AcademicRegistrationSession next)
    {
        if (old.Date != next.Date || old.Time is null || old.Time != next.Time || old.EndTime != next.EndTime ||
            string.IsNullOrWhiteSpace(old.Location) || Normalize(old.Location) != Normalize(next.Location)) return false;
        var a = old.Evidence;
        var b = next.Evidence;
        if (a.Source.GroupId != b.Source.GroupId) return false;
        if (a.LinkedMaterial is { } first && b.LinkedMaterial is { } second)
            return first.Origin == second.Origin && first.Url == second.Url;
        return a.Source.MessageId == b.Source.MessageId;
    }

    private static bool IsSessionTitleCorrection(AcademicRegistrationSession old, AcademicRegistrationSession next,
        AcademicRegistration previous, AcademicRegistration candidate)
    {
        if (next.Title is null || !SameVerifiedSlot(old, next)) return false;
        var a = old.TitleIdentity(previous.ActivityTitle);
        var b = next.TitleIdentity(candidate.ActivityTitle);
        return a != b && b != Normalize(candidate.ActivityTitle) &&
            (a == Normalize(previous.ActivityTitle) || a.Length >= 4 && b.Contains(a, StringComparison.Ordinal));
    }

    internal static bool IsCompatibleRegistrationActivityTitle(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        var a = Normalize(left);
        var b = Normalize(right);
        return a == b || a.Length >= 4 && b.Length >= 4 &&
            (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal));
    }

    internal static bool HasRegistrationSessionScheduleConflict(AcademicRegistration? previous, AcademicRegistration? candidate) =>
        RegistrationSchedulesConflict(previous, candidate);

    internal static bool HasRegistrationSessionCompletion(AcademicRegistration? previous, AcademicRegistration? candidate)
    {
        if (previous is null || candidate is null || !CompatibleRegistrationSubjects(previous, candidate)) return false;
        var old = previous.GetSessions();
        var next = candidate.GetSessions();
        if (old.Count == 0 || next.Count == 0) return false;
        var matches = MatchRegistrationSessions(previous, candidate);
        for (var index = 0; index < next.Count; index++)
        {
            if (matches[index] is not { } prior) continue;
            var existing = old[prior];
            var incoming = next[index];
            if (SessionSchedulesConflict(existing, incoming)) continue;
            if (existing.Time is null && incoming.Time is not null ||
                existing.EndTime is null && incoming.EndTime is not null ||
                existing.Location is null && incoming.Location is not null)
                return true;
        }
        return false;
    }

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
        ModelReportsLocationConflict(old.Location, next.Location, next.ConflictingSavedLocation);

    private static int?[] MatchRegistrationSessions(AcademicRegistration previous, AcademicRegistration candidate)
    {
        var old = previous.GetSessions();
        var next = candidate.GetSessions();
        if (previous.Sessions is null && candidate.Sessions is null && old.Count == 1 && next.Count == 1) return [0];
        var matches = new int?[next.Count];
        var used = new HashSet<int>();
        var previousSubject = Normalize(previous.ActivityTitle);
        var candidateSubject = Normalize(candidate.ActivityTitle);
        bool SameRenamedSlot(AcademicRegistrationSession before, AcademicRegistrationSession after) =>
            IsSessionTitleCorrection(before, after, previous, candidate) || IsSessionTitleCorrection(after, before, candidate, previous) ||
            before.TitleIdentity(previous.ActivityTitle) == previousSubject && after.TitleIdentity(candidate.ActivityTitle) == candidateSubject &&
            SameVerifiedSlot(before, after);
        var renameTargets = old.Select(prior => Enumerable.Range(0, next.Count)
            .Where(index => SameRenamedSlot(prior, next[index])).Take(2).ToArray()).ToArray();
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
            var corrected = Enumerable.Range(0, old.Count)
                .Where(prior => renameTargets[prior] is [var only] && only == index).Take(2).ToArray();
            var found = exact is [var certain] ? certain : corrected is [var upgraded] ? upgraded : labels is [var named] &&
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
        if (registration.Sessions is { } sessions && (sessions.IsDefaultOrEmpty ||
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
        evidence is { Source: not null } && !string.IsNullOrWhiteSpace(evidence.Quote) && evidence.Quote.Length <= 2400 &&
        (evidence.LinkedMaterial is not { } material || material is { Url.Length: <= 4096, Title.Length: <= 240 } &&
            (material.Origin == AcademicMaterialOrigin.Web
                ? Uri.TryCreate(material.Url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0
                : Enum.IsDefined(material.Origin) && AcademicLinkedScheduleMaterial.IsQqMediaKey(material.Url)));

    private static IEnumerable<AcademicScheduleEvidence> CandidateScheduleEvidence(AcademicCandidate candidate)
    {
        if (candidate.SubjectEvidence is { } subject) yield return subject;
        if (candidate.ScheduleEvidence is { } own) yield return own;
        if (candidate.LocationEvidence is { } venue) yield return venue;
        foreach (var evidence in CardTextEvidence(candidate)) yield return evidence;
        foreach (var proposal in candidate.ScheduleProposals ?? [])
        {
            yield return proposal.Evidence;
            if (proposal.LocationEvidence is { } proposalVenue && proposalVenue != proposal.Evidence) yield return proposalVenue;
        }
        foreach (var session in candidate.Registration?.GetSessions() ?? [])
        {
            if (session?.Evidence is { } evidence) yield return evidence;
            if (session?.LocationEvidence is { } sessionVenue && sessionVenue != session.Evidence) yield return sessionVenue;
        }
    }

    private static IEnumerable<AcademicScheduleEvidence> CardTextEvidence(AcademicCandidate candidate)
    {
        if (candidate.LayeredTextEvidence is { } prose) yield return prose;
        if (candidate.LayeredText is { KeyDates.IsDefaultOrEmpty: false } text)
            foreach (var date in text.KeyDates) yield return date.Evidence;
    }

    private static AcademicCandidate MarkCommunityCardText(AcademicCandidate candidate) => candidate with
    {
        LayeredTextEvidence = candidate.LayeredTextEvidence is { } evidence ? CommunityCitation(evidence) : null,
        LayeredText = candidate.LayeredText is { KeyDates.IsDefaultOrEmpty: false } text
            ? text with { KeyDates = text.KeyDates.Select(date => date with { Evidence = CommunityCitation(date.Evidence) }).ToImmutableArray() }
            : candidate.LayeredText
    };

    private static AcademicScheduleEvidence CommunityCitation(AcademicScheduleEvidence evidence) =>
        evidence with { Source = evidence.Source with { IsCommunity = true } };

    private static AcademicRegistration? MarkCommunityRegistration(AcademicRegistration? registration)
    {
        static AcademicRegistrationSession CommunitySession(AcademicRegistrationSession session) => session with
        {
            Evidence = session.Evidence with { Source = session.Evidence.Source with { IsCommunity = true } },
            LocationEvidence = session.LocationEvidence is { } venue ? venue with { Source = venue.Source with { IsCommunity = true } } : null
        };
        return registration is null ? null : registration with
        {
            Session = registration.Session is { } legacy ? CommunitySession(legacy) : null,
            Sessions = registration.Sessions?.Select(CommunitySession).ToImmutableArray()
        };
    }

    private static AcademicItem ScopeRegistrationEvidence(AcademicItem item, IReadOnlySet<string>? groups)
    {
        if (groups is null) return item;
        item = ScopeCalendarCancellations(item, groups);
        item = ScopeUserScheduleUpdates(item, groups);
        if (item.ReadScheduleUpdate is { } update && (!groups.Contains(update.PreviousEvidence.Source.GroupId) ||
                !groups.Contains(update.CurrentEvidence.Source.GroupId))) item = item with { ReadScheduleUpdate = null };
        var value = ScopeFieldEvidence(ScopeScheduleProposals(item.Value, groups));
        if (value != item.Value) item = item with { Value = value };
        if (item.PreviousValues is { Count: > 0 } history)
            item = item with { PreviousValues = history.Where(revision => revision.FollowUp is not { } followUp ||
                    (followUp.Previous is null || groups.Contains(followUp.Previous.Source.GroupId)) && groups.Contains(followUp.Current.Source.GroupId))
                .Select(revision => revision with
                { Value = ScopeFieldEvidence(ScopeScheduleProposals(revision.Value, groups)) }).ToArray() };
        if (item.Value.Registration is not { } registration) return item;
        var session = registration.Session is { } legacy && groups.Contains(legacy.Evidence.Source.GroupId) ? legacy : null;
        var canonical = registration.GetSessions();
        if (session == registration.Session && canonical.All(leg => groups.Contains(leg.Evidence.Source.GroupId) &&
            (leg.LocationEvidence is not { } venue || groups.Contains(venue.Source.GroupId)))) return item;
        var visible = canonical.Where(leg => groups.Contains(leg.Evidence.Source.GroupId)).Select(ScopeVenue).ToImmutableArray();
        return item with { Value = item.Value with { Registration = registration with
        {
            Session = session is null || visible.IsDefaultOrEmpty ? null : ScopeVenue(session),
            Sessions = registration.Sessions is not null && !visible.IsDefaultOrEmpty ? visible : null
        } } };

        AcademicRegistrationSession ScopeVenue(AcademicRegistrationSession leg) =>
            leg.LocationEvidence is { } venue && !groups.Contains(venue.Source.GroupId)
                ? leg with { Location = null, LocationEvidence = null } : leg;

        AcademicCandidate ScopeFieldEvidence(AcademicCandidate candidate)
        {
            if (candidate.ScheduleEvidence is { } timing && !groups.Contains(timing.Source.GroupId))
                candidate = candidate with { Date = null, Time = null, EndTime = null, DateRole = null, DateOptions = null,
                    ScheduleWording = null, UnrepresentableRange = null, ScheduleEvidence = null };
            if (candidate.LocationEvidence is { } venue && !groups.Contains(venue.Source.GroupId))
                candidate = candidate with { Location = null, LocationEvidence = null };
            if (CardTextEvidence(candidate).Any(evidence => !groups.Contains(evidence.Source.GroupId)))
                candidate = candidate with { LayeredText = null, OriginalDetails = null, LayeredTextEvidence = null };
            return candidate;
        }
    }
}
