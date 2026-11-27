namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal static class AcademicRegistrationActions
{
    internal static bool OffersParticipation(AcademicItem item, AcademicItemDisposition folder) =>
        item.Value.Registration is not null && !item.IsCompleted && item.Participation is null &&
        item.Value.Change == AcademicChange.Create && item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review &&
        folder is AcademicItemDisposition.Pending or AcademicItemDisposition.Held;

    internal static bool OffersSessions(AcademicItem item, AcademicItemDisposition folder) =>
        folder == AcademicItemDisposition.Held && item.Participation == AcademicParticipationDecision.Participating &&
        item.Value.Change == AcademicChange.Create && item.Status is AcademicItemStatus.Active or AcademicItemStatus.Review &&
        item.GetRegistrationSessions().Count > 0;

    internal static string? Describe(AcademicItem item, bool autoUnrelated, IReadOnlySet<string> groups)
    {
        if (item.Value.Registration is not { } registration) return null;
        var folder = item.GetDisposition(autoUnrelated);
        if (OffersParticipation(item, folder))
            return item.Value.Kind == AcademicItemKind.Task ? "我要报名/不参加" : "我要参加/不参加";
        var state = item.Participation switch
        {
            AcademicParticipationDecision.Participating => "已选参加",
            AcademicParticipationDecision.Declined => "已选不参加",
            _ => "未表态"
        };
        if (!OffersSessions(item, folder) || !item.Sources.Any(source => groups.Contains(source.GroupId)))
            return state + "；无参与或选场按钮";
        var selectable = item.GetRegistrationSessions()
            .GroupBy(slot => (slot.TitleIdentity(registration.ActivityTitle), item.RegistrationSessionId(slot)))
            .Where(matches => matches.Count() == 1)
            .Select(matches => matches.First())
            .Where(slot => groups.Contains(slot.Evidence.Source.GroupId))
            .ToArray();
        var selected = selectable.Count(item.IsRegistrationSessionSelected);
        var actions = new List<string>();
        if (selected < selectable.Length) actions.Add($"加入周历×{selectable.Length - selected}");
        if (selected > 0) actions.Add($"移出周历×{selected}");
        return state + "；" + (actions.Count == 0 ? "无可操作场次" : string.Join("、", actions));
    }
}
