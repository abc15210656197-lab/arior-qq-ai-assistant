using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

internal partial class AcademicDrawer
{
    /// <summary>A saved version's display row. It does not take part in workflow or calendar state.</summary>
    internal sealed class AcademicCardVersionRow(AcademicItem owner, AcademicCardVersion version)
    {
        private IReadOnlyList<AcademicCardUpdate>? _updateHistory;

        public AcademicCardVersion Version { get; } = version;
        public string PersistedItemId => owner.Id;
        internal (string ItemId, string VersionKey) Key => (owner.Id, Version.Key);
        public bool IsOriginal => Version.IsOriginal;
        public string Title => Version.Snapshot?.Title ?? (Version.IsOriginal ? "首次通知" : "历史补充") + " · 当时的标题未留存";
        public string? Summary => Version.Summary ?? Version.Snapshot?.Details;
        public string KindLabel => Version.IsOriginal ? "首次通知" : Version.IsLatest ? "最新整理" : "历史补充";
        public string? SentAtLabel => Version.PublishedAt is { } published && published != default
            ? BeijingTime.DateTimeWithWeekday(published) : null;
        public AcademicDrawerEvidence? Original => Version.Source is { } source ? new(source, Version.Evidence?.Quote) : null;
        public bool HasOriginal => Original is not null;
        public CardLinks Links { get; } = new();
        public IReadOnlyList<AcademicCardUpdate> UpdateHistory => _updateHistory ??= AcademicCardUpdates.ForItem(owner);
        public bool HasUpdateHistory => UpdateHistory.Count > 0;

        internal bool SameContent(AcademicCardVersionRow other) =>
            Key == other.Key && Version.Value == other.Version.Value && Version.Source == other.Version.Source &&
            Version.PublishedAt == other.Version.PublishedAt && Version.Summary == other.Version.Summary &&
            Version.IsOriginal == other.Version.IsOriginal && Version.IsLatest == other.Version.IsLatest &&
            Version.Evidence == other.Version.Evidence && Title == other.Title &&
            (owner.PreviousValues ?? []).SequenceEqual(other.Owner.PreviousValues ?? []) && owner.Value == other.Owner.Value;

        internal AcademicItem Owner => owner;
    }

    internal sealed partial class AcademicDrawerRow
    {
        private IReadOnlyList<AcademicCardVersion>? _cardVersions;
        internal AcademicItem VersionOwner => StoredUpdateCard;
        internal IReadOnlyList<AcademicCardVersion> CardVersions => _cardVersions ??= AcademicCardUpdates.VersionsFor(VersionOwner);
        public AcademicCardVersion? LatestVersion => CardVersions.FirstOrDefault(version => version.IsLatest);
        public string? LatestVersionSentAtLabel => CardVersions.Count > 1 && LatestVersion?.PublishedAt is { } published && published != default
            ? BeijingTime.DateTimeWithWeekday(published) : null;
        public string? LatestVersionSummary => CardVersions.Count > 1 && LatestVersion?.Summary is { } summary &&
            !Title.Contains(summary, StringComparison.Ordinal) ? summary : null;
        public bool HasLatestVersionSummary => !string.IsNullOrWhiteSpace(LatestVersionSummary);
    }

    internal static object[] InsertCardVersionRows(object[] rows)
    {
        var timeline = new List<object>(rows.Length);
        foreach (var entry in rows)
        {
            timeline.Add(entry);
            if (entry is not AcademicDrawerRow row) continue;
            var currentKey = row.LatestVersion?.Key;
            var historical = row.CardVersions.Where(version => !version.IsLatest && version.Key != currentKey &&
                    version.PublishedAt is { } published && published != default)
                .DistinctBy(version => version.Key, StringComparer.Ordinal);
            foreach (var version in historical)
                timeline.Add(new AcademicCardVersionRow(row.VersionOwner, version));
        }

        // Retain the existing ordering for ties, including proposals and questions already placed by the timeline.
        return timeline.Count == rows.Length ? rows : timeline.OrderByDescending(VersionRowSentAt).ToArray();
    }

    private static DateTimeOffset VersionRowSentAt(object row) => row switch
    {
        AcademicCardVersionRow history => history.Version.PublishedAt ?? DateTimeOffset.MinValue,
        AcademicDrawerRow { CardVersions.Count: > 1 } item when item.LatestVersion?.PublishedAt is { } published && published != default => published,
        AcademicDrawerRow item => DisplaySentTime(item.Item),
        ClarificationRow question => question.Source.SentAtUtc,
        ProposalRow proposal => proposal.Proposal.Evidence.Source.SentAtUtc,
        ProposalGroupRow grouped => grouped.Rows.Max(proposal => proposal.Proposal.Evidence.Source.SentAtUtc),
        ScheduleNoticeRow notice => notice.Citation.Source.SentAtUtc,
        _ => DateTimeOffset.MinValue
    };
}
