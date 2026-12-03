using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    // Length and number of lines are asked for in the prompt only; the program checks dates and quotes, not wording.
    private const int MaximumKeyDateQuote = 600;

    // Phrases not specific enough for a DateOnly still need a verbatim match when used in card prose.
    private static readonly Regex ApproximateCardDate = Pattern(
        @"昨天|昨日|大前天|前天|今晨|今午|昨晚|(?:本|这|下|上)周末|周末|(?:本|下)月底|月底|月初|月中|上旬|中旬|下旬|(?:本|这|下|上)(?:周|星期|礼拜|月)|[0-9０-９]{4}年|[0-9０-９]{1,2}月(?:份|初|末|底)?");
    private static readonly Regex BareCardDay = new(
        @"(?<![0-9０-９])[0-9０-９]{1,2}(?:日|号(?![楼门]|宿舍|教学楼|考场|机房|窗口))",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly Regex ProseNumericSeparator = new(
        @"(?<=\d)\s*([.:/·‐‑‒–—−-])\s*(?=\d)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly Regex DottedReferenceLabel = Pattern(
        @"(?:习题|练习题|例题|章节|小节|单元|题组|题号|定理|公式)\s*[:：]?\s*(?:第\s*)?$");
    private static readonly Regex DottedReferenceOrdinal = Pattern(@"第\s*$");
    private static readonly Regex DottedReferenceUnit = Pattern(@"^\s*[章节题课]");
    private static readonly Regex DottedDateSuffix = Pattern(
        @"^\s*(?:[(（]\s*)?(?:[日号前后起止]|截止|开始|结束|交|提交|到期|" + DayPeriodPattern + ")");

    internal static AcademicCardLayeredText? ValidateLayeredText(AcademicLayeredReply reply,
        IReadOnlyList<AcademicNotice> allowedSources) => ValidateLayeredText(reply, allowedSources,
        id => id is null ? allowedSources : allowedSources.Where(source => source.Source.MessageId == id));

    internal static AcademicCardLayeredText? ValidateLayeredText(AcademicLayeredReply reply,
        IReadOnlyList<AcademicNotice> allowedSources, Func<string?, IEnumerable<AcademicNotice>> resolveDateSources) =>
        ValidateLayeredText(reply, allowedSources, resolveDateSources, problems: null);

    /// <summary>
    /// Checks the facts of the card text: every date and time it writes must appear in the allowed sources after normalizing presentation punctuation, and
    /// every key date must quote a message that names that date. The text is taken whole or not at all; when it is not,
    /// <paramref name="problems"/> receives one plain reason per failed check, to be sent back to the model.
    /// </summary>
    internal static AcademicCardLayeredText? ValidateLayeredText(AcademicLayeredReply reply,
        IReadOnlyList<AcademicNotice> allowedSources, Func<string?, IEnumerable<AcademicNotice>> resolveDateSources,
        List<string>? problems)
    {
        problems ??= [];
        var before = problems.Count;
        if (reply.KeyDates is { Length: > MaximumDateOptions })
            problems.Add($"key_dates \u8d85\u8fc7 {MaximumDateOptions} \u9879\u3002");
        var headline = CleanLayeredLine(reply.Headline);
        if (reply.Headline is not null && headline is null) problems.Add("headline \u4e3a\u7a7a\uff0c\u6216\u542b\u5f15\u7528\u7f16\u53f7\u3001\u6362\u884c\u7b49\u63a7\u5236\u5b57\u7b26\u3002");
        var points = ImmutableArray.CreateBuilder<string>();
        foreach (var (raw, index) in (reply.KeyPoints ?? []).Select((raw, index) => (raw, index)))
        {
            if (CleanLayeredLine(raw) is { } point) points.Add(point);
            else problems.Add($"key_points \u7b2c {index + 1} \u6761\u4e3a\u7a7a\uff0c\u6216\u542b\u5f15\u7528\u7f16\u53f7\u3001\u6362\u884c\u7b49\u63a7\u5236\u5b57\u7b26\u3002");
        }

        var dates = ImmutableArray.CreateBuilder<AcademicCardKeyDate>();
        foreach (var (raw, index) in (reply.KeyDates ?? []).Select((raw, index) => (raw, index)))
        {
            var name = raw?.Label is { Length: > 0 } written ? $"key_dates \u7b2c {index + 1} \u9879\u300c{written.Trim()}\u300d" : $"key_dates \u7b2c {index + 1} \u9879";
            if (raw is null || CleanLayeredLine(raw.Label) is not { } label)
            {
                problems.Add($"{name} \u7f3a\u5c11 label\uff0c\u6216 label \u542b\u5f15\u7528\u7f16\u53f7\u3001\u63a7\u5236\u5b57\u7b26\u3002");
                continue;
            }
            if (!DateOnly.TryParseExact(raw.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) || date == default)
            {
                problems.Add($"{name} \u7684 date \u4e0d\u662f yyyy-MM-dd \u683c\u5f0f\u7684\u6709\u6548\u65e5\u671f\u3002");
                continue;
            }
            if (!IsText(raw.Quote, MaximumKeyDateQuote, multiline: true) || ContainsCitation(raw.Quote))
            {
                problems.Add($"{name} \u7684 quote \u4e3a\u7a7a\u3001\u8d85\u8fc7 {MaximumKeyDateQuote} \u5b57\u6216\u542b\u5f15\u7528\u7f16\u53f7\u3002");
                continue;
            }
            var evidence = resolveDateSources(raw.SourceMessageId)
                .Where(source => CanGroundLayeredText(source) && HasVerbatimCardDate(raw.Quote, date, source))
                .Select(source => new AcademicScheduleEvidence(source.Source, raw.Quote) { LinkedMaterial = source.LinkedMaterial })
                .Distinct().Take(2).ToArray();
            if (evidence is not [var citation])
            {
                problems.Add(evidence.Length == 0
                    ? $"{name} \u7684 quote \u5728 source_message_id \u6240\u6307\u539f\u6587\u4e2d\u627e\u4e0d\u5230\u9010\u5b57\u539f\u8bdd\uff0c\u6216\u8fd9\u6bb5\u539f\u8bdd\u8bfb\u4e0d\u51fa {raw.Date}\u3002"
                    : $"{name} \u7684 quote \u540c\u65f6\u51fa\u73b0\u5728\u51e0\u6761\u539f\u6587\u91cc\uff0c\u8bf7\u7528 source_message_id \u6307\u660e\u51fa\u5904\u3002");
                continue;
            }
            dates.Add(new(label, date, citation));
        }

        if (problems.Count == before && headline is null && points.Count == 0 && dates.Count == 0)
            problems.Add("headline\u3001key_points\u3001key_dates \u90fd\u4e3a\u7a7a\u3002");
        var prose = points.Append(headline ?? "").Concat(dates.Select(date => date.Label));
        foreach (var mention in UnmatchedProseDates(prose, allowedSources))
            problems.Add($"\u6587\u5b57\u4e2d\u7684\u300c{mention}\u300d\u5728\u539f\u6587\u91cc\u627e\u4e0d\u5230\u3002日期、时刻应与原文对应。");
        return problems.Count == before ? new(headline, points.ToImmutable(), dates.ToImmutable()) : null;
    }

    internal static string? ValidateLayeredChange(string? change, IReadOnlyList<AcademicNotice> allowedSources) =>
        CleanLayeredLine(change) is { } description && !UnmatchedProseDates([description], allowedSources).Any()
            ? description : null;

    private static string? CleanLayeredLine(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Any(ch => char.IsControl(ch) || ch is '\u2028' or '\u2029') || ContainsCitation(raw))
            return null;
        return AcademicMediaText.WithoutVisualOnlyStatus(raw);
    }

    private static bool CanGroundLayeredText(AcademicNotice source) => !source.IsBackgroundOnlyContext &&
        !source.LinkedMaterialUnread && AcademicMediaText.WithoutVisualOnlyStatus(source.Text) is not null;

    /// <summary>Dates and times in the card text with no matching value in the allowed sources.</summary>
    private static IEnumerable<string> UnmatchedProseDates(IEnumerable<string> prose, IReadOnlyList<AcademicNotice> allowedSources)
    {
        var mentions = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mention in prose.SelectMany(CardTimeMentions))
            if (seen.Add(mention)) mentions.Add(mention);
        if (mentions.Count == 0) return [];
        foreach (var source in allowedSources.Where(CanGroundLayeredText))
        {
            var found = CardTimeMentions(source.Text).ToHashSet(StringComparer.Ordinal);
            mentions.RemoveAll(found.Contains);
            if (mentions.Count == 0) break;
        }
        return mentions;
    }

    private static IEnumerable<string> CardTimeMentions(string text)
    {
        text = ProseNumericSeparator.Replace(text.Normalize(NormalizationForm.FormKC), match =>
            match.Groups[1].Value is "." or ":" or "/" ? match.Groups[1].Value : "-");
        foreach (Match date in DateToken.Matches(text))
            if (!IsDottedReference(text, date)) yield return date.Value;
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

    private static bool IsDottedReference(string text, Match token)
    {
        // A label or an ordinal with a chapter/section unit distinguishes a dotted reference from a short date.
        if (token.Groups["year"].Success || !token.Value.Contains('.') && !token.Value.Contains('．')) return false;
        var before = text[..token.Index];
        var after = text[(token.Index + token.Length)..];
        return !DottedDateSuffix.IsMatch(after) && (DottedReferenceLabel.IsMatch(before) ||
            DottedReferenceOrdinal.IsMatch(before) && DottedReferenceUnit.IsMatch(after));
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
            var quoted = matches.Where(match => match.Index >= start && match.Index + match.Length <= end && !IsDottedReference(source.Text, match))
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

        var problems = new List<string>();
        var layered = reply is null ? null : ValidateLayeredText(reply, sources, Resolve, problems);
        if (reply is null) problems.Add("card_text 不是可读取的 JSON 对象。");
        // Evidence can be an unverified/model-only transcription on the relaxed route.
        string?[] excerpts = [item.Details, item.Evidence, candidate.Evidence, notice.Text];
        var original = excerpts.FirstOrDefault(excerpt => IsText(excerpt, 2400, multiline: true) &&
            !excerpt!.Contains(AcademicMediaText.VisualOnlyStatus, StringComparison.Ordinal) &&
            notice.Text.Contains(excerpt, StringComparison.Ordinal));
        return candidate with
        {
            LayeredText = layered,
            OriginalDetails = layered is null ? original : null,
            LayeredTextEvidence = original is null ? null : new(notice.Source, original),
            ChangeDescription = isFollowUp && reply is not null ? ValidateLayeredChange(reply.Change, [notice]) : null,
            // The excerpt stands in until the text is sent back once with these reasons (RewriteLayeredTextAsync).
            PendingLayeredRewrite = layered is null ? new(notice, sources, element.GetRawText(), problems, isFollowUp) : null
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
