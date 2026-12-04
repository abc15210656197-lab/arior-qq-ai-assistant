using System.IO;
using System.Text.Json.Serialization;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal enum AcademicRepostProof { None, SameText, SameTextWithUnverifiedFace }

public sealed partial record AcademicRevision
{
    // ExactDuplicateOf also anchors verified text repeats. This distinguishes them from full-message equality.
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal AcademicRepostProof RepostProof { get; init; }
}

public sealed partial class AcademicWorkflowStore
{
    private const int MaximumCachedAnnouncementBodies = 1_024;
    private readonly Dictionary<(string Group, string Id, DateTimeOffset Sent), AnnouncementBody?> _announcementBodies = [];
    private long _announcementBodyArchiveRevision = -1;
    private int _nextRepostProjectionIndex;

    private (AcademicItem Item, AcademicRepostProof Proof)? RecordRepeatedAnnouncement(AcademicItem item, AcademicCandidate next, AcademicSource source,
        IReadOnlySet<string> authorized, DateTimeOffset now)
    {
        if (item.IsManual || next.SourceOnly || !SameEventSchedule(item.Value, next)) return null;
        var history = item.PreviousValues ?? [];
        if (item.Sources.Any(existing => SourceIdentity(existing) == SourceIdentity(source)))
        {
            var existing = history.FirstOrDefault(revision => revision.IsExactDuplicate && revision.FollowUp is { } followUp &&
                SourceIdentity(followUp.Current.Source) == SourceIdentity(source));
            return existing is null ? null : (item, existing.RepostProof);
        }

        var reads = 8;
        foreach (var earlier in item.ContentSources().OrderBy(saved => saved.SentAtUtc))
        {
            var proof = CompareAnnouncementBodies(earlier, source, authorized, ref reads);
            if (proof == AcademicRepostProof.None) continue;
            var revision = new AcademicRevision(item.Value, earlier, now)
            {
                ExactDuplicateOf = earlier,
                RepostProof = proof,
                FollowUp = new(null, new(source, next.Evidence), null, null)
            };
            return (item with { Sources = [.. item.Sources, source], PreviousValues = [revision, .. history] }, proof);
        }
        return null;
    }

    // Older runs may have saved a repeat as a follow-up. Correct presentation from the archive, without a write.
    internal AcademicWorkflowSnapshot ProjectRepeatedAnnouncements(AcademicWorkflowSnapshot snapshot, IReadOnlySet<string> authorized)
    {
        lock (_sync)
        {
            var count = snapshot.Items.Count;
            if (count == 0) return snapshot;
            var start = _nextRepostProjectionIndex % count;
            _nextRepostProjectionIndex = start;
            var reads = 16;
            AcademicItem[]? projected = null;
            for (var offset = 0; offset < count; offset++)
            {
                var index = (start + offset) % count;
                var item = snapshot.Items[index];
                if (item.IsManual || item.IsUpdateHistoryRestricted || item.PreviousValues is not { Count: > 0 } history) continue;
                AcademicRevision[]? revisions = null;
                var value = item.Value;
                for (var i = 0; i < history.Count; i++)
                {
                    var revision = history[i];
                    if (revision.IsExactDuplicate || revision.ResultValue is not { } result ||
                        revision.FollowUp is not { Previous.Source: { } earlier, Current.Source: var later, RegistrationSessionId: null } ||
                        !SameEventSchedule(revision.Value, result)) continue;
                    var beforeReads = reads;
                    var proof = CompareAnnouncementBodies(earlier, later, authorized, ref reads);
                    if (beforeReads > 0 && reads == 0) _nextRepostProjectionIndex = (index + 1) % count;
                    if (proof == AcademicRepostProof.None) continue;
                    revisions ??= history.ToArray();
                    revisions[i] = revision with { ExactDuplicateOf = earlier, RepostProof = proof };
                    if (i == 0 && item.Participation is null && item.CalendarPlacement is null && !item.IsAdopted &&
                        item.ConfirmedRegistrationSessionIds is not { IsDefaultOrEmpty: false } &&
                        revision.Value.Registration is null && result.Registration is not null && value.Registration == result.Registration)
                        value = value with { Registration = null };
                }
                if (revisions is null) continue;
                projected ??= snapshot.Items.ToArray();
                projected[index] = item with { Value = value, PreviousValues = revisions };
            }
            return projected is null ? snapshot : snapshot with { Items = projected };
        }
    }

    private static bool SameEventSchedule(AcademicCandidate before, AcademicCandidate after) =>
        before is { Kind: AcademicItemKind.Event, Change: AcademicChange.Create, Date: not null, Time: not null,
            NeedsReview: false, EvidenceUnverified: false } &&
        after is { Kind: AcademicItemKind.Event, Change: AcademicChange.Create, NeedsReview: false, EvidenceUnverified: false } &&
        before.Date == after.Date && before.Time == after.Time && before.EndTime == after.EndTime &&
        (before.DateRole ?? AcademicDateRole.Start) == (after.DateRole ?? AcademicDateRole.Start) &&
        before.Location == after.Location && before.ScheduleWording == after.ScheduleWording &&
        before.Course == after.Course && before.Audience == after.Audience &&
        before.Registration?.GetSessions().Count is not > 0 && after.Registration?.GetSessions().Count is not > 0 &&
        before.ScheduleProposals is not { IsDefaultOrEmpty: false } && after.ScheduleProposals is not { IsDefaultOrEmpty: false } &&
        before.DateOptions is null && after.DateOptions is null && before.UnrepresentableRange is null && after.UnrepresentableRange is null;

    private AcademicRepostProof CompareAnnouncementBodies(AcademicSource earlier, AcademicSource later,
        IReadOnlySet<string> authorized, ref int reads)
    {
        if (earlier.IsCommunity || later.IsCommunity || earlier.GroupId == later.GroupId || later.SentAtUtc == DateTimeOffset.MaxValue ||
            earlier.SentAtUtc >= later.SentAtUtc || BeijingDate(earlier.SentAtUtc) != BeijingDate(later.SentAtUtc) ||
            _state.EnabledAtUtc is not { } enabled || earlier.SentAtUtc < enabled.AddDays(-7) ||
            !IsAuthorized(earlier.GroupId) || !IsAuthorized(later.GroupId) ||
            !authorized.Contains(earlier.GroupId) || !authorized.Contains(later.GroupId) ||
            ReadAnnouncementBody(earlier, ref reads) is not { } left || ReadAnnouncementBody(later, ref reads) is not { } right)
            return AcademicRepostProof.None;

        if (!left.HasTrailingFace && !right.HasTrailingFace && left.Sha256 == right.Sha256)
            return AcademicRepostProof.SameText;
        // The archived QQ face segment has no face code. The body can corroborate another source,
        // but the original and the limit of the comparison still belong in the history.
        if (left.HasTrailingFace && !right.HasTrailingFace && left.Sha256 == right.Sha256WithoutRose ||
            right.HasTrailingFace && !left.HasTrailingFace && right.Sha256 == left.Sha256WithoutRose)
            return AcademicRepostProof.SameTextWithUnverifiedFace;
        return AcademicRepostProof.None;
    }

    private AnnouncementBody? ReadAnnouncementBody(AcademicSource source, ref int reads)
    {
        if (source.SentAtUtc == DateTimeOffset.MaxValue) return null;
        var revision = _archive.MessageRemovalRevision;
        if (revision != _announcementBodyArchiveRevision)
        {
            _announcementBodies.Clear();
            _announcementBodyArchiveRevision = revision;
        }
        var key = (source.GroupId, source.MessageId, source.SentAtUtc);
        if (_announcementBodies.TryGetValue(key, out var available)) return available;
        if (reads <= 0) return null;
        reads--;

        try
        {
            var scope = new QueryScope([source.GroupId], source.SentAtUtc, source.SentAtUtc.AddTicks(1), allowContext: true);
            var message = _archive.ReadAcademicContextReply(_accountId, scope, source.MessageId);
            var body = message is null ? null : AnnouncementText(message);
            if (message is not null)
            {
                if (_announcementBodies.Count >= MaximumCachedAnnouncementBodies) _announcementBodies.Remove(_announcementBodies.Keys.First());
                _announcementBodies[key] = body;
            }
            return body;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static AnnouncementBody? AnnouncementText(CanonicalMessage message)
    {
        const string mention = "@全体成员";
        const string rose = "[玫瑰]";
        var elements = message.Elements;
        var first = QqMention.TryGetTargetId(elements[0], out var target) && target == QqMention.All ? 1 : 0;
        var last = elements[^1];
        var trailingFace = last.Kind == MessageElementKind.Unknown && last.Text == "[未解析消息段]" && last.Attributes.Count == 1 &&
            last.Attributes.TryGetValue("segment_type", out var segment) && segment == "face";
        var text = elements.Skip(first).Take(elements.Count - first - (trailingFace ? 1 : 0)).ToArray();
        if (text.Any(element => element.Kind != MessageElementKind.Text)) return null;
        var body = string.Concat(text.Select(SourceTextEncoding.GetOriginalText)).ReplaceLineEndings("\n").Trim();
        if (first == 0 && body.StartsWith(mention, StringComparison.Ordinal) && body.Length > mention.Length &&
            char.IsWhiteSpace(body[mention.Length])) body = body[mention.Length..].TrimStart();
        if (body.Length < 32) return null;
        var withoutRose = body.EndsWith(rose, StringComparison.Ordinal) ? body[..^rose.Length].TrimEnd() : null;
        return new(AcademicMessageFingerprint.Hash(body), withoutRose is { Length: >= 32 } &&
            withoutRose[^1] is '。' or '！' or '!' ? AcademicMessageFingerprint.Hash(withoutRose) : null, trailingFace);
    }

    private sealed record AnnouncementBody(string Sha256, string? Sha256WithoutRose, bool HasTrailingFace);
}
