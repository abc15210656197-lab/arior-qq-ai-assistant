using System.Collections.Immutable;
using System.Globalization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    /// <summary>
    /// Lightweight structural parser used when the rule group disables local program verification: accepts the model's
    /// extracted title, dates, times and summary without strict verbatim-quote or regex rejections while preserving
    /// storage invariants and source-mode authority fences.
    /// </summary>
    private static AcademicCandidate? ParseUnverifiedCandidate(ReplyItem? item, AcademicNotice notice,
        IReadOnlyDictionary<string, AcademicNotice>? context, IReadOnlyDictionary<string, ExistingTarget>? targets,
        IReadOnlyDictionary<string, string> relevanceRules, bool communityOnly,
        AcademicAdvancedOptions? advanced = null, string? sourceAlias = null)
    {
        advanced ??= AcademicAdvancedOptions.Default;
        if (item is null) return null;
        if (ReadCalendarCancellation(item, notice, targets, communityOnly) is { } cancellation)
            return ReadLayeredModel(item!, cancellation, notice, context, sourceAlias);
        item = NormalizeSavedSessionUpdate(item, notice, targets);
        if (item.SourceOnly) return ReadMaterialFollowUp(item, notice);
        var title = AcademicProcessingLedgerBuilder.CleanSingleLine(item.Title, 200);
        if (string.IsNullOrWhiteSpace(title)) return null;
        var kind = item.Kind switch
        {
            "event" => AcademicItemKind.Event,
            "notice" => AcademicItemKind.Notice,
            "task" => AcademicItemKind.Task,
            _ => AcademicItemKind.Task
        };
        var change = communityOnly ? AcademicChange.Create : item.Change switch
        {
            "update" => AcademicChange.Update,
            "cancel" => AcademicChange.Cancel,
            _ => AcademicChange.Create
        };
        var target = !communityOnly && change != AcademicChange.Create && item.TargetItem is { } targetAlias
            ? targets?.GetValueOrDefault(targetAlias) : null;
        if (target is not null && target.Item.Value.Kind != kind) target = null;

        var sourceText = AcademicMediaText.WithoutVisualOnlyStatus(notice.Text);
        var modelEvidence = CleanMultilineCap(AcademicMediaText.WithoutVisualOnlyStatus(item.Evidence), 2400);
        var groundedEvidence = sourceText is not null && IsText(item.Evidence, 2400, multiline: true)
            ? AcademicQuoteGrounding.Find(sourceText, item.Evidence, 2400) ??
                (notice.IsImageText ? AcademicQuoteGrounding.FindInRecognizedText(sourceText, item.Evidence, 2400) : null)
            : null;
        // Where the model's quote is not in the message, the evidence follows the user's choice: the model's quote as
        // written, the whole message instead, or the model's quote marked as not found in the original.
        var evidence = groundedEvidence ?? (advanced.UnverifiedQuoteDisplay == AcademicUnverifiedQuoteDisplay.WholeMessage
            ? CleanMultilineCap(sourceText, 2400) ?? modelEvidence
            : modelEvidence ?? CleanMultilineCap(sourceText, 2400)) ?? title;
        var visualOnly = sourceText is null && (notice.IsImageText || notice.IsFileText) && notice.VisualImages.Count > 0;
        var evidenceUnverified = visualOnly || groundedEvidence is null &&
            advanced.UnverifiedQuoteDisplay == AcademicUnverifiedQuoteDisplay.MarkUnverified &&
            !notice.Text.Contains(evidence, StringComparison.Ordinal);

        DateOnly? date = !string.IsNullOrWhiteSpace(item.Date) &&
            DateOnly.TryParseExact(item.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate)
            ? parsedDate : null;
        var time = date is null ? null : ParseModelTime(item.Time, allowEndOfDay: kind == AcademicItemKind.Task);
        if (kind == AcademicItemKind.Notice && time == AcademicClockTime.EndOfDay) time = null;
        var endTime = time is null || time == AcademicClockTime.EndOfDay ? null : ParseModelTime(item.EndTime, allowEndOfDay: false);
        if (endTime <= time) endTime = null;

        ImmutableArray<DateOnly>? dateOptions = null;
        if (date is null && item.DateOptions is { Length: >= 2 } rawOptions)
        {
            var parsedOptions = rawOptions
                .Select(option => !string.IsNullOrWhiteSpace(option?.Date) &&
                    DateOnly.TryParseExact(option.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                    ? d : (DateOnly?)null)
                .OfType<DateOnly>()
                .Distinct()
                .Order()
                .Take(MaximumDateOptions)
                .ToImmutableArray();
            if (parsedOptions.Length >= 2) dateOptions = parsedOptions;
        }

        var role = kind == AcademicItemKind.Notice ? AcademicDateRole.Unspecified : item.DateRole switch
        {
            "deadline" => AcademicDateRole.Deadline,
            "start" => AcademicDateRole.Start,
            "unspecified" => AcademicDateRole.Unspecified,
            _ when date is not null && kind == AcademicItemKind.Task => AcademicDateRole.Deadline,
            _ when date is not null && kind == AcademicItemKind.Event => AcademicDateRole.Start,
            _ => AcademicDateRole.Unspecified
        };

        var displayTitle = AcademicProcessingLedgerBuilder.CleanSingleLine(item.DisplayTitle, 180);
        if (displayTitle == title) displayTitle = null;
        var course = AcademicProcessingLedgerBuilder.CleanSingleLine(item.Course, 150);
        var location = AcademicProcessingLedgerBuilder.CleanSingleLine(item.Location, 200);
        var audience = AcademicProcessingLedgerBuilder.CleanSingleLine(item.Audience, 300);
        var details = CleanMultilineCap(AcademicMediaText.WithoutVisualOnlyStatus(item.Summary), 1600) ??
            CleanMultilineCap(AcademicMediaText.WithoutVisualOnlyStatus(item.Details), 1600) ??
            (visualOnly ? CleanMultilineCap(modelEvidence, 1600) : null);

        AcademicScheduleEvidence? scheduleEvidence = null;
        if (date is not null || dateOptions is not null)
        {
            if (item.ScheduleSource is { } scheduleAlias && context?.GetValueOrDefault(scheduleAlias) is { } linked &&
                linked.Source.GroupId == notice.Source.GroupId && !linked.IsBackgroundOnlyContext && !linked.LinkedMaterialUnread &&
                IsText(item.ScheduleEvidence, 2400, multiline: true) &&
                AcademicQuoteGrounding.Find(linked.Text, item.ScheduleEvidence, 2400) is { } linkedQuote)
            {
                scheduleEvidence = new AcademicScheduleEvidence(linked.Source, linkedQuote) { LinkedMaterial = linked.LinkedMaterial };
            }
            else if (sourceText?.Contains(evidence, StringComparison.Ordinal) == true)
            {
                scheduleEvidence = new AcademicScheduleEvidence(notice.Source, evidence);
            }
        }

        AcademicScheduleEvidence? locationEvidence = null;
        if (location is not null)
        {
            if (item.LocationSource is { } locationAlias && context?.GetValueOrDefault(locationAlias) is { } linkedLoc &&
                linkedLoc.Source.GroupId == notice.Source.GroupId && !linkedLoc.IsBackgroundOnlyContext && !linkedLoc.LinkedMaterialUnread &&
                IsText(item.LocationQuote, 600, multiline: true) &&
                AcademicQuoteGrounding.Find(linkedLoc.Text, item.LocationQuote, 600) is { } locQuote &&
                locQuote.Contains(location, StringComparison.Ordinal))
            {
                locationEvidence = new AcademicScheduleEvidence(linkedLoc.Source, locQuote) { LinkedMaterial = linkedLoc.LinkedMaterial };
            }
            else if (IsText(item.LocationQuote, 600, multiline: true) &&
                AcademicQuoteGrounding.Find(notice.Text, item.LocationQuote, 600) is { } ownLocQuote &&
                ownLocQuote.Contains(location, StringComparison.Ordinal))
            {
                locationEvidence = new AcademicScheduleEvidence(notice.Source, ownLocQuote);
            }
        }

        string? reviewReason = null;
        AcademicReviewReasonOrigin? reviewOrigin = null;
        if (item.NeedsReview)
        {
            var cleanedReason = AcademicProcessingLedgerBuilder.CleanSingleLine(item.ReviewReason, AcademicCandidate.MaximumReviewReasonLength);
            reviewReason = !string.IsNullOrWhiteSpace(cleanedReason) && !ContainsCitation(cleanedReason)
                ? cleanedReason
                : "模型将这项安排标为待确认，请核对原文。";
            reviewOrigin = AcademicReviewReasonOrigin.Model;
        }

        var resolvedSameSavedItemId = ResolveCatalogItemId(notice, item.SameSavedItem);
        var candidate = new AcademicCandidate(title, kind, evidence, course, date, time, location,
            NeedsReview: item.NeedsReview, change, details, endTime, audience, scheduleEvidence, displayTitle,
            target is not null && date is null ? null : role, dateOptions)
        {
            LocationEvidence = locationEvidence,
            ConflictingSavedLocation = locationEvidence is not null && IsText(item.ConflictingSavedLocation, 200)
                ? item.ConflictingSavedLocation : null,
            SameSavedItemId = change == AcademicChange.Create ? resolvedSameSavedItemId : null,
            RequiredAfterDecline = IsRequiredAfterDecline(item, notice, resolvedSameSavedItemId, groundedEvidence),
            UnresolvedRescheduledRegistrationSession = NeedsSessionTarget(item, notice, target?.Item),
            ExplicitScheduleCorrection = communityOnly && item.Change == "update" && item.TargetItem is null &&
                date is not null && groundedEvidence is not null && (scheduleEvidence is null || scheduleEvidence.Source == notice.Source),
            ScheduleChangeAffectsPlans = item.ScheduleChangeAffectsPlans && item.Change == "update" &&
                date is not null && groundedEvidence is not null && (target is not null ||
                    communityOnly && item.TargetItem is null && ResolveCatalogItemId(notice, item.SameSavedItem) is not null),
            ModelUnrelated = ReadModelUnrelated(item, notice, repairable: false),
            GroupCourse = GroundGroupCourse(item.GroupCourse, notice),
            TargetItemId = target?.Item.Id,
            ReviewReason = reviewReason,
            ReviewReasonOrigin = reviewOrigin,
            EvidenceUnverified = evidenceUnverified
        };
        candidate = ReadLayeredModel(item, candidate, notice, context, sourceAlias);
        candidate = candidate with { LearnedRelevance = ReadLearnedRelevance(item, notice, candidate, relevanceRules) };
        if (item.Registration is not null && sourceAlias is not null)
        {
            var proposals = new List<AcademicScheduleProposal>();
            var registration = ReadRegistration(ReadRegistrationReply(item, notice, context, sourceAlias, target?.Item), candidate, notice, context,
                DateOnly.FromDateTime(notice.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime), proposals, advanced.EveningClock, sourceAlias, target?.Item.Value.Registration);
            candidate = candidate with { Registration = registration,
                ScheduleProposals = proposals.Count == 0 ? null : proposals.ToImmutableArray() };
        }
        if (item.Date is not null && date is null || item.Time is not null && time is null || item.EndTime is not null && endTime is null)
            candidate = candidate.RequireReview("提取的时间无法直接写入日程，请结合原文核实。") with { ExtractionClaim = OriginalClaim(item) };
        return candidate;
    }

    private static string? CleanMultilineCap(string? raw, int max)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var cleaned = string.Concat(raw.Trim().Where(ch => ch != '\0' && (!char.IsControl(ch) || ch is '\r' or '\n' or '\t'))).Trim();
        if (cleaned.Length == 0) return null;
        var cut = cleaned.Length <= max ? cleaned.Length : char.IsHighSurrogate(cleaned[max - 1]) ? max - 1 : max;
        return cleaned[..cut];
    }
}
