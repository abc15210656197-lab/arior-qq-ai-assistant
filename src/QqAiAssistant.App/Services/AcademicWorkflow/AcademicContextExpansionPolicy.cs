using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

[Flags]
internal enum AcademicInformationGap { None = 0, Subject = 1, Date = 2, Time = 4, Location = 8, Reference = 16 }

/// <summary>
/// One lookup round for one notice: what is missing, the terms to search, where to look, which round this is and how
/// many more context messages the notice may take.
/// </summary>
internal sealed record AcademicContextExpansionRequest(AcademicInformationGap MissingFields, IReadOnlyList<string> QueryTerms,
    AcademicLookupDirection Direction = AcademicLookupDirection.Search, int Round = 1, int RemainingMessages = int.MaxValue,
    int? WindowMinutes = null, IReadOnlyList<string>? ExpandItemIds = null, bool HasMessageLookup = true)
{
    internal bool ShouldExpand => MissingFields != AcademicInformationGap.None || ExpandItemIds is { Count: > 0 };
    internal IReadOnlyList<string> RequestedExpandItemIds => ExpandItemIds ?? [];
}

/// <summary>Identifies a reason for one bounded evidence search; it never supplies or confirms a missing value.</summary>
internal static class AcademicContextExpansionPolicy
{
    internal const int MaximumQueryTerms = 4;
    internal static bool IsGenericSubject(string title) => GenericSubject.IsMatch(title);
    internal const int MaximumQueryTermLength = 32;
    private const string Gap = @"未(?:能|知|明确|核实|确认|找到)|不(?:明|详|清楚)|待(?:核对|核实|确认|查)|缺(?:少|失)|无法|仍需|尚需|需要.{0,6}(?:核对|核实|确认|查)";
    private static readonly Regex SubjectGap = FieldGap("名称|主题|标题|具体事项|哪项|什么活动");
    private static readonly Regex DateGap = FieldGap("日期|哪天|截止时间|截止日期");
    private static readonly Regex TimeGap = FieldGap("时刻|几点|具体时间|准确时间|开始时间|活动时间");
    private static readonly Regex LocationGap = FieldGap("地点|教室|场地|地址|会议链接|会议号");
    private static readonly Regex GenericSubject = Pattern(
        @"^(?:(?:待核对|待核实|待确认|未明确|未知|不详)(?:的)?(?:学业)?(?:事项|日程|活动|安排|任务|名称)|" +
        @"(?:事项|日程|活动|安排|活动名称|名称|主题)(?:待核对|待核实|待确认|未明确|未知|不详)?|" +
        @"(?:报名|参加|参与|出席|前往|到场)(?:本次|这次|此次|该)?(?:活动|会议|讲座|培训|课程|比赛)|报名|待办|任务)[。！! ]*$");
    private static readonly Regex HistoryRequest = Pattern(
        @"(?:回查|查阅|查找|查看|查证|寻找|补查|需要|缺少|未找到).{0,18}(?:历史|之前|此前|上次|原通知|上下文|前文|原安排)|" +
        @"(?:历史|之前|此前|上次|原通知|上下文|前文|原安排).{0,18}(?:待查|待核对|待核实|需要查|需查|不足|不全|缺失)");
    private static readonly Regex UnboundReference = Pattern(@"这个|那个|该活动|该事项|上述|前述|上文|前文|上面的|前面的|之前那里|刚才那个");
    private static readonly Regex ScheduleOrAction = Pattern(@"活动|安排|日程|时间|日期|地点|场地|教室|提交|报名|上交|截止|集合|开会");
    private static readonly Regex PendingSchedule = Pattern(
        @"(?:时间|日期|日程|安排|活动).{0,12}(?:待定|暂定|未定|另行通知|后续通知|待通知|尚未确定)|" +
        @"(?:待定|暂定|未定).{0,12}(?:时间|日期|日程)|暂定.{0,16}(?:[0-9０-９]{1,4}[年月日点时]|(?:星期|周)[一二三四五六日天])|" +
        @"^(?:暂定|待定)|(?:时间|日期)以.{0,12}通知为准");
    private static readonly Regex PendingLocation = Pattern(@"(?:地点|教室|场地|地址).{0,12}(?:待定|暂定|未定|另行通知|后续通知|待通知)");
    private static readonly Regex AllDay = Pattern(@"全天|整天|全日|不限时间|时间不限|随时|不设固定时间");
    private static readonly Regex Deadline = Pattern(@"截止|截至|最迟|最晚|提交时间|上交时间|报名时间");
    private static readonly Regex LocationReference = Pattern(@"(?:地点|教室|场地|地址).{0,16}(?:之前|上次|原来|照旧|那里|前文|上文|上述|前述)|" +
        @"(?:上述|前述|上面|前面).{0,6}(?:地点|教室|场地|地址)|老地方");
    private static readonly Regex Words = Pattern(@"[\p{L}\p{N}]{2,32}");
    private static readonly Regex QueryFiller = Pattern(
        @"请问|想问|同学们|大家|有的|好的|收到|谢谢|这个|那个|这次|那次|该活动|上述|前述|之前|以前|此前|上次|原来|原先|" +
        @"历史|通知|安排|活动|时间|日期|时刻|地点|教室|场地|地址|名称|主题|待核对|待核实|待确认|待定|暂定|未知|不详|" +
        @"仍需|需要|核实|确认|哪里|那里|几点|什么时候|一样|还是|照旧|本周|这周|下周|今天|明天|后天|" +
        @"(?:星期|周)[一二三四五六日天]|凌晨|早上|上午|中午|下午|傍晚|晚上|[0-9０-９]{1,4}[年月日号点时分]|^的|的$|[吗么呢啊]$");

    internal static AcademicContextExpansionRequest Analyze(AcademicNotice notice, IReadOnlyList<AcademicCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(notice);
        ArgumentNullException.ThrowIfNull(candidates);
        var text = Bounded(notice.Text, 16_000);
        var reference = AcademicHistoricalReference.CanReuseSchedule(text);
        var gaps = AcademicInformationGap.None;
        if (candidates.Count == 0 && (reference || UnboundReference.IsMatch(text) && ScheduleOrAction.IsMatch(text)))
            gaps |= AcademicInformationGap.Reference;

        foreach (var candidate in candidates.Take(64))
        {
            if (candidate.Change == AcademicChange.Cancel) continue;
            var reason = Bounded(string.Join("\n", candidate.ReviewReason, candidate.Details), 2_000);
            var evidence = Bounded(string.Join("\n", candidate.Evidence, candidate.ScheduleEvidence?.Quote), 4_000);
            var title = candidate.DisplayTitle ?? candidate.Title;
            var subjectMissing = string.IsNullOrWhiteSpace(title) || GenericSubject.IsMatch(title.Trim()) || SubjectGap.IsMatch(reason);
            if (subjectMissing) gaps |= AcademicInformationGap.Subject;
            var asksHistory = HistoryRequest.IsMatch(reason);
            if (asksHistory) gaps |= AcademicInformationGap.Reference;
            var pending = PendingSchedule.IsMatch(evidence) || AcademicNoticeExtractor.HasProvisionalSchedule(candidate);
            var hasDate = candidate.Date is not null || candidate.DateOptions is { IsDefaultOrEmpty: false };
            if (!pending && candidate.UnrepresentableRange is null)
            {
                if (!hasDate && (candidate.Kind == AcademicItemKind.Event || DateGap.IsMatch(reason) ||
                    candidate.DateRole == AcademicDateRole.PublishedDeadlinePending || Deadline.IsMatch(evidence)))
                    gaps |= AcademicInformationGap.Date;
                // A day-only deadline and an explicit broad period (e.g. evening) are usable as written.
                // Search for a precise clock only when an event omitted it or asks to recover an earlier arrangement.
                if (candidate.Kind == AcademicItemKind.Event && candidate.Time is null && !AllDay.IsMatch(evidence) &&
                    (candidate.ScheduleWording is null || reference || TimeGap.IsMatch(reason)))
                    gaps |= AcademicInformationGap.Time;
            }
            if (string.IsNullOrWhiteSpace(candidate.Location) && !PendingLocation.IsMatch(evidence) &&
                (LocationGap.IsMatch(reason) || LocationReference.IsMatch(text))) gaps |= AcademicInformationGap.Location;
            if (reference && (subjectMissing || !hasDate || candidate.Time is null && !AllDay.IsMatch(evidence) ||
                LocationReference.IsMatch(text))) gaps |= AcademicInformationGap.Reference;
        }

        if (gaps == AcademicInformationGap.None) return new(gaps, []);
        return new(gaps, QueryTerms(notice, candidates));
    }

    private static IReadOnlyList<string> QueryTerms(AcademicNotice notice, IReadOnlyList<AcademicCandidate> candidates)
    {
        var context = (notice.Context ?? []).Where(item => item.Source.GroupId == notice.Source.GroupId &&
            item.Source.SentAtUtc <= notice.Source.SentAtUtc).Take(12).ToArray();
        var quotes = new[] { Bounded(notice.Text, 16_000), Bounded(notice.Source.GroupName, 256) }
            .Concat(context.Select(item => Bounded(item.Text, 4_000))).ToArray();
        var terms = new List<string>();
        foreach (var candidate in candidates.Take(64))
        {
            Add(AcademicHistoricalReference.SubjectWithoutCurrentLocation(candidate.DisplayTitle ?? candidate.Title, candidate.Location));
            // A reminder may omit the subject yet retain a searchable room or venue.
            // Use the model's value only when the source itself contains it.
            if (candidate.Location is { Length: > 0 } location && notice.Text.Contains(location, StringComparison.Ordinal))
                Add(location);
            Add(candidate.Course);
            Add(candidate.GroupCourse);
        }
        foreach (var quote in quotes.Take(1).Concat(context.OrderByDescending(item => item.IsExplicitReplyContext)
                     .Select(item => Bounded(item.Text, 4_000))))
        {
            foreach (Match word in Words.Matches(QueryFiller.Replace(quote, " ")))
                Add(word.Value.Trim().TrimEnd('的', '和', '与', '跟'));
            if (terms.Count == MaximumQueryTerms) break;
        }
        return terms.ToArray();

        void Add(string? proposed)
        {
            var term = proposed?.Trim(' ', '。', '！', '!', '？', '?', '：', ':', '“', '”', '"');
            if (terms.Count == MaximumQueryTerms || term is not { Length: >= 2 and <= MaximumQueryTermLength } ||
                term.Any(char.IsControl) || GenericSubject.IsMatch(term) ||
                string.IsNullOrWhiteSpace(QueryFiller.Replace(term, " ")) ||
                !quotes.Any(quote => quote.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
                terms.Any(existing => string.Equals(existing, term, StringComparison.OrdinalIgnoreCase))) return;
            terms.Add(term);
        }
    }

    private static string Bounded(string value, int maximum) => value.Length <= maximum ? value : value[..maximum];
    private static Regex FieldGap(string field) => Pattern("(?:" + field + ").{0,20}(?:" + Gap + ")|(?:" + Gap + ").{0,20}(?:" + field + ")");
    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        TimeSpan.FromSeconds(1));
}
