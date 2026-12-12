using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static readonly Regex ContextScheduleWords = Pattern(
        @"^(?:(?:(?:活动|考试|讲座|会议|上课|补课|提交|报名|缴费|作业)(?:开始|截止)?(?:时间|日期|时刻))|补充|时间|日期|时刻|截止|截至|不晚于|不迟于|最晚于|最晚在|最晚|最迟|截止至|截至到|定在|定于|安排在|将在|将于|暂定|次日|翌日|的|是|为|在|于|前|之前|以前|之内|内|开始|举行|举办|进行|结束|至|到|[\s：:，,。；;！!（）()~—–～-])*$");
    private static readonly Regex DateClue = Pattern(
        "今天|今日|今早|今晚|明天|明日|明早|明晚|后天|后晚|下周|本周|这周|周[一二三四五六日天]|星期[一二三四五六日天]|礼拜[一二三四五六日天]|月底|月初|[0-9]{1,2}月[0-9]{1,2}|[0-9]{1,2}[/-\u2010-\u2014\uFF0D][0-9]{1,2}|[0-9]{1,2}[日号]");
    private static readonly Regex BroadSchedulePeriod = Pattern(
        "(?:上上|下下|上|本|这|下)(?:周末|周|星期|礼拜)|周末|(?:上|本|这|下)个?月(?:初|中|底|末)?|月(?:初|中|底|末)");
    private static readonly Regex AffirmativeScheduleReply = Pattern(
        @"^(?:有(?:的(?:有的)?)?|是的|对的?|照常|(?:如期|照常|正常)(?:举行|举办|进行))[\s。！!，,～~]*$");
    private static readonly Regex OccurrenceQuestion = Pattern(
        @"(?:还有|还会有|会有|有没有|有)\s*(?:一场)?\s*$");
    private static readonly Regex OccurrenceQuestionEnding = Pattern(
        @"^(?:\s*活动)?\s*(?:吗|嘛|么|呢)?$");
    private static readonly Regex OccurrenceVerbEnding = Pattern(
        @"^(?:\s*活动)?\s*(?:还|会|照常|如期)*(?:举行|举办|开展|进行)\s*(?:吗|嘛|么|呢)?$");
    private static readonly Regex AlternativeQuestion = Pattern("还是|或者|或是|哪(?:天|个|场)|挪到|不(?:会|办|举行|举办)");

    private static bool HasUnverifiedSummaryTiming(string summary, string original, string? context, string? approximatePeriod,
        AcademicItem? referencedSavedItem = null, AcademicSavedItemComparison? referencedComparison = null, DateOnly localDate = default)
    {
        var preciseTokens = DateToken.Matches(summary).Concat(TimeToken.Matches(summary)).Select(match => match.Value);
        var broadTokens = BroadSchedulePeriod.Matches(DateToken.Replace(summary, "")).Select(match => match.Value);
        return preciseTokens.Any(token => AcademicQuoteGrounding.Find(original, token, 64) is null &&
                   (context is null || AcademicQuoteGrounding.Find(context, token, 64) is null) &&
                   !MatchesReferencedSavedTiming(token, referencedSavedItem, referencedComparison, localDate)) ||
            broadTokens.Any(token => !original.Contains(token, StringComparison.Ordinal) &&
                context?.Contains(token, StringComparison.Ordinal) != true &&
                approximatePeriod?.Contains(token, StringComparison.Ordinal) != true &&
                !MatchesReferencedSavedBroadTiming(token, referencedSavedItem, referencedComparison));
    }

    private static bool MatchesReferencedSavedTiming(string token, AcademicItem? savedItem,
        AcademicSavedItemComparison? comparison, DateOnly localDate)
    {
        if (savedItem is null && comparison is null) return false;
        if (savedItem is not null)
        {
            var value = savedItem.Value;
            foreach (var text in SavedItemTimingTexts(value))
                if (AcademicQuoteGrounding.Find(text, token, 64) is not null)
                    return true;
        }
        var anchorDay = localDate == default && savedItem?.Sources.FirstOrDefault() is { } firstSource
            ? DateOnly.FromDateTime(firstSource.SentAtUtc.ToOffset(BeijingOffset).DateTime)
            : localDate;
        if (anchorDay != default && AbsoluteDate.IsMatch(token) && ParseDate(token, anchorDay) is { } parsedDate)
        {
            if (savedItem is not null && SavedItemHasDate(savedItem, parsedDate)) return true;
            if (comparison is not null && (comparison.Date == parsedDate || comparison.Session?.Date == parsedDate ||
                    comparison.UserTimedSessions.Any(session => session.Date == parsedDate)))
                return true;
        }
        if (ParseTime(token, allowEndOfDay: true) is { } parsedTime)
        {
            if (savedItem is not null && SavedItemHasTime(savedItem, parsedTime)) return true;
            if (comparison is not null && (comparison.Time == parsedTime || comparison.EndTime == parsedTime ||
                    comparison.Session is { } session && (session.Time == parsedTime || session.EndTime == parsedTime) ||
                    comparison.UserTimedSessions.Any(s => s.Time == parsedTime || s.EndTime == parsedTime)))
                return true;
        }
        return false;
    }

    private static bool MatchesReferencedSavedBroadTiming(string token, AcademicItem? savedItem,
        AcademicSavedItemComparison? comparison)
    {
        if (savedItem is not null)
        {
            foreach (var text in SavedItemTimingTexts(savedItem.Value))
                if (text.Contains(token, StringComparison.Ordinal))
                    return true;
        }
        return comparison?.TimeWording?.Contains(token, StringComparison.Ordinal) == true;
    }

    private static IEnumerable<string> SavedItemTimingTexts(AcademicCandidate value)
    {
        if (!value.EvidenceUnverified && !string.IsNullOrWhiteSpace(value.Evidence)) yield return value.Evidence;
        if (value.ScheduleEvidence is { Quote.Length: > 0 } scheduleEvidence) yield return scheduleEvidence.Quote;
        if (!string.IsNullOrWhiteSpace(value.Details)) yield return value.Details;
        if (!string.IsNullOrWhiteSpace(value.ScheduleWording)) yield return value.ScheduleWording;
        if (value.Registration is { } registration)
        {
            foreach (var session in registration.GetSessions())
            {
                if (!string.IsNullOrWhiteSpace(session.Evidence.Quote)) yield return session.Evidence.Quote;
                if (!string.IsNullOrWhiteSpace(session.ScheduleWording)) yield return session.ScheduleWording;
            }
        }
    }

    private static bool SavedItemHasDate(AcademicItem item, DateOnly date)
    {
        var value = item.Value;
        if (value.Date == date) return true;
        if (value.DateOptions is { IsDefaultOrEmpty: false } options && options.Contains(date)) return true;
        if (value.LayeredText is { KeyDates.IsDefaultOrEmpty: false } layered &&
            layered.KeyDates.Any(entry => entry.Date == date)) return true;
        return item.GetRegistrationSessions().Any(session => session.Date == date);
    }

    private static bool SavedItemHasTime(AcademicItem item, TimeOnly time)
    {
        var value = item.Value;
        if (value.Time == time || value.EndTime == time) return true;
        return item.GetRegistrationSessions().Any(session => session.Time == time || session.EndTime == time);
    }

    private static ContextSchedule? ReadContextSchedule(ReplyItem item, AcademicNotice notice,
        IReadOnlyDictionary<string, AcademicNotice>? context, AcademicItemKind kind, DateOnly? existingDate,
        RegistrationReply? registration = null, string? replySubject = null)
    {
        if (context is null || FindScheduleContext(item, context) is not { } linked) return null;
        var quote = item.ScheduleEvidence!;
        var currentLocation = Ground(item.Location, item.Evidence, 200);
        var subject = linked.IsHistoricalReferenceContext ? HistoricalSubject(item) :
            linked.LinkedMaterial is not null ? registration?.ActivityTitle ?? replySubject ?? item.Title :
            linked.IsExplicitReplyContext && replySubject is not null ? replySubject : item.Title;
        if (replySubject is not null && linked.IsExplicitReplyContext && currentLocation is not null &&
            !linked.Text.Contains(currentLocation, StringComparison.Ordinal)) return null;
        // In a verified reply to a registration notice, the deadline clause can omit the activity's name.
        // Keep the reply's session time separate and only accept a uniquely identified cutoff in the original notice.
        var schedule = kind == AcademicItemKind.Task && item.DateRole == "deadline" && linked == registration?.ReplyOriginal &&
            ScheduleDateTokens(linked.Text).Where(token => IsTaskDeadline(linked.Text, token)).Take(2).ToArray() is [var cutoff] &&
            quote.Contains(cutoff.Value, StringComparison.Ordinal) && DeadlineStatement.IsMatch(quote)
            ? ReadSchedule(quote, quote, kind, AcademicChange.Create,
                DateOnly.FromDateTime(linked.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime))
            : ReadLinkedSchedule(notice, linked, subject, quote, kind, existingDate, currentLocation, item.Evidence,
                fromReply: replySubject is not null);
        if (schedule.Date is null || existingDate is not null && schedule.Date != existingDate) return null;
        var anchorDay = DateOnly.FromDateTime(notice.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        if (schedule.Date < anchorDay || existingDate is null &&
            UseInferredDate(item.Date, item.DateQuote, schedule) != schedule.Date) return null;
        if (schedule.UnrepresentableRange is not null)
            return new(schedule, new(linked.Source, schedule.Evidence ?? quote) { LinkedMaterial = linked.LinkedMaterial }, true);

        foreach (var other in context.Values)
        {
            if (ReferenceEquals(linked, other)) continue;
            if (replySubject is not null && currentLocation is not null && other.LinkedMaterial is not null &&
                !other.LinkedMaterialUnread && other.Source == linked.Source &&
                HasCompetingVenueSchedule(other.Text, currentLocation, schedule, anchorDay)) return null;
            if (linked.IsHistoricalReferenceContext && other.IsHistoricalReferenceContext)
            {
                var alternatives = HistoricalSchedules(notice, other, subject, kind, existingDate, currentLocation, item.Evidence);
                if (alternatives.Any(competing => competing.Time != schedule.Time || competing.EndTime != schedule.EndTime ||
                    currentLocation is null && item.Location is { Length: > 0 } location &&
                    competing.Evidence?.Contains(location, StringComparison.Ordinal) != true)) return null;
                continue;
            }
            var alternative = FindQuoteContext(subject, other.Text, 0).Clause.Trim();
            if (alternative.Length == 0) alternative = other.Text.Trim();
            if (!IsText(alternative, 2400, multiline: true)) continue;
            var competing = ReadLinkedSchedule(notice, other, subject, alternative, kind, existingDate, currentLocation,
                fromReply: replySubject is not null);
            if (competing.Date is not null && (competing.Date != schedule.Date ||
                competing.Time is not null && schedule.Time is not null && competing.Time != schedule.Time)) return null;
        }

        var time = UseInferredTime(item.Time, item.TimeQuote, schedule.Time, schedule.TimeSource);
        var endTime = time is null ? null : UseInferredTime(item.EndTime, item.EndTimeQuote, schedule.EndTime, schedule.EndTimeSource);
        var evidence = schedule.Evidence ?? quote;
        return new(schedule with { Time = time, EndTime = endTime },
            new(linked.Source, evidence) { LinkedMaterial = linked.LinkedMaterial },
            IsUncertainQuote(quote, linked.Text) || Uncertain.IsMatch(evidence) || time is null && schedule.HasTimeClue);
    }

    private static AcademicNotice? FindScheduleContext(ReplyItem item, IReadOnlyDictionary<string, AcademicNotice>? context) =>
        context is not null && item.ScheduleSource is { } id && context.TryGetValue(id, out var linked) &&
        !linked.IsBackgroundOnlyContext && !linked.LinkedMaterialUnread &&
        IsText(item.ScheduleEvidence, 2400, multiline: true) && linked.Text.Contains(item.ScheduleEvidence, StringComparison.Ordinal)
            ? linked : null;

    private static ScheduleEvidence ReadLinkedSchedule(AcademicNotice notice, AcademicNotice linked, string title,
        string quote, AcademicItemKind kind, DateOnly? existingDate, string? currentLocation = null, string? currentEvidence = null,
        bool fromReply = false)
    {
        if (linked.IsBackgroundOnlyContext) return default;
        if (linked.LinkedMaterial is not null)
            return ReadLinkedMaterialSchedule(notice, linked, title, quote, kind, fromReply, currentLocation);
        if (linked.IsHistoricalReferenceContext)
        {
            var choices = HistoricalSchedules(notice, linked, title, kind, existingDate, currentLocation, currentEvidence);
            // The model cannot select one of several equally plausible sessions by quoting just its clock.
            return choices is [var only] && only.Evidence?.Contains(quote, StringComparison.Ordinal) == true ? only : default;
        }
        if (linked.IsExpandedContext)
            return ReadExpandedSameGroupSchedule(notice, linked, title, quote, kind, existingDate, currentLocation);
        var samePublisher = notice.Source.PublisherKey is { Length: > 0 } publisher && publisher == linked.Source.PublisherKey;
        var separation = linked.Source.SentAtUtc - notice.Source.SentAtUtc;
        var closeContinuation = separation >= TimeSpan.Zero && separation <= TimeSpan.FromMinutes(2);
        var linkedTopic = linked.Source.GroupId == notice.Source.GroupId
            ? AcademicQuoteGrounding.Find(quote, title, 200) ?? title : title;
        var named = title.Length >= 4 && !GenericTitle.IsMatch(title) && !ProceduralTitle.IsMatch(title) &&
            ContainsTopic(quote, linkedTopic);
        var bare = IsTimingPhrase(linked.Text);
        if (!linked.IsExplicitReplyContext && (!samePublisher || separation.Duration() > TimeSpan.FromMinutes(15) ||
            !named && !closeContinuation) || !named && !bare)
            return default;

        var topicQuote = named ? linkedTopic : quote;
        var topic = FindQuoteContext(topicQuote, linked.Text, 0);
        var clause = topic.Clause;
        if (SeparateItem.IsMatch(clause) || PriorSchedule.IsMatch(clause) || Reschedule.IsMatch(clause) || Cancellation.IsMatch(clause))
            return default;
        var localDate = DateOnly.FromDateTime(linked.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        var schedule = ReadSchedule(topicQuote, linked.Text, kind, AcademicChange.Create, localDate);
        if (schedule.Date is not null)
            return !named || HasConnectedTopicTiming(schedule.Evidence ?? topicQuote, topicQuote, schedule) ? schedule : default;
        if (existingDate is null) return default;

        var timing = named ? IncludeLabeledScheduleLines(topic, linked.Text).Clause : quote;
        var clock = TimeToken.Matches(timing);
        if (clock.Count != 1 || DateToken.IsMatch(timing) || kind == AcademicItemKind.Task &&
            !DeadlinePrefix.IsMatch(timing.AsSpan(0, clock[0].Index)) && !DeadlineSuffix.IsMatch(timing.AsSpan(clock[0].Index + clock[0].Length)))
            return default;
        schedule = new(existingDate, null, ParseTime(clock[0].Value), clock[0].Value, null, null, timing.Trim(), true);
        return !named || HasConnectedTopicTiming(timing, topicQuote, schedule) ? schedule : default;
    }

    private static bool HasConnectedTopicTiming(string evidence, string title, ScheduleEvidence schedule)
    {
        var topic = evidence.IndexOf(title, StringComparison.Ordinal);
        if (topic < 0) return false;
        var start = topic;
        var end = topic + title.Length;
        foreach (var token in new[] { schedule.DateSource, schedule.TimeSource, schedule.EndTimeSource })
        {
            if (token is null) continue;
            var offset = evidence.IndexOf(token, StringComparison.Ordinal);
            if (offset < 0) return false;
            start = Math.Min(start, offset);
            end = Math.Max(end, offset + token.Length);
        }
        return IsTimingPhrase(evidence[start..end].Remove(topic - start, title.Length));
    }

    private static bool IsTimingPhrase(string text) => ContextScheduleWords.IsMatch(
        DayPeriod.Replace(DateToken.Replace(TimeToken.Replace(text, " "), " "), " "));

    private static bool ContainsTopic(string quote, string title)
    {
        var index = quote.IndexOf(title, StringComparison.Ordinal);
        if (index < 0) return false;
        var end = index + title.Length;
        return !(index > 0 && char.IsAsciiLetterOrDigit(title[0]) && char.IsAsciiLetterOrDigit(quote[index - 1])) &&
            !(end < quote.Length && char.IsAsciiLetterOrDigit(title[^1]) && char.IsAsciiLetterOrDigit(quote[end]));
    }

    private readonly record struct ContextSchedule(ScheduleEvidence Schedule, AcademicScheduleEvidence Evidence, bool NeedsReview);
}
