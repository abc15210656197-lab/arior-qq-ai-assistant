namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>Read earlier or later chat, search authorized messages, or find additional authorized saved cards.</summary>
internal enum AcademicLookupDirection { Earlier, Later, Search, SavedItems }

/// <summary>
/// The model's own statement, per notice, of whether its material was complete and what to fetch next. It names a
/// gap and where to look; it never supplies a value. Search terms are only retrieval hints.
/// </summary>
internal sealed record AcademicLookupRequest(bool Complete, AcademicInformationGap Missing,
    AcademicLookupDirection? Direction, IReadOnlyList<string> Terms, int? WindowMinutes = null, int? MaxMessages = null,
    IReadOnlyList<string>? ExpandItems = null)
{
    internal static readonly AcademicLookupRequest Done = new(true, AcademicInformationGap.None, null, []);
    internal IReadOnlyList<string> RequestedExpandItems => ExpandItems ?? [];
}

/// <summary>How many lookup rounds a notice may have and how many context messages it may hold in total.</summary>
internal sealed record AcademicLookupLimits(int Rounds, int MaxTotalMessages)
{
    /// <summary>One supplemental pass, the behaviour before the rule group options.</summary>
    internal static readonly AcademicLookupLimits SinglePass = new(1, AcademicNoticeExtractor.MaximumContextNotices);

    internal static AcademicLookupLimits From(AcademicReadingOptions options) =>
        new(options.LookupRounds == AcademicReadingOptions.Unlimited
                ? AcademicReadingOptions.UnlimitedLookupRoundsCap : options.LookupRounds,
            options.MaxTotalMessages == AcademicReadingOptions.Unlimited
                ? AcademicReadingOptions.UnlimitedContextCap : options.MaxTotalMessages);
}

/// <summary>
/// The interval one lookup round reads on one side of a notice. Each round widens the default window by one step
/// (four times the window, at least a day back or half a day forward), never past the rule group's lookup limit, never
/// before the authorized start and never after now.
/// </summary>
internal static class AcademicLookupWindow
{
    private static readonly TimeSpan MinimumEarlierStep = TimeSpan.FromDays(1);
    private static readonly TimeSpan MinimumLaterStep = TimeSpan.FromHours(12);

    internal static (DateTimeOffset Start, DateTimeOffset End)? Earlier(AcademicReadingOptions options, DateTimeOffset sentUtc,
        int round, DateTimeOffset authorizedStartUtc, int? windowMinutes = null)
    {
        var step = options.Before * 4 > MinimumEarlierStep ? options.Before * 4 : MinimumEarlierStep;
        var reach = windowMinutes is > 0 ? TimeSpan.FromMinutes(windowMinutes.Value) : options.Before + step * Math.Max(1, round);
        if (reach > options.MaximumBefore) reach = options.MaximumBefore;
        var earliest = options.EarliestLookup(sentUtc, authorizedStartUtc);
        var start = sentUtc - reach > earliest ? sentUtc - reach : earliest;
        return start < sentUtc ? (start, sentUtc) : null;
    }

    internal static (DateTimeOffset Start, DateTimeOffset End)? Later(AcademicReadingOptions options, DateTimeOffset sentUtc,
        int round, DateTimeOffset nowUtc, int? windowMinutes = null)
    {
        var step = options.After * 4 > MinimumLaterStep ? options.After * 4 : MinimumLaterStep;
        var reach = windowMinutes is > 0 ? TimeSpan.FromMinutes(windowMinutes.Value) : options.After + step * Math.Max(1, round);
        if (reach > options.MaximumAfter) reach = options.MaximumAfter;
        var end = sentUtc + reach < nowUtc ? sentUtc + reach : nowUtc;
        return end > sentUtc ? (sentUtc, end) : null;
    }
}

/// <summary>Closed counts for diagnostics only; no text.</summary>
internal sealed class AcademicLookupCounters
{
    internal int Rounds { get; set; }
    internal int MessagesAdded { get; set; }
    internal int ImagesRead { get; set; }
    internal int FilesRead { get; set; }
    internal int MediaUnread { get; set; }
}

/// <summary>Reads and checks the optional per-row lookup object of an extraction reply.</summary>
internal static class AcademicLookupReply
{
    internal const int MaximumTerms = 8;
    internal const int MaximumTermLength = 200;
    internal const int MaximumExpandItems = 8;
    internal const int MaximumExpandItemIdLength = 160;

    /// <summary>
    /// The model's request, or null when it made none. Unknown field values make the whole reply invalid, as for any other field.
    /// </summary>
    internal static AcademicLookupRequest? Read(bool? complete, IReadOnlyList<string?>? missing, string? direction,
        IReadOnlyList<string?>? terms, Func<Exception> invalid, int? windowMinutes = null, int? maxMessages = null,
        IReadOnlyList<string?>? expandItems = null)
    {
        if (complete == true) return AcademicLookupRequest.Done;
        if (complete is null && missing is null && direction is null && terms is null &&
            windowMinutes is null && maxMessages is null && expandItems is null) return null;
        if (windowMinutes is <= 0 || maxMessages is <= 0) throw invalid();
        if (missing is { Count: > 5 } || terms is { Count: > MaximumTerms } ||
            expandItems is { Count: > MaximumExpandItems }) throw invalid();
        var gaps = AcademicInformationGap.None;
        foreach (var field in missing ?? [])
            gaps |= field switch
            {
                "date" => AcademicInformationGap.Date,
                "time" => AcademicInformationGap.Time,
                "location" => AcademicInformationGap.Location,
                "subject" => AcademicInformationGap.Subject,
                "reference" => AcademicInformationGap.Reference,
                _ => throw invalid()
            };
        AcademicLookupDirection? where = direction switch
        {
            null => null,
            "earlier" => AcademicLookupDirection.Earlier,
            "later" => AcademicLookupDirection.Later,
            "search" => AcademicLookupDirection.Search,
            "saved_items" => AcademicLookupDirection.SavedItems,
            _ => throw invalid()
        };

        var queries = (terms ?? []).OfType<string>().Select(term => term.Trim())
            .Where(term => term.Length is >= 1 and <= MaximumTermLength && !term.Any(char.IsControl))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var itemsToExpand = (expandItems ?? []).OfType<string>().Select(id => id.Trim())
            .Where(id => id.Length is >= 1 and <= MaximumExpandItemIdLength && !id.Any(char.IsControl))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (gaps == AcademicInformationGap.None && where is null && queries.Length == 0 && itemsToExpand.Length == 0)
            return complete == false ? new(false, AcademicInformationGap.Reference, null, []) : null;
        return new(false, gaps == AcademicInformationGap.None ? AcademicInformationGap.Reference : gaps, where, queries,
            windowMinutes, maxMessages, itemsToExpand.Length == 0 ? null : itemsToExpand);
    }

}
