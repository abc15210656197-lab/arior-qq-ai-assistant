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
        List<AiEvidence> evidence, ref long remainingCharacters,
        Dictionary<string, AiAcademicCommunityGroup>? groups = null)
    {
        foreach (var original in (notice.RelatedContext ?? []).DistinctBy(item => item.Source.MessageId, StringComparer.Ordinal))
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
            var role = "其他已授权群背景（仅供理解，不得借作当前日期时刻）" + (item.IsExcerpt ? " · 原文过长，已节选" : "");
            evidence.Add(BuildEvidence(alias, item, role) with
            {
                AcademicContextFor = noticeId, AcademicBackgroundOnly = true,
                AcademicRelatedGroupName = name, AcademicCommunityGroup = group
            });
            remainingCharacters -= item.Text.Length;
        }
    }

    private static void ReportLookupCoverage(AcademicNotice notice, string alias, List<AiEvidence> evidence,
        bool sharedTranscript = false)
    {
        if (notice.LookupStatus is null) return;
        var requestedContext = (notice.Context ?? []).Concat(notice.RelatedContext ?? [])
            .Where(row => row.Source.MessageId != notice.Source.MessageId && !string.IsNullOrWhiteSpace(row.Text))
            .DistinctBy(row => row.Source.MessageId, StringComparer.Ordinal).ToArray();
        if (requestedContext.Length == 0) return;
        var included = evidence.Where(row => row.AcademicLinkedMaterial is null &&
                (sharedTranscript || row.AcademicContextFor == alias))
            .Select(row => row.AcademicMessageOrigin?.MessageId).ToHashSet(StringComparer.Ordinal);
        var delivered = requestedContext.Count(row => included.Contains(row.Source.MessageId));
        var excerpted = requestedContext.Count(row => row.IsExcerpt && included.Contains(row.Source.MessageId));
        var coverage = $" 本次请求实际随附 {delivered}/{requestedContext.Length} 条已取得的上下文。";
        if (excerpted > 0) coverage += $"其中 {excerpted} 条为节选。";
        var at = evidence.FindIndex(row => row.MessageId == alias);
        evidence[at] = evidence[at] with { AcademicLookupStatus = notice.LookupStatus + coverage };
    }

    private static ScheduleEvidence ReadExpandedSameGroupSchedule(AcademicNotice notice, AcademicNotice linked, string title,
        string quote, AcademicItemKind kind, DateOnly? currentDate, string? currentLocation)
    {
        if (linked.IsBackgroundOnlyContext || linked.Source.GroupId != notice.Source.GroupId ||
            linked.Source.SentAtUtc >= notice.Source.SentAtUtc || title.Length < 4 ||
            GenericTitle.IsMatch(title) || ProceduralTitle.IsMatch(title) ||
            PriorSchedule.IsMatch(quote) || Reschedule.IsMatch(quote) || Cancellation.IsMatch(quote)) return default;
        if (AcademicQuoteGrounding.Find(notice.Text, title, 96) is null ||
            AcademicQuoteGrounding.Find(linked.Text, title, 96) is not { } linkedTitle ||
            !AcademicHistoricalReference.IsPrimarySubject(linked.Text, linkedTitle)) return default;
        var sourceDay = DateOnly.FromDateTime(linked.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        var currentDay = DateOnly.FromDateTime(notice.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        var schedule = ReadSchedule(linkedTitle, linked.Text, kind, AcademicChange.Create, sourceDay);
        // An explicit future date must agree with this occurrence; no recurrence is inferred.
        if (schedule.Date is not { } date || date < currentDay || currentDate is { } current && current != date ||
            schedule.DateSource is not { } dateSource || !quote.Contains(dateSource, StringComparison.Ordinal) ||
            schedule.TimeSource is { } clock && !quote.Contains(clock, StringComparison.Ordinal)) return default;
        if (currentLocation is not null && (AcademicQuoteGrounding.Find(quote, currentLocation, 96) is null ||
            AcademicQuoteGrounding.Find(schedule.Evidence ?? quote, currentLocation, 96) is null)) return default;
        return schedule;
    }
}
