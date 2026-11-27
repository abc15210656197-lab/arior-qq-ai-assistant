using System.Collections.Immutable;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicWorkflowStore
{
    // Rereading the same source can enrich other fields, but it is not the user's acceptance of a new time.
    private static AcademicCandidate PreserveHistoricalUserTiming(AcademicItem item, AcademicCandidate proposed)
    {
        var saved = item.Value;
        if (item.UserTimeFor() is { } userTime && (item.UserSetPrimaryTime == true ||
                ChangesUserPlacement(item, proposed, userTime)))
            proposed = proposed with
            {
                Date = saved.Date, Time = saved.Time, EndTime = saved.EndTime, DateRole = saved.DateRole,
                DateOptions = saved.DateOptions, UnrepresentableRange = saved.UnrepresentableRange,
                UndatedTime = saved.UndatedTime, ScheduleWording = saved.ScheduleWording, ScheduleEvidence = saved.ScheduleEvidence
            };

        if (item.UserTimedSessionIds is not { IsDefaultOrEmpty: false } protectedIds ||
            saved.Registration is not { } oldRegistration || proposed.Registration == oldRegistration) return proposed;
        if (proposed.Registration is not { } registration) return proposed with { Registration = oldRegistration };
        var before = oldRegistration.GetSessions();
        var after = registration.GetSessions().ToArray();
        var matches = MatchRegistrationSessions(oldRegistration, registration);
        var changed = false;
        for (var index = 0; index < before.Count; index++)
        {
            var original = before[index];
            if (!protectedIds.Contains(item.RegistrationSessionId(original))) continue;
            var match = Array.IndexOf(matches, (int?)index);
            if (match < 0) return proposed with { Registration = oldRegistration };
            if (after[match] == original) continue;
            // The saved identity includes the clock, caption and venue. Keeping the same occurrence also
            // keeps its manual-time marker and the user's existing selection across a historical reread.
            after[match] = original;
            changed = true;
        }
        if (!changed) return proposed;
        return proposed with { Registration = registration.Sessions is null && after is [var single]
            ? registration with { Session = single }
            : registration with { Sessions = after.ToImmutableArray(), Session = oldRegistration.Session } };
    }

    private static bool ChangesUserPlacement(AcademicItem item, AcademicCandidate proposed, AcademicUserTime saved)
    {
        // A manually placed item can still recover a missing source clock if its actual calendar interval stays intact.
        var displayed = (item with { Disposition = AcademicItemDisposition.Held, Value = proposed }).GetCalendarItem()?.Value;
        return displayed is null || (displayed.Date, displayed.Time, displayed.EndTime) != (saved.Date, saved.Time, saved.EndTime);
    }
}
