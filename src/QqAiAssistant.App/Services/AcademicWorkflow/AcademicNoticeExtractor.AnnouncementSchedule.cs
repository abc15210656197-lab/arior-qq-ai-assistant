using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static readonly Regex AnnouncementSectionHeading = Pattern(
        @"^\s*" + FieldDecoration + @"(?:【|#{1,6}\s|第[一二三四五六七八九十0-9]+[项场部分]|[一二三四五六七八九十0-9]+[、.．])");

    private static QuoteContext IncludeAnnouncementScheduleFields(QuoteContext context, string message,
        string? topic, DateOnly localDate)
    {
        // A single-event announcement often puts its labeled time after several descriptive
        // paragraphs. Only bridge that layout when the first line identifies this event and
        // the remaining text has one unambiguous schedule, without another event/section.
        if (!IsText(message, 1200, multiline: true) || topic is not { Length: >= 4 } ||
            GenericTitle.IsMatch(topic) || ProceduralTitle.IsMatch(topic) ||
            ScheduleDateTokens(context.Clause).Any(match => ParseDate(match.Value, localDate) is not null))
            return context;

        var lines = message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2 || !ContainsTopic(lines[0], topic) ||
            !context.Clause.Contains(topic, StringComparison.Ordinal)) return context;
        var headingEnd = message.IndexOf(lines[0], StringComparison.Ordinal) + lines[0].Length;
        if (context.AbsoluteStart >= headingEnd) return context;

        var body = message[headingEnd..];
        if (SeparateItem.IsMatch(body) || PriorSchedule.IsMatch(body) || Reschedule.IsMatch(body) ||
            Cancellation.IsMatch(body) || lines.Skip(1).Any(AnnouncementSectionHeading.IsMatch) ||
            HistoricalNamedBranch.Matches(body).Any(match => !match.Value.Contains(topic, StringComparison.Ordinal)))
            return context;

        var fields = lines.Skip(1).Where(line => ScheduleLine.IsMatch(line)).ToArray();
        if (fields.Length is < 1 or > 2) return context;
        var datedFields = fields.Where(line => ScheduleDateTokens(line)
            .Any(match => ParseDate(match.Value, localDate) is not null)).ToArray();
        if (datedFields.Length != 1 || fields.Count(TimeToken.IsMatch) != 1) return context;
        var fieldDates = ScheduleDateTokens(datedFields[0]).Where(match => ParseDate(match.Value, localDate) is not null).ToArray();
        if (fieldDates.Length != 1 || ScheduleDateTokens(message)
            .Count(match => ParseDate(match.Value, localDate) is not null) != 1) return context;

        return context with
        {
            Clause = message,
            Offset = context.AbsoluteStart,
            EndOffset = context.AbsoluteStart + context.EndOffset - context.Offset
        };
    }
}
