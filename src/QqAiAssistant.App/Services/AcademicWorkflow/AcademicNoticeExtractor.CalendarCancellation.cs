using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial record AcademicCandidate
{
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? CalendarCancellationTargetId { get; init; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal bool CancelsWholeSchedule { get; init; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal ImmutableArray<string>? CancelledRegistrationSessionIds { get; init; }
}

public sealed partial class AcademicNoticeExtractor
{
    private const string UnclearCancellationScope = "尚未核实这条通知取消的是整项安排还是其中哪些场次。";

    private static AcademicCandidate? ReadCalendarCancellation(ReplyItem? item, AcademicNotice notice,
        IReadOnlyDictionary<string, ExistingTarget>? targets, bool community)
    {
        if (item is not { Change: "cancel", SourceOnly: false } || community && item.TargetItem is not null)
            return null;
        var savedId = ResolveCatalogItemId(notice, item.SameSavedItem);
        var target = item.TargetItem is { } alias
            ? targets?.GetValueOrDefault(alias)?.Item
            : notice.CatalogSavedItems.FirstOrDefault(saved => saved.Id == savedId);
        if (item.SameSavedItem is not null && target?.Id != savedId) return null;
        if (target is null || target.IsManual || target.IsCompleted || target.RemovedFromUnrelated ||
            target.Value.Change != AcademicChange.Create || target.Timetable is not null ||
            target.Value.Kind != AcademicItemKind.Event && target.Value.Registration is null ||
            !target.GetCalendarItems().Any() && target.CalendarCancellations is not { IsDefaultOrEmpty: false }) return null;

        if (!target.Sources.Any(saved => saved.SentAtUtc < notice.Source.SentAtUtc)) return null;

        var quote = IsText(item.Evidence, 2400, multiline: true)
            ? AcademicQuoteGrounding.Find(notice.Text, item.Evidence, 2400) : null;
        var candidate = new AcademicCandidate(target.Value.Title, target.Value.Kind,
            quote ?? notice.Text[..Math.Min(2400, notice.Text.Length)],
            Change: AcademicChange.Cancel, DisplayTitle: target.Value.DisplayTitle)
        {
            CalendarCancellationTargetId = target.Id, SameSavedItemId = target.Id,
            EvidenceUnverified = quote is null, AwaitsScheduleReview = true
        };
        if (item.NeedsReview) candidate = candidate.RequireModelReview(ExtractionModelReason(item) ?? "取消的依据仍需核实。");
        return candidate.RequireReview(UnclearCancellationScope);
    }

    private sealed record CancellationSessionWire(string Id, string Title, string Date, string? Time,
        string? EndTime, string? Location);

    private static CancellationSessionWire[] CancellationSessions(AcademicItem target) =>
        target.GetRegistrationSessions().Select((session, index) => new CancellationSessionWire(
            "s" + (index + 1).ToString(CultureInfo.InvariantCulture), session.Title ?? target.Value.Registration!.ActivityTitle,
            session.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), FormatReviewClock(session.Time),
            FormatReviewClock(session.EndTime), session.Location)).ToArray();

    private static AcademicCandidate ApplyCancellationVerdict(AcademicCandidate candidate, AcademicNotice notice,
        ReviewVerdict verdict, AcademicAdvancedOptions? advanced)
    {
        var target = notice.CatalogSavedItems.Concat(notice.ExistingItems ?? [])
            .FirstOrDefault(saved => saved.Id == candidate.CalendarCancellationTargetId);
        candidate = candidate with { AwaitsScheduleReview = false, CancelsWholeSchedule = false,
            CancelledRegistrationSessionIds = null };
        if (verdict.Consistent != true)
            return candidate.RequireModelReview(IsText(verdict.Reason, MaximumReviewReasonLength) && !ContainsCitation(verdict.Reason)
                ? verdict.Reason.Trim() : UnclearCancellationScope);
        if (candidate.ModelReason is { } concern && verdict.ModelConcernResolved != true)
            return candidate.RequireModelReview(concern);
        if (target is null || candidate.EvidenceUnverified || verdict.Supplement == true || verdict.Schedule is not null ||
            advanced?.Cancellation == AcademicCancellationJudgement.RequireCancelWords && !Cancellation.IsMatch(candidate.Evidence))
            return candidate.RequireReview(UnclearCancellationScope);
        // The store rechecks the configured publisher policy against the live card. A later ordinary-group
        // repost cannot take the place of an authoritative announcement, even if the quoted text is accurate.
        if (notice.Source.IsCommunity && (target.Sources.Any(saved => !saved.IsCommunity) ||
                notice.Source.PublisherKey is null || target.Sources.MinBy(saved => saved.SentAtUtc) is not { } owner ||
                owner.PublisherKey != notice.Source.PublisherKey || owner.GroupId != notice.Source.GroupId))
            return candidate.RequireReview("这条取消消息无法核实为原发布方通知。");
        if (verdict.CancellationScope == "whole" && verdict.CancelledSessions is not { Length: > 0 })
            return candidate.ClearReview() with { CancelsWholeSchedule = true };
        if (verdict.CancellationScope != "sessions" || verdict.CancelledSessions is not { Length: > 0 } chosen)
            return candidate.RequireReview(UnclearCancellationScope);

        var sessions = target.GetRegistrationSessions();
        var keys = sessions.Select((session, index) => (Id: "s" + (index + 1).ToString(CultureInfo.InvariantCulture),
                Key: target.RegistrationSessionId(session)))
            .ToDictionary(pair => pair.Id, pair => pair.Key, StringComparer.Ordinal);
        if (chosen.Any(alias => string.IsNullOrEmpty(alias) || !keys.ContainsKey(alias)) ||
            chosen.Distinct(StringComparer.Ordinal).Count() != chosen.Length)
            return candidate.RequireReview(UnclearCancellationScope);
        return candidate.ClearReview() with { CancelledRegistrationSessionIds = chosen.Select(alias => keys[alias]).ToImmutableArray() };
    }
}
