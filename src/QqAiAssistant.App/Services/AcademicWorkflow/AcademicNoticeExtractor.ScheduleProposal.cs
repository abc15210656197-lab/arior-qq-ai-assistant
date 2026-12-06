using System.Collections.Immutable;
using System.Globalization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static AcademicCandidate? ReadProposalForUnmatchedSourceQuote(ReplyItem item, AcademicNotice notice)
    {
        if (item.Change != "create" || item.TargetItem is not null || item.Kind is not ("task" or "event") ||
            item.DateRole is not (null or "unspecified" or "start" or "deadline") || string.IsNullOrWhiteSpace(notice.Text))
            return null;
        var date = DateOnly.TryParseExact(item.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var parsed) ? parsed : (DateOnly?)null;
        var time = ParseModelTime(item.Time, item.Kind == "task");
        var endTime = ParseModelTime(item.EndTime, false);
        var location = IsText(item.Location, 200) ? item.Location : null;

        var sourceText = AcademicMediaText.WithoutVisualOnlyStatus(notice.Text);
        var visualOnly = sourceText is null && (notice.IsImageText || notice.IsFileText) && notice.VisualImages.Count > 0;
        var modelQuote = visualOnly ? CleanMultilineCap(AcademicMediaText.WithoutVisualOnlyStatus(item.Evidence), 2400) : null;
        var summary = AcademicMediaText.WithoutVisualOnlyStatus(item.Summary);
        var details = IsText(summary, 1600, multiline: true) ? summary : null;
        if (visualOnly)
            details ??= CleanMultilineCap(AcademicMediaText.WithoutVisualOnlyStatus(item.Details), 1600) ??
                CleanMultilineCap(modelQuote, 1600);
        // The original image can support a proposal even if local OCR missed it. Keep that reading subject to review.
        var quote = sourceText is null ? modelQuote ?? (visualOnly ? details : null) :
            sourceText[..Math.Min(sourceText.Length, 2400)].Trim();
        if (!IsText(quote, 2400, multiline: true)) return null;
        var reason = AnchorQuoteReviewReason(notice);
        var title = IsText(item.DisplayTitle, 180) ? item.DisplayTitle.Trim() : item.Title;
        var candidate = new AcademicCandidate(item.Title, item.Kind == "task" ? AcademicItemKind.Task : AcademicItemKind.Event,
            quote, Details: details,
            DisplayTitle: title == item.Title ? null : title).RequireReview(reason);
        if (visualOnly) candidate = candidate with { EvidenceUnverified = true };
        if (date is null && time is null && endTime is null && location is null)
            return candidate;

        var proposal = new AcademicScheduleProposal(false, title, date, time, endTime, location,
            new(notice.Source, quote), reason) { DateRole = ProposalDateRole(item.DateRole) };
        return candidate with { ScheduleProposals = [proposal] };
    }

    private static AcademicCandidate AttachModelScheduleProposals(ReplyItem item, AcademicCandidate candidate,
        RegistrationReply? registration, AcademicNotice notice, IReadOnlyDictionary<string, AcademicNotice>? context,
        DateOnly localDate, bool titleGrounded, bool invalidScheduleReference, string? reviewRule, AcademicEveningClock eveningClock,
        string? sourceAlias = null, AcademicItem? targetItem = null)
    {
        var proposals = new List<AcademicScheduleProposal>();
        var confirmedRegistration = ReadRegistration(registration, candidate, notice, context, localDate, proposals, eveningClock,
            sourceAlias, targetItem?.Value.Registration);
        candidate = candidate with { Registration = confirmedRegistration };

        var date = DateOnly.TryParseExact(item.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var parsedDate) ? parsedDate : (DateOnly?)null;
        var time = ParseModelTime(item.Time, allowEndOfDay: candidate.Kind == AcademicItemKind.Task);
        var endTime = ParseModelTime(item.EndTime, allowEndOfDay: false);
        var role = ProposalDateRole(item.DateRole);
        var hasSeparateLocationCitation = item.LocationQuote is not null || item.LocationSource is not null;
        var location = hasSeparateLocationCitation ? candidate.Location : IsText(item.Location, 200) ? item.Location : null;
        var mismatches = new List<string>();
        // A deadline at 24:00 and midnight on the following date denote exactly the same instant.
        var sameMidnight = candidate.Kind == AcademicItemKind.Task && candidate.Time == AcademicClockTime.EndOfDay &&
            candidate.Date is { } deadline && date is { } nextDay && nextDay.DayNumber == deadline.DayNumber + 1 &&
            time == TimeOnly.MinValue;
        if (!titleGrounded) mismatches.Add("名称");
        if (!sameMidnight && date is not null && date != candidate.Date) mismatches.Add("日期");
        if (!sameMidnight && time is not null && time != candidate.Time)
            mismatches.Add(role == AcademicDateRole.Deadline ? "截止时间" : "开始时间");
        if (endTime is not null && endTime != candidate.EndTime) mismatches.Add("结束时间");
        if (location is not null && location != candidate.Location) mismatches.Add("地点");
        if (role is not null && candidate.DateRole is AcademicDateRole.Start or AcademicDateRole.Deadline &&
            role != candidate.DateRole) mismatches.Add("开始或截止");

        if (mismatches.Count > 0 || invalidScheduleReference && (date is not null || time is not null || location is not null))
        {
            var linked = FindScheduleContext(item, context);
            var evidence = linked is not null && linked.Source.GroupId == notice.Source.GroupId &&
                (linked.LinkedMaterial is null || linked.LinkedMaterialAnchorId == notice.Source.MessageId)
                ? new AcademicScheduleEvidence(linked.Source, item.ScheduleEvidence!) { LinkedMaterial = linked.LinkedMaterial }
                : new AcademicScheduleEvidence(notice.Source, item.Evidence!);
            var reason = reviewRule ?? $"请对照原文确认{string.Join("、", mismatches)}。";
            var title = IsText(item.DisplayTitle, 180) ? item.DisplayTitle.Trim() : item.Title;
            proposals.Add(new(false, title, date, time, endTime, location, evidence, reason)
                { DateRole = role, LocationEvidence = candidate.LocationEvidence });
            candidate = candidate.RequireReview(reason);
        }

        return proposals.Count == 0 ? candidate : candidate with
        {
            ScheduleProposals = proposals.DistinctBy(proposal => proposal.Id).ToImmutableArray()
        };
    }

    private static AcademicDateRole? ProposalDateRole(string? role) => role switch
    {
        "start" => AcademicDateRole.Start,
        "deadline" => AcademicDateRole.Deadline,
        _ => null
    };
}
