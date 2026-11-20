using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal static partial class AcademicNoticeRelevance
{
    internal const string LearnedReasonPrefix = "根据你的处理习惯 · ";
    internal static IReadOnlyDictionary<string, string> Classify(AcademicWorkflowSnapshot workflow,
        AcademicProfile profile, IReadOnlySet<string> kept, string? workspaceMemory = null,
        IReadOnlySet<string>? communityGroupIds = null, IReadOnlyDictionary<string, AcademicLearnedMemory>? learnedRules = null,
        string? onlyItemId = null)
    {
        var groups = workflow.GroupIds.ToHashSet(StringComparer.Ordinal);
        var unrelated = new Dictionary<string, string>(StringComparer.Ordinal);
        var fingerprint = MemoryFingerprint(workspaceMemory);
        foreach (var item in workflow.Items)
        {
            if (onlyItemId is not null && item.Id != onlyItemId) continue;
            if (item.Disposition is AcademicItemDisposition.Unrelated)
            {
                unrelated[item.Id] = item.MarkedUnrelated ? "你已将这条通知移到与我无关。" : "此事项归入与我无关。";
                continue;
            }
            if (item.Disposition is not null) continue;
            if (item.IsManual || item.Timetable is not null || item.IsCompleted ||
                item.Status is AcademicItemStatus.Dismissed or AcademicItemStatus.Cancelled || item.Sources.Count == 0 ||
                !IsInRelevantSourceScope(item, groups, communityGroupIds)) continue;
            if (item.MarkedUnrelated)
            {
                unrelated[item.Id] = "你已将这条通知移到与我无关。";
                continue;
            }
            if (item.IsAdopted || kept.Contains(item.Id)) continue;
            var value = item.Value;
            var hint = fingerprint is not null && value.MemoryRelevance is { } saved &&
                saved.MemoryFingerprint == fingerprint && IsValidMemoryHint(value, saved) &&
                workspaceMemory!.Contains(saved.MemoryQuote, StringComparison.Ordinal) ? saved : null;
            // A model classification cannot override a user-confirmed gender and a clear, exclusive instruction.
            var reason = hint?.Kind == AcademicRelevanceKind.Relevant
                ? GenderExclusionReason(value, profile) : ExclusionReason(value, profile);
            reason ??= SplitGenderSubmissionReason(item, workflow.Items, profile, groups, communityGroupIds);
            if (reason is null && hint?.Kind == AcademicRelevanceKind.Unrelated)
                reason = MemoryExclusionReason(value, profile, hint);
            if (reason is null && item.PreviousValues?.Any(revision =>
                    revision.Value.Date != value.Date || revision.Value.Time != value.Time ||
                    revision.Value.EndTime != value.EndTime || revision.Value.Location != value.Location) != true &&
                value.LearnedRelevance is { } learned &&
                IsValidLearnedHint(value, learned) && learnedRules?.GetValueOrDefault(learned.RuleId) is { } rule &&
                rule.GroupIds is [var group] && group == learned.GroupId &&
                item.Sources.All(source => source.GroupId == learned.GroupId) &&
                item.Sources.Any(source => source.MessageId == learned.MessageId))
                reason = LearnedReasonPrefix + learned.Reason;
            if (reason is not null) unrelated[item.Id] = reason;
        }
        return unrelated;
    }

    internal static bool CanMarkUnrelated(AcademicItem item) => !item.IsManual && item.Timetable is null &&
        !item.IsCompleted && item.Sources.Count != 0 &&
        item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review;

    internal static bool IsValidLearnedHint(AcademicCandidate candidate, AcademicLearnedRelevance hint) =>
        candidate.Change == AcademicChange.Create && !candidate.HasUnresolvedScheduleChange &&
        candidate.DateRole is not (AcademicDateRole.Deadline or AcademicDateRole.ExamStartCutoff) &&
        IsSingleLine(hint.RuleId, 160) && IsSingleLine(hint.GroupId, 160) && IsSingleLine(hint.MessageId, 160) &&
        !string.IsNullOrWhiteSpace(hint.Quote) && hint.Quote.Length <= 1200 && IsSingleLine(hint.Reason, 160) &&
        candidate.Evidence.Contains(hint.Quote, StringComparison.Ordinal);

    internal static AcademicLearnedRelevance? CarryLearnedHint(AcademicCandidate candidate, AcademicLearnedRelevance? hint) =>
        hint is not null && IsValidLearnedHint(candidate, hint) ? hint : null;

    private static bool IsInRelevantSourceScope(AcademicItem item, IReadOnlySet<string> officialGroupIds,
        IReadOnlySet<string>? communityGroupIds)
    {
        var official = item.Sources.Where(source => !source.IsCommunity).ToArray();
        // A corroborated item's current value comes from its official notice. Other sources remain attached for reference.
        return official.Length != 0 ? official.All(source => officialGroupIds.Contains(source.GroupId)) :
            communityGroupIds is not null && item.Sources.All(source => communityGroupIds.Contains(source.GroupId));
    }

    internal static string? MemoryFingerprint(string? markdown) => string.IsNullOrWhiteSpace(markdown)
        ? null : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(markdown)));

    internal static bool IsValidMemoryHint(AcademicCandidate candidate, AcademicMemoryRelevance hint) =>
        Enum.IsDefined(hint.Kind) && hint.MemoryFingerprint is { Length: 64 } fingerprint &&
        fingerprint.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f') &&
        IsSingleLine(hint.AudienceQuote, 96) && IsSingleLine(hint.MemoryQuote, 120) && IsSingleLine(hint.Reason, 160) &&
        candidate.Evidence.Contains(hint.AudienceQuote, StringComparison.Ordinal);

    private static bool IsSingleLine(string? value, int maxLength) => !string.IsNullOrWhiteSpace(value) &&
        value.Length <= maxLength && !value.Any(char.IsControl);

    internal static bool AllowsUnrelatedFromOriginal(string evidence)
    {
        if (string.IsNullOrWhiteSpace(evidence) || BroadOrConditional().IsMatch(evidence)) return false;
        var clauses = ExplicitAudience().Matches(evidence);
        return clauses.Count == 0 || clauses.Count == 1 && !AlternativeAudience().IsMatch(clauses[0].Groups[1].Value);
    }

    private static string? MemoryExclusionReason(AcademicCandidate candidate, AcademicProfile profile, AcademicMemoryRelevance hint)
    {
        if (!AllowsUnrelatedFromOriginal(candidate.Evidence) || ScopedAudience(candidate) is not { } audience ||
            AlternativeAudience().IsMatch(audience) || OpenRange().IsMatch(audience) ||
            candidate.Audience is not { } groundedAudience || !hint.AudienceQuote.Contains(groundedAudience, StringComparison.Ordinal) ||
            !audience.Contains(groundedAudience, StringComparison.Ordinal) || HasConfirmedMatch(candidate, profile, audience)) return null;
        return hint.Reason;
    }

    private static bool HasConfirmedMatch(AcademicCandidate candidate, AcademicProfile profile, string audience)
    {
        var target = Normalize(audience);
        var targetClasses = ClassNumber().Matches(target);
        if ((profile.AudienceMemberships ?? []).Any(membership => ContainsLabel(target, membership))) return true;

        if ((target.Contains("行政班", StringComparison.Ordinal) || TechnologyTrack().IsMatch(target)) &&
            MatchesClass(targetClasses, profile.ClassName)) return true;
        if (candidate.Course is { Length: > 0 } course && candidate.Evidence.Contains(course, StringComparison.Ordinal))
        {
            var key = AcademicProfileDiscoveryService.CourseKey(course);
            if (key.Length != 0 && profile.Courses.Any(enrollment => AcademicProfileDiscoveryService.CourseKey(enrollment.Name) == key &&
                (MatchesClass(targetClasses, enrollment.Section) || ContainsLabel(target, enrollment.Teacher) ||
                 !target.Contains('班') && !target.Contains('组')))) return true;
        }
        if (target.Contains('班') || target.Contains('组')) return false;
        var ownCohort = Cohort().Match(Normalize(profile.Cohort));
        return ownCohort.Success && target.Contains(ownCohort.Value, StringComparison.Ordinal) ||
            ContainsLabel(target, profile.College) || (Normalize(profile.Gender) switch
            {
                "男" or "男生" => target.EndsWith("男生", StringComparison.Ordinal),
                "女" or "女生" => target.EndsWith("女生", StringComparison.Ordinal),
                _ => false
            });
    }

    private static bool ContainsLabel(string target, string? label) => Normalize(label) is { Length: >= 2 } key &&
        target.Contains(key, StringComparison.Ordinal);

    private static bool MatchesClass(MatchCollection targetClasses, string? ownClass)
    {
        var own = ClassNumber().Match(Normalize(ownClass));
        return own.Success && targetClasses.Any(match =>
            match.Groups[1].Value.TrimStart('0') == own.Groups[1].Value.TrimStart('0'));
    }

    internal static string? ExclusionReason(AcademicCandidate candidate, AcademicProfile profile)
    {
        var evidence = candidate.Evidence;
        if (GenderExclusionReason(candidate, profile) is { } genderReason) return genderReason;
        if (ScopedAudience(candidate) is not { } audience) return null;
        var normalizedAudience = Normalize(audience);
        foreach (var excluded in profile.ExcludedAudiences ?? [])
        {
            var label = Normalize(excluded);
            if (label.Length < 2 || !normalizedAudience.Contains(label, StringComparison.Ordinal) ||
                AlternativeAudience().IsMatch(audience)) continue;
            if ((profile.AudienceMemberships ?? []).Any(membership =>
                normalizedAudience.Contains(Normalize(membership), StringComparison.Ordinal))) return null;
            return $"通知面向你已排除的对象 · {excluded}";
        }

        var myYear = Cohort().Match(Normalize(profile.Cohort));
        var years = Cohort().Matches(normalizedAudience).Select(match => match.Groups[1].Value).Distinct().ToArray();
        if (myYear.Success && years.Length > 0 && !years.Contains(myYear.Groups[1].Value) &&
            !OpenRange().IsMatch(audience) && !AlternativeAudience().IsMatch(audience))
            return $"通知面向 {string.Join('、', years)} 级";

        var college = College().Match(normalizedAudience);
        var myCollege = College().Match(Normalize(profile.College));
        // "本书院", "各书院", "五大书院" name no particular college, so they never exclude the user.
        if (college.Success && myCollege.Success && !GenericCollege().IsMatch(college.Value) && college.Value != myCollege.Value &&
            !normalizedAudience.Contains(myCollege.Value, StringComparison.Ordinal) && !AlternativeAudience().IsMatch(audience))
            return $"通知面向{college.Value}";

        if (candidate.Course is { Length: > 0 } course && evidence.Contains(course, StringComparison.Ordinal))
        {
            var key = AcademicProfileDiscoveryService.CourseKey(course);
            var possibleCourses = profile.Courses.Where(entry => IsPossibleCourseMatch(key,
                AcademicProfileDiscoveryService.CourseKey(entry.Name))).ToArray();
            if (key.Length >= 2 && possibleCourses.Length == 0 && profile.IsCourseListComplete &&
                CourseEnrollment().IsMatch(audience) && audience.Contains(course, StringComparison.Ordinal) &&
                !AlternativeAudience().IsMatch(audience)) return $"通知面向修读{course}的同学";
            if (possibleCourses is [var enrolled] && AcademicProfileDiscoveryService.CourseKey(enrolled.Name) == key &&
                !ContainsLabel(normalizedAudience, enrolled.Teacher) &&
                ClassRestriction(enrolled.Section, audience) is { } section) return $"通知面向{enrolled.Name} {section}班";
        }

        if ((normalizedAudience.Contains("行政班", StringComparison.Ordinal) ||
             TechnologyTrack().IsMatch(normalizedAudience) && TechnologyTrack().IsMatch(Normalize(profile.ClassName) + Normalize(profile.MajorOrTrack))) &&
            ClassRestriction(profile.ClassName, audience) is { } otherClass)
            return $"通知面向行政班 {otherClass}班";
        return null;
    }

    private static string? GenderExclusionReason(AcademicCandidate candidate, AcademicProfile profile)
    {
        if (ConfirmedGender(profile) is not { } own) return null;
        var other = own == "男生" ? "女生" : "男生";
        var evidence = candidate.Evidence;
        if (!AllowsUnrelatedFromOriginal(evidence) || GenderBroadAudience().IsMatch(evidence) ||
            evidence.Contains(own, StringComparison.Ordinal) || evidence.Contains(own[0] + "同学", StringComparison.Ordinal))
            return null;

        if (ScopedAudience(candidate) is { } scoped && Normalize(scoped).EndsWith(other, StringComparison.Ordinal) &&
            !Normalize(scoped).Contains(own[0]) && !AlternativeAudience().IsMatch(scoped))
            return $"通知仅面向{other}";

        var audience = candidate.Audience?.Trim();
        var normalized = Normalize(audience);
        if (audience is null || !evidence.Contains(audience, StringComparison.Ordinal) ||
            ExplicitAudience().IsMatch(evidence) ||
            normalized != other && normalized != other + "同学") return null;
        var clauses = GenderInstruction().Matches(evidence);
        return clauses.Count == 1 && clauses[0].Groups["audience"].Value == other ? $"通知仅面向{other}" : null;
    }

    private static string? SplitGenderSubmissionReason(AcademicItem item, IReadOnlyList<AcademicItem> items,
        AcademicProfile profile, IReadOnlySet<string> officialGroupIds, IReadOnlySet<string>? communityGroupIds)
    {
        if (ConfirmedGender(profile) is not { } own || item.Value.Kind != AcademicItemKind.Task ||
            item.Value.Change != AcademicChange.Create || BroadOrConditional().IsMatch(item.Value.Evidence)) return null;
        var other = own == "男生" ? "女生" : "男生";
        if (Normalize(item.Value.Audience) != other) return null;

        var split = SplitGenderSubmission().Match(item.Value.Evidence.Trim());
        if (!split.Success || split.Groups["own"].Value != own || split.Groups["other"].Value != other) return null;
        var ownClause = split.Groups["ownClause"].Value;
        var communityOnly = item.Sources.All(source => source.IsCommunity);

        // This mixed original can be split only when the applicable instruction is independently retained in the same source.
        var ownItemExists = items.Any(sibling => sibling.Id != item.Id && sibling.Value.Kind == AcademicItemKind.Task &&
            sibling.Value.Change == AcademicChange.Create && sibling.Status is AcademicItemStatus.Active or AcademicItemStatus.Review or AcademicItemStatus.Preview &&
            Normalize(sibling.Value.Audience) == own && sibling.Value.Evidence.Trim().TrimEnd('。', '！', '？') == ownClause &&
            IsInRelevantSourceScope(sibling, officialGroupIds, communityGroupIds) &&
            item.Sources.Any(anchor => anchor.IsCommunity == communityOnly && sibling.Sources.Any(source =>
                source.IsCommunity == anchor.IsCommunity && source.GroupId == anchor.GroupId && source.MessageId == anchor.MessageId)));
        return ownItemExists ? $"这条事项仅面向{other}，同一通知中适用于你的事项已单独保留" : null;
    }

    private static string? ConfirmedGender(AcademicProfile profile) => Normalize(profile.Gender) switch
    {
        "男" or "男生" => "男生",
        "女" or "女生" => "女生",
        _ => null
    };

    private static string? ScopedAudience(AcademicCandidate candidate)
    {
        var evidence = candidate.Evidence;
        if (BroadOrConditional().IsMatch(evidence)) return null;
        var clauses = ExplicitAudience().Matches(evidence);
        if (clauses.Count == 1) return clauses[0].Groups[1].Value.Trim();
        var audience = candidate.Audience?.Trim();
        return clauses.Count == 0 && !string.IsNullOrWhiteSpace(audience) && IsTargetedInstruction(audience, evidence) ? audience : null;
    }

    private static string? ClassRestriction(string? own, string audience)
    {
        if (OpenRange().IsMatch(audience) || AlternativeAudience().IsMatch(audience)) return null;
        var ownClass = ClassNumber().Match(Normalize(own));
        var target = ClassNumber().Matches(Normalize(audience));
        if (!ownClass.Success || target.Count != 1) return null;
        var ownNumber = ownClass.Groups[1].Value.TrimStart('0');
        var other = target[0].Groups[1].Value.TrimStart('0');
        return ownNumber == other ? null : other;
    }

    private static bool IsTargetedInstruction(string audience, string evidence)
    {
        if (!TargetGroup().IsMatch(audience)) return false;
        var start = evidence.IndexOf(audience, StringComparison.Ordinal);
        if (start < 0) return false;
        var suffix = evidence.AsSpan(start + audience.Length).TrimStart(" ，,：:".AsSpan());
        return TargetAction().IsMatch(suffix);
    }

    private static bool IsPossibleCourseMatch(string key, string enrolled) => key == enrolled ||
        key.Length >= 2 && enrolled.Length >= 2 &&
        (key.StartsWith(enrolled, StringComparison.Ordinal) || enrolled.StartsWith(key, StringComparison.Ordinal));

    private static string Normalize(string? value) => value is null ? string.Empty :
        string.Concat(value.Normalize(NormalizationForm.FormKC).Where(character => !char.IsWhiteSpace(character)));

    [GeneratedRegex(@"(?:仅限|只限|限于|仅面向|只面向|面向|仅适用于)\s*([^，,。！？；;：:\r\n]{2,80})", RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitAudience();
    [GeneratedRegex(@"全体|所有同学|所有学生|全校|不限|都可以|均可|也可报名|也可参加|同样可|均适用|或(?:接收|接受|允许)|除[^，。]{0,20}(?:之外|外)|不含|不包括|非|无需|不需要|勿报|不要报名", RegexOptions.CultureInvariant)]
    private static partial Regex BroadOrConditional();
    [GeneratedRegex(@"或|以及|另有|同时面向|、|[和及](?=\p{Nd}|其余|其他|男生|女生)|等(?:班|同学|学生|人员)", RegexOptions.CultureInvariant)]
    private static partial Regex AlternativeAudience();
    [GeneratedRegex(@"及以上|及以下|以后|以前|起|至|到|[-–—~～]", RegexOptions.CultureInvariant)]
    private static partial Regex OpenRange();
    [GeneratedRegex(@"(?<!\d)(20\d{2})级", RegexOptions.CultureInvariant)]
    private static partial Regex Cohort();
    [GeneratedRegex(@"[\p{IsCJKUnifiedIdeographs}]{1,10}书院", RegexOptions.CultureInvariant)]
    private static partial Regex College();
    [GeneratedRegex(@"(?:本|各|全|诸|所有|全体|每个|各个|[一二三四五六七八九十两]大|[0-9一二三四五六七八九十两]个)书院$", RegexOptions.CultureInvariant)]
    private static partial Regex GenericCollege();
    [GeneratedRegex(@"(?<!\d)(\d{1,2})班", RegexOptions.CultureInvariant)]
    private static partial Regex ClassNumber();
    [GeneratedRegex(@"(?:技术科学|技科)", RegexOptions.CultureInvariant)]
    private static partial Regex TechnologyTrack();
    [GeneratedRegex(@"(?:修读|修习|选修|已选|选了).{1,45}(?:的同学|的学生)", RegexOptions.CultureInvariant)]
    private static partial Regex CourseEnrollment();
    [GeneratedRegex(@"(?:同学|学生|成员|人员|本科生|研究生|女生|男生)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex TargetGroup();
    [GeneratedRegex(@"^(?:请|须|务必|需要|应当|填写|提交|参加|完成|报名|到场)", RegexOptions.CultureInvariant)]
    private static partial Regex TargetAction();
    [GeneratedRegex(@"男女|女男|所有人|全班|全员|大家|同学们|每位同学|各位同学|各班同学|其他(?:同学|学生|人员)|其余(?:同学|学生|人员)", RegexOptions.CultureInvariant)]
    private static partial Regex GenderBroadAudience();
    [GeneratedRegex(@"(?:^|[，,。；;！？\r\n])\s*(?<audience>女生|男生)(?:同学)?\s*(?:同(?:一个|个|一|样)时间\s*(?:交给|上交|提交)|可[于在][^，,。；;！？\r\n]{1,36}?领取)", RegexOptions.CultureInvariant)]
    private static partial Regex GenderInstruction();
    [GeneratedRegex(@"^(?<ownClause>请(?<own>男生|女生)于[^，,。；;！？\r\n]{1,120}将[^，,。；;！？\r\n]{1,50}交到[^，,。；;！？\r\n]{1,40})[，,]\s*(?<other>男生|女生)同(?:个|一)时间交给[^，,。；;！？\r\n]{1,40}[。！？]?$", RegexOptions.CultureInvariant)]
    private static partial Regex SplitGenderSubmission();
}
