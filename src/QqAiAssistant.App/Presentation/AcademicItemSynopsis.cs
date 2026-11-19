using System.Text.RegularExpressions;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal static class AcademicItemSynopsis
{
    private static readonly Regex IndependentRequirement = new(
        @"\A(?:要求\s*[：:]|注意(?:事项)?\s*[：:]|仅限|只需|只做|至少|至多|每人|请务必|务必|必须|无需|不必|不要求|任选|可选|可根据|具体(?:服务)?时段)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string Display(AcademicItem item)
    {
        var title = AcademicItemTitle.Display(item).Trim();
        if (item.Timetable is not null) return title;
        var details = item.Value.Details?.Trim();
        var evidence = item.Value.Evidence;
        if (!string.IsNullOrWhiteSpace(details))
            return Combine(title, details);

        // Older records may only have the archived quote. A separate requirement can
        // still be useful, but copying the whole quote would repeat the source panel.
        var clauses = evidence.Split(['\n', '\r', '。', '；', ';', '！', '!'],
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (clauses.Length < 2) return title;
        var points = clauses.Where(clause => clause.Length is >= 5 and <= 92 &&
                IndependentRequirement.IsMatch(clause) && !title.Contains(clause, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return points.Length == 0 || points.Length == clauses.Length ? title :
            Combine(title, string.Join("。", points) + "。");
    }

    internal static string? WeekDetails(AcademicItem item, string? details)
    {
        details = details?.Trim();
        if (string.IsNullOrEmpty(details)) return null;
        var body = ComparisonText(details);
        if (body.Length == 0 || ComparisonText(AcademicItemTitle.Display(item)).Contains(body, StringComparison.Ordinal))
            return null;
        return item.Sources.Count != 0 && ComparisonText(item.Value.Evidence).Contains(body, StringComparison.Ordinal)
            ? null : details;
    }

    private static string Combine(string title, string details)
    {
        var heading = ComparisonText(title);
        var body = ComparisonText(details);
        if (body.Length == 0 || heading.Contains(body, StringComparison.Ordinal)) return title;
        // Keep the fuller statement once when it already names the item. Otherwise preserve
        // the title's subject: a legacy summary can begin with "请提交" or "具体地点待定".
        if (heading.Length == 0 || body.Contains(heading, StringComparison.Ordinal) ||
            title is "日程待核对" or "待核对的学业事项" or "事项待核对") return details;
        return title.TrimEnd('。', '！', '!', '：', ':') + "：" + details;
    }

    private static string ComparisonText(string value) =>
        new(value.Where(character => !char.IsWhiteSpace(character) && !char.IsPunctuation(character)).ToArray());
}
