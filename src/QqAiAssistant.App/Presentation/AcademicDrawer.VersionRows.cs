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
        // Ordering visits every row, including off-screen ones. Without a follow-up the
        // version builder can only return the original card and exact duplicates.
        internal bool HasMultipleContentVersions =>
            VersionOwner.PreviousValues?.Any(revision => !revision.IsExactDuplicate && revision.FollowUp is not null) == true &&
            CardVersions.Count(version => !version.IsExactDuplicate) > 1;
        public AcademicCardVersion? LatestVersion => CardVersions.FirstOrDefault(version => version.IsLatest);
        public string? LatestVersionSentAtLabel => HasMultipleContentVersions && LatestVersion?.PublishedAt is { } published && published != default
            ? BeijingTime.DateTimeWithWeekday(published) : null;
        public string? LatestVersionSummary => !LatestIsGroupedSupplement && HasMultipleContentVersions && LatestVersion?.Summary is { } summary &&
            !Title.Contains(summary, StringComparison.Ordinal) ? summary : null;
        public bool HasLatestVersionSummary => !string.IsNullOrWhiteSpace(LatestVersionSummary);
    }

    /// <summary>
    /// An updated card sits at the time of its latest update, so a fresh change surfaces near the top. Earlier
    /// versions are not separate list cards; they appear in the card's update history.
    /// </summary>
    internal static object[] OrderByLatestUpdate(object[] rows) =>
        rows.Any(row => row is AcademicDrawerRow { HasMultipleContentVersions: true })
            ? rows.OrderByDescending(RowSentAt).ToArray() // Stable: ties keep the timeline's own order.
            : rows;

    private static DateTimeOffset RowSentAt(object row) => row switch
    {
        AcademicDrawerRow { HasMultipleContentVersions: true } item when item.LatestVersion?.PublishedAt is { } published && published != default => published,
        AcademicDrawerRow item => DisplaySentTime(item.Item),
        ClarificationRow question => question.Source.SentAtUtc,
        ProposalRow proposal => proposal.Proposal.Evidence.Source.SentAtUtc,
        ProposalGroupRow grouped => grouped.Rows.Max(proposal => proposal.Proposal.Evidence.Source.SentAtUtc),
        ScheduleNoticeRow notice => notice.Citation.Source.SentAtUtc,
        SupplementBatchRow batch => batch.SentAtUtc,
        _ => DateTimeOffset.MinValue
    };
}
