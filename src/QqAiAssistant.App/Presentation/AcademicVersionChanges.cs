using System.Globalization;
using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal enum AcademicChangeKind { FirstNotice, Repeat, Reschedule, Relocate, SessionsAdded, SessionsRemoved, Supplement, Cancelled, Renamed, Unverifiable }

internal sealed record AcademicVersionChange(AcademicChangeKind Kind, string Text)
{
    public string Label => Kind switch
    {
        AcademicChangeKind.FirstNotice => "首次通知",
        AcademicChangeKind.Repeat => "重复通知",
        AcademicChangeKind.Reschedule => "改期",
        AcademicChangeKind.Relocate => "改地点",
        AcademicChangeKind.SessionsAdded => "新增场次",
        AcademicChangeKind.SessionsRemoved => "取消场次",
        AcademicChangeKind.Supplement => "补充",
        AcademicChangeKind.Cancelled => "取消",
        AcademicChangeKind.Renamed => "改名",
        _ => "更新"
    };
}

/// <summary>
/// What one saved version changed relative to the version before it. Times, places, sessions, names and
/// cancellation are compared field by field; only a change confined to the wording falls back to the update's
/// own summary. Two versions whose visible fields are all equal are a repeat.
/// </summary>
internal static class AcademicVersionChanges
{
    private const int ListedSessions = 3;
    private const int ShortTitle = 14;

    internal static IReadOnlyList<AcademicVersionChange> Between(AcademicCandidate? before, AcademicCandidate? after, string? summary)
    {
        if (after is null) return [new(AcademicChangeKind.Unverifiable, OneLine(summary) ?? "这次更新的内容当前无法核对")];
        if (before is null) return [new(AcademicChangeKind.FirstNotice, OneLine(summary) ?? "")];

        var changes = new List<AcademicVersionChange>();
        if (after.Change == AcademicChange.Cancel && before.Change != AcademicChange.Cancel)
            changes.Add(new(AcademicChangeKind.Cancelled, "通知取消了这项安排"));
        var (wasWhen, nowWhen) = (When(before), When(after));
        if (wasWhen != nowWhen)
            changes.Add(new(AcademicChangeKind.Reschedule, $"{RoleLabel(after)} {wasWhen} → {nowWhen}"));
        if (!Same(before.Location, after.Location))
            changes.Add(new(AcademicChangeKind.Relocate, $"地点 {Shown(before.Location)} → {Shown(after.Location)}"));
        changes.AddRange(SessionChanges(before.Registration, after.Registration));
        if (!Same(Name(before), Name(after)))
            changes.Add(new(AcademicChangeKind.Renamed, $"名称 {Name(before)} → {Name(after)}"));
        // News can live only in the update's summary (a requirement no field holds), so a summary keeps it a
        // supplement; a repeat is an update that changed no field and said nothing new.
        if (changes.Count == 0)
            changes.Add(OneLine(summary) is { } line
                ? new(AcademicChangeKind.Supplement, line)
                : SameVisibleContent(before, after)
                    ? new(AcademicChangeKind.Repeat, "内容无变化")
                    : new(AcademicChangeKind.Supplement, "补充了说明"));
        return changes;
    }

    private static IEnumerable<AcademicVersionChange> SessionChanges(AcademicRegistration? before, AcademicRegistration? after)
    {
        var old = Sessions(before);
        var current = Sessions(after);
        if (old.Count == 0 && current.Count == 0) yield break;
        // Sessions are matched by title when titles are unique on both sides; otherwise only exact sessions are matched.
        var byTitle = old.Select(entry => entry.Title).Distinct().Count() == old.Count &&
            current.Select(entry => entry.Title).Distinct().Count() == current.Count;
        if (byTitle)
        {
            var oldByTitle = old.ToDictionary(entry => entry.Title, StringComparer.Ordinal);
            foreach (var entry in current.Where(entry => oldByTitle.ContainsKey(entry.Title)))
            {
                var previous = oldByTitle[entry.Title];
                if (previous.When != entry.When)
                    yield return new(AcademicChangeKind.Reschedule, $"“{entry.Title}” {previous.When} → {entry.When}");
                if (!Same(previous.Location, entry.Location))
                    yield return new(AcademicChangeKind.Relocate, $"“{entry.Title}” {Shown(previous.Location)} → {Shown(entry.Location)}");
            }
        }
        var added = current.Where(entry => byTitle ? old.All(other => other.Title != entry.Title) : !old.Contains(entry)).ToArray();
        var removed = old.Where(entry => byTitle ? current.All(other => other.Title != entry.Title) : !current.Contains(entry)).ToArray();
        if (added.Length > 0) yield return new(AcademicChangeKind.SessionsAdded, $"新增 {added.Length} 场：{Listed(added)}");
        if (removed.Length > 0) yield return new(AcademicChangeKind.SessionsRemoved, $"取消 {removed.Length} 场：{Listed(removed)}");
    }

    private static string Listed(IReadOnlyList<SessionEntry> sessions) =>
        string.Join("、", sessions.Take(ListedSessions).Select(entry =>
            entry.Location is null ? Short(entry.Title) : $"{Short(entry.Title)}（{entry.Location}）")) +
        (sessions.Count > ListedSessions ? " 等" : "");

    private static string Short(string title) => title.Length <= ShortTitle ? title : title[..(ShortTitle - 1)] + "…";

    private static List<SessionEntry> Sessions(AcademicRegistration? registration) =>
        registration?.GetSessions().Select(session => new SessionEntry(
            string.IsNullOrWhiteSpace(session.Title) ? registration.ActivityTitle.Trim() : session.Title.Trim(),
            Day(session.Date) + Spaced(session.ScheduleWording ?? AcademicCardStatus.Range(session.Time, session.EndTime)),
            string.IsNullOrWhiteSpace(session.Location) ? null : session.Location.Trim())).ToList() ?? [];

    private static bool SameVisibleContent(AcademicCandidate before, AcademicCandidate after) =>
        Same(Name(before), Name(after)) && before.Kind == after.Kind && When(before) == When(after) &&
        Same(before.Location, after.Location) && Same(before.Details, after.Details) && Same(before.Audience, after.Audience) &&
        Same(before.Course, after.Course) && Sessions(before.Registration).SequenceEqual(Sessions(after.Registration));

    private static string When(AcademicCandidate value)
    {
        if (value.DateOptions is { IsDefaultOrEmpty: false } options) return "候选 " + string.Join("、", options.Select(Day));
        if (value.Date is not { } date || date == default) return "未定";
        var time = value.ScheduleWording ?? AcademicCardStatus.Range(value.Time, value.EndTime);
        return Day(date) + Spaced(time);
    }

    private static string RoleLabel(AcademicCandidate value) =>
        (value.DateRole ?? (value.Kind == AcademicItemKind.Task ? AcademicDateRole.Deadline : AcademicDateRole.Start)) switch
        {
            AcademicDateRole.Deadline or AcademicDateRole.ExamStartCutoff or AcademicDateRole.PublishedDeadlinePending => "截止",
            _ => "时间"
        };

    private static string Name(AcademicCandidate value) => (string.IsNullOrWhiteSpace(value.DisplayTitle) ? value.Title : value.DisplayTitle).Trim();
    private static string Day(DateOnly date) => date.ToString("MM-dd", CultureInfo.InvariantCulture);
    private static string Spaced(string? text) => string.IsNullOrWhiteSpace(text) ? "" : " " + text.Trim();
    private static string Shown(string? text) => string.IsNullOrWhiteSpace(text) ? "未注明" : text.Trim();
    private static bool Same(string? left, string? right) =>
        string.Equals(string.IsNullOrWhiteSpace(left) ? null : left.Trim(), string.IsNullOrWhiteSpace(right) ? null : right.Trim(), StringComparison.Ordinal);

    private static string? OneLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var line = text.Trim().Split('\n', 2)[0].Trim();
        return line.Length == 0 ? null : line;
    }

    private readonly record struct SessionEntry(string Title, string When, string? Location);
}
