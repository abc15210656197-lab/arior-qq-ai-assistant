using System.Text.RegularExpressions;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    internal const string UngroundedDateReviewReason = "未能从原文核实这项安排的日期。";
    internal const string UngroundedUpdateReviewReason = "原文不足以核实具体变更内容或新的时间安排。";

    private static AcademicCandidate? ValidateCandidate(ReplyItem? item, AcademicNotice notice,
        IReadOnlyDictionary<string, AcademicNotice>? context, IReadOnlyDictionary<string, ExistingTarget>? targets,
        string sourceAlias, IReadOnlyDictionary<string, string> relevanceRules, AcademicAdvancedOptions? advanced = null)
    {
        advanced ??= AcademicAdvancedOptions.Default;
        if (ReadCalendarCancellation(item, notice, targets, community: false) is { } cancellation)
            return ReadLayeredModel(item!, cancellation, notice, context, sourceAlias);
        item = NormalizeSavedSessionUpdate(item, notice, targets);
        if (item is { SourceOnly: true })
            return ReadLayeredModel(item, ReadMaterialFollowUp(item, notice), notice, context, sourceAlias);
        if (item is null || !IsText(item.Title, 200) || !IsText(item.Evidence, 2400, multiline: true))
            throw Rejected(DiagnosticFailure.ExtractionItemText);
        var quote = FindMainQuote(notice, item.Evidence);
        if (!IsText(quote, 2400, multiline: true))
        {
            var proposal = ReadProposalForUnmatchedSourceQuote(item, notice);
            if (proposal is not null) proposal = ReadLayeredModel(item, proposal, notice, context, sourceAlias);
            if (proposal is null && item.Change is "update" or "cancel" && item.TargetItem is { } id &&
                targets?.ContainsKey(id) == true)
            {
                proposal = ParseUnverifiedCandidate(item, notice, context, targets, relevanceRules,
                    communityOnly: false, advanced, sourceAlias);
                proposal = proposal?.RequireReview(AnchorQuoteReviewReason(notice));
            }
            if (proposal is null) throw Rejected(DiagnosticFailure.ExtractionQuoteNotFound);
            // A bad quote for the main item does not invalidate independently cited registration sessions.
            if (proposal.Kind == AcademicItemKind.Task &&
                ReadRegistrationReply(item, notice, context, sourceAlias) is { ActivityTitleGrounded: true } signup)
            {
                var suggestions = new List<AcademicScheduleProposal>();
                var sentDay = DateOnly.FromDateTime(notice.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
                var confirmed = ReadRegistration(signup, proposal, notice, context, sentDay, suggestions, advanced.EveningClock, sourceAlias);
                proposal = proposal with
                {
                    Registration = confirmed,
                    DateRole = AcademicDateRole.Deadline,
                    ScheduleProposals = (proposal.ScheduleProposals ?? []).AddRange(suggestions) is { IsEmpty: false } schedules
                        ? schedules : null
                };
            }
            return proposal with { ExtractionClaim = OriginalClaim(item), PendingModelReason = ExtractionModelReason(item) };
        }

        string? linkedQuote = null;
        if (item.ScheduleSource is { } scheduleAlias && context?.GetValueOrDefault(scheduleAlias) is { } scheduleNotice &&
            scheduleNotice.Source.GroupId == notice.Source.GroupId && !scheduleNotice.IsBackgroundOnlyContext &&
            !scheduleNotice.LinkedMaterialUnread && IsText(item.ScheduleEvidence, 2400, multiline: true))
        {
            linkedQuote = AcademicQuoteGrounding.Find(scheduleNotice.Text, item.ScheduleEvidence, 2400) ??
                (scheduleNotice.IsImageText || scheduleNotice.LinkedMaterial is { IsImage: true }
                    ? AcademicQuoteGrounding.FindInRecognizedText(scheduleNotice.Text, item.ScheduleEvidence, 2400) : null);
            if (!IsText(linkedQuote, 2400, multiline: true)) linkedQuote = null;
        }

        var timingEvidence = linkedQuote ?? quote;
        item = item with
        {
            Evidence = quote,
            ScheduleEvidence = linkedQuote ?? item.ScheduleEvidence,
            DateQuote = RestoreTimingQuote(item.DateQuote, timingEvidence, 48),
            TimeQuote = RestoreTimingQuote(item.TimeQuote, timingEvidence, 48),
            EndTimeQuote = RestoreTimingQuote(item.EndTimeQuote, timingEvidence, 48)
        };
        var kind = item.Kind switch
        {
            "task" => AcademicItemKind.Task,
            "event" => AcademicItemKind.Event,
            "notice" => AcademicItemKind.Notice,
            _ => throw Rejected(DiagnosticFailure.ExtractionFieldValue)
        };
        var change = item.Change switch
        {
            "create" => AcademicChange.Create,
            "update" => AcademicChange.Update,
            "cancel" => AcademicChange.Cancel,
            _ => throw Rejected(DiagnosticFailure.ExtractionFieldValue)
        };
        if (item.DateRole is not (null or "unspecified" or "deadline" or "start"))
            throw Rejected(DiagnosticFailure.ExtractionFieldValue);
        var target = item.TargetItem is { } alias ? targets?.GetValueOrDefault(alias) : null;
        if (item.TargetItem is not null &&
            (target is null || change == AcademicChange.Create || target.Item.Value.Kind != kind))
            throw Rejected(DiagnosticFailure.ExtractionTargetItem);
        var localDate = DateOnly.FromDateTime(notice.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        var source = FindQuoteContext(quote, notice.Text, 0);
        var titleInNotice = AcademicQuoteGrounding.Find(quote, item.Title, 200) is not null;
        var titleCitations = ReadDisplayTitleCitations(item, sourceAlias, notice, context);
        var modelDisplayTitle = IsText(item.DisplayTitle, 180) ? item.DisplayTitle.Trim() : null;
        var occurrenceSubject = modelDisplayTitle ?? item.Title;
        var replySubject = kind == AcademicItemKind.Event && change == AcademicChange.Create
            ? ReadQuotedEventSubject(item, notice, context, titleCitations) : null;
        var approximatePeriod = kind == AcademicItemKind.Event && change == AcademicChange.Create
            ? ReadConfirmedOccurrencePeriod(notice, context, titleCitations, occurrenceSubject) : null;
        var sourcedTaskTitle = !titleInNotice && kind == AcademicItemKind.Task && change == AcademicChange.Create
            ? ReadSourcedTaskTitle(item.Title, quote, sourceAlias, titleCitations) : null;
        var sourcedNoticeTitle = !titleInNotice && kind == AcademicItemKind.Notice && change == AcademicChange.Create &&
            titleCitations is not null && IsDisplayTitle(item.Title) && !GenericTitle.IsMatch(item.Title);
        var titleGrounded = !MetadataTitle.IsMatch(item.Title) && (titleInNotice || sourcedTaskTitle is not null || sourcedNoticeTitle || replySubject is not null ||
            approximatePeriod is not null && item.Title == occurrenceSubject ||
            !GenericTitle.IsMatch(item.Title) && !ProceduralTitle.IsMatch(item.Title) && context is not null &&
                AcademicHistoricalReference.HasSubject(notice, HistoricalSubject(item), context.Values) ||
            target is not null && (target.Source is null
                ? !string.IsNullOrWhiteSpace(target.Item.Value.Evidence)
                : target.Source.Text.Contains(item.Title, StringComparison.Ordinal) ||
                  target.Item.Value.Evidence is { Length: > 0 } oldQuote && target.Source.Text.Contains(oldQuote, StringComparison.Ordinal)));
        var registration = ReadRegistrationReply(item, notice, context, sourceAlias, target?.Item);
        var contextClaimed = item.ScheduleSource is not null || item.ScheduleEvidence is not null;
        var invalidScheduleReference = contextClaimed && FindScheduleContext(item, context) is null;
        var update = change == AcademicChange.Update ? Reschedule.Match(quote) : Match.Empty;
        var restated = change == AcademicChange.Update && !contextClaimed
            ? ReadRestatedOccurrence(quote, notice.Text, localDate, target?.Item.Value) : default;
        if (restated.Date is not null &&
            (UseInferredDate(item.Date, item.DateQuote, restated) != restated.Date ||
             UseInferredTime(item.Time, item.TimeQuote, restated.Time, restated.TimeSource) != restated.Time ||
             item.EndTime is not null && (restated.EndTime is null ||
                UseInferredTime(item.EndTime, item.EndTimeQuote, restated.EndTime, restated.EndTimeSource) != restated.EndTime)))
            restated = default;
        if (restated.Date is not null) update = Match.Empty;
        var supplement = change == AcademicChange.Update && !update.Success &&
            (restated.Date is not null || target?.Source is { IsExplicitReplyContext: true, IsBackgroundOnlyContext: false }) && titleGrounded;
        var newTiming = update.Success ? source with { Offset = source.Offset + update.Index + update.Length } : source;
        var inferred = restated.Date is not null ? restated :
            ReadSchedule(quote, notice.Text, kind, supplement ? AcademicChange.Create : change, localDate, item.Title);
        if (supplement && inferred.UnrepresentableRange is null && target?.Item.Value.Date is { } oldDate && inferred.Date != oldDate)
            inferred = default;
        var unrepresentableRange = inferred.UnrepresentableRange;
        var options = unrepresentableRange is null && kind == AcademicItemKind.Event && change == AcademicChange.Create
            ? ReadDateOptions(quote, notice.Text, localDate) : null;
        if (inferred.Date is null && inferred.Wording is null && unrepresentableRange is null && options is null)
            inferred = ReadCurrentOccurrenceSchedule(item, notice.Text, kind, change, localDate);
        var verifiedDayEnd = IsVerifiedEndOfDayDeadline(item, inferred, newTiming.Clause);
        var groundedDate = verifiedDayEnd ? inferred.Date : GroundedDate(item.Date, item.DateQuote, newTiming, localDate);
        var date = groundedDate;
        if (!item.DateWasLeftBlank || restated.Date is not null)
            date ??= contextClaimed ? UseInferredDate(item.Date, null, inferred) : UseInferredDate(item.Date, item.DateQuote, inferred);
        // Where the local reading finds no date at all, a date the model cites verbatim is accepted pending an independent
        // review of the claim: a wording the reader does not know ("周天，22号") is not a failed verification. Where the
        // local reading finds a different date, a date the model cites verbatim goes to the same review, which is shown both
        // readings; a date it does not cite verbatim is still held back as before.
        var awaitsScheduleReview = false;
        var onlyClockAwaitsReview = false;
        AcademicScheduleReading? localReading = null;
        if (unrepresentableRange is not null || options is not null)
            date = null;
        else if (change == AcademicChange.Create || supplement)
        {
            if (date != inferred.Date)
            {
                var conflicting = inferred.Date is not null && groundedDate is not null;
                date = inferred.Date is null || conflicting ? groundedDate : null;
                awaitsScheduleReview = date is not null;
                if (conflicting)
                    localReading = new(inferred.Date!.Value, inferred.Time, inferred.EndTime, inferred.DateSource, inferred.TimeSource)
                    {
                        Evidence = inferred.Evidence ?? quote, Wording = inferred.Time is null ? inferred.Wording : null
                    };
            }
            if (date is null && inferred.Date is null && !item.DateWasLeftBlank && !contextClaimed &&
                QuotedUnparsedDate(item, timingEvidence, localDate) is { } spokenDate)
            {
                date = spokenDate;
                awaitsScheduleReview = true;
            }
        }
        var reviewEvening = advanced.EveningClock == AcademicEveningClock.Review && IsShortEvening(inferred.TimeSource);
        var time = date is null || reviewEvening ? null : verifiedDayEnd ? inferred.Time : GroundedTime(item.Time, item.TimeQuote, newTiming,
            allowEndOfDay: inferred.Time == AcademicClockTime.EndOfDay);
        if ((change == AcademicChange.Create || update.Success || supplement) &&
            time is not null && date == inferred.Date && time != inferred.Time)
            time = null;
        if (!reviewEvening && time is null && (!item.TimeWasLeftBlank || restated.Time is not null) && date is not null && date == inferred.Date)
            time = contextClaimed ? UseInferredTime(item.Time, null, inferred.Time, inferred.TimeSource) : UseInferredTime(item.Time, item.TimeQuote, inferred.Time, inferred.TimeSource);
        var endTime = time is null ? null : GroundedTime(item.EndTime, item.EndTimeQuote, newTiming);
        if ((change == AcademicChange.Create || update.Success || supplement) &&
            endTime is not null && date == inferred.Date && endTime != inferred.EndTime)
            endTime = null;
        if (endTime is null && !item.EndTimeWasLeftBlank && time is not null && time == inferred.Time)
            endTime = contextClaimed ? UseInferredTime(item.EndTime, null, inferred.EndTime, inferred.EndTimeSource) : UseInferredTime(item.EndTime, item.EndTimeQuote, inferred.EndTime, inferred.EndTimeSource);
        // The model's clock comes first. One the local reader confirms stands. One it cannot confirm (a wording it does not
        // know, or a conflict with its own reading) is kept only when cited verbatim as a clock, and goes to the
        // independent review with the date. An end time is kept only when confirmed locally against a local date.
        // The end time of a date waiting for the review goes to the review too, unless the user chose to drop it.
        if (awaitsScheduleReview)
            endTime = advanced.PendingEndTime == AcademicPendingEndTime.Drop ? null : endTime ?? CitedEndClock(item, timingEvidence, time);
        // "晚7点" read locally where the user chose so; "最晚7点" is a cutoff, never an evening clock.
        if (time is null && date is not null && !item.TimeWasLeftBlank && advanced.EveningClock == AcademicEveningClock.ReadLocally &&
            EveningClock(item, timingEvidence) is { } evening)
            time = evening;
        // A clock the local reader could not read at all goes to the review. For a new item or a supplement, so does a cited
        // clock where the local reader read a different one for this date: the review is shown both readings.
        // A standalone “12:00” citation loses the evening qualifier in “明晚12:00”.
        // Keep the model's proposed time for review without treating it as a noon start.
        if (!inferred.AmbiguousMidnight && time is null && date is not null && !item.TimeWasLeftBlank &&
            !contextClaimed && change != AcademicChange.Cancel &&
            (inferred.Time is null || date != inferred.Date || change == AcademicChange.Create || supplement) &&
            CitedClock(item, timingEvidence, kind) is { } citedClock)
        {
            if (date == inferred.Date && inferred.Time is { } localClock && localClock != citedClock)
                localReading = new(date.Value, localClock, inferred.EndTime, inferred.DateSource, inferred.TimeSource)
                {
                    Evidence = inferred.Evidence ?? quote
                };
            time = citedClock;
            endTime = advanced.PendingEndTime == AcademicPendingEndTime.Drop ? null : CitedEndClock(item, timingEvidence, time);
            onlyClockAwaitsReview = !awaitsScheduleReview;
            awaitsScheduleReview = true;
        }
        AcademicScheduleEvidence? contextEvidence = null;
        string? contextWording = null;
        var contextNeedsReview = false;
        if (unrepresentableRange is null && options is null && change == AcademicChange.Create && titleGrounded && time is null &&
            ReadContextSchedule(item, notice, context, kind, date, registration, replySubject?.Title) is { } linked)
        {
            var linkedDate = linked.Schedule.Date;
            var addedDate = date is null && linkedDate is not null;
            var addedTime = linked.Schedule.Time is not null;
            if (linked.Schedule.UnrepresentableRange is { } linkedRange)
            {
                date = null;
                unrepresentableRange = linkedRange;
                contextEvidence = linked.Evidence;
            }
            else if (addedDate || addedTime || linked.Schedule.Wording is not null)
            {
                if (!item.DateWasLeftBlank) date ??= linkedDate;
                if (date is not null && !item.TimeWasLeftBlank) time = linked.Schedule.Time;
                if (time is not null && !item.EndTimeWasLeftBlank) endTime = linked.Schedule.EndTime;
                if (date is not null) contextEvidence = linked.Evidence;
                contextWording = linked.Schedule.Wording;
                contextNeedsReview = linked.NeedsReview;
            }
        }
        if (endTime <= time) endTime = null;
        var course = Ground(item.Course, quote, 150);
        var locationEvidence = ReadLocationEvidence(item.Location, item.LocationQuote, item.LocationSource, notice, context, notice, quote, sourceAlias);
        if (locationEvidence is null && item.LocationQuote is null && item.LocationSource is null &&
            Ground(item.Location, contextEvidence?.Quote ?? "", 200) is { } linkedLocation)
            locationEvidence = contextEvidence! with { Quote = linkedLocation };
        var location = locationEvidence is null ? null : AcademicQuoteGrounding.Find(locationEvidence.Quote, item.Location!.Trim(), 200);
        var audience = Ground(item.Audience, quote, 300) ?? GroundMentionAudience(item.Audience, notice);
        var originalDetails = Ground(item.Details, quote, 1600);
        var details = IsText(item.Summary, 1600, multiline: true) ? item.Summary.Trim() :
            IsText(item.Details, 1600, multiline: true) ? item.Details.Trim() : null;
        if (details is null && titleGrounded && approximatePeriod is not null && date is null && options is null && unrepresentableRange is null)
            details = $"{approximatePeriod}举行，具体日期和时刻未注明。";
        var addsGroundedSupplement = supplement && target is not null &&
            (date is not null && target.Item.Value.Date is null || time is not null && target.Item.Value.Time is null ||
                location is not null && location != target.Item.Value.Location ||
                details is not null && details != target.Item.Value.Details && originalDetails is not null);
        var newSchedule = newTiming.Clause[newTiming.Offset..];
        var noticeHasForbiddenDeadline = kind == AcademicItemKind.Notice &&
            (item.DateRole == "deadline" || time == AcademicClockTime.EndOfDay);
        if (noticeHasForbiddenDeadline && time == AcademicClockTime.EndOfDay)
            time = null;
        // Whether a date is a start or a cutoff is the model's call. The local wording rules only fill in a role the model
        // left open, or one for an item without a date; 24:00 is always a cutoff.
        var role = kind == AcademicItemKind.Notice || unrepresentableRange is not null ? AcademicDateRole.Unspecified :
            time == AcademicClockTime.EndOfDay || kind == AcademicItemKind.Task && registration is not null && item.DateRole == "deadline"
                ? AcademicDateRole.Deadline : (date is null ? null : item.DateRole) switch
            {
                "deadline" => AcademicDateRole.Deadline,
                "start" => AcademicDateRole.Start,
                _ => ReadDateRole(kind, change, date, source.Clause, contextEvidence?.Quote)
            };
        if (restated.Date is not null && role == AcademicDateRole.Unspecified) role = AcademicDateRole.Start;
        var optionsMismatch = item.DateOptions is { Length: > 0 } &&
            (options is null || !DateOptionsMatch(item.DateOptions, options));
        // A new message whose cited schedule differs from the saved item the model matched it to is a change, whether or
        // not it says "改到" or "推迟". The cited date passed the local check; whether this message really moves that item
        // (and is not a mere proposal) is left to the independent review, which sees the saved item next to the message.
        var reviewedChange = change == AcademicChange.Update && target is not null && !update.Success && titleGrounded &&
            date is not null && (date != target.Item.Value.Date || time is not null && time != target.Item.Value.Time);
        if (reviewedChange) { awaitsScheduleReview = true; onlyClockAwaitsReview = false; }
        // A cancellation the model reads without an explicit cancel word goes to the review with the saved item, unless the
        // user requires the word.
        var reviewedCancel = change == AcademicChange.Cancel && target is not null && titleGrounded &&
            advanced.Cancellation == AcademicCancellationJudgement.ModelThenReview && !Cancellation.IsMatch(quote);
        var resolvedSameSavedItemId = ResolveCatalogItemId(notice, item.SameSavedItem);
        var explicitCorrection = notice.Source.IsCommunity && item.ScheduleCorrection && date is not null &&
            resolvedSameSavedItemId is not null &&
            (contextEvidence is null || contextEvidence.Source == notice.Source);
        // Whether a message is tentative, a proposal or a change is the model's call (needs_review). The program holds a
        // change only where its new content cannot be checked against the original, and a cancellation without a cancel
        // word that cannot go to the review (the user requires the word, or there is no saved item to show the review).
        var changeNeedsReview = !reviewedChange && !reviewedCancel && change switch
        {
            AcademicChange.Update => update.Success
                ? date is null || ScheduleDateTokens(newSchedule).Length != 1 ||
                    (time is null && TimeToken.IsMatch(source.Clause.AsSpan(0, newTiming.Offset)))
                : !addsGroundedSupplement,
            AcademicChange.Cancel => !Cancellation.IsMatch(quote),
            // Kept: a change or cancellation returned as a new item is marked as an unresolved schedule change, which the
            // store uses to attach it to the matched card instead of creating a second, active card with the new time.
            _ => kind != AcademicItemKind.Notice && (Cancellation.IsMatch(source.Clause) ||
                !explicitCorrection && (PriorSchedule.IsMatch(source.Clause) || Reschedule.IsMatch(source.Clause)))
        };
        string? reviewRule = null;
        if (invalidScheduleReference)
            reviewRule = UnverifiedScheduleReferenceReviewReason;
        else if (noticeHasForbiddenDeadline)
            reviewRule = "纯知晓通知（notice）不应包含截止时间；若有明确截止请改判为待办（task）并核对原文。";
        else if (unrepresentableRange is not null)
            reviewRule = UnrepresentableRangeReviewReason;
        else if (!titleGrounded)
            reviewRule = UngroundedTitleReviewReason;
        else if ((target is not null && !MatchesTargetTitle(target.Item, item.Title, notice.Source.GroupId)) ||
            (target?.Source?.IsBackgroundOnlyContext == true && !titleInNotice) ||
            (change != AcademicChange.Create && target is null && course is null && GenericTitle.IsMatch(item.Title)))
            reviewRule = "这条消息没有明确说明要变更的是哪一项安排。";
        else if (changeNeedsReview)
            reviewRule = change switch
            {
                AcademicChange.Update => UngroundedUpdateReviewReason,
                AcademicChange.Cancel => "原文不足以确认这项安排已经取消。",
                _ => AcademicCandidate.UnresolvedScheduleChangeReviewReason
            };
        else if (contextNeedsReview)
            reviewRule = "日期或时刻来自关联消息，需要核对它是否适用于这项安排。";
        else if (optionsMismatch || item.Date is not null && date is null)
            reviewRule = "模型给出的日期或可选日期无法在原文中核实。";
        else if (InstructionLikeText.IsMatch(source.Clause))
            reviewRule = "原文含有类似指令的文字，请核对这项安排是否属实。";
        // Doubt words ("暂定", "如果") and a date before the message are no longer held by the program: whether the
        // arrangement is tentative or misdated is the model's call (needs_review with a concrete reason).
        else if (item.EndTime is not null && endTime is null || time is null && (inferred.AmbiguousMidnight || item.Time is not null ||
            !item.TimeWasLeftBlank && change != AcademicChange.Cancel && (TimeToken.IsMatch(newSchedule) ||
                date is not null && date == inferred.Date && inferred.HasTimeClue)))
            reviewRule = AcademicCandidate.UngroundedTimeReviewReason;
        else if (item.DisplayTitleSources is not null && titleCitations is null)
            reviewRule = "模型给出的标题引用无法定位，请对照原文。";
        else if (IsText(item.Course, 64) && course is null || IsText(item.Audience, 96) && audience is null)
            reviewRule = "课程或适用对象未能从引用的原文直接核实，请确认。";
        else if (details is not null && HasUnverifiedSummaryTiming(details, notice.Text, contextEvidence?.Quote, approximatePeriod,
            target?.Item ?? (resolvedSameSavedItemId is { } referencedId
                ? notice.CatalogSavedItems.Concat(notice.ExistingItems ?? []).FirstOrDefault(saved => saved.Id == referencedId) : null),
            resolvedSameSavedItemId is { } comparedId
                ? notice.SavedItemsForComparison.FirstOrDefault(saved => saved.ItemId == comparedId) : null,
            localDate))
            reviewRule = "模型摘要中的时间表述未能从引用的原文直接核实，请确认。";
        // Keep the identity of the referenced event, but preserve the model's wording for display.
        var title = titleGrounded ? replySubject?.Title ?? sourcedTaskTitle ?? item.Title : item.Title;
        var wording = unrepresentableRange is null && time is null && options is null
            ? contextWording ?? (date == inferred.Date ? inferred.Wording : null) : null;
        var evidence = options?.Evidence ?? (inferred.UnrepresentableRange is not null || date == inferred.Date && (date is not null || wording is not null)
            ? inferred.Evidence : null) ?? quote;
        var displayTitle = modelDisplayTitle ?? item.Title;
        var scheduleEvidence = contextEvidence ?? (time is not null && (item.TimeQuote is not null || restated.Time is not null)
            ? new AcademicScheduleEvidence(notice.Source, evidence) : null);
        var candidate = new AcademicCandidate(title, kind, evidence, IsText(item.Course, 64) ? item.Course.Trim() : null, date,
            time, location, item.NeedsReview, change, details, endTime, IsText(item.Audience, 96) ? item.Audience.Trim() : null,
            scheduleEvidence, displayTitle == title ? null : displayTitle, target is not null && date is null ? null : role, options?.Dates)
        {
            SubjectEvidence = replySubject?.Evidence,
            LocationEvidence = locationEvidence,
            ConflictingSavedLocation = locationEvidence is not null && IsText(item.ConflictingSavedLocation, 200)
                ? item.ConflictingSavedLocation : null,
            SameSavedItemId = change == AcademicChange.Create ? resolvedSameSavedItemId : null,
            RequiredAfterDecline = titleGrounded && IsRequiredAfterDecline(item, notice, resolvedSameSavedItemId, quote),
            UnresolvedRescheduledRegistrationSession = NeedsSessionTarget(item, notice, target?.Item),
            ExplicitScheduleCorrection = explicitCorrection,
            ScheduleChangeAffectsPlans = item.ScheduleChangeAffectsPlans && date is not null &&
                (explicitCorrection || change == AcademicChange.Update && target is not null),
            // A first reading whose mark fails the fact check is sent back once; the re-read keeps the card visible.
            ModelUnrelated = ReadModelUnrelated(item, notice, repairable: !notice.Source.IsCommunity && notice.RepairFeedback is null),
            GroupCourse = GroundGroupCourse(item.GroupCourse, notice),
            ScheduleWording = wording,
            UnrepresentableRange = unrepresentableRange,
            TargetItemId = target?.Item.Id
        };
        candidate = ReadLayeredModel(item, candidate, notice, context, sourceAlias);
        if (reviewRule is null || date is null && options is null && reviewRule == UngroundedDateReviewReason)
            candidate = candidate with { LearnedRelevance = ReadLearnedRelevance(item, notice, candidate, relevanceRules) };
        // "中午前" as 12:00 where the user chose so; the wording is otherwise kept as written.
        if (advanced.NoonWording == AcademicNoonWording.Noon && candidate is { Date: not null, Time: null, ScheduleWording: { } noonWording } &&
            noonWording.Contains("中午", StringComparison.Ordinal))
            candidate = candidate with { Time = new TimeOnly(12, 0), ScheduleWording = null };
        candidate = AttachModelScheduleProposals(item, candidate, registration, notice, context, localDate, titleGrounded, invalidScheduleReference, reviewRule, advanced.EveningClock, sourceAlias, target?.Item);
        if (candidate.ReviewReasonOrigin == AcademicReviewReasonOrigin.Rule)
            candidate = candidate with { ExtractionClaim = OriginalClaim(item) };
        if (reviewedCancel)
        {
            candidate = candidate with { AwaitsScheduleReview = true };
            if (reviewRule is null && !item.NeedsReview) return candidate.RequireReview(PendingCancellationReviewReason);
        }
        if (awaitsScheduleReview && candidate.Date is not null)
        {
            // Until the independent review answers, the claim is held for review; the review clears this reason only.
            candidate = candidate with
            {
                AwaitsScheduleReview = true, OnlyClockAwaitsReview = onlyClockAwaitsReview,
                // Where the local reader read the date or clock differently, the review is shown both readings.
                ScheduleReadings = localReading is null ? null : new(
                    new(candidate.Date.Value, candidate.Time, candidate.EndTime,
                        IsText(item.DateQuote, 48) ? item.DateQuote.Trim() : null,
                        candidate.Time is not null && IsText(item.TimeQuote, 48) ? item.TimeQuote.Trim() : null),
                    localReading)
            };
            if (reviewRule is null && !item.NeedsReview) return candidate.RequireReview(PendingScheduleReviewReason);
        }
        if (ExtractionModelReason(item) is { } modelReason)
            candidate = candidate.ReviewReasonOrigin == AcademicReviewReasonOrigin.Rule
                ? candidate with { PendingModelReason = modelReason }
                : candidate.RequireModelReview(modelReason);
        if (reviewRule is not null) return candidate.RequireReview(reviewRule) with { ExtractionClaim = OriginalClaim(item) };
        if (candidate.ReviewReason is not null) return candidate;
        return item.NeedsReview ? candidate.RequireReview("模型将这项安排标为待确认，但没有给出可用的具体原因，请核对原文。") : candidate;
    }
}
