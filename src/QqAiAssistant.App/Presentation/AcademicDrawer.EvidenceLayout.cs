using QqAiAssistant.App.Services.AcademicWorkflow;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    internal static (string Group, string Message, DateTimeOffset SentAt, bool IsCommunity) EvidenceSourceKey(
        AcademicSource source) => (source.GroupId, source.MessageId, source.SentAtUtc, source.IsCommunity);

    internal sealed partial class AcademicDrawerRow
    {
        public string? OrganizedEvidenceDetails => ShowsCardDetails && Details is { } details &&
            !Title.Contains(details.Trim(), StringComparison.Ordinal) ? details : null;
        public bool HasOrganizedEvidenceDetails => !string.IsNullOrWhiteSpace(OrganizedEvidenceDetails);

        public IReadOnlyList<LinkedScheduleRow> DistinctFieldEvidence => LinkedScheduleEvidence
            .DistinctBy(row => (row.Heading, row.Quote, row.EvidenceAnnotation, EvidenceSourceKey(row.Source)))
            .ToArray();

        public IReadOnlyList<AcademicDrawerEvidence> DistinctEvidenceOriginals => Sources
            .Concat(ScheduleEvidence is { } schedule ? [schedule] : Array.Empty<AcademicDrawerEvidence>())
            .Concat(LinkedScheduleEvidence.Where(row => row.HasOriginal).Select(row => row.Original))
            .DistinctBy(evidence => EvidenceSourceKey(evidence.Source))
            .ToArray();

        public IReadOnlyList<LinkedScheduleRow> DistinctEvidenceMaterials
        {
            get
            {
                var targets = CardMaterialTargets();
                return LinkedScheduleEvidence.Where(row => row.Uri is { } uri && targets.Add(uri.AbsoluteUri)).ToArray();
            }
        }

        public string ExtraEvidenceLinks
        {
            get
            {
                var targets = CardMaterialTargets();
                targets.UnionWith(LinkedScheduleEvidence.Select(row => row.Uri).OfType<Uri>().Select(uri => uri.AbsoluteUri));
                return string.Join("\n", LinkDisplayFormatter.ExtractCompactLinks(Evidence)
                    .Concat(LinkDisplayFormatter.ExtractCompactLinks(ScheduleEvidence?.RawQuote))
                    .Where(link => targets.Add(link.Uri.AbsoluteUri))
                    .Select(link => link.Uri.AbsoluteUri));
            }
        }

        private HashSet<string> CardMaterialTargets() => CardAttachments.Items
            .Select(item => item.WebUri).OfType<Uri>().Select(uri => uri.AbsoluteUri).ToHashSet(StringComparer.Ordinal);
    }
}
