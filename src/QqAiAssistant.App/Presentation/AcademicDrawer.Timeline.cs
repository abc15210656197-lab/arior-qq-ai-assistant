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
            _timeline ??= BuildTimeline(CardVersions, VersionOwner.UpdatesSeenThroughUtc);

        /// <summary>Newest first, without repeats; each entry says what changed and shows the card as it then stood.</summary>
        public IReadOnlyList<AcademicTimelineEntry> UpdateTimeline => Timeline.Updates;
        public IReadOnlyList<AcademicTimelineEntry> RepeatedUpdates => Timeline.Repeats;
        public bool HasUpdateTimeline => UpdateTimeline.Count > 0 || RepeatedUpdates.Count > 0;
        public string? LatestVersionShortTime => CardVersions.Count > 1 && LatestVersion?.PublishedAt is { } sent && sent != default
            ? BeijingTime.Of(sent).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) : null;
        public bool HasRepeatedUpdates => RepeatedUpdates.Count > 0;
        public string RepeatedUpdatesLabel => $"另有 {RepeatedUpdates.Count} 次重复通知，内容无变化";
        public string UpdateCountLabel => $"更新记录 · {UpdateHistory.Count} 次";
        public bool HasUnseenUpdates => !IsActivityThreadCard && UpdateTimeline.Any(entry => entry.IsUnseen);

        public string? LatestUnseenChange => UpdateTimeline.FirstOrDefault(entry => entry.IsUnseen) is { } entry
            ? $"最近 {entry.ShortTimeLabel}：{entry.ChangeLines.FirstOrDefault() ?? entry.KindLabel}" : null;

        internal static (IReadOnlyList<AcademicTimelineEntry> Updates, IReadOnlyList<AcademicTimelineEntry> Repeats) BuildTimeline(
            IReadOnlyList<AcademicCardVersion> versions, DateTimeOffset seenThroughUtc)
        {
            if (versions.Count <= 1 && versions.All(version => !version.IsSupplement)) return ([], []);
            var updates = new List<AcademicTimelineEntry>();
            var repeats = new List<AcademicTimelineEntry>();
            var anyUnseen = false;
            var dividerPlaced = false;
            // Versions arrive newest first; numbering follows publication order, oldest ①.
            for (var index = 0; index < versions.Count; index++)
            {
                var version = versions[index];
                var previous = index + 1 < versions.Count ? versions[index + 1] : null;
                IReadOnlyList<AcademicVersionChange> changes = version.IsOriginal
                    ? [new(AcademicChangeKind.FirstNotice, "")]
                    : previous?.Value is null || version.Value is null
                        ? [new(AcademicChangeKind.Unverifiable, version.Summary is { Length: > 0 } summary ? summary.Trim() : "这次更新的内容当前无法核对")]
                        : AcademicVersionChanges.Between(previous.Value, version.Value, version.Summary);
                var number = versions.Count - index;
                var unseen = version.IsSupplement && version.AppliedAtUtc is { } applied && applied > seenThroughUtc;
                if (changes[0].Kind == AcademicChangeKind.Repeat)
                {
                    repeats.Add(new(version, number, changes)
                    {
                        RepeatOf = previous is null ? null : $"与 {AcademicTimelineEntry.CircledNumber(number - 1)} 内容相同"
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
        if (_detached || !row.HasUnseenUpdates || !row.CanChangeActivity) return;
        var itemId = row.PersistedItemId;
        _ = Task.Run(async () =>
        {
            try { await _source.MarkUpdatesSeenAsync(itemId, DateTimeOffset.UtcNow).ConfigureAwait(false); }
            catch (Exception) { } // Only a convenience marker; the next look tries again.
        });
    }

    internal Task OpenTimelineOriginalAsync(AcademicSource source) =>
        RunAsync(() => _source.OpenEvidenceAsync(source), "暂时无法打开原消息，请重试。");
}
