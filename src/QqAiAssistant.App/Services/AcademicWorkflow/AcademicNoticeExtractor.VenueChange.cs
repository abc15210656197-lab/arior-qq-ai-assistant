using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static readonly Regex VenueChange = Pattern(
        @"(?:地点|场地|会场|教室|场馆|地址)\s*(?:现|已)?\s*(?:更改|变更|改|调整|更换|迁移)(?:为|至|到)");

    internal static DateOnly? ReadConfirmedVenueChangeDate(string evidence, string location, DateTimeOffset sent)
    {
        if (sent == default || TimeToken.IsMatch(evidence) || ProposedChange.IsMatch(evidence) || Uncertain.IsMatch(evidence) ||
            Cancellation.IsMatch(evidence) || SeparateItem.IsMatch(evidence))
            return null;

        foreach (var segment in evidence.Split(SegmentBreaks, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var match = VenueChange.Match(segment);
            if (!match.Success) continue;
            var destination = segment.AsSpan(match.Index + match.Length).TrimStart();
            if (!destination.IsEmpty && destination[0] is '【' or '《' or '“' or '「' or '(' or '（')
                destination = destination[1..].TrimStart();
            if (!destination.StartsWith(location, StringComparison.Ordinal)) continue;
            var remainder = destination[location.Length..].TrimStart();
            if (!remainder.IsEmpty && remainder[0] is not ('】' or '》' or '”' or '」' or ')' or '）' or '！' or '!' or '。'))
                continue;
            var localDate = DateOnly.FromDateTime(sent.ToOffset(BeijingOffset).DateTime);
            var dates = ScheduleDateTokens(segment).Select(token => ParseDate(token.Value, localDate))
                .Distinct().ToArray();
            return dates is [var date] && date is { } resolved && resolved >= localDate ? resolved : null;
        }
        return null;
    }
}
