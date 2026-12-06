using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial record AcademicCandidate
{
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? CalendarCancellationTargetId { get; init; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal bool CancelsWholeSchedule { get; init; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal ImmutableArray<string>? CancelledRegistrationSessionIds { get; init; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal bool IsUndatedPostponement { get; init; }

    /// <summary>
    /// A community message from another sender or group than the one that posted a community-only card, which the
    /// independent review confirmed as an authoritative cancellation of that arrangement.
    /// </summary>
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal bool ReviewedCommunityAuthority { get; init; }
}

public sealed partial class AcademicNoticeExtractor
{
    private const string UnclearCancellationScope = "尚未核实这条通知取消的是整项安排还是其中哪些场次。";
    private const string UnclearPostponementScope = "尚未核实这条延期通知涉及整项安排还是其中哪些场次。";
    internal const string UnverifiedCancellationPublisherReason = "这条取消消息无法核实为原发布方通知。";

    private enum CommunityCancellationSource { NotCommunity, OfficialCard, SameSender, OtherSender }

    /// <summary>How a community cancel or postponement relates to the publisher of the card it targets.</summary>
    private static CommunityCancellationSource CommunityCancellationOrigin(AcademicNotice notice, AcademicItem target)
    {
        if (!notice.Source.IsCommunity) return CommunityCancellationSource.NotCommunity;
        if (target.Sources.Any(saved => !saved.IsCommunity)) return CommunityCancellationSource.OfficialCard;
        return notice.Source.PublisherKey is not null && target.ContentSources().MinBy(saved => saved.SentAtUtc) is { } owner &&
            owner.PublisherKey == notice.Source.PublisherKey && owner.GroupId == notice.Source.GroupId
                ? CommunityCancellationSource.SameSender : CommunityCancellationSource.OtherSender;
    }

    private sealed record AuthorityCheckWire(string? OriginalSender, string? OriginalSentAt, bool SameGroup);

    /// <summary>
    /// For a community cancel from another sender or group than the card's: what the review is told about the original
    /// notice. Its sender's name is known only when that message is among the notice's context.
    /// </summary>
    private static AuthorityCheckWire? CancellationAuthorityCheck(AcademicCandidate candidate, AcademicNotice notice)
    {
        if (candidate.CalendarCancellationTargetId is not { } id ||
            notice.CatalogSavedItems.Concat(notice.ExistingItems ?? []).FirstOrDefault(saved => saved.Id == id) is not { } target ||
            CommunityCancellationOrigin(notice, target) != CommunityCancellationSource.OtherSender ||
            target.ContentSources().MinBy(saved => saved.SentAtUtc) is not { } owner) return null;
        var original = (notice.Context ?? []).FirstOrDefault(context => context.Source.GroupId == owner.GroupId &&
            context.Source.MessageId == owner.MessageId);
        return new(AcademicExtractionWire.CleanName(original?.SenderName, AcademicExtractionWire.MaximumSenderLength),
            owner.SentAtUtc.ToOffset(BeijingOffset).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            owner.GroupId == notice.Source.GroupId);
    }

    private static AcademicCandidate? ReadCalendarCancellation(ReplyItem? item, AcademicNotice notice,
        IReadOnlyDictionary<string, ExistingTarget>? targets, bool community)
    {
        if (item is not { Change: "cancel" or "postpone", SourceOnly: false } || community && item.TargetItem is not null)
            return null;
        var quote = IsText(item.Evidence, 2400, multiline: true)
            ? AcademicQuoteGrounding.Find(notice.Text, item.Evidence, 2400) : null;
        var postponed = item.Change == "postpone";
        if (postponed && (item.Date is not null || item.Time is not null || item.EndTime is not null))
            return null;
        var savedId = ResolveCatalogItemId(notice, item.SameSavedItem);
        var target = item.TargetItem is { } alias
            ? targets?.GetValueOrDefault(alias)?.Item
            : notice.CatalogSavedItems.FirstOrDefault(saved => saved.Id == savedId);
        if (item.SameSavedItem is not null && target?.Id != savedId) return null;
        if (target is null || target.IsManual || target.IsCompleted || target.RemovedFromUnrelated ||
            target.Value.Change != AcademicChange.Create || target.Timetable is not null) return null;
        var isCommunityOnlyTarget = target.Sources.Count != 0 && target.Sources.All(saved => saved.IsCommunity);
        var onCalendar = target.GetCalendarItems().Any() || target.CalendarCancellations is { IsDefaultOrEmpty: false };
        var canCancelCommunityCard = community && !postponed && isCommunityOnlyTarget &&
            target.Status is AcademicItemStatus.Active or AcademicItemStatus.Review;
        if (!onCalendar && !canCancelCommunityCard) return null;
        if (!canCancelCommunityCard && target.Value.Kind != AcademicItemKind.Event && target.Value.Registration is null) return null;

        if (!target.ContentSources().Any(saved => saved.SentAtUtc < notice.Source.SentAtUtc)) return null;

        var candidate = new AcademicCandidate(target.Value.Title, target.Value.Kind,
            quote ?? notice.Text[..Math.Min(2400, notice.Text.Length)],
            Change: AcademicChange.Cancel, DisplayTitle: target.Value.DisplayTitle)
        {
            CalendarCancellationTargetId = target.Id, SameSavedItemId = target.Id,
            EvidenceUnverified = quote is null, AwaitsScheduleReview = true, IsUndatedPostponement = postponed
        };
        if (item.NeedsReview) candidate = candidate.RequireModelReview(ExtractionModelReason(item) ??
            (postponed ? "延期的依据仍需核实。" : "取消的依据仍需核实。"));
        return candidate.RequireReview(postponed ? UnclearPostponementScope : UnclearCancellationScope);
    }

    private sealed record SavedSessionWire(string Id, string Title, string Date, string? Time,
        string? EndTime, string? Location, PreviousEvidenceWire? Evidence, UserTimeWire? UserSetTime,
        bool? Selected = null);

    private static SavedSessionWire[] SavedReviewSessions(AcademicItem target, AcademicNotice notice) =>
        target.GetRegistrationSessions().Select((session, index) => new SavedSessionWire(
            SavedSessionAlias(index), session.Title ?? target.Value.Registration!.ActivityTitle,
            session.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), FormatReviewClock(session.Time),
            FormatReviewClock(session.EndTime), session.Location,
            IsEarlierReviewEvidence(session.Evidence, notice) ? ReviewEvidence(session.Evidence) : null,
            ReviewUserTime(target.UserTimeFor(target.RegistrationSessionId(session))),
            target.IsRegistrationSessionSelected(session) ? true : null)).ToArray();

    private static AcademicCandidate ApplyCancellationVerdict(AcademicCandidate candidate, AcademicNotice notice,
        ReviewVerdict verdict, AcademicAdvancedOptions? advanced)
    {
        var target = notice.CatalogSavedItems.Concat(notice.ExistingItems ?? [])
            .FirstOrDefault(saved => saved.Id == candidate.CalendarCancellationTargetId);
        var postponed = verdict.CalendarChange == "postpone";
        var unclear = candidate.IsUndatedPostponement || postponed ? UnclearPostponementScope : UnclearCancellationScope;
        candidate = candidate with { AwaitsScheduleReview = false, CancelsWholeSchedule = false,
            CancelledRegistrationSessionIds = null };
        if (verdict.Consistent != true)
            return candidate.RequireModelReview(IsText(verdict.Reason, MaximumReviewReasonLength) && !ContainsCitation(verdict.Reason)
                ? verdict.Reason.Trim() : unclear);
        if (candidate.ModelReason is { } concern && verdict.ModelConcernResolved != true)
            return candidate.RequireModelReview(concern);
        var reviewedQuote = IsText(verdict.CalendarChangeQuote, 2400, multiline: true)
            ? AcademicQuoteGrounding.Find(notice.Text, verdict.CalendarChangeQuote, 2400) : null;
        if (target is null || verdict.Supplement == true || verdict.Schedule is not null ||
            verdict.CalendarChange is not ("cancel" or "postpone") || reviewedQuote is null ||
            !postponed && advanced?.Cancellation == AcademicCancellationJudgement.RequireCancelWords &&
                !Cancellation.IsMatch(reviewedQuote))
            return candidate.RequireReview(unclear);
        candidate = candidate with { Evidence = reviewedQuote, EvidenceUnverified = false,
            IsUndatedPostponement = postponed };
        // The store rechecks the configured publisher policy against the live card. A later ordinary-group
        // repost cannot take the place of an official announcement, even if the quoted text is accurate. On a card
        // only ordinary groups posted, another sender's message counts once the review judged it authoritative.
        switch (CommunityCancellationOrigin(notice, target))
        {
            case CommunityCancellationSource.OfficialCard:
                return candidate.RequireReview(UnverifiedCancellationPublisherReason);
            case CommunityCancellationSource.OtherSender when verdict.Authoritative != true:
                return candidate.RequireReview(UnverifiedCancellationPublisherReason);
            case CommunityCancellationSource.OtherSender:
                candidate = candidate with { ReviewedCommunityAuthority = true };
                break;
        }
        if (verdict.CancellationScope == "whole" && verdict.CancelledSessions is not { Length: > 0 })
            return candidate.ClearReview() with { CancelsWholeSchedule = true };
        if (verdict.CancellationScope != "sessions" || verdict.CancelledSessions is not { Length: > 0 } chosen)
            return candidate.RequireReview(unclear);

        var sessions = target.GetRegistrationSessions();
        var keys = sessions.Select((session, index) => (Id: SavedSessionAlias(index),
                Key: target.RegistrationSessionId(session)))
            .ToDictionary(pair => pair.Id, pair => pair.Key, StringComparer.Ordinal);
        if (chosen.Any(alias => string.IsNullOrEmpty(alias) || !keys.ContainsKey(alias)) ||
            chosen.Distinct(StringComparer.Ordinal).Count() != chosen.Length)
            return candidate.RequireReview(unclear);
        return candidate.ClearReview() with { CancelledRegistrationSessionIds = chosen.Select(alias => keys[alias]).ToImmutableArray() };
    }
}
