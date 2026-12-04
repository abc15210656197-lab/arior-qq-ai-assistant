using System.Globalization;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

/// <summary>One message in a card's update history: what it changed, and the whole card as it then stood.</summary>
internal sealed class AcademicTimelineEntry(AcademicCardVersion version, IReadOnlyList<AcademicVersionChange> changes)
{
    public AcademicCardVersion Version { get; } = version;
    public IReadOnlyList<AcademicVersionChange> Changes { get; } = changes;
    public string TimeLabel => Version.PublishedAt is { } sent && sent != default ? BeijingTime.DateTimeWithWeekday(sent) : "发布时间未知";
    public string ShortTimeLabel => Version.PublishedAt is { } sent && sent != default
        ? BeijingTime.Of(sent).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) : "";
    public AcademicChangeKind Kind => Changes[0].Kind;
    public string KindLabel => Changes[0].Label;
    public string KindVariant => Kind switch
    {
        AcademicChangeKind.SessionsAdded => "New",
        AcademicChangeKind.Reschedule or AcademicChangeKind.Relocate or AcademicChangeKind.Renamed => "Change",
        AcademicChangeKind.Cancelled or AcademicChangeKind.SessionsRemoved => "Cancel",
        _ => "Plain"
    };
    public IReadOnlyList<string> ChangeLines => Changes.Select(change => change.Text).Where(text => text.Length > 0).ToArray();
    public bool HasChangeLines => ChangeLines.Count > 0;
    public bool IsRepeat => Kind == AcademicChangeKind.Repeat;
    /// <summary>This version is the card shown above, so its snapshot is not drawn again.</summary>
    public bool IsCurrent { get; init; }
    public bool IsGroupedSupplement { get; init; }
    public bool IsUnseen { get; init; }
    /// <summary>The newest entry the user had already seen, under which “你上次看到这里” is drawn.</summary>
    public bool ShowsSeenDivider { get; init; }
    public bool ShowsSnapshot => !IsCurrent && !IsGroupedSupplement;
    public bool ShowsCurrentCardNote => IsCurrent && !IsGroupedSupplement;
    public string? RepeatOf { get; init; }
    public AcademicSource? OriginalSource => Version.Evidence?.Source ?? Version.Source;
    public AcademicEvidenceBadgeEntry OriginalEvidenceBadge => new("原文", "通知原文",
        [new(OriginalSource, Version.Evidence?.Quote, Material: Version.Evidence?.LinkedMaterial)]);

    internal static string? DescribeSource(AcademicSource? source)
    {
        if (source is null) return null;
        var heading = string.Join(" · ", new[] { source.GroupName,
            source.SentAtUtc != default ? BeijingTime.DateTimeWithWeekday(source.SentAtUtc) : null }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        return heading.Length == 0 ? null : heading;
    }
}

internal partial class AcademicDrawer
{
    internal sealed partial class AcademicDrawerRow
    {
        private (IReadOnlyList<AcademicTimelineEntry> Updates, IReadOnlyList<AcademicTimelineEntry> Repeats)? _timeline;
        private IReadOnlyDictionary<DateTimeOffset, bool>? _groupedSupplements;
        private IReadOnlyDictionary<DateTimeOffset, bool> GroupedSupplements =>
            _groupedSupplements ??= AcademicSupplementBatch.ForItem(VersionOwner)
                .ToDictionary(batch => batch.AppliedAtUtc, batch => batch.IsPending);
        private bool LatestIsGroupedSupplement => VersionOwner.PreviousValues is { Count: >= 2 } &&
            LatestVersion?.AppliedAtUtc is { } time && GroupedSupplements.ContainsKey(time);

        private (IReadOnlyList<AcademicTimelineEntry> Updates, IReadOnlyList<AcademicTimelineEntry> Repeats) Timeline =>
            _timeline ??= BuildTimeline(CardVersions, VersionOwner.UpdatesSeenThroughUtc, UpdateDescriptionFor, GroupedSupplements);

        /// <summary>Newest first, without repeats; each entry says what changed and shows the card as it then stood.</summary>
        public IReadOnlyList<AcademicTimelineEntry> UpdateTimeline => Timeline.Updates;
        public IReadOnlyList<AcademicTimelineEntry> RepeatedUpdates => Timeline.Repeats;
        public bool HasUpdateTimeline => UpdateTimeline.Count > 0 || RepeatedUpdates.Count > 0;
        public string? LatestVersionShortTime => HasMultipleContentVersions && LatestVersion?.PublishedAt is { } sent && sent != default
            ? BeijingTime.Of(sent).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) : null;
        public bool HasRepeatedUpdates => RepeatedUpdates.Count > 0;
        public string RepeatedUpdatesLabel => RepeatedUpdates.Any(entry => entry.Version.RepostProof == AcademicRepostProof.SameTextWithUnverifiedFace)
            ? $"另有 {RepeatedUpdates.Count} 次重复发布" : $"另有 {RepeatedUpdates.Count} 次重复通知，内容无变化";
        public string UpdateCountLabel => UpdateTimeline.Count(entry => entry.Version.IsSupplement) is > 0 and var count
            ? $"更新记录 · {count} 次" : "更新记录";
        public bool HasUnseenUpdates => !IsHistoricalActivity && UpdateTimeline.Any(entry => entry.IsUnseen);

        internal DateTimeOffset? LatestVisibleUnseenUpdateUtc => UpdateTimeline.Where(entry => entry.IsUnseen)
            .Max(entry => entry.Version.AppliedAtUtc);

        public string? LatestUnseenChange => UpdateTimeline.FirstOrDefault(entry => entry.IsUnseen) is { } entry
            ? $"最近 {entry.ShortTimeLabel}：{entry.ChangeLines.FirstOrDefault() ?? entry.KindLabel}" : null;

        private string? UpdateDescriptionFor(AcademicCardVersion version) =>
            VersionOwner.IsUpdateHistoryRestricted || version.Source is not { } source ? null :
                VersionOwner.PreviousValues?.FirstOrDefault(revision => !revision.IsExactDuplicate &&
                    revision.ChangedAtUtc == version.AppliedAtUtc &&
                    revision.FollowUp is { } followUp && IsSameEvidenceMessage(followUp.Current.Source, source))?.ChangeDescription;

        internal static (IReadOnlyList<AcademicTimelineEntry> Updates, IReadOnlyList<AcademicTimelineEntry> Repeats) BuildTimeline(
            IReadOnlyList<AcademicCardVersion> versions, DateTimeOffset seenThroughUtc,
            Func<AcademicCardVersion, string?>? describe = null, IReadOnlyDictionary<DateTimeOffset, bool>? groupedSupplements = null)
        {
            if (versions.Count <= 1 && versions.All(version => !version.IsSupplement)) return ([], []);
            var updates = new List<AcademicTimelineEntry>();
            var repeats = new List<AcademicTimelineEntry>();
            var anyUnseen = false;
            var dividerPlaced = false;
            for (var index = 0; index < versions.Count; index++)
            {
                var version = versions[index];
                if (version.IsExactDuplicate)
                {
                    var earlier = AcademicTimelineEntry.DescribeSource(version.ExactDuplicateOf);
                    var description = version.RepostProof switch
                    {
                        AcademicRepostProof.SameTextWithUnverifiedFace => "通知正文相同，末尾表情未核实",
                        AcademicRepostProof.SameText => "通知正文相同",
                        _ => "内容无变化"
                    };
                    repeats.Add(new(version, [new(AcademicChangeKind.Repeat, description)])
                    {
                        RepeatOf = version.RepostProof == AcademicRepostProof.None
                            ? earlier is null ? "与较早的通知一字不差" : $"与 {earlier} 的消息一字不差"
                            : earlier is null ? null : $"原通知 {earlier}"
                    });
                    continue;
                }
                var previous = versions.Skip(index + 1).FirstOrDefault(entry => !entry.IsExactDuplicate);
                var summary = Clean(describe?.Invoke(version)) ?? version.Summary;
                IReadOnlyList<AcademicVersionChange> changes = version.IsOriginal
                    ? [new(AcademicChangeKind.FirstNotice, "")]
                    : previous?.Value is null || version.Value is null
                        ? [new(AcademicChangeKind.Unverifiable, Clean(summary) ?? "这次更新的内容当前无法核对")]
                        : AcademicVersionChanges.Between(previous.Value, version.Value, summary);
                var pending = true;
                var grouped = version.IsSupplement && version.AppliedAtUtc is { } appliedAt &&
                    groupedSupplements?.TryGetValue(appliedAt, out pending) == true;
                var unseen = version.IsSupplement && version.AppliedAtUtc is { } applied && applied > seenThroughUtc &&
                    (!grouped || pending);
                if (changes[0].Kind == AcademicChangeKind.Repeat)
                {
                    repeats.Add(new(version, changes)
                    {
                        RepeatOf = AcademicTimelineEntry.DescribeSource(previous?.Source) is { } original
                            ? $"与 {original} 的消息内容相同" : null
                    });
                    continue;
                }
                var divider = anyUnseen && !unseen && !dividerPlaced;
                dividerPlaced |= divider;
                anyUnseen |= unseen;
                updates.Add(new(version, changes)
                {
                    IsCurrent = version.IsLatest,
                    IsGroupedSupplement = grouped,
                    IsUnseen = unseen,
                    ShowsSeenDivider = divider
                });
            }
            return (updates, repeats);
        }
    }

    /// <summary>Called when the user closes a card's update history or acts on the card.</summary>
    internal void MarkUpdatesSeen(AcademicDrawerRow row)
    {
        if (_detached || row.IsHistoricalActivity || row.LatestVisibleUnseenUpdateUtc is not { } seenAt) return;
        var itemId = row.PersistedItemId;
        _ = Task.Run(async () =>
        {
            try { await _source.MarkUpdatesSeenAsync(itemId, seenAt).ConfigureAwait(false); }
            catch (Exception) { } // Only a convenience marker; the next look tries again.
        });
    }
}
