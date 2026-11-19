using System.Collections.Immutable;
using System.Text.Json;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static RegistrationReply? ReadRegistrationReply(ReplyItem item, AcademicNotice notice,
        IReadOnlyDictionary<string, AcademicNotice>? context, string sourceAlias)
    {
        if (item.Change != "create" || item.Registration is not { ValueKind: JsonValueKind.Object } registration) return null;

        RegistrationReply? reply;
        try { reply = registration.Deserialize<RegistrationReply>(JsonOptions); }
        catch (JsonException) { return null; }
        if (reply is null || !IsDisplayTitle(reply.ActivityTitle) || GenericTitle.IsMatch(reply.ActivityTitle)) return null;
        var activity = reply.ActivityTitle;
        if (ContainsTopic(notice.Text, activity)) return reply;
        var titleCitations = ReadDisplayTitleCitations(item, sourceAlias, notice, context);
        return titleCitations?.Any(citation => context?.GetValueOrDefault(citation.Source) is
            { LinkedMaterial: not null, LinkedMaterialUnread: false } linked && linked.Source.GroupId == notice.Source.GroupId &&
            linked.LinkedMaterialAnchorId == notice.Source.MessageId &&
            ContainsTopic(citation.Quote, activity)) == true ? reply : null;
    }

    private static AcademicRegistration? ReadRegistration(RegistrationReply? reply, AcademicCandidate candidate,
        AcademicNotice notice, IReadOnlyDictionary<string, AcademicNotice>? context, DateOnly sentDay)
    {
        if (candidate.LearnedRelevance is not null || candidate.DateRole == AcademicDateRole.Start && candidate.Kind == AcademicItemKind.Task ||
            reply?.ActivityTitle is not { } activity) return null;
        var registration = new AcademicRegistration(activity);
        if (candidate.Kind != AcademicItemKind.Task) return registration;
        if (reply.Sessions is not null)
        {
            var sessions = reply.Sessions.Take(AcademicRegistration.MaximumSessions).Select(ReadSession)
                .OfType<AcademicRegistrationSession>()
                .DistinctBy(session => (session.Title, session.Date, session.Time, session.EndTime, session.Location))
                .ToImmutableArray();
            return sessions.IsEmpty ? registration : registration with { Sessions = sessions };
        }
        return registration with { Session = ReadSession(reply.Session) };

        AcademicRegistrationSession? ReadSession(RegistrationSessionReply? proposed)
        {
            if (proposed is null) return null;
            var source = proposed.ScheduleSource is { } alias ? context?.GetValueOrDefault(alias) : notice;
            return source is null ? null : ReadRegistrationSession(proposed, activity, candidate.Date, notice, source, context, sentDay);
        }
    }

    private static AcademicRegistrationSession? ReadRegistrationSession(RegistrationSessionReply proposed, string activity,
        DateOnly? deadlineDay, AcademicNotice notice, AcademicNotice source,
        IReadOnlyDictionary<string, AcademicNotice>? context, DateOnly sentDay)
    {
        if (!IsText(proposed.ScheduleEvidence, 1200, multiline: true) || !IsText(proposed.DateQuote, 24) ||
            proposed.Date is null || !source.Text.Contains(proposed.ScheduleEvidence, StringComparison.Ordinal) ||
            !proposed.ScheduleEvidence.Contains(proposed.DateQuote, StringComparison.Ordinal) ||
            source.IsBackgroundOnlyContext || source.IsHistoricalReferenceContext || source.LinkedMaterialUnread ||
            source.Source.GroupId != notice.Source.GroupId) return null;

        var quote = proposed.ScheduleEvidence;
        var sessionTitle = IsDisplayTitle(proposed.Title) && !GenericTitle.IsMatch(proposed.Title) &&
            (ContainsTopic(source.Text, proposed.Title) || source.LinkedMaterial is { } material && ContainsTopic(material.Title, proposed.Title))
            ? proposed.Title : activity;
        var topic = IsText(proposed.NoticeTopic, 80) && ContainsTopic(notice.Text, proposed.NoticeTopic) &&
            (ContainsTopic(source.Text, proposed.NoticeTopic) || source.LinkedMaterial is { } linked && ContainsTopic(linked.Title, proposed.NoticeTopic))
            ? proposed.NoticeTopic : activity;
        var sourceDay = DateOnly.FromDateTime(source.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        var schedule = source.LinkedMaterial is not null
            ? ReadLinkedMaterialSchedule(notice, source, topic, quote, AcademicItemKind.Event)
            : ContainsTopic(quote, topic) || source == notice
                ? ReadSchedule(quote, source.Text, AcademicItemKind.Event, AcademicChange.Create, sourceDay, topic)
                : default;
        if (UseInferredDate(proposed.Date, proposed.DateQuote, schedule) is not { } date || date < sentDay || date < deadlineDay ||
            schedule.UnrepresentableRange is not null ||
            ScheduleDateTokens(quote).Any(match => match.Value == proposed.DateQuote && IsTaskDeadline(quote, match)) ||
            IsDoubtfulScheduleQuote(quote, source.Text)) return null;

        var time = IsText(proposed.TimeQuote, 24) && proposed.Time is not null && quote.Contains(proposed.TimeQuote, StringComparison.Ordinal)
            ? UseInferredTime(proposed.Time, proposed.TimeQuote, schedule.Time, schedule.TimeSource) : null;
        var endTime = time is not null && IsText(proposed.EndTimeQuote, 24) && proposed.EndTime is not null &&
            quote.Contains(proposed.EndTimeQuote, StringComparison.Ordinal)
            ? UseInferredTime(proposed.EndTime, proposed.EndTimeQuote, schedule.EndTime, schedule.EndTimeSource) : null;
        if (time == AcademicClockTime.EndOfDay || time is null && (schedule.HasTimeClue || proposed.Time is not null) ||
            proposed.EndTime is not null && (endTime is null || endTime <= time)) return null;

        if (context?.Values.Any(other => other != source && ConflictingLinkedSession(notice, source, other, topic, date, time, endTime)) == true)
            return null;
        var wording = time is null && schedule.Wording is { } words && IsGroundedScheduleWording(words, quote) ? words : null;
        return new(date, time, endTime, Ground(proposed.Location, quote, 96), wording,
            new(source.Source, quote) { LinkedMaterial = source.LinkedMaterial }) { Title = sessionTitle };
    }

    private static bool ConflictingLinkedSession(AcademicNotice notice, AcademicNotice source, AcademicNotice other,
        string activity, DateOnly date, TimeOnly? time, TimeOnly? endTime)
    {
        if (other.LinkedMaterial is null || other.LinkedMaterialUnread) return false;
        // OCR is a transcription of the article's imagery. An explicit schedule in the
        // corresponding article text has priority over a conflicting OCR character.
        if (source.LinkedMaterial is { IsImage: false } && other.LinkedMaterial.IsImage && other.Source == source.Source) return false;
        var competing = ReadLinkedMaterialSchedule(notice, other, activity, other.Text, AcademicItemKind.Event);
        return competing.Date is { } otherDate && (date != otherDate ||
            time is not null && competing.Time is { } otherStart && time != otherStart ||
            endTime is not null && competing.EndTime is { } otherEnd && endTime != otherEnd);
    }

    private static AcademicCandidate[] RemoveRedundantRegistrationItems(IEnumerable<AcademicCandidate> source)
    {
        var candidates = source.ToArray();
        return candidates.Where(candidate => candidate.Kind != AcademicItemKind.Event || candidate.Change != AcademicChange.Create ||
            !candidates.Any(other => other.Kind == AcademicItemKind.Task && other.Registration is { } registration &&
                registration.GetSessions().Any(session => session.Date == candidate.Date && session.Time == candidate.Time &&
                    (NormalizeClarificationSubject(candidate.Title) == NormalizeClarificationSubject(session.Title ?? registration.ActivityTitle) ||
                        candidate.DisplayTitle is { } label && NormalizeClarificationSubject(label) ==
                            NormalizeClarificationSubject(session.Title ?? registration.ActivityTitle)))))
            .ToArray();
    }

    private sealed record RegistrationReply(string? ActivityTitle, RegistrationSessionReply? Session, RegistrationSessionReply?[]? Sessions);

    private sealed record RegistrationSessionReply(string? Date, string? DateQuote, string? Time, string? TimeQuote,
        string? EndTime, string? EndTimeQuote, string? Location, string? ScheduleSource, string? ScheduleEvidence,
        string? Title, string? NoticeTopic);
}
