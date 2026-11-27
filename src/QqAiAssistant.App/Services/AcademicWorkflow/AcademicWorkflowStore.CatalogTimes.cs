using System.Globalization;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal sealed record AcademicCatalogCitation(string SentAt, string Quote);
internal sealed record AcademicCatalogScheduleEvidence(string ItemId, string? SessionTitle, AcademicCatalogCitation Citation);

public sealed partial class AcademicWorkflowStore
{
    private const int MaximumPriorScheduleCitations = 12;

    internal static IReadOnlyList<AcademicCatalogScheduleEvidence> CatalogScheduleEvidence(AcademicNotice notice)
    {
        if (notice.CatalogSavedItems.Count == 0) return [];
        var edited = notice.CatalogSavedItems.Where(item => item.Sources.Any(s => s.GroupId == notice.Source.GroupId) &&
            (item.IsManual || item.UserSetPrimaryTime == true || item.UserSetPlacementTime == true ||
                item.UserTimedSessionIds is { IsDefaultOrEmpty: false })).ToDictionary(item => item.Id, StringComparer.Ordinal);
        if (edited.Count == 0) return [];
        var citations = new List<AcademicCatalogScheduleEvidence>();
        foreach (var row in notice.SavedItemsForComparison)
        {
            if (row.ItemId is not { } id || !edited.TryGetValue(id, out var item)) continue;
            var alias = row.WireId ?? id;
            if (CatalogPrimaryCitation(item, notice) is { } main)
                citations.Add(new(alias, null, main));
            if (citations.Count == MaximumPriorScheduleCitations) break;
            if (item.UserTimedSessionIds is not { IsDefaultOrEmpty: false }) continue;
            foreach (var slot in item.GetRegistrationSessions())
            {
                if (item.UserTimeFor(item.RegistrationSessionId(slot)) is null || CatalogCitation(slot.Evidence, notice) is not { } citation)
                    continue;
                citations.Add(new(alias, AcademicExtractionWire.CleanName(slot.Title ?? item.Value.Registration?.ActivityTitle, 160), citation));
                if (citations.Count == MaximumPriorScheduleCitations) return citations;
            }
        }
        return citations;
    }

    private static AcademicCatalogCitation? CatalogPrimaryCitation(AcademicItem item, AcademicNotice notice)
    {
        var userTime = item.UserTimeFor();
        var renamed = item.IsManual && item.PreviousValues?.Any(r =>
            (r.Value.DisplayTitle ?? r.Value.Title) != (item.Value.DisplayTitle ?? item.Value.Title)) == true;
        if (userTime is null && !renamed) return null;
        var versions = new[] { (item.Value, item.Sources.Count == 1 ? item.Sources[0] : null) }
            .Concat((item.PreviousValues ?? []).Select(r => (r.Value, r.Source)));
        var sources = versions.SelectMany(version => new AcademicScheduleEvidence?[]
        {
            version.Item1.ScheduleEvidence,
            !version.Item1.EvidenceUnverified && version.Item2 is { } source ? new(source, version.Item1.Evidence) : null
        }).OfType<AcademicScheduleEvidence>().OrderByDescending(entry => entry.Source.SentAtUtc);
        return sources.Select(entry => CatalogCitation(entry, notice)).FirstOrDefault(entry => entry is not null);
    }

    private static AcademicCatalogCitation? CatalogCitation(AcademicScheduleEvidence entry, AcademicNotice notice) =>
        entry.Source.GroupId == notice.Source.GroupId && entry.Source.SentAtUtc <= notice.Source.SentAtUtc &&
        entry.Source.MessageId != notice.Source.MessageId && CleanMultilineDetail(entry.Quote, 320) is { } quote
            ? new(BeijingTime.Of(entry.Source.SentAtUtc).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), quote)
            : null;
}
