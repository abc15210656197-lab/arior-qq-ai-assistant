using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static (string Title, AcademicScheduleEvidence Evidence)? ReadQuotedEventSubject(ReplyItem item, AcademicNotice notice,
        IReadOnlyDictionary<string, AcademicNotice>? context, HashSet<(string Source, string Quote)>? citations)
    {
        if (context is null || citations is null) return null;
        // Only the model's verbatim citation of a verified reply target can supply a missing subject.
        // A neighbouring notice, even one from the same room or sender, cannot do so.
        var quotedReplies = citations.Where(citation => context.TryGetValue(citation.Source, out var reply) &&
                reply.IsExplicitReplyContext && !reply.IsBackgroundOnlyContext && reply.LinkedMaterial is null &&
                reply.Source.GroupId == notice.Source.GroupId && reply.Source.SentAtUtc <= notice.Source.SentAtUtc)
            .Select(citation => new AcademicScheduleEvidence(context[citation.Source].Source, citation.Quote)).ToArray();
        if (quotedReplies.Length == 0) return null;
        foreach (var proposed in new[] { item.Title, item.DisplayTitle })
        {
            if (!IsDisplayTitle(proposed)) continue;
            if (FindEvidence(proposed) is { } exact) return (proposed, exact);
            // A displayed name may put the notice's action before or after the original title.
            // Remove only a verb or a generic action phrase reproduced in the notice itself.
            for (var length = 1; length <= proposed.Length - 4; length++)
            {
                var headless = proposed[length..].Trim();
                if (GroundedAction(proposed[..length]) && FindEvidence(headless) is { } prefix) return (headless, prefix);
                var tailless = proposed[..^length].Trim();
                if (GroundedAction(proposed[^length..]) && FindEvidence(tailless) is { } suffix) return (tailless, suffix);
            }
        }
        return null;

        bool GroundedAction(string text) => item.Evidence.Contains(text.Trim(), StringComparison.Ordinal) &&
            (TaskTitleActions.Contains(text.Trim(), StringComparer.Ordinal) || AcademicContextExpansionPolicy.IsGenericSubject(text.Trim()));

        AcademicScheduleEvidence? FindEvidence(string value) => value.Length >= 4 && !GenericTitle.IsMatch(value) &&
            !ProceduralTitle.IsMatch(value) && !AcademicContextExpansionPolicy.IsGenericSubject(value)
                ? quotedReplies.FirstOrDefault(reply => AcademicHistoricalReference.IsPrimarySubject(reply.Quote, value)) : null;
    }

    private static void AppendRelatedContext(AcademicNotice notice, string noticeId,
        Dictionary<string, AcademicNotice> context, List<AiEvidence> evidence, ref long remainingCharacters,
        Dictionary<string, AiAcademicCommunityGroup>? groups = null)
    {
        foreach (var original in (notice.RelatedContext ?? []).DistinctBy(item => item.Source.MessageId).Take(8))
        {
            var name = AcademicExtractionWire.CleanName(original.Source.GroupName, 256);
            if (original.Source.GroupId == notice.Source.GroupId || original.Source.GroupId.StartsWith("qqdm:", StringComparison.Ordinal) ||
                name is null || string.IsNullOrWhiteSpace(original.Text) || original.Text.Length > remainingCharacters) continue;
            // Retrieved from another allowed group: useful background, never a schedule link.
            var item = original with { IsBackgroundOnlyContext = true, IsExplicitReplyContext = false,
                IsHistoricalReferenceContext = false, IsExpandedContext = false, Context = null, RelatedContext = null };
            var alias = AcademicExtractionWire.MessageId(evidence.Count + 1);
            // Deliberately absent from the quotable context map: neither schedule_source
            // nor display_title_sources may promote another group's background to proof.
            AiAcademicCommunityGroup? group = null;
            if (groups is not null && !groups.TryGetValue(item.Source.GroupId, out group))
            {
                group = new(AcademicExtractionWire.GroupId(groups.Count + 1), name);
                groups.Add(item.Source.GroupId, group);
            }
            evidence.Add(BuildEvidence(alias, item, "其他已授权群背景（仅供理解，不得借作当前日期时刻）") with
            {
                AcademicContextFor = noticeId, AcademicBackgroundOnly = true,
                AcademicRelatedGroupName = name, AcademicCommunityGroup = group
            });
            remainingCharacters -= item.Text.Length;
        }
    }

    private static ScheduleEvidence ReadExpandedSameGroupSchedule(AcademicNotice notice, AcademicNotice linked, string title,
        string quote, AcademicItemKind kind, DateOnly? currentDate, string? currentLocation)
    {
        if (linked.IsBackgroundOnlyContext || linked.Source.GroupId != notice.Source.GroupId ||
            linked.Source.SentAtUtc >= notice.Source.SentAtUtc || title.Length < 4 ||
            GenericTitle.IsMatch(title) || ProceduralTitle.IsMatch(title) ||
            !notice.Text.Contains(title, StringComparison.Ordinal) ||
            !AcademicHistoricalReference.IsPrimarySubject(linked.Text, title) ||
            PriorSchedule.IsMatch(quote) || Reschedule.IsMatch(quote) || Cancellation.IsMatch(quote)) return default;
        var sourceDay = DateOnly.FromDateTime(linked.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        var currentDay = DateOnly.FromDateTime(notice.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        var schedule = ReadSchedule(title, linked.Text, kind, AcademicChange.Create, sourceDay);
        // An explicit future date must agree with this occurrence; no recurrence is inferred.
        if (schedule.Date is not { } date || date < currentDay || currentDate is { } current && current != date ||
            schedule.DateSource is not { } dateSource || !quote.Contains(dateSource, StringComparison.Ordinal) ||
            schedule.TimeSource is { } clock && !quote.Contains(clock, StringComparison.Ordinal)) return default;
        if (currentLocation is not null && (!quote.Contains(currentLocation, StringComparison.Ordinal) ||
            !(schedule.Evidence ?? quote).Contains(currentLocation, StringComparison.Ordinal))) return default;
        return schedule;
    }
}
