namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static AcademicScheduleEvidence? ReadLocationEvidence(string? location, string? locationQuote, string? locationSource,
        AcademicNotice notice, IReadOnlyDictionary<string, AcademicNotice>? context, AcademicNotice defaultSource, string defaultQuote,
        string? sourceAlias = null)
    {
        if (!IsText(location, 200)) return null;
        var pointsToCurrent = locationSource is null || sourceAlias is not null && locationSource == sourceAlias;
        if (pointsToCurrent && locationQuote is null)
        {
            var original = AcademicQuoteGrounding.Find(defaultQuote, location.Trim(), 200);
            return original is null ? null : new(defaultSource.Source, original) { LinkedMaterial = defaultSource.LinkedMaterial };
        }
        var source = pointsToCurrent ? notice : context?.GetValueOrDefault(locationSource!);
        if (source is null || source.Source.GroupId != notice.Source.GroupId || source.IsBackgroundOnlyContext ||
            source.LinkedMaterialUnread || source.LinkedMaterial is not null && !IsBoundLinkedMaterial(notice, source) ||
            !IsText(locationQuote, 600, multiline: true)) return null;
        var quote = AcademicQuoteGrounding.Find(source.Text, locationQuote, 600);
        return quote is not null && AcademicQuoteGrounding.Find(quote, location.Trim(), 200) is not null
            ? new(source.Source, quote) { LinkedMaterial = source.LinkedMaterial }
            : null;
    }
}
