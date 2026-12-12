using System.Globalization;
using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static readonly Regex EventStart = Pattern("开始|举行|举办|召开|开考|开幕|开课|定于|安排在");
    // Group chats often write a cutoff as "ddl：", "最晚", "不晚于", "最晚于", or "截止至" instead of "截止".
    private const string ShorthandDeadline = @"不晚于|不迟于|最晚(?:于|在)?|最迟(?:于|在)?|[dD][dD][lL]|[dD]eadline|DEADLINE";
    private static readonly Regex DeadlineStatement = Pattern("截止(?:时间|日期|时刻|至|到)?|截至(?:至|到)?|" + ShorthandDeadline);

    private const string FieldDecoration = @"(?:[\p{So}\p{Sk}\p{M}\p{Cs}•·-]\s*)*";
    private const string ScheduleField =
        @"^\s*" + FieldDecoration + @"(?:活动|考试|讲座|会议|上课|补课|提交|报名|缴费|作业)?(?:(?:开始|截止)?(?:时间|日期|时刻)|截止)";
    private static readonly Regex ScheduleLine = Pattern(ScheduleField + @"\s*[：:]");
    private static readonly Regex ScheduleLink = Pattern(ScheduleField + @"\s*(?:[：:]|是|为|定在)\s*(?:暂定\s*)?$");
    private static readonly Regex DeadlinePrefix = Pattern(
        @"(?:截止(?:时间|日期|时刻|至|到)?|截至(?:至|到)?|" + ShorthandDeadline + @"|(?:提交|上交|报名|缴费|填写|填报)(?:时间|日期|时刻|截止))\s*(?:[：:为至于到在]\s*)?(?:[【［\[]\s*)?" +
        // "最晚本周日11.22" / "最晚礼拜天": a weekday may stand between the cutoff word and the date it names.
        @"(?:(?:(?:本|这|下)?(?:周|星期|礼拜))[一二三四五六日天]\s*)?$");
    private static readonly Regex DeadlineSuffix = Pattern(
        @"^\s*(?:[】］\]]\s*)?(?:(?:结束前|之前|以前|之内|前|内)(?:[\s，,。；】］\]]|请|须|需|交|将|把|完成|提交|上交|补交|核对|报名|填写|截止|$)|(?:提交|上交|补交|上传|交(?:[^，,。；;\r\n]{0,6}?(?:作业|报告|论文|材料|实验|线代|承诺书|表格|表单|登记表|申请表|报名表|资料))|填写|填报|缴费|报名(?:截止|结束)|完成|(?:将|把)[^，,。；;\r\n]{1,48}?(?:提交|上交|交到|交给|交至)))");

    private const string DayPeriodPattern = "凌晨|清晨|早上|上午|中午|下午|傍晚|晚上";
    private static readonly Regex DayPeriod = Pattern(DayPeriodPattern);
    private const string AllDayWordingPattern = "全天|整天|全日";
    private static readonly Regex AllDayWording = Pattern(AllDayWordingPattern);
    private static readonly Regex AllDayScheduleGap = Pattern(@"^\s*(?:[，,]\s*)?(?:(?:活动时间|时间|时段|当天|当日)\s*[:：]?\s*)?(?:[（(：:]\s*)?一?$");
    private const string DeadlineWordingEnding = "结束前|之前|以前|之内|前|内";
    private static readonly Regex BeforeTime = Pattern(@"^[ \t]*(?:" + DeadlineWordingEnding + ")");
    private static readonly Regex WrappedDeadlineLead = Pattern(@"^\s*(?:(?:请|须|需|务必)\s*)?(?:于|在)\s*[【［\[]\s*$");
    private static readonly Regex WrappedDeadlineAction = Pattern(@"^\s*(?:" + DeadlineWordingEnding +
        @")\s*[】］\]]\s*(?<action>[^【［\[，,。；;\r\n]{1,16})[【［\[]");
    private static readonly char[] ClosingScheduleBrackets = ['】', '］', ']'];
    private static readonly Regex ScheduleWordingPattern = Pattern("^(?:(?:" + RelativeDatePattern + "|" + AbsoluteDatePattern +
        @")[ \t]*(?:(?:" + DayPeriodPattern + @")[ \t]*)?(?:" + DeadlineWordingEnding + ")|(?:" +
        DayPeriodPattern + @")(?:[ \t]*(?:" + DeadlineWordingEnding + "))?|(?:" + AllDayWordingPattern + "))$");
    private static readonly Regex BareDateBoundary = Pattern("^(?:" + RelativeDatePattern + "|" + AbsoluteDatePattern + @")[ \t]*(?:之前|以前|前)$");
    private static readonly Regex ProvisionalTimePrefix = Pattern(@"(?:暂定|暫定|暂拟|待定)\s*(?:于|为|在)?\s*[：:]?\s*$");
    private static readonly Regex ProvisionalTimeSuffix = Pattern(@"^\s*(?:[（(]\s*(?:暂定|暫定|待定|待通知|待确认)\s*[）)]|(?:暂定|暫定|待定)(?:[，,。；;\r\n]|$))");
    private static readonly char[] ClauseBreaks = ['。', '；', ';', '\r', '\n'];
    private static readonly char[] SegmentBreaks = ['，', ',', '。', '；', ';', '\r', '\n'];

    private static string? ReadDatedWording(string clause, Match date, int limit)
    {
        var afterDate = date.Index + date.Length;
        var after = SkipDateAnnotation(clause, afterDate);
        var allDay = AllDayWording.Match(clause, after);
        if (allDay.Success && allDay.Index + allDay.Length <= limit &&
            AllDayScheduleGap.IsMatch(clause.AsSpan(after, allDay.Index - after)) &&
            !BeforeTime.IsMatch(clause.AsSpan(allDay.Index + allDay.Length)))
            return allDay.Value;
        var period = DayPeriod.Match(clause, after);
        var hasPeriod = IsAdjacent(clause, after, period) && period.Index + period.Length <= limit;
        if (hasPeriod) after = period.Index + period.Length;
        var before = ReadBeforeTime(clause, after);
        if (before > after && before <= limit && afterDate == SkipDateAnnotation(clause, afterDate))
            return clause[date.Index..before];
        return hasPeriod ? clause[period.Index..Math.Min(before, limit)] : null;
    }

    private static ScheduleEvidence ReadUndatedWording(QuoteContext context)
    {
        var clause = context.Clause;
        if (TimeToken.IsMatch(clause) || SeparateItem.IsMatch(clause)) return default;
        var words = DayPeriod.Matches(clause).Where(match => IsDateConnectedToQuote(clause, context, match)).ToArray();
        if (words is not [var period]) return default;
        var end = ReadBeforeTime(clause, period.Index + period.Length);
        var expanded = period.Index < context.Offset || end > context.EndOffset;
        return new(null, null, null, null, null, null, expanded ? clause.Trim() : null, false, clause[period.Index..end]);
    }

    private static int ReadBeforeTime(string clause, int after)
    {
        var bound = BeforeTime.Match(clause[after..]);
        return bound.Success && DeadlineSuffix.IsMatch(clause.AsSpan(after)) ? after + bound.Length : after;
    }

    internal static bool HasProvisionalSchedule(AcademicCandidate candidate)
    {
        return IsProvisional(candidate.Evidence) || candidate.ScheduleEvidence is { } linked && IsProvisional(linked.Quote);

        bool IsProvisional(string text)
        {
            if (candidate.ScheduleWording is { Length: > 0 } wording &&
                text.IndexOf(wording, StringComparison.Ordinal) is var start && start >= 0 &&
                HasProvisionalQualifier(text, start, wording.Length)) return true;
            foreach (Match clock in TimeToken.Matches(text))
            {
                if (ParseTimeWithImplicitPeriod(clock.Value, ImplicitPeriodPreceding(text, clock.Index),
                        allowEndOfDay: candidate.Time == AcademicClockTime.EndOfDay) is { } time &&
                    (time == candidate.Time || time == candidate.EndTime) &&
                    HasProvisionalQualifier(text, clock.Index, clock.Length)) return true;
            }
            return candidate.Date is { } day && ScheduleDateTokens(text) is [var date] &&
                (!AbsoluteDate.IsMatch(date.Value) || ParseDate(date.Value, day) == day) &&
                HasProvisionalQualifier(text, date.Index, date.Length);
        }
    }

    private static bool HasProvisionalQualifier(string text, int start, int length) =>
        ProvisionalTimePrefix.IsMatch(text.AsSpan(0, start)) || ProvisionalTimeSuffix.IsMatch(text.AsSpan(start + length));

    private static QuoteContext IncludeLabeledScheduleLines(QuoteContext context, string message)
    {
        var hasDate = ScheduleDateTokens(context.Clause).Length > 0;
        var hasTime = TimeToken.IsMatch(context.Clause);
        for (var field = 0; field < 2 && !(hasDate && hasTime); field++)
        {
            var end = context.AbsoluteStart - context.Offset + context.Clause.Length;
            var next = end;
            if (next < message.Length && message[next] is '。' or '；' or ';') next++;
            while (next < message.Length && message[next] is ' ' or '\t') next++;
            if (next >= message.Length || message[next] is not ('\r' or '\n')) break;
            next += message[next] == '\r' && next + 1 < message.Length && message[next + 1] == '\n' ? 2 : 1;
            var lineEnd = message.IndexOfAny(ClauseBreaks, next);
            var line = message[next..(lineEnd < 0 ? message.Length : lineEnd)];
            if (!ScheduleLine.IsMatch(line)) break;
            var lineHasDate = ScheduleDateTokens(line).Length > 0;
            var lineHasTime = TimeToken.IsMatch(line);
            if (!(lineHasDate || lineHasTime) || hasDate && lineHasDate || hasTime && lineHasTime) break;
            context = context with { Clause = context.Clause + message[end..next] + line };
            hasDate |= lineHasDate;
            hasTime |= lineHasTime;
        }
        return context;
    }

    private static bool IsTaskDeadline(string clause, Match date)
    {
        var before = date.Index == 0 ? 0 : clause.LastIndexOfAny(SegmentBreaks, date.Index - 1) + 1;
        if (DeadlinePrefix.IsMatch(clause.AsSpan(before, date.Index - before))) return true;
        var after = SkipDateAnnotation(clause, date.Index + date.Length);
        var clock = TimeToken.Match(clause, after);
        if (IsAdjacent(clause, after, clock))
        {
            after = clock.Index + clock.Length;
            var end = TimeToken.Match(clause, after);
            if (end.Success && (TimeRange.IsMatch(clause.AsSpan(after, end.Index - after)) ||
                OvernightTimeRange.IsMatch(clause.AsSpan(after, end.Index - after)))) after = end.Index + end.Length;
        }
        else
        {
            var period = DayPeriod.Match(clause, after);
            if (IsAdjacent(clause, after, period)) after = period.Index + period.Length;
        }
        return DeadlineSuffix.IsMatch(clause.AsSpan(after));
    }

    private static bool IsDateConnectedToQuote(string clause, QuoteContext context, Match date)
    {
        if (IsWithin(date, context.Offset, context.EndOffset)) return true;
        var end = date.Index + date.Length;
        if (end <= context.Offset)
        {
            var beforeQuote = clause.AsSpan(end, context.Offset - end);
            if (beforeQuote.IndexOfAny(SegmentBreaks) < 0) return true;
            var segmentStart = date.Index == 0 ? 0 : clause.LastIndexOfAny(SegmentBreaks, date.Index - 1) + 1;
            return clause.AsSpan(segmentStart, date.Index - segmentStart).Trim().IsEmpty &&
                (beforeQuote.Trim().SequenceEqual("，") || beforeQuote.Trim().SequenceEqual(","));
        }
        if (date.Index < context.EndOffset) return false;
        var afterQuote = clause.AsSpan(context.EndOffset, date.Index - context.EndOffset);
        var separator = afterQuote.LastIndexOfAny(SegmentBreaks);
        return separator < 0 || ScheduleLink.IsMatch(afterQuote[(separator + 1)..]);
    }

    private static bool IsWrappedDeadlineConnectedToQuote(string clause, QuoteContext context, Match date)
    {
        var afterDate = SkipDateAnnotation(clause, date.Index + date.Length);
        var clock = TimeToken.Match(clause, afterDate);
        if (!IsAdjacent(clause, afterDate, clock) || ParseTime(clock.Value, allowEndOfDay: true) != AcademicClockTime.EndOfDay)
            return false;

        var afterClock = clock.Index + clock.Length;
        var action = WrappedDeadlineAction.Match(clause[afterClock..]);
        if (!action.Success || !TaskLanguage.IsMatch(action.Groups["action"].ValueSpan)) return false;

        // A comma before "于【日期…前】" can join a request to its deadline. A comma inside
        // the action's own brackets can also separate parts of that same request.
        if (context.EndOffset <= date.Index)
        {
            var lead = clause.AsSpan(context.EndOffset, date.Index - context.EndOffset);
            return WrappedDeadlineLead.IsMatch(lead[(lead.LastIndexOfAny(SegmentBreaks) + 1)..]) &&
                TaskLanguage.IsMatch(clause.AsSpan(context.Offset, context.EndOffset - context.Offset));
        }
        var actionStart = afterClock + action.Length;
        var actionVerb = afterClock + action.Groups["action"].Index;
        if (context.Offset < actionVerb) return false;
        var actionEnd = clause.IndexOfAny(ClosingScheduleBrackets, actionStart);
        return actionEnd >= context.Offset && (actionEnd >= context.EndOffset ||
            clause.AsSpan(actionEnd + 1, context.EndOffset - actionEnd - 1).IndexOfAny(SegmentBreaks) < 0);
    }

    private static bool IsWithin(Match match, int from, int to) => match.Index >= from && match.Index + match.Length <= to;

    private static bool IsVerifiedEndOfDayDeadline(ReplyItem item, ScheduleEvidence inferred, string original)
    {
        if (item.DateWasLeftBlank || item.TimeWasLeftBlank ||
            inferred.Time != AcademicClockTime.EndOfDay || inferred.Date is not { } day ||
            !IsQuotedToken(item.DateQuote, inferred.DateSource) || !IsQuotedToken(item.TimeQuote, inferred.TimeSource))
            return false;

        // The inferred date and clock come from one verified deadline in the original.
        // Accept verbatim quotes with surrounding labels and restore the day boundary commonly normalized by a model.
        if (item.Date is null || item.Date == day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            return item.Time is null or AcademicClockTime.EndOfDayText;

        return item.Time == "00:00" && day != DateOnly.MaxValue &&
            item.Date == day.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        bool IsQuotedToken(string? quote, string? token) => quote is null ||
            token is not null && quote.Contains(token, StringComparison.Ordinal) && original.Contains(quote, StringComparison.Ordinal);
    }
}
