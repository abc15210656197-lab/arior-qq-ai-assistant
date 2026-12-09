using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public enum AcademicItemKind { Task, Event, Notice }

public enum AcademicDateRole { Unspecified, Start, Deadline, ExamStartCutoff, PublishedDeadlinePending }

internal static class AcademicClockTime
{
    internal const string EndOfDayText = "24:00";
    // A minute-precision deadline at the end of its stated date. TimeOnly has no 24:00.
    internal static readonly TimeOnly EndOfDay = TimeOnly.MaxValue;

    internal static string? Format(TimeOnly? time) => time == EndOfDay
        ? EndOfDayText
        : time?.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
}

public enum AcademicChange { Create, Update, Cancel }

public enum AcademicItemStatus { Preview, Active, Review, Dismissed, Cancelled }
public enum AcademicItemDisposition { Pending, Unrelated, Read, Held }
public enum AcademicParticipationDecision { Participating, Declined }

public enum AcademicReviewReasonOrigin { Model, Rule }

/// <summary>
/// The extraction model judged that this notice is not addressed to the user (from the user's profile, learned rules and
/// the original), or that it hits one of the user's manual reject rules. The quote is the original wording the judgment
/// rests on; the program only checks that it is verbatim in the notice and that the reason is one clean line.
/// </summary>
public sealed record AcademicModelUnrelated(string Quote, string Reason)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RejectRuleId { get; init; }
}

public sealed record AcademicLearnedRelevance(string RuleId, string GroupId, string MessageId, string Quote, string Reason);

public sealed record AcademicSource(string MessageId, string GroupId, string GroupName, DateTimeOffset SentAtUtc,
    string? PublisherKey = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool IsCommunity = false);

/// <summary>Identifies the saved action being rechecked. Its label is a search hint, never schedule evidence.</summary>
internal sealed record AcademicRecheckTarget(string Kind, string Role, string? Label)
{
    internal static AcademicRecheckTarget From(AcademicItem item, AcademicSource source, string sourceText)
    {
        var value = item.Value;
        var registration = value.Registration;
        var label = registration?.ActivityTitle ?? value.Title;
        var role = registration is not null ? "registration" :
            value.Kind == AcademicItemKind.Event ? "occurrence" :
            value.Kind == AcademicItemKind.Notice ? "notice" :
            value.DateRole is AcademicDateRole.Deadline or AcademicDateRole.PublishedDeadlinePending ? "deadline" : "task";
        // A merged card may have acquired a label from another group. Only reuse it here if this source also says it.
        var sameGroup = item.Sources.All(s => s.GroupId == source.GroupId);
        var kindWire = value.Kind switch
        {
            AcademicItemKind.Event => "event",
            AcademicItemKind.Notice => "notice",
            _ => "task"
        };
        return new(kindWire, role,
            sameGroup || sourceText.Contains(label, StringComparison.Ordinal) ? label : null);
    }
}

/// <summary>Transient text from the authorized source, never stored in the work queue.</summary>
public sealed record AcademicNotice(AcademicSource Source, string Text, string? SenderName = null,
    IReadOnlyList<AcademicNotice>? Context = null, bool IsExplicitReplyContext = false, bool IsBackgroundOnlyContext = false,
    IReadOnlyList<AcademicItem>? ExistingItems = null, bool IsHistoricalReferenceContext = false,
    IReadOnlyList<AcademicNotice>? RelatedContext = null, bool IsExpandedContext = false)
{
    internal string? LookupStatus { get; init; }
    internal string? ActivityClarificationContext { get; init; }
    /// <summary>Why the model's previous answer for this notice failed local verification; set only for a repair re-read.</summary>
    internal string? RepairFeedback { get; init; }
    /// <summary>Open fragments of this notice's group, newest first, shown to the model so a new message can complete one.</summary>
    internal IReadOnlyList<AcademicOpenFragment> OpenFragments { get; init; } = [];
    internal AcademicRecheckTarget? RecheckTarget { get; init; }
    internal IReadOnlyList<string> ArchiveReplyIds { get; init; } = [];
    internal IReadOnlyList<AcademicQqMention> QqMentions { get; init; } = [];
    internal bool IsReplyAncestorContext { get; init; }
    internal IReadOnlyList<string> LinkedUrls { get; init; } = [];
    internal bool IsMaterialOnlyMessage { get; init; }
    internal AcademicLinkedScheduleMaterial? LinkedMaterial { get; init; }
    internal string? LinkedMaterialAnchorId { get; init; }
    internal bool LinkedMaterialUnread { get; init; }
    internal IReadOnlyList<AcademicSavedItemComparison> SavedItemsForComparison { get; init; } = [];
    /// <summary>Local-only snapshot of authorized catalog items for on-demand target validation; never serialized on the wire.</summary>
    internal IReadOnlyList<AcademicItem> CatalogSavedItems { get; init; } = [];
    /// <summary>Saved items within the comparison window left out because the catalog reached its size limit.</summary>
    internal int OmittedCatalogItems { get; init; }
    /// <summary>Full details of specific authorized catalog items requested via lookup.expand_items for this notice only.</summary>
    internal IReadOnlyList<AcademicSavedItemDetail> ExpandedSavedItems { get; init; } = [];
    /// <summary>Whether web pages linked from this notice are read (its rule group's 网页链接 option).</summary>
    internal bool ReadsWebLinks { get; init; } = true;
    /// <summary>QQ images and files in this message (and, for an anchor, in its bound neighbors) that may be read.</summary>
    internal IReadOnlyList<AcademicMediaReference> MediaReferences { get; init; } = [];
    /// <summary>Locally recognized text of QQ images and files, bound to this notice like linked web material.</summary>
    internal IReadOnlyList<AcademicNotice> AttachedMaterials { get; init; } = [];
    /// <summary>The message has no text of its own; <see cref="Text"/> is the local OCR of its image(s).</summary>
    internal bool IsImageText { get; init; }
    /// <summary>The message has no text of its own; <see cref="Text"/> is from its locally read file(s).</summary>
    internal bool IsFileText { get; init; }
    /// <summary>Visual image assets (QQ images or rendered PDF pages) sent alongside this notice or material.</summary>
    internal IReadOnlyList<QqAiAssistant.App.Services.Harness.HarnessImageAsset> VisualImages { get; init; } = [];
    /// <summary>Local-only quote verification for images already included in the extraction request.</summary>
    internal IReadOnlyList<AcademicMediaProof> MediaProofs { get; init; } = [];
    /// <summary>A long context message shortened to its opening and its schedule sentences.</summary>
    internal bool IsExcerpt { get; init; }
    /// <summary>How a lookup round found this context message; none for the initial window.</summary>
    internal AcademicLookupRole LookupRole { get; init; }
}

internal sealed record AcademicQqMention(string TargetId, string? DisplayName, bool IsCurrentGroupCard);

internal enum AcademicLookupRole { None, Earlier, Later, Search }

internal enum AcademicMediaKind { Image, File }

/// <summary>One image or file element of an authorized QQ message. The message is re-read and checked before use.</summary>
internal sealed record AcademicMediaReference(AcademicSource Source, int Position, AcademicMediaKind Kind,
    string? FileName = null, long? Size = null);

public enum AcademicMaterialOrigin { Web, QqImage, QqFile }

internal sealed record AcademicSavedItemComparison(string Title, AcademicItemKind Kind, string? Course, string? Audience,
    AcademicDateRole? DateRole, DateOnly? Date, TimeOnly? Time, TimeOnly? EndTime, string? Location, string? TimeWording,
    string? ActivityTitle, AcademicSavedSessionComparison? Session, bool IsOfficial, bool IsCompleted)
{
    public string? ItemId { get; init; }
    /// <summary>Stable short wire alias (e.g. 8-hex prefix for 32-hex store GUIDs) sent as item_id; falls back to ItemId.</summary>
    public string? WireId { get; init; }
    public bool IsReview { get; init; }
    public bool HasSessions { get; init; }
    internal AcademicUserTime? UserSetTime { get; init; }
    internal IReadOnlyList<AcademicSavedSessionComparison> UserTimedSessions { get; init; } = [];
    internal bool FromHistorySearch { get; init; }
    internal string? RegistrationActions { get; init; }
    /// <summary>Stable, batch-independent short group tag ("gxxxxxx", comma-joined for multi-group, or "manual") so the comparison catalog stays byte-identical across groups.</summary>
    public string? GroupCode { get; init; }
    public IReadOnlyList<AcademicSavedSessionComparison> ScheduledSessions { get; init; } = [];
}

/// <summary>Full local details of an authorized catalog item, expanded only on demand for an ambiguous notice in Round 2.</summary>
internal sealed record AcademicSavedItemDetail(
    string ItemId,
    string Title,
    AcademicItemKind Kind,
    string? Course,
    string? Audience,
    AcademicDateRole? DateRole,
    DateOnly? Date,
    TimeOnly? Time,
    TimeOnly? EndTime,
    string? Location,
    string? TimeWording,
    string? Details,
    string? Evidence,
    string? ActivityTitle,
    AcademicSavedSessionComparison? Session,
    bool IsOfficial,
    bool IsCompleted,
    bool IsReview)
{
    public string? WireId { get; init; }
    public string? SourceGroupName { get; init; }
    public bool CanUpdateTarget { get; init; }
    internal AcademicUserTime? UserSetTime { get; init; }
    internal AcademicCatalogCitation? PriorScheduleEvidence { get; init; }
    internal string? RegistrationActions { get; init; }
    public IReadOnlyList<AcademicSavedSessionComparison> Sessions { get; init; } = [];
    public IReadOnlyList<AcademicSavedSessionComparison> ScheduledSessions { get; init; } = [];
}

internal sealed record AcademicSavedSessionComparison(DateOnly Date, TimeOnly? Time, TimeOnly? EndTime, string? Location)
{
    public string? Title { get; init; }
    internal AcademicUserTime? UserSetTime { get; init; }
    internal AcademicCatalogCitation? PriorScheduleEvidence { get; init; }
}

public sealed record AcademicLinkedScheduleMaterial(string Url, string Title, bool IsImage)
{
    internal const string QqMediaScheme = "qq-media:";

    /// <summary>Web material (the default and every value saved before QQ media) or a QQ image or file read on this PC.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public AcademicMaterialOrigin Origin { get; init; }

    /// <summary>A stable, opaque key for one QQ media element: it names no file, path or download address.</summary>
    internal static string QqMediaKey(AcademicSource source, int position) => QqMediaScheme + Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(source.GroupId + "\0" + source.MessageId + "\0" + position.ToString(
            System.Globalization.CultureInfo.InvariantCulture))))[..32];

    internal static bool IsQqMediaKey(string? value) => value is { Length: 41 } &&
        value.StartsWith(QqMediaScheme, StringComparison.Ordinal) && !value.AsSpan(QqMediaScheme.Length).ContainsAnyExcept("0123456789abcdef");
}

public sealed partial record AcademicScheduleEvidence(AcademicSource Source, string Quote)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicLinkedScheduleMaterial? LinkedMaterial { get; init; }
}

public sealed partial record AcademicCandidate(string Title, AcademicItemKind Kind, string Evidence, string? Course = null,
    DateOnly? Date = null, TimeOnly? Time = null, string? Location = null, bool NeedsReview = false,
    AcademicChange Change = AcademicChange.Create, string? Details = null, TimeOnly? EndTime = null, string? Audience = null,
    AcademicScheduleEvidence? ScheduleEvidence = null, string? DisplayTitle = null,
    AcademicDateRole? DateRole = null, ImmutableArray<DateOnly>? DateOptions = null)
{
    internal const int MaximumReviewReasonLength = 160;
    internal const string CommunityReviewReason = "此事项来自其他群聊，目前只有非官方来源，请核对后采用。";
    internal const string UnresolvedScheduleChangeReviewReason = "原文涉及旧安排、改期或取消，无法直接作为新增事项。";
    internal const string UngroundedTimeReviewReason = "原文不足以核实模型给出的时刻，或无法把原文中的时刻对应到该事项。";

    [System.Text.Json.Serialization.JsonIgnore]
    internal bool HasUnresolvedScheduleChange => Change == AcademicChange.Create && NeedsReview &&
        ReviewReasonOrigin == AcademicReviewReasonOrigin.Rule && ReviewReason == UnresolvedScheduleChangeReviewReason;

    internal bool HasSingleDayCalendarSchedule => Date is { } date && date != default && UnrepresentableRange is null &&
        !HasUnresolvedScheduleChange && DateOptions is null && DateRole != AcademicDateRole.PublishedDeadlinePending &&
        (ScheduleEvidence is { IsUserCorrected: true } || !AcademicNoticeExtractor.HasProvisionalSchedule(this));

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    // Items saved before this mark may still carry the retired "MemoryRelevance" member; it is ignored on load.
    public AcademicModelUnrelated? ModelUnrelated { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicLearnedRelevance? LearnedRelevance { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReviewReason { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicReviewReasonOrigin? ReviewReasonOrigin { get; init; }

    // Keep the model's reason when a local check still needs to be sent for adjudication.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    [System.Text.Json.Serialization.JsonInclude]
    internal string? PendingModelReason { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal string? ModelReason => ReviewReasonOrigin == AcademicReviewReasonOrigin.Model ||
        ReviewReason?.StartsWith(AcademicNoticeExtractor.ScheduleReviewDisagreementPrefix, StringComparison.Ordinal) == true
            ? ReviewReason : PendingModelReason;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ScheduleWording { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TimeOnly? UndatedTime { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicScheduleEvidence? SubjectEvidence { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? ConflictingSavedLocation { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicScheduleEvidence? LocationEvidence { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? SameSavedItemId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal bool RequiredAfterDecline { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool SourceOnly { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? SourceMatchReason { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicUnrepresentableRange? UnrepresentableRange { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicRegistration? Registration { get; init; }
    /// <summary>
    /// The course or platform the source group is dedicated to, as the model read it from the group's
    /// name and as it literally appears there. It names the subject when the notice itself does not;
    /// item identity and merging still use <see cref="Course"/>, which comes from the notice text.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? GroupCourse { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? TargetItemId { get; init; }

    internal AcademicCandidate RequireReview(string reason) => this with
    {
        NeedsReview = true,
        ReviewReason = reason,
        ReviewReasonOrigin = AcademicReviewReasonOrigin.Rule,
        PendingModelReason = ModelReason
    };

    internal AcademicCandidate RequireModelReview(string reason) => this with
    {
        NeedsReview = true,
        ReviewReason = reason,
        ReviewReasonOrigin = AcademicReviewReasonOrigin.Model,
        PendingModelReason = null
    };

    internal AcademicCandidate ClearReview() => this with
    {
        NeedsReview = false,
        ReviewReason = null,
        ReviewReasonOrigin = null,
        PendingModelReason = null
    };
}

/// <summary>Source timing that cannot be projected as a single-day entry. A known end is used only for expiry.</summary>
public sealed record AcademicUnrepresentableRange(DateTimeOffset? EndsAtUtc);

public sealed record AcademicRegistration(string ActivityTitle, AcademicRegistrationSession? Session = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<AcademicRegistrationSession>? Sessions { get; init; }

    public IReadOnlyList<AcademicRegistrationSession> GetSessions()
    {
        if (Sessions is { IsDefaultOrEmpty: false } sessions) return sessions;
        return Session is { } legacy ? [legacy] : [];
    }
}

public sealed record AcademicRegistrationSession(DateOnly Date, TimeOnly? Time, TimeOnly? EndTime, string? Location,
    string? ScheduleWording, AcademicScheduleEvidence Evidence)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? ConflictingSavedLocation { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicScheduleEvidence? LocationEvidence { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }

    internal string TitleIdentity(string fallback) => string.Concat((Title ?? fallback).Normalize(NormalizationForm.FormKC)
        .Where(char.IsLetterOrDigit)).ToUpperInvariant();

    // A legacy single entry can be named by later rechecks of the same notice.
    internal bool MatchesLegacyOccurrence(AcademicRegistrationSession known) => Date == known.Date &&
        (Time is null || known.Time is null || Time == known.Time) &&
        (Location is null || known.Location is null || Location.Contains(known.Location, StringComparison.Ordinal) ||
            known.Location.Contains(Location, StringComparison.Ordinal));
}

public sealed partial record AcademicRevision(AcademicCandidate Value, AcademicSource? Source, DateTimeOffset ChangedAtUtc)
{
    public AcademicSourceFollowUp? FollowUp { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicCandidate? ResultValue { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<string> ValueGroupIds { get; init; }
}

public sealed record AcademicSourceFollowUp(AcademicScheduleEvidence? Previous, AcademicScheduleEvidence Current,
    string? Summary, string? ReviewReason, string? RegistrationSessionId = null);

public sealed record AcademicCourseOccurrence(string Course, DateOnly Date, TimeOnly StartTime, TimeOnly EndTime,
    string? Location = null, string? Teacher = null, string? CourseCode = null, string? ClassCode = null,
    int? TeachingWeek = null, int? StartPeriod = null, int? EndPeriod = null);

public sealed record AcademicTimetable(string TermId, string TermName, string SourceUrl, DateTimeOffset ImportedAtUtc,
    IReadOnlyList<AcademicCourseOccurrence> Occurrences);

public sealed record AcademicCourseOrigin(string TermId, string TermName, string SourceUrl, DateTimeOffset ImportedAtUtc,
    AcademicCourseOccurrence Occurrence);

public sealed record AcademicCalendarPlacement(DateOnly Date, TimeOnly? Time)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool PreserveSourceTiming { get; init; }
}

public sealed partial record AcademicItem(string Id, AcademicCandidate Value, AcademicItemStatus Status,
    IReadOnlyList<AcademicSource> Sources, bool IsCompleted = false, bool IsManual = false,
    string? TargetItemId = null, IReadOnlyList<AcademicRevision>? PreviousValues = null,
    AcademicCourseOrigin? Timetable = null, bool IsAdopted = false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool IsUpdateHistoryRestricted { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool MarkedUnrelated { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RemovedFromUnrelated { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicItemDisposition? Disposition { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicCalendarPlacement? CalendarPlacement { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicItemDisposition? ReadReturnDisposition { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicParticipationDecision? Participation { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RelatedDeclinedRegistrationId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<string>? ConfirmedRegistrationSessionIds { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal string? RegistrationItemId { get; init; }

    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal AcademicStandaloneReviewLabel? StandaloneReview { get; init; }

    public AcademicItemDisposition GetDisposition(bool autoUnrelated = false)
    {
        if (Disposition is { } chosen) return chosen;
        if (MarkedUnrelated) return AcademicItemDisposition.Unrelated;
        if (Status is AcademicItemStatus.Dismissed or AcademicItemStatus.Cancelled) return AcademicItemDisposition.Read;
        if (Timetable is not null || IsCompleted || IsManual || IsAdopted) return AcademicItemDisposition.Held;
        return autoUnrelated ? AcademicItemDisposition.Unrelated : AcademicItemDisposition.Pending;
    }

    internal bool IsChatImported => IsManual && Sources.Count == 0 && !string.IsNullOrWhiteSpace(Value.Evidence);

    public AcademicItem? GetCalendarItem()
    {
        if (GetDisposition() != AcademicItemDisposition.Held || RemovedFromUnrelated || PrimaryCalendarCancellationRemoved() ||
            Status is AcademicItemStatus.Cancelled or AcademicItemStatus.Dismissed) return null;
        if (Participation == AcademicParticipationDecision.Participating && Value.Registration is not null &&
            CalendarPlacement is not { PreserveSourceTiming: false })
        {
            if (Value is not { HasSingleDayCalendarSchedule: true, Date: { } date }) return null;
            if (Value.DateRole != AcademicDateRole.Deadline &&
                (Value.Registration.GetSessions().Count != 0 || GetRegistrationSessions() is not [var direct] ||
                    !IsRegistrationSessionSelected(direct))) return null;
            return this with { Status = AcademicItemStatus.Active,
                CalendarPlacement = new(date, Value.Time) { PreserveSourceTiming = true } };
        }
        if (CalendarPlacement is not { } placement)
            return Value.Change != AcademicChange.Cancel && Value.HasSingleDayCalendarSchedule ? this : null;
        if (placement.PreserveSourceTiming && Value.Date == placement.Date && Value.Time == placement.Time)
            return this with { Status = AcademicItemStatus.Active };

        TimeOnly? placedEnd = null;
        if (placement.Time is { } time && Value.Time is { } originalStart && Value.EndTime is { } originalEnd)
        {
            var end = time.Add(originalEnd - originalStart, out var wrappedDays);
            if (wrappedDays == 0 && end > time) placedEnd = end;
        }
        return this with
        {
            Status = AcademicItemStatus.Active,
            Value = Value with
            {
                Date = placement.Date,
                Time = placement.Time,
                EndTime = placedEnd,
                DateOptions = null,
                DateRole = AcademicDateRole.Start,
                Change = AcademicChange.Create,
                ScheduleWording = placement.Time is null ? "全天" : null,
                UnrepresentableRange = null,
                ScheduleEvidence = null
            }
        };
    }

    public IReadOnlyList<AcademicRegistrationSession> GetRegistrationSessions()
    {
        if (Value.Registration is not { } registration) return [];
        var sessions = registration.GetSessions();
        if (sessions.Count != 0) return sessions;
        if (Value is not { Kind: AcademicItemKind.Event, HasSingleDayCalendarSchedule: true, Date: { } date } ||
            Value.DateRole == AcademicDateRole.Deadline) return [];
        var evidence = Value.ScheduleEvidence ?? (Sources.FirstOrDefault() is { } source && !string.IsNullOrWhiteSpace(Value.Evidence)
            ? new AcademicScheduleEvidence(source, Value.Evidence) : null);
        return evidence is null ? [] : [new(date, Value.Time, Value.EndTime, Value.Location, Value.ScheduleWording, evidence)
            { Title = registration.ActivityTitle }];
    }

    public bool IsRegistrationSessionSelected(AcademicRegistrationSession session) =>
        Participation == AcademicParticipationDecision.Participating &&
        ConfirmedRegistrationSessionIds is { IsDefaultOrEmpty: false } ids &&
        ids.Contains(RegistrationSessionId(session), StringComparer.Ordinal);

    internal string RegistrationSessionId(AcademicRegistrationSession session)
    {
        var registration = Value.Registration!;
        // A named replacement for the sole legacy occurrence keeps its confirmation at the same time and place.
        var legacy = registration.Session;
        var title = legacy is { Title: null } && legacy.MatchesLegacyOccurrence(session) &&
            registration.GetSessions().Count(legacy.MatchesLegacyOccurrence) == 1
            ? legacy.TitleIdentity(registration.ActivityTitle) : session.TitleIdentity(registration.ActivityTitle);
        var key = FormattableString.Invariant($"{title}\n{session.Date.DayNumber}\n{session.Time?.Ticks}\n{session.EndTime?.Ticks}\n{session.Location?.Trim()}\n{session.ScheduleWording?.Trim()}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    public IEnumerable<AcademicItem> GetCalendarItems()
    {
        if (GetCalendarItem() is { } primary) yield return primary;
        if (GetDisposition() != AcademicItemDisposition.Held || RemovedFromUnrelated ||
            Status is AcademicItemStatus.Cancelled or AcademicItemStatus.Dismissed ||
            Participation != AcademicParticipationDecision.Participating ||
            Value.Registration is not { } registration) yield break;
        var sessions = registration.GetSessions();
        var legacy = registration.Session is { } legacySession &&
            sessions.Where(legacySession.MatchesLegacyOccurrence).Take(2).ToArray() is [var match] ? match : null;
        foreach (var session in sessions)
        {
            if (!IsRegistrationSessionSelected(session)) continue;
            var sessionId = RegistrationSessionId(session);
            var sessionValue = new AcademicCandidate(session.Title ?? registration.ActivityTitle, AcademicItemKind.Event, Value.Evidence,
                Date: session.Date, Time: session.Time, EndTime: session.EndTime, Location: session.Location, Audience: Value.Audience,
                ScheduleEvidence: session.Evidence, DateRole: AcademicDateRole.Start)
                { ScheduleWording = session.ScheduleWording, LocationEvidence = session.LocationEvidence };
            if (!sessionValue.HasSingleDayCalendarSchedule) continue;
            var childId = Id + "/registration-session";
            if (!ReferenceEquals(legacy, session))
            {
                var key = session.TitleIdentity(registration.ActivityTitle);
                if (sessions.Count(other => other.TitleIdentity(registration.ActivityTitle) == key) > 1)
                    key = FormattableString.Invariant($"{key}\n{session.Date.DayNumber}\n{session.Time?.Ticks}\n{session.Location}");
                childId += "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 12));
            }
            yield return new(childId, sessionValue, AcademicItemStatus.Active, ContentSources(), IsAdopted: IsAdopted)
            {
                Disposition = AcademicItemDisposition.Held,
                CalendarPlacement = new(session.Date, session.Time) { PreserveSourceTiming = true },
                RegistrationItemId = Id,
                PreviousValues = PreviousValues?.Where(revision => revision.FollowUp?.RegistrationSessionId == sessionId).ToArray()
            };
        }
    }
}
// IsAdopted records an explicit acceptance made through the legacy review workflow.

public sealed record AcademicJob(AcademicSource Source, bool IsPreview, int Attempts, DateTimeOffset RetryAtUtc,
    long AuthorizationVersion)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ReceivedAtUtc { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? QuietBatchId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ManuallyFlushedQuietBatch { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? SealedAtUtc { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicOfficialSealReason? SealReason { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int SealedQuietSettleSeconds { get; init; }
    internal bool IsFirstManualQuietDispatch => ManuallyFlushedQuietBatch && Attempts == 0 && !ManualRetryGranted;
    public bool TracksAttempts { get; init; }
    public bool AttemptInProgress { get; init; }
    public bool ManualRetryGranted { get; init; }
    public bool AutomaticClosed { get; init; }
    public DateTimeOffset? NotBeforeUtc { get; init; }
    public string? RetryFeedback { get; init; }

    /// <summary>
    /// Set when the user re-runs a processed batch and chose to replace its earlier results: before this message is
    /// applied, what its previous reading produced and the user has not acted on is removed.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReplacesEarlierResults { get; init; }
}

internal sealed record AcademicOfficialQueue(
    IReadOnlyList<AcademicJob> DueJobs,
    DateTimeOffset? NextQuietWakeUtc,
    IReadOnlyList<AcademicQuietWaitingGroup> QuietGroups,
    IReadOnlyList<AcademicJob> QuietJobs,
    IReadOnlyList<AcademicSealedWaitingGroup> SealedGroups,
    int RetryWaitingCount,
    DateTimeOffset? NextRetryUtc)
{
    public AcademicOfficialBufferState? OfficialBuffer { get; init; }
    public AcademicOfficialSealedState? OfficialSealed { get; init; }
}

public sealed record AcademicWorkflowSnapshot(bool Enabled, DateTimeOffset? EnabledAtUtc, IReadOnlyList<string> GroupIds,
    IReadOnlyList<AcademicItem> Items, int Pending, int PreviewPending, bool PreviewConfirmed, bool PreviewSeeded,
    DateTimeOffset? NextAttemptUtc, long AuthorizationVersion, int Failed = 0, int PreviewFailures = 0,
    bool RequiresProviderAuthorization = false, IReadOnlyList<AcademicTimetable>? Timetables = null)
{
    public IReadOnlyList<string> CommunityGroupIds { get; init; } = [];
    public DateTimeOffset? CommunityThroughUtc { get; init; }
    public long CommunityAuthorizationVersion { get; init; }
    public AcademicUndoState? UndoState { get; init; }
    public DateTimeOffset? ServiceRetryAtUtc { get; init; }
}
