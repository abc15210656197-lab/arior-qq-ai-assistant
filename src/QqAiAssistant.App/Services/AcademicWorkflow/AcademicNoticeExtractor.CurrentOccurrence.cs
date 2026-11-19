using System.Globalization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static ScheduleEvidence ReadCurrentOccurrenceSchedule(ReplyItem item, string message, AcademicItemKind kind,
        AcademicChange change, DateOnly localDate)
    {
        // A single quoted answer can describe several sessions without punctuation. Bind a
        // proposed date to its uniquely named current venue before reusing the usual parser.
        if (kind != AcademicItemKind.Event || change != AcademicChange.Create ||
            !AcademicHistoricalReference.NeedsLookup(message) || HistoricalNamedBranch.IsMatch(item.Evidence) ||
            Ground(item.Location, item.Evidence, 96) is not { Length: >= 2 } location ||
            !DateOnly.TryParseExact(item.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var proposed))
            return default;
        var dates = ScheduleDateTokens(item.Evidence);
        var venue = item.Evidence.IndexOf(location, StringComparison.Ordinal);
        if (dates.Length < 2 || dates.Count(match => match.Value == item.DateQuote) != 1 ||
            venue < 0 || item.Evidence.Contains('或') ||
            item.Evidence.IndexOf(location, venue + location.Length, StringComparison.Ordinal) >= 0) return default;
        var index = Array.FindIndex(dates, match => match.Value == item.DateQuote);
        var selected = dates[index];
        if (ParseDate(selected.Value, localDate) != proposed || proposed < localDate) return default;
        var end = index + 1 < dates.Length ? dates[index + 1].Index : item.Evidence.Length;
        if (venue < selected.Index + selected.Length || venue + location.Length > end) return default;
        var branch = item.Evidence[selected.Index..end].Trim();
        var schedule = ReadSchedule(branch, branch, kind, change, localDate);
        return schedule.Date == proposed && schedule.UnrepresentableRange is null
            ? schedule with { Evidence = item.Evidence } : default;
    }
}
