using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial record AcademicCandidate
{
    [JsonIgnore]
    internal string? RescheduledRegistrationSessionId { get; init; }

    [JsonIgnore]
    internal bool UnresolvedRescheduledRegistrationSession { get; init; }
}

public sealed partial class AcademicNoticeExtractor
{
    [return: NotNullIfNotNull(nameof(item))]
    private static ReplyItem? NormalizeSavedSessionUpdate(ReplyItem? item, AcademicNotice notice,
        IReadOnlyDictionary<string, ExistingTarget>? targets)
    {
        // A session is an event; its saved parent can be the signup task with a different primary deadline.
        if (notice.Source.IsCommunity || item is not { Change: "update", Kind: "event" }) return item;
        var savedId = ResolveCatalogItemId(notice, item.SameSavedItem);
        var target = item.TargetItem is { } alias ? targets?.GetValueOrDefault(alias)?.Item :
            notice.CatalogSavedItems.FirstOrDefault(saved => saved.Id == savedId);
        if (target is not { Value.Kind: AcademicItemKind.Task } parent ||
            parent.Value.Registration?.GetSessions().Count is not > 0 ||
            ResolveCatalogItemId(notice, parent.Id) is null ||
            item.SameSavedItem is not null && savedId != parent.Id) return item;
        return item with { Change = "create", TargetItem = null, SameSavedItem = parent.Id, ScheduleCorrection = true };
    }

    private static bool NeedsSessionTarget(ReplyItem item, AcademicNotice notice, AcademicItem? target)
    {
        if (item.Kind != "event" || item.DateRole == "deadline" || item.Change != "update" && !item.ScheduleCorrection)
            return false;
        var id = ResolveCatalogItemId(notice, item.SameSavedItem);
        return (target ?? notice.CatalogSavedItems.FirstOrDefault(saved => saved.Id == id))?.Value.Registration?.GetSessions().Count > 0;
    }

    private static AcademicItem? SavedSessionParent(AcademicCandidate candidate, AcademicNotice notice)
    {
        var id = candidate.SameSavedItemId ?? candidate.TargetItemId;
        if (candidate.Kind != AcademicItemKind.Event || candidate.DateRole == AcademicDateRole.Deadline || id is null) return null;
        var parent = notice.CatalogSavedItems.Concat(notice.ExistingItems ?? []).FirstOrDefault(item => item.Id == id);
        return parent?.Value.Registration?.GetSessions().Count > 0 ? parent : null;
    }

    private static AcademicCandidate BindRescheduledSession(AcademicCandidate original, AcademicCandidate candidate,
        AcademicNotice notice, ReviewVerdict verdict)
    {
        if (SavedSessionParent(original, notice) is not { } parent) return candidate;
        if (verdict.Consistent == true && verdict.Supplement == true)
            return candidate with { UnresolvedRescheduledRegistrationSession = false };
        var confirmed = verdict.Consistent == true && !candidate.NeedsReview && !candidate.EvidenceUnverified && candidate.Date is not null;
        if (confirmed && verdict.RescheduledSession == "primary" && parent.Value.Kind == original.Kind)
            return candidate with { UnresolvedRescheduledRegistrationSession = false };
        if (confirmed && verdict.RescheduledSession is { } alias)
        {
            var sessions = parent.GetRegistrationSessions();
            for (var index = 0; index < sessions.Count; index++)
            {
                if (alias != SavedSessionAlias(index)) continue;
                var id = parent.RegistrationSessionId(sessions[index]);
                if (sessions.Count(slot => parent.RegistrationSessionId(slot) == id) != 1) break;
                return candidate with { Change = AcademicChange.Create, SameSavedItemId = parent.Id, TargetItemId = null,
                    RescheduledRegistrationSessionId = id, ConfirmedScheduleChange = true, UnresolvedRescheduledRegistrationSession = false };
            }
        }
        if (!original.UnresolvedRescheduledRegistrationSession && original.Change != AcademicChange.Update &&
            !original.ExplicitScheduleCorrection && !original.HasUnresolvedScheduleChange &&
            verdict.RescheduledSession is null && verdict.ScheduleChangeAffectsPlans != true)
            return candidate with { ConfirmedScheduleChange = false };
        var unresolved = candidate with { Change = AcademicChange.Create, SameSavedItemId = parent.Id, TargetItemId = null,
            ConfirmedScheduleChange = false, ExplicitScheduleCorrection = false, ScheduleChangeAffectsPlans = false,
            UnresolvedRescheduledRegistrationSession = true };
        return unresolved.NeedsReview ? unresolved : unresolved.RequireReview("通知指向的原场次仍需核对，暂时保留原安排。");
    }

    private static string SavedSessionAlias(int index) => "s" + (index + 1).ToString(CultureInfo.InvariantCulture);
}
