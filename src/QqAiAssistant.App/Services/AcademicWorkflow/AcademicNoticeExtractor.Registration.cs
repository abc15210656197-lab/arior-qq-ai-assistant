using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static RegistrationReply? ReadRegistrationReply(ReplyItem item, AcademicNotice notice,
        IReadOnlyDictionary<string, AcademicNotice>? context, string sourceAlias, AcademicItem? targetItem = null)
    {
        if (item.Change is not ("create" or "update") || item.Registration is not { ValueKind: JsonValueKind.Object } registration) return null;

        RegistrationReply? reply;
        try { reply = registration.Deserialize<RegistrationReply>(JsonOptions); }
        catch (JsonException) { return null; }
        if (reply is null || !IsText(reply.ActivityTitle, 160, multiline: true)) return null;
        var activity = UnwrapRegistrationHeading(reply.ActivityTitle);
        if (!IsText(activity, 160)) return null;
        var replyOriginal = context?.Values.Where(linked =>
            linked is { IsExplicitReplyContext: true, IsBackgroundOnlyContext: false, LinkedMaterial: null } &&
            linked.Source.GroupId == notice.Source.GroupId && linked.Source.SentAtUtc <= notice.Source.SentAtUtc &&
            AcademicHistoricalReference.IsPrimarySubject(linked.Text, activity) &&
            linked.Text.Contains("报名", StringComparison.Ordinal)).DistinctBy(linked => linked.Source.MessageId)
            .Take(2).ToArray() is [var original] ? original : null;
        var targetGrounded = item.Change == "update" && targetItem?.Value.Registration is { } savedRegistration &&
            (AcademicQuoteGrounding.IsEquivalent(activity, savedRegistration.ActivityTitle) ||
                AcademicWorkflowStore.IsCompatibleRegistrationActivityTitle(savedRegistration.ActivityTitle, activity));
        var grounded = targetGrounded || replyOriginal is not null || ContainsTopic(notice.Text, activity) ||
            ReadDisplayTitleCitations(item, sourceAlias, notice, context)?.Any(citation => context?.GetValueOrDefault(citation.Source) is
            { LinkedMaterial: not null, LinkedMaterialUnread: false } linked && linked.Source.GroupId == notice.Source.GroupId &&
            linked.LinkedMaterialAnchorId == notice.Source.MessageId &&
            ContainsTopic(citation.Quote, activity)) == true;
        return reply with { ActivityTitle = activity, ActivityTitleGrounded = grounded, ReplyOriginal = replyOriginal };
    }

    private static AcademicRegistration? ReadRegistration(RegistrationReply? reply, AcademicCandidate candidate,
        AcademicNotice notice, IReadOnlyDictionary<string, AcademicNotice>? context, DateOnly sentDay,
        List<AcademicScheduleProposal> review, AcademicEveningClock eveningClock, string? sourceAlias = null,
        AcademicRegistration? targetRegistration = null)
    {
        if (candidate.LearnedRelevance is not null || candidate.DateRole == AcademicDateRole.Start && candidate.Kind == AcademicItemKind.Task ||
            reply?.ActivityTitle is not { } activity) return null;
        var registration = new AcademicRegistration(activity);
        if (candidate.Kind != AcademicItemKind.Task) return reply.ActivityTitleGrounded ? registration : null;
        var isUpdate = candidate.Change == AcademicChange.Update;
        var proposals = reply.Sessions ?? [reply.Session];
        var sessions = proposals.Select(ReadSession).OfType<AcademicRegistrationSession>()
            .DistinctBy(session => (session.Title, session.Date, session.Time, session.EndTime, session.Location))
            .ToImmutableArray();
        if (sessions.IsEmpty) return registration;
        return reply.Sessions is null && sessions.Length == 1
            ? registration with { Session = sessions[0] } : registration with { Sessions = sessions };

        AcademicRegistrationSession? ReadSession(RegistrationSessionReply? proposed)
        {
            if (proposed is null || proposed.Date is null && proposed.DateQuote is null) return null;
            var source = proposed.ScheduleSource is { } alias && alias != sourceAlias ? context?.GetValueOrDefault(alias) : notice;
            string? reason = null;
            if (source is null)
            {
                source = notice;
                reason = "模型所指的场次来源无法核对，请参照报名通知确认。";
            }
            else if (source.IsBackgroundOnlyContext || source.IsHistoricalReferenceContext || source.LinkedMaterialUnread ||
                source.Source.GroupId != notice.Source.GroupId || source.LinkedMaterial is not null && !IsBoundLinkedMaterial(notice, source))
                return null;
            else if (!reply.ActivityTitleGrounded || source != notice && source != reply.ReplyOriginal && source.LinkedMaterial is null &&
                (!IsText(proposed.NoticeTopic, 80) || !ContainsTopic(notice.Text, proposed.NoticeTopic) ||
                    !ContainsTopic(source.Text, proposed.NoticeTopic)))
            {
                reason = "场次和报名通知是否属于同一活动仍需确认。";
            }
            var shortEvening = false;
            var verified = reason is null
                ? ReadRegistrationSession(proposed, activity, notice, source, context, sentDay, proposals, reply.ReplyOriginal,
                    out reason, out shortEvening, sourceAlias, targetRegistration, isUpdate)
                : null;
            if (verified is not null && shortEvening && eveningClock == AcademicEveningClock.Review)
            {
                var checkedSession = new AcademicScheduleProposal(true, verified.Title ?? activity, verified.Date, verified.Time,
                    verified.EndTime, verified.Location, verified.Evidence, "按设置复核简称时刻，请对照场次原文。")
                {
                    LocallyVerifiedSession = true, LocationEvidence = verified.LocationEvidence
                };
                if (!review.Any(existing => existing.Id == checkedSession.Id)) review.Add(checkedSession);
                return null;
            }
            if (verified is null && ReadRegistrationProposal(proposed, activity, source, reason!) is { } suggestion &&
                !review.Any(existing => existing.Id == suggestion.Id)) review.Add(suggestion);
            return verified;
        }
    }

    private static AcademicScheduleProposal? ReadRegistrationProposal(RegistrationSessionReply proposed, string activity,
        AcademicNotice source, string reason)
    {
        var title = UnwrapRegistrationHeading(string.IsNullOrWhiteSpace(proposed.Title) ? activity : proposed.Title);
        if (!IsText(title, 160)) return null;
        var date = DateOnly.TryParseExact(proposed.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var parsedDate) && parsedDate != default ? parsedDate : (DateOnly?)null;
        var time = ParseModelTime(proposed.Time, false);
        var end = ParseModelTime(proposed.EndTime, false);
        var location = IsText(proposed.Location, 200) ? proposed.Location : null;
        var excerpt = ReadRegistrationQuote(source.Text, proposed.ScheduleEvidence, 2400, multiline: true);
        var reviewReason = reason;
        if (excerpt is null)
        {
            if (string.IsNullOrWhiteSpace(source.Text)) return null;
            var anchor = ReadRegistrationQuote(source.Text, proposed.TitleQuote, 320, multiline: true) ??
                ReadRegistrationQuote(source.Text, proposed.Title, 160, multiline: true) ??
                ReadRegistrationQuote(source.Text, proposed.DateQuote, 48);
            var from = anchor is null ? 0 : source.Text.IndexOf(anchor, StringComparison.Ordinal);
            excerpt = source.Text.Substring(from, Math.Min(2400, source.Text.Length - from));
            reviewReason += "模型所引文字无法核对。";
        }
        if (date is null) reviewReason += "采用前请补充具体日期。";
        var unparsed = new[]
        {
            date is null && IsText(proposed.Date, 24) ? proposed.Date : null,
            time is null && IsText(proposed.Time, 24) ? proposed.Time : null,
            end is null && IsText(proposed.EndTime, 24) ? proposed.EndTime : null
        }.OfType<string>().ToArray();
        var unparsedTiming = unparsed.Length == 0 ? null : string.Join("、", unparsed);
        if (unparsedTiming is not null) reviewReason += $"模型填写的是「{unparsedTiming}」。";
        return new(true, title, date, time, end, location,
            new(source.Source, excerpt) { LinkedMaterial = source.LinkedMaterial }, reviewReason)
            { UnparsedModelTiming = unparsedTiming };
    }

    private static AcademicRegistrationSession? ReadRegistrationSession(RegistrationSessionReply proposed, string activity,
        AcademicNotice notice, AcademicNotice source,
        IReadOnlyDictionary<string, AcademicNotice>? context, DateOnly sentDay, RegistrationSessionReply?[] siblings,
        AcademicNotice? replyOriginal, out string reason, out bool shortEvening, string? sourceAlias = null,
        AcademicRegistration? targetRegistration = null, bool isUpdate = false)
    {
        shortEvening = false;
        reason = "模型给出的日期或时段无法与这场活动的原文逐项对应。";
        var quote = ReadRegistrationQuote(source.Text, proposed.ScheduleEvidence, 2400, multiline: true);
        if (proposed.Date is null || quote is null || ReadRegistrationQuote(quote, proposed.DateQuote, 48) is not { } dateQuote)
            return null;

        proposed = proposed with
        {
            ScheduleEvidence = quote,
            DateQuote = dateQuote,
            TimeQuote = ReadRegistrationQuote(quote, proposed.TimeQuote, 48),
            EndTimeQuote = ReadRegistrationQuote(quote, proposed.EndTimeQuote, 48)
        };
        var sessionTitle = ReadSessionTitle(proposed, activity, source, siblings, targetRegistration);
        if (sessionTitle is null)
        {
            reason = "模型给出的题名无法与这段时间所在的小节对应。";
            return null;
        }
        var topic = IsText(proposed.NoticeTopic, 80) && ContainsTopic(notice.Text, proposed.NoticeTopic) &&
            (ContainsTopic(source.Text, proposed.NoticeTopic) || source.LinkedMaterial is { } linked && ContainsTopic(linked.Title, proposed.NoticeTopic))
            ? proposed.NoticeTopic : activity;
        var sourceDay = DateOnly.FromDateTime(source.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        if (source.LinkedMaterial is null && source != notice && !ContainsTopic(quote, topic)) return null;
        ScheduleEvidence VerifyWithDay(string excerpt, DateOnly referenceDay)
        {
            if (source.LinkedMaterial is not null)
                return ReadLinkedMaterialSchedule(notice, source, topic, excerpt, AcademicItemKind.Event);
            var fullText = excerpt == quote ? source.Text : excerpt;
            if (isUpdate && Reschedule.IsMatch(excerpt))
            {
                var updatedSchedule = ReadSchedule(excerpt, fullText, AcademicItemKind.Event, AcademicChange.Update, referenceDay, topic);
                if (updatedSchedule.Date is not null) return updatedSchedule;
            }
            return ReadSchedule(excerpt, fullText, AcademicItemKind.Event, AcademicChange.Create, referenceDay, topic);
        }
        ScheduleEvidence ResolveSchedule(DateOnly referenceDay)
        {
            ScheduleEvidence VerifyExcerpt(string excerpt) => VerifyWithDay(excerpt, referenceDay);
            var listedIntervals = ReadListedIntervals(proposed, quote, VerifyExcerpt);
            if (listedIntervals is not null)
                return listedIntervals.FirstOrDefault(interval =>
                    proposed.Time is not null && proposed.EndTime is not null &&
                    UseInferredTime(proposed.Time, proposed.TimeQuote, interval.Time, interval.TimeSource) is not null &&
                    UseInferredTime(proposed.EndTime, proposed.EndTimeQuote, interval.EndTime, interval.EndTimeSource) is not null);
            var primary = VerifyExcerpt(quote);
            if (primary.Date is not null || primary.UnrepresentableRange is not null) return primary;
            // When schedule_evidence spans multiple lines with sibling dates (e.g. a Wednesday line above a Thursday line),
            // verify against the single line inside the already-grounded quote that carries the cited date and clocks.
            if (quote.IndexOf('\n') >= 0)
            {
                var matchingLines = quote.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(line => line.Contains(proposed.DateQuote!, StringComparison.Ordinal) &&
                        (proposed.TimeQuote is null || line.Contains(proposed.TimeQuote, StringComparison.Ordinal)) &&
                        (proposed.EndTimeQuote is null || line.Contains(proposed.EndTimeQuote, StringComparison.Ordinal)))
                    .Take(2).ToArray();
                if (matchingLines is [var singleLine])
                {
                    var lineListed = ReadListedIntervals(proposed, singleLine, VerifyExcerpt);
                    if (lineListed is not null)
                        return lineListed.FirstOrDefault(interval =>
                            proposed.Time is not null && proposed.EndTime is not null &&
                            UseInferredTime(proposed.Time, proposed.TimeQuote, interval.Time, interval.TimeSource) is not null &&
                            UseInferredTime(proposed.EndTime, proposed.EndTimeQuote, interval.EndTime, interval.EndTimeSource) is not null);
                    return VerifyExcerpt(singleLine);
                }
            }
            return primary;
        }
        var schedule = ResolveSchedule(sourceDay);
        var resolvedDate = UseInferredDate(proposed.Date, proposed.DateQuote, schedule);
        if (resolvedDate is null && source.LinkedMaterial is null && BareWeekdayQuote.IsMatch(proposed.DateQuote) &&
            FindUniqueAnchoredWeekStart(source.Text, sourceDay) is { } anchoredWeek && anchoredWeek > sourceDay)
        {
            var anchoredSchedule = ResolveSchedule(anchoredWeek);
            if (UseInferredDate(proposed.Date, proposed.DateQuote, anchoredSchedule) is { } anchoredDay &&
                anchoredDay >= anchoredWeek && anchoredDay <= anchoredWeek.AddDays(6))
            {
                schedule = anchoredSchedule;
                resolvedDate = anchoredDay;
            }
        }
        if (resolvedDate is not { } date || date < sentDay ||
            schedule.UnrepresentableRange is not null ||
            ScheduleDateTokens(quote).Any(match => MatchesDateQuote(proposed.DateQuote, match.Value, null) && IsTaskDeadline(quote, match)) ||
            IsDoubtfulScheduleQuote(quote, source.Text)) return null;


        var time = proposed.TimeQuote is not null && proposed.Time is not null
            ? UseInferredTime(proposed.Time, proposed.TimeQuote, schedule.Time, schedule.TimeSource) : null;
        var timingEvidence = new AcademicScheduleEvidence(source.Source, quote) { LinkedMaterial = source.LinkedMaterial };
        if (time is null && schedule.Time is null && source == notice && sessionTitle == activity && replyOriginal is not null &&
            ReadReplyRegistrationStart(replyOriginal, activity, proposed, date, quote) is { } confirmedStart)
        {
            time = confirmedStart.Time;
            timingEvidence = confirmedStart.Evidence;
        }
        var endTime = time is not null && proposed.EndTimeQuote is not null && proposed.EndTime is not null
            ? UseInferredTime(proposed.EndTime, proposed.EndTimeQuote, schedule.EndTime, schedule.EndTimeSource) : null;
        var arrivalCutoffOnly = proposed.Time is null && proposed.TimeQuote is null &&
            schedule.EndTime is null && schedule.TimeSource is { } clockSource &&
            IsArrivalCutoffClock(quote, clockSource);
        if (time == AcademicClockTime.EndOfDay || time is null && (!arrivalCutoffOnly && schedule.HasTimeClue || proposed.Time is not null) ||
            proposed.EndTime is not null && (endTime is null || endTime <= time)) return null;

        var conflictTopic = sessionTitle == activity ? topic : sessionTitle;
        if (context?.Values.Any(other => other != source &&
            ConflictingLinkedSession(notice, source, other, conflictTopic, date, time, endTime)) == true)
        {
            reason = "关联资料给出了不同的场次时间。";
            return null;
        }
        var locationEvidence = ReadLocationEvidence(proposed.Location, proposed.LocationQuote, proposed.LocationSource,
            notice, context, source, quote, sourceAlias);
        var location = locationEvidence is null ? null : ReadRegistrationQuote(locationEvidence.Quote, proposed.Location, 200);
        if (proposed.Location is not null && location is null && proposed.LocationQuote is null && proposed.LocationSource is null)
        {
            reason = "模型给出的地点无法在这场活动的时间依据中核实。";
            return null;
        }
        shortEvening = time is not null && IsShortEvening(schedule.TimeSource);
        var wording = time is null && schedule.Wording is { } words && IsGroundedScheduleWording(words, quote) ? words : null;
        return new(date, time, endTime, location, wording, timingEvidence)
            {
                Title = sessionTitle, LocationEvidence = location is null ? null : locationEvidence,
                ConflictingSavedLocation = location is not null && locationEvidence is not null && IsText(proposed.ConflictingSavedLocation, 200)
                    ? proposed.ConflictingSavedLocation : null
            };
    }

    private static (TimeOnly Time, AcademicScheduleEvidence Evidence)? ReadReplyRegistrationStart(
        AcademicNotice original, string activity, RegistrationSessionReply proposed, DateOnly date, string quote)
    {
        // A reply saying "9 点开始" leaves the time of day implicit. The named original can
        // disambiguate that cited start if it agrees with the date, clock wording, and model value.
        if (proposed.TimeQuote is not { } clockQuote || proposed.EndTime is not null ||
            ScheduleDateTokens(quote) is not [var dateToken] || !EventStart.IsMatch(quote)) return null;
        var afterDate = SkipDateAnnotation(quote, dateToken.Index + dateToken.Length);
        var clock = TimeToken.Match(quote, afterDate);
        if (!IsAdjacent(quote, afterDate, clock) || clock.Value != clockQuote ||
            ReadClockNumber(clock, "hour") is < 1 or > 11 || ParseTime(clockQuote) is not null) return null;

        var originalDay = DateOnly.FromDateTime(original.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        var exact = ReadSchedule(activity, original.Text, AcademicItemKind.Event, AcademicChange.Create, originalDay, activity);
        if (exact.Date != date || exact.Time is not { } start || ParseModelTime(proposed.Time, false) != start ||
            exact.Evidence is not { } evidence || !ContainsTopic(evidence, activity) ||
            ScheduleDateTokens(evidence).Count(token => !IsTaskDeadline(evidence, token)) != 1 ||
            IsDoubtfulScheduleQuote(evidence, original.Text)) return null;

        var period = start.Hour < 12 ? "上午" : "下午";
        return ParseTime(period + clockQuote) == start ? (start, new(original.Source, evidence)) : null;
    }

    private static string? ReadSessionTitle(RegistrationSessionReply proposed, string activity, AcademicNotice source,
        RegistrationSessionReply?[] siblings, AcademicRegistration? targetRegistration = null)
    {
        var modelHeading = proposed.TitleQuote ?? proposed.Title;
        if (string.IsNullOrWhiteSpace(modelHeading)) return activity;
        if (!IsText(modelHeading, 320, multiline: true)) return null;
        var unwrappedHeading = UnwrapRegistrationHeading(modelHeading);
        var title = UnwrapRegistrationHeading(proposed.Title ?? modelHeading);
        if (!IsText(title, 160) || GenericTitle.IsMatch(title) || ContainsCitation(title) ||
            !IsGroundedSessionTitle(unwrappedHeading, title)) return null;
        if (AcademicQuoteGrounding.IsEquivalent(title, activity)) return title;
        // Identical schedule rows can occur under several headings. Locate the quoted row
        // inside its own section before accepting a title for that row.
        var heading = ReadRegistrationQuote(source.Text, modelHeading, 320, multiline: true);
        if (heading is null)
        {
            if (proposed.TitleQuote is null && source.LinkedMaterial is { } material && ContainsTopic(material.Title, modelHeading))
                return title;
            if (targetRegistration is not null && targetRegistration.GetSessions().Any(saved =>
                    saved.Title is not null && AcademicQuoteGrounding.IsEquivalent(saved.Title, title)))
                return title;
            return null;
        }
        var headings = siblings.OfType<RegistrationSessionReply>().Where(s => s.ScheduleSource == proposed.ScheduleSource)
            .Select(s => ReadRegistrationQuote(source.Text, s.TitleQuote ?? s.Title, 320, multiline: true)).OfType<string>()
            .Where(h => h != heading && !AcademicQuoteGrounding.IsEquivalent(h, activity)).Distinct(StringComparer.Ordinal).ToArray();
        var standalone = LastSectionHeading(source.Text, heading, 0, source.Text.Length) >= 0;
        var quote = proposed.ScheduleEvidence!;
        for (var row = source.Text.IndexOf(quote, StringComparison.Ordinal); row >= 0;
            row = source.Text.IndexOf(quote, row + quote.Length, StringComparison.Ordinal))
        {
            var dateAt = row + quote.IndexOf(proposed.DateQuote!, StringComparison.Ordinal);
            var at = standalone ? LastSectionHeading(source.Text, heading, 0, dateAt)
                : source.Text.AsSpan(0, dateAt).LastIndexOf(heading.AsSpan(), StringComparison.Ordinal);
            if (at < 0 && !quote.Contains(heading, StringComparison.Ordinal)) continue;
            if (at < 0) at = standalone ? LastSectionHeading(source.Text, heading, row, row + quote.Length)
                : row + quote.IndexOf(heading, StringComparison.Ordinal);
            if (at < 0 || headings.Any(other => LastSectionHeading(source.Text, other, at + heading.Length, row + quote.Length) >= 0)) continue;
            return title;
        }
        return null;
    }

    private static readonly Regex SessionHeadingPrefix = Pattern(
        @"^(?:[（(]\s*[一二三四五六七八九十百0-9]+\s*[）)]|[一二三四五六七八九十]+[、.．]|[0-9]+[、.．)）]|[①-⑳])\s*");
    private static readonly Regex SessionSlotQualifierSuffix = Pattern(
        @"^[\s·•\-—–:：/／]*(?:[（(]\s*)?(?:(?:周|星期|礼拜)[一二三四五六日天](?:上午|中午|下午|晚间|晚上|早|午|晚)?场?|(?:上午|中午|下午|晚间|晚上|早|午|晚)场|第[一二三四五六七八九十0-9]+(?:场|批|组|班)|[0-9]{1,2}月[0-9]{1,2}[日号]场?)(?:\s*[）)])?$");
    private static readonly Regex BareWeekdayQuote = Pattern(@"^(?:周|星期|礼拜)[一二三四五六日天]$");
    private static readonly Regex NextWeekAnnotation = Pattern(
        @"^\s*[（(]\s*下(?:周|星期|礼拜)(?<day>[一二三四五六日天])\s*[）)]");
    private static readonly Regex NextWeekBeforeDate = Pattern(
        @"下(?:周|星期|礼拜)(?<day>[一二三四五六日天])\s*[（(]\s*$");
    private static readonly Regex ArrivalCutoffAfterClock = Pattern(@"^\s*(?:之前|以前|前)");

    private static bool IsGroundedSessionTitle(string unwrappedModelHeading, string title)
    {
        if (AcademicQuoteGrounding.IsEquivalent(unwrappedModelHeading, title)) return true;
        var baseHeading = SessionHeadingPrefix.Replace(unwrappedModelHeading, "").Trim();
        if (baseHeading.Length < 2) return false;
        if (AcademicQuoteGrounding.IsEquivalent(baseHeading, title)) return true;
        if (title.StartsWith(baseHeading, StringComparison.Ordinal))
        {
            var suffix = title[baseHeading.Length..];
            return suffix.Length > 0 && SessionSlotQualifierSuffix.IsMatch(suffix);
        }
        return false;
    }

    private static DateOnly? FindUniqueAnchoredWeekStart(string text, DateOnly localDate)
    {
        DateOnly? anchoredMonday = null;
        foreach (Match match in DateToken.Matches(text))
        {
            if (!AbsoluteDate.IsMatch(match.Value) || ParseDate(match.Value, localDate) is not { } parsed) continue;
            char? annotatedDay = null;
            var afterStart = match.Index + match.Length;
            var after = NextWeekAnnotation.Match(text.Substring(afterStart, Math.Min(16, text.Length - afterStart)));
            if (after.Success)
                annotatedDay = after.Groups["day"].Value[0];
            else
            {
                var prefixStart = Math.Max(0, match.Index - 12);
                var before = NextWeekBeforeDate.Match(text.Substring(prefixStart, match.Index - prefixStart));
                if (before.Success) annotatedDay = before.Groups["day"].Value[0];
            }
            if (annotatedDay is null) continue;
            var expectedIndex = Math.Min(6, "一二三四五六日天".IndexOf(annotatedDay.Value));
            var parsedIndex = ((int)parsed.DayOfWeek + 6) % 7;
            if (expectedIndex != parsedIndex) continue;
            var monday = parsed.AddDays(-parsedIndex);
            if (anchoredMonday is not null && anchoredMonday != monday) return null;
            anchoredMonday = monday;
        }
        return anchoredMonday;
    }

    private static bool IsArrivalCutoffClock(string quote, string clockSource)
    {
        var found = false;
        for (var index = quote.IndexOf(clockSource, StringComparison.Ordinal); index >= 0;
            index = quote.IndexOf(clockSource, index + clockSource.Length, StringComparison.Ordinal))
        {
            found = true;
            if (!ArrivalCutoffAfterClock.IsMatch(quote.AsSpan(index + clockSource.Length)))
                return false;
        }
        return found;
    }

    private static string? ReadRegistrationQuote(string original, string? quote, int maximumLength, bool multiline = false)
    {
        var grounded = IsText(quote, maximumLength, multiline) ? AcademicQuoteGrounding.Find(original, quote, maximumLength) : null;
        return IsText(grounded, maximumLength, multiline) ? grounded : null;
    }

    private static readonly Regex RegistrationHeadingBreak = Pattern(@"[^\S\r\n]*[\r\n]+\s*");
    private static readonly Regex IntervalListSeparator = Pattern(@"^[\s、,，;/；／|或和及与]+$");

    private static string UnwrapRegistrationHeading(string source)
    {
        var trimmed = source.Trim();
        return RegistrationHeadingBreak.Replace(trimmed, m =>
            char.IsAsciiLetterOrDigit(trimmed[m.Index - 1]) && char.IsAsciiLetterOrDigit(trimmed[m.Index + m.Length]) ? " " : "");
    }

    private static int LastSectionHeading(string source, string heading, int from, int end)
    {
        var last = -1;
        while (from < end)
        {
            var at = source.IndexOf(heading, from, end - from, StringComparison.Ordinal);
            if (at < 0) break;
            var lineStart = at == 0 ? 0 : source.LastIndexOf('\n', at - 1) + 1;
            from = at + heading.Length;
            var lineEnd = source.IndexOf('\n', from);
            if (lineEnd < 0) lineEnd = source.Length;
            if (source.AsSpan(lineStart, at - lineStart).Trim().IsEmpty &&
                source.AsSpan(from, lineEnd - from).Trim().IsEmpty) last = at;
        }
        return last;
    }

    private static ScheduleEvidence[]? ReadListedIntervals(RegistrationSessionReply proposed, string quote,
        Func<string, ScheduleEvidence> verify)
    {
        var dates = ScheduleDateTokens(quote);
        var clocks = TimeToken.Matches(quote);
        if (dates.Length != 1 || dates[0].Value != proposed.DateQuote || clocks.Count < 4 ||
            clocks.Count % 2 != 0 || dates[0].Index > clocks[0].Index) return null;
        var firstEnd = clocks[1].Index + clocks[1].Length;
        var first = verify(quote[..firstEnd]);
        if (first.Date is null || first.UnrepresentableRange is not null) return null;
        // One adjacent date can qualify a whole list, e.g. “明晚8:00-8:30、9:00-9:30”.
        // The separator check below prevents carrying that period into another instruction.
        var implicitPeriod = IsClockImmediatelyAfterDate(quote, dates[0], clocks[0])
            ? ImplicitPeriodOfDate(dates[0].Value) : null;
        var result = new List<ScheduleEvidence>();
        for (var i = 0; i < clocks.Count; i += 2)
        {
            var start = clocks[i];
            var end = clocks[i + 1];
            if (!TimeRange.IsMatch(Separator(start, end)) ||
                i > 0 && !IntervalListSeparator.IsMatch(Separator(clocks[i - 1], start))) return null;
            var from = ParseTimeWithImplicitPeriod(start.Value, implicitPeriod);
            var to = ParseRangeEnd(start.Value, end.Value, implicitPeriod);
            if (from is null || to is null || to <= from ||
                i == 0 && (first.Time != from || first.EndTime != to)) return null;
            result.Add(first with { Time = from, TimeSource = start.Value, EndTime = to, EndTimeSource = end.Value, Evidence = quote });
        }
        return result.ToArray();

        ReadOnlySpan<char> Separator(Match left, Match right) =>
            quote.AsSpan(left.Index + left.Length, right.Index - left.Index - left.Length);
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
        var candidates = source.ToList();
        var registrationIndices = new List<int>();
        for (var i = 0; i < candidates.Count; i++)
        {
            if (candidates[i].Kind == AcademicItemKind.Task && candidates[i].Registration is not null)
                registrationIndices.Add(i);
        }
        if (registrationIndices.Count == 0) return candidates.ToArray();

        var remove = new HashSet<int>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (candidate.Kind != AcademicItemKind.Event || candidate.Change != AcademicChange.Create) continue;

            // 1. Drop an already-confirmed duplicate event covered by a sibling registration session.
            if (!candidate.NeedsReview && candidate.ScheduleProposals is not { IsDefaultOrEmpty: false } &&
                registrationIndices.Any(rIdx =>
                {
                    var other = candidates[rIdx];
                    var registration = other.Registration!;
                    return (candidate.Details is null || candidate.Details == other.Details) &&
                        (candidate.Audience is null || candidate.Audience == other.Audience) &&
                        (candidate.Course is null || candidate.Course == other.Course) &&
                        registration.GetSessions().Any(session => session.Date == candidate.Date && session.Time == candidate.Time &&
                            (candidate.EndTime is null || candidate.EndTime == session.EndTime) &&
                            (candidate.Location is null || candidate.Location == session.Location) &&
                            (candidate.ScheduleWording is null || candidate.ScheduleWording == session.ScheduleWording) &&
                            (NormalizeClarificationSubject(candidate.Title) == NormalizeClarificationSubject(session.Title ?? registration.ActivityTitle) ||
                                candidate.DisplayTitle is { } label && NormalizeClarificationSubject(label) ==
                                    NormalizeClarificationSubject(session.Title ?? registration.ActivityTitle)));
                }))
            {
                remove.Add(i);
                continue;
            }

            // 2. Fold a split tentative/review event from the SAME notice into its sibling registration task
            //    as a pending registration-session proposal so one notice never renders as two detached cards.
            var parentIndex = registrationIndices.FirstOrDefault(rIdx =>
                rIdx != i && MatchesSiblingRegistrationTopic(candidate, candidates[rIdx]));
            if (parentIndex >= 0 && MatchesSiblingRegistrationTopic(candidate, candidates[parentIndex]))
            {
                var parent = candidates[parentIndex];
                var folded = new List<AcademicScheduleProposal>();
                if (candidate.ScheduleProposals is { IsDefaultOrEmpty: false } existingProposals)
                {
                    foreach (var p in existingProposals)
                        folded.Add(p with { IsRegistrationSession = true });
                }
                else if (candidate.ScheduleEvidence is { } schedEv && (candidate.Date is not null || candidate.Time is not null))
                {
                    folded.Add(new AcademicScheduleProposal(
                        IsRegistrationSession: true,
                        Title: candidate.DisplayTitle ?? candidate.Title,
                        Date: candidate.Date,
                        Time: candidate.Time,
                        EndTime: candidate.EndTime,
                        Location: candidate.Location,
                        Evidence: schedEv,
                        Reason: candidate.ReviewReason ?? "活动场次时间仍需核对。")
                    {
                        DateRole = AcademicDateRole.Start,
                        LocationEvidence = candidate.LocationEvidence
                    });
                }

                if (folded.Count > 0)
                {
                    var merged = (parent.ScheduleProposals ?? ImmutableArray<AcademicScheduleProposal>.Empty)
                        .Concat(folded)
                        .DistinctBy(p => p.Id, StringComparer.Ordinal)
                        .ToImmutableArray();
                    candidates[parentIndex] = parent with { ScheduleProposals = merged };
                    remove.Add(i);
                }
            }
        }

        return candidates.Where((_, idx) => !remove.Contains(idx)).ToArray();
    }

    private static bool MatchesSiblingRegistrationTopic(AcademicCandidate eventCandidate, AcademicCandidate registrationTask)
    {
        var activity = NormalizeClarificationSubject(registrationTask.Registration?.ActivityTitle ?? "");
        var taskTitle = NormalizeClarificationSubject(registrationTask.DisplayTitle ?? registrationTask.Title);
        var eventTitle = NormalizeClarificationSubject(eventCandidate.DisplayTitle ?? eventCandidate.Title);
        var eventRawTitle = NormalizeClarificationSubject(eventCandidate.Title);
        if (eventTitle.Length < 3) return false;
        return SameOrContained(activity, eventTitle) || SameOrContained(activity, eventRawTitle) ||
            SameOrContained(taskTitle, eventTitle) || SameOrContained(taskTitle, eventRawTitle);

        static bool SameOrContained(string a, string b) =>
            a.Length >= 3 && b.Length >= 3 &&
            (string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ||
             a.Contains(b, StringComparison.OrdinalIgnoreCase) ||
             b.Contains(a, StringComparison.OrdinalIgnoreCase));
    }

    private sealed record RegistrationReply(string? ActivityTitle, RegistrationSessionReply? Session, RegistrationSessionReply?[]? Sessions)
    {
        public bool ActivityTitleGrounded { get; init; }
        public AcademicNotice? ReplyOriginal { get; init; }
    }

    private sealed record RegistrationSessionReply(string? Date, string? DateQuote, string? Time, string? TimeQuote,
        string? EndTime, string? EndTimeQuote, string? Location, string? ScheduleSource, string? ScheduleEvidence,
        string? Title, string? NoticeTopic, string? TitleQuote, string? LocationSource, string? LocationQuote, string? ConflictingSavedLocation = null);
}
