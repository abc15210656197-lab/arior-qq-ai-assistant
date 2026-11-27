using System.Text;
using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>What a knowledge card is about.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicKnowledgeKind>))]
internal enum AcademicKnowledgeKind { Wording, Person, Place, Convention, MyRelation, Overview }

/// <summary>
/// Where a card stands. Model-proposed, user-written and user-confirmed cards are in use; a pending card waits for the
/// user (the learned-rule switch asks to confirm each, or it conflicts with the user's own card); a replaced card
/// was superseded by a newer reading and is kept for reference.
/// </summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicKnowledgeStatus>))]
internal enum AcademicKnowledgeStatus { ModelProposed, UserWritten, UserConfirmed, Pending, Replaced }

/// <summary>How a card came about.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicKnowledgeOrigin>))]
internal enum AcademicKnowledgeOrigin { Organizing, Chat, Correction, History, Answer, Migration, Manual }

/// <summary>
/// What a group's knowledge was last taken from the old group memory: the complete background's time, the user's own
/// memory text version and supplementary note. A later change to any of them takes the group through again.
/// </summary>
internal sealed record AcademicKnowledgeMigration(string GroupId, DateTimeOffset? BackgroundUpdatedAtUtc,
    string? RevisionVersion, string? NoteFingerprint)
{
    /// <summary>
    /// Raised when the way old memory is read changes, so groups taken through by an earlier way are read again.
    /// 2: the reading no longer goes through the chat path that dropped every card, and every group gets 群概况.
    /// </summary>
    internal const int CurrentReading = 2;
    public int Reading { get; init; }
}

/// <summary>One verbatim quote of an original QQ message a card rests on.</summary>
internal sealed record AcademicKnowledgeCitation(string GroupId, string MessageId, string Quote, DateTimeOffset SentAtUtc);

/// <summary>
/// One piece of stable knowledge that helps read later messages: who someone is, what a place or a phrase refers to,
/// a standing group convention or the user's relation to a group. Never an event, a task or a date: those belong to
/// the academic schedule. A card applies to one group, or to every group when <see cref="GroupId"/> is null.
/// </summary>
internal sealed record AcademicKnowledgeCard(string Id, AcademicKnowledgeKind Kind, string Text, string? GroupId,
    AcademicKnowledgeOrigin Origin, AcademicKnowledgeStatus Status, DateTimeOffset CreatedAtUtc, DateTimeOffset LastSeenUtc)
{
    internal const int MaximumModelTextLength = 400;
    internal const int MaximumUserTextLength = 4000;
    internal const int MaximumKeyLength = 40;
    internal const int MaximumCitations = 8;

    /// <summary>The word or phrase the card explains (for example 老地方), matched against the messages being read.</summary>
    public string? Key { get; init; }

    /// <summary>For a card that applies to every group: the group it was learned from.</summary>
    public string? SourceGroupId { get; init; }

    public AcademicKnowledgeCitation[] Citations { get; init; } = [];

    /// <summary>For a pending card that contradicts one of the user's own cards: that card.</summary>
    public string? ConflictsWithId { get; init; }

    public string? ReplacedById { get; init; }
    public DateTimeOffset? ReplacedAtUtc { get; init; }

    internal bool IsGlobal => GroupId is null;
    // Read-time provenance of an old revision card. Its text may mix several answers with user-authored prose.
    internal bool HasMergedActivityAnswers { get; init; }
    internal bool IsActivityScoped => HasMergedActivityAnswers ||
        Origin == AcademicKnowledgeOrigin.Answer && Status == AcademicKnowledgeStatus.UserConfirmed;
    internal bool IsInUse => !IsActivityScoped && Status is (AcademicKnowledgeStatus.ModelProposed or
        AcademicKnowledgeStatus.UserWritten or AcademicKnowledgeStatus.UserConfirmed);
    internal bool IsUsers => Status is AcademicKnowledgeStatus.UserWritten or AcademicKnowledgeStatus.UserConfirmed;

    /// <summary>The group a card belongs to for display: its own, or for an every-group card the group it came from.</summary>
    internal string? OwnerGroupId => GroupId ?? SourceGroupId;

    internal bool IsValid =>
        AcademicKnowledgeText.ValidId(Id) && Enum.IsDefined(Kind) && Enum.IsDefined(Origin) && Enum.IsDefined(Status) &&
        AcademicKnowledgeText.ValidText(Text, IsUsers || Origin == AcademicKnowledgeOrigin.Migration
            ? MaximumUserTextLength : MaximumModelTextLength) &&
        (Key is null || AcademicKnowledgeText.ValidText(Key, MaximumKeyLength) && !Key.Contains('\n')) &&
        (GroupId is null || AcademicKnowledgeText.ValidId(GroupId)) &&
        (SourceGroupId is null || AcademicKnowledgeText.ValidId(SourceGroupId)) &&
        (ConflictsWithId is null || AcademicKnowledgeText.ValidId(ConflictsWithId)) &&
        (ReplacedById is null || AcademicKnowledgeText.ValidId(ReplacedById)) &&
        CreatedAtUtc != default && LastSeenUtc != default && Citations is { Length: <= MaximumCitations } &&
        Citations.All(citation => citation is not null && AcademicKnowledgeText.ValidId(citation.GroupId) &&
            AcademicKnowledgeText.ValidId(citation.MessageId) && AcademicKnowledgeText.ValidText(citation.Quote, 2400) &&
            citation.SentAtUtc != default);
}

/// <summary>Text rules shared by the cards, their store and their checks.</summary>
internal static class AcademicKnowledgeText
{
    internal static bool ValidId(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 160 && !value.Any(char.IsControl);

    internal static bool ValidText([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? value, int maximumLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximumLength && !value.Contains('\0') &&
        !value.Any(character => char.IsControl(character) && character is not ('\n' or '\r' or '\t'));

    /// <summary>A comparison form: width-folded, letters and digits only, case-insensitive.</summary>
    internal static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var folded = value.Normalize(NormalizationForm.FormKC);
        var builder = new StringBuilder(folded.Length);
        foreach (var character in folded)
            if (char.IsLetterOrDigit(character)) builder.Append(char.ToUpperInvariant(character));
        return builder.ToString();
    }

    // "老地方就是仙二201", "DDL 指截止时间": the explained phrase comes first.
    private static readonly System.Text.RegularExpressions.Regex Definition = new(
        @"^(?<key>[^，,。；;：:\s]{1,12}?)\s*(?:就是|是指|指的是|指|即|=|＝)\s*\S",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly System.Text.RegularExpressions.Regex PersonWords = new(
        "老师|助教|学委|班长|课代表|辅导员|负责人|同学", System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));
    private static readonly System.Text.RegularExpressions.Regex PlaceWords = new(
        @"教室|楼|馆|室|地点|校区|食堂|广场|中心|[\u4e00-\u9fff]{1,4}\d{2,4}", System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    /// <summary>
    /// A first guess at what a stated piece of knowledge is about, and the phrase it explains, for a card the user
    /// then saves as it is or corrects.
    /// </summary>
    internal static (AcademicKnowledgeKind Kind, string? Key) ReadStatement(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        try
        {
            var match = Definition.Match(text);
            var key = match.Success ? match.Groups["key"].Value.Trim() : null;
            if (key is { Length: 0 }) key = null;
            var kind = text.StartsWith('我') || text.StartsWith("本人", StringComparison.Ordinal) ? AcademicKnowledgeKind.MyRelation
                : PersonWords.IsMatch(text) ? AcademicKnowledgeKind.Person
                : PlaceWords.IsMatch(text) ? AcademicKnowledgeKind.Place
                : key is not null ? AcademicKnowledgeKind.Wording
                : AcademicKnowledgeKind.Convention;
            return (kind, key);
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return (AcademicKnowledgeKind.Convention, null); }
    }

    /// <summary>Whether the normalized key appears in the normalized text.</summary>
    internal static bool Mentions(string? text, string? key)
    {
        var normalizedKey = Normalize(key);
        return normalizedKey.Length > 0 && Normalize(text).Contains(normalizedKey, StringComparison.Ordinal);
    }
}
