using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private const int MaximumLayeredHeadline = 16;
    private const int MaximumLayeredPoints = 3;
    private const int MaximumLayeredLine = 24;
    private const int MaximumKeyDateQuote = 600;

    // Phrases not specific enough for a DateOnly still need a verbatim match when used in card prose.
    private static readonly Regex ApproximateCardDate = Pattern(
        @"昨天|昨日|大前天|前天|今晨|今午|昨晚|(?:本|这|下|上)周末|周末|(?:本|下)月底|月底|月初|月中|上旬|中旬|下旬|(?:本|这|下|上)(?:周|星期|礼拜|月)|[0-9０-９]{4}年|[0-9０-９]{1,2}月(?:份|初|末|底)?");
    private static readonly Regex BareCardDay = new(
        @"(?<![0-9０-９])[0-9０-９]{1,2}(?:日|号(?![楼门]|宿舍|教学楼|考场|机房|窗口))",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal static AcademicCardLayeredText? ValidateLayeredText(AcademicLayeredReply reply,
        IReadOnlyList<AcademicNotice> allowedSources) => ValidateLayeredText(reply, allowedSources,
        id => id is null ? allowedSources : allowedSources.Where(source => source.Source.MessageId == id));

    internal static AcademicCardLayeredText? ValidateLayeredText(AcademicLayeredReply reply,
        IReadOnlyList<AcademicNotice> allowedSources, Func<string?, IEnumerable<AcademicNotice>> resolveDateSources)
    {
        if (reply.KeyPoints is { Length: > MaximumLayeredPoints } || reply.KeyDates is { Length: > MaximumDateOptions }) return null;
        var headline = CleanLayeredLine(reply.Headline, MaximumLayeredHeadline);
        if (reply.Headline is not null && headline is null) return null;
        var points = ImmutableArray.CreateBuilder<string>();
        foreach (var raw in reply.KeyPoints ?? [])
        {
            if (CleanLayeredLine(raw, MaximumLayeredLine) is not { } point) return null;
            points.Add(point);
        }

        var dates = ImmutableArray.CreateBuilder<AcademicCardKeyDate>();
        foreach (var raw in reply.KeyDates ?? [])
        {
            if (raw is null || CleanLayeredLine(raw.Label, MaximumLayeredHeadline) is not { } label ||
                !DateOnly.TryParseExact(raw.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) || date == default ||
                !IsText(raw.Quote, MaximumKeyDateQuote, multiline: true) || ContainsCitation(raw.Quote)) return null;
            var evidence = resolveDateSources(raw.SourceMessageId)
                .Where(source => CanGroundLayeredText(source) && HasVerbatimCardDate(raw.Quote, date, source))
                .Select(source => new AcademicScheduleEvidence(source.Source, raw.Quote) { LinkedMaterial = source.LinkedMaterial })
                .Distinct().Take(2).ToArray();
            if (evidence is not [var citation]) return null;
            dates.Add(new(label, date, citation));
        }

        if (headline is null && points.Count == 0 && dates.Count == 0) return null;
        var prose = points.Append(headline ?? "").Concat(dates.Select(date => date.Label));
        if (!LayeredProseDatesAreVerbatim(prose, allowedSources)) return null;
        return new(headline, points.ToImmutable(), dates.ToImmutable());
    }

    internal static string? ValidateLayeredChange(string? change, IReadOnlyList<AcademicNotice> allowedSources) =>
        CleanLayeredLine(change, MaximumLayeredLine) is { } description && LayeredProseDatesAreVerbatim([description], allowedSources)
            ? description : null;

    private static string? CleanLayeredLine(string? raw, int maximum)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Any(ch => char.IsControl(ch) || ch is '\u2028' or '\u2029') || ContainsCitation(raw))
            return null;
        var text = raw.Trim();
        return new StringInfo(text).LengthInTextElements <= maximum ? text : null;
    }

    private static bool CanGroundLayeredText(AcademicNotice source) => !source.IsBackgroundOnlyContext && !source.LinkedMaterialUnread;

    private static bool LayeredProseDatesAreVerbatim(IEnumerable<string> prose, IReadOnlyList<AcademicNotice> allowedSources)
    {
        var mentions = prose.SelectMany(CardTimeMentions).ToHashSet(StringComparer.Ordinal);
        if (mentions.Count == 0) return true;
        foreach (var source in allowedSources.Where(CanGroundLayeredText))
        {
            mentions.ExceptWith(CardTimeMentions(source.Text));
            if (mentions.Count == 0) return true;
        }
        return false;
    }

    private static IEnumerable<string> CardTimeMentions(string text)
    {
        foreach (Match date in DateToken.Matches(text)) yield return date.Value;
        foreach (Match date in ApproximateCardDate.Matches(text)) yield return date.Value;
        foreach (Match date in BareCardDay.Matches(text)) yield return date.Value;
        foreach (Match period in DayPeriod.Matches(text)) yield return period.Value;
        foreach (Match period in AllDayWording.Matches(text)) yield return period.Value;
        foreach (Match time in TimeToken.Matches(text))
        {
            var end = time.Index + time.Length;
            if ((time.Index == 0 || !char.IsDigit(text[time.Index - 1])) &&
                (end == text.Length || !char.IsDigit(text[end]))) yield return time.Value;
        }
    }

    private static bool HasVerbatimCardDate(string quote, DateOnly date, AcademicNotice source)
    {
        var first = source.Text.IndexOf(quote, StringComparison.Ordinal);
        if (first < 0) return false;
        var sentDay = DateOnly.FromDateTime(source.Source.SentAtUtc.ToOffset(BeijingOffset).DateTime);
        var matches = DateToken.Matches(source.Text);
        for (var start = first; start >= 0; start = source.Text.IndexOf(quote, start + 1, StringComparison.Ordinal))
        {
            var end = start + quote.Length;
            var quoted = matches.Where(match => match.Index >= start && match.Index + match.Length <= end)
                .Select(match => ParseDate(match.Value, sentDay)).OfType<DateOnly>().Distinct().Take(2).ToArray();
            if (quoted is [var grounded] && grounded == date) return true;
        }
        return false;
    }

    private static AcademicCandidate ReadLayeredModel(ReplyItem item, AcademicCandidate candidate, AcademicNotice notice,
        IReadOnlyDictionary<string, AcademicNotice>? context = null, string? sourceAlias = null)
    {
        if (item.CardText is not { } element || element.ValueKind == JsonValueKind.Null) return candidate;
        var isFollowUp = item.Change != "create" || item.SameSavedItem is not null || item.SourceOnly || item.ScheduleCorrection;
        var reply = DeserializeLayeredReply(element);
        var sources = new List<AcademicNotice> { notice };
        foreach (var source in context?.Values ?? [])
            if (CanUseContext(source)) sources.Add(source);

        var layered = reply is null ? null : ValidateLayeredText(reply, sources, Resolve);
        // Evidence can be an unverified/model-only transcription on the relaxed route.
        string?[] excerpts = [item.Details, item.Evidence, candidate.Evidence, notice.Text];
        var original = excerpts.FirstOrDefault(excerpt => IsText(excerpt, 2400, multiline: true) &&
            notice.Text.Contains(excerpt, StringComparison.Ordinal));
        return candidate with
        {
            LayeredText = layered,
            OriginalDetails = layered is null ? original : null,
            LayeredTextEvidence = original is null ? null : new(notice.Source, original),
            ChangeDescription = isFollowUp && reply is not null ? ValidateLayeredChange(reply.Change, [notice]) : null
        };

        bool CanUseContext(AcademicNotice source) => source.Source.GroupId == notice.Source.GroupId &&
            CanGroundLayeredText(source) && (!notice.Source.IsCommunity || source.LinkedMaterial is not null ||
                source.Source.SentAtUtc < notice.Source.SentAtUtc);

        IEnumerable<AcademicNotice> Resolve(string? alias)
        {
            if (alias is null || alias == sourceAlias) return [notice];
            return context?.GetValueOrDefault(alias) is { } source && CanUseContext(source) ? [source] : [];
        }
    }

    private static AcademicLayeredReply? DeserializeLayeredReply(JsonElement? element)
    {
        if (element is not { ValueKind: JsonValueKind.Object } json) return null;
        try { return json.Deserialize<AcademicLayeredReply>(JsonOptions); }
        catch (JsonException) { return null; }
    }
}
