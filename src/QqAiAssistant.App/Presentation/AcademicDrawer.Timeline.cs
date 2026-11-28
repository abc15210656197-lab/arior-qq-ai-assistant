using System.Globalization;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Presentation;

/// <summary>One message in a card's update history: what it changed, and the whole card as it then stood.</summary>
internal sealed class AcademicTimelineEntry(AcademicCardVersion version, int number, IReadOnlyList<AcademicVersionChange> changes)
{
    private static readonly string[] CircledDigits = ["①", "②", "③", "④", "⑤", "⑥", "⑦", "⑧", "⑨", "⑩", "⑪", "⑫", "⑬", "⑭", "⑮", "⑯", "⑰", "⑱", "⑲", "⑳"];

    internal static string CircledNumber(int number) =>
        number >= 1 && number <= CircledDigits.Length ? CircledDigits[number - 1] : $"({number})";

    public AcademicCardVersion Version { get; } = version;
    public IReadOnlyList<AcademicVersionChange> Changes { get; } = changes;
    public string NumberLabel { get; } = CircledNumber(number);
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
    public bool IsUnseen { get; init; }
    /// <summary>The newest entry the user had already seen, under which “你上次看到这里” is drawn.</summary>
    public bool ShowsSeenDivider { get; init; }
    public bool ShowsSnapshot => !IsCurrent;
    public string? RepeatOf { get; init; }
    public string OriginalHeading => $"{NumberLabel} {TimeLabel}" + (Version.Source?.GroupName is { Length: > 0 } group ? " · " + group : "");
    public string OriginalQuote => Version.Evidence?.Quote is { Length: > 0 } quote ? quote : "这一版没有留存原话。";
    public AcademicSource? OriginalSource => Version.Evidence?.Source ?? Version.Source;
}

internal partial class AcademicDrawer
{
    internal sealed partial class AcademicDrawerRow
    {
        private (IReadOnlyList<AcademicTimelineEntry> Updates, IReadOnlyList<AcademicTimelineEntry> Repeats)? _timeline;

        private (IReadOnlyList<AcademicTimelineEntry> Updates, IReadOnlyList<AcademicTimelineEntry> Repeats) Timeline =>
            _timeline ??= BuildTimeline(CardVersions, VersionOwner.UpdatesSeenThroughUtc, EvidenceNumbers, UpdateDescriptionFor);

        /// <summary>Newest first, without repeats; each entry says what changed and shows the card as it then stood.</summary>
        public IReadOnlyList<AcademicTimelineEntry> UpdateTimeline => Timeline.Updates;
        public IReadOnlyList<AcademicTimelineEntry> RepeatedUpdates => Timeline.Repeats;
        public bool HasUpdateTimeline => UpdateTimeline.Count > 0 || RepeatedUpdates.Count > 0;
        public string? LatestVersionShortTime => HasMultipleContentVersions && LatestVersion?.PublishedAt is { } sent && sent != default
            ? BeijingTime.Of(sent).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) : null;
        public bool HasRepeatedUpdates => RepeatedUpdates.Count > 0;
        public string RepeatedUpdatesLabel => $"另有 {RepeatedUpdates.Count} 次重复通知，内容无变化";
        public string UpdateCountLabel => $"更新记录 · {UpdateHistory.Count} 次";
        public bool HasUnseenUpdates => !IsActivityThreadCard && UpdateTimeline.Any(entry => entry.IsUnseen);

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
            AcademicEvidenceSourceNumbers? sourceNumbers = null, Func<AcademicCardVersion, string?>? describe = null)
        {
            if (versions.Count <= 1 && versions.All(version => !version.IsSupplement)) return ([], []);
            sourceNumbers ??= new(versions.Select(version => version.Source).OfType<AcademicSource>());
            var updates = new List<AcademicTimelineEntry>();
            var repeats = new List<AcademicTimelineEntry>();
            var anyUnseen = false;
            var dividerPlaced = false;
            for (var index = 0; index < versions.Count; index++)
            {
                var version = versions[index];
                var number = sourceNumbers.NumberFor(version.Source) ?? versions.Count - index;
                if (version.IsExactDuplicate)
                {
                    repeats.Add(new(version, number, [new(AcademicChangeKind.Repeat, "内容无变化")])
                    {
                        RepeatOf = sourceNumbers.LabelFor(version.ExactDuplicateOf) is { } original
                            ? $"与 {original} 一字不差" : "与较早的通知一字不差"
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
                var unseen = version.IsSupplement && version.AppliedAtUtc is { } applied && applied > seenThroughUtc;
                if (changes[0].Kind == AcademicChangeKind.Repeat)
                {
                    repeats.Add(new(version, number, changes)
                    {
                        RepeatOf = sourceNumbers.LabelFor(previous?.Source) is { } original ? $"与 {original} 内容相同" : null
                    });
                    continue;
                }
                var divider = anyUnseen && !unseen && !dividerPlaced;
                dividerPlaced |= divider;
                anyUnseen |= unseen;
                updates.Add(new(version, number, changes)
                {
                    IsCurrent = version.IsLatest,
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
        if (_detached || row.IsActivityThreadSnapshot || row.IsHistoricalActivity || row.LatestVisibleUnseenUpdateUtc is not { } seenAt) return;
        var itemId = row.PersistedItemId;
        _ = Task.Run(async () =>
        {
            try { await _source.MarkUpdatesSeenAsync(itemId, seenAt).ConfigureAwait(false); }
            catch (Exception) { } // Only a convenience marker; the next look tries again.
        });
    }

    internal async Task OpenTimelineOriginalAsync(AcademicSource source)
    {
        if (await CanOpenPopupOriginalAsync(source))
            await RunAsync(() => _source.OpenEvidenceAsync(source), "暂时无法打开原消息，请重试。");
    }
}
