using System.Text;
using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>What a knowledge card is about.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicKnowledgeKind>))]
internal enum AcademicKnowledgeKind { Wording, Person, Place, Convention, MyRelation }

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
    string? RevisionVersion, string? NoteFingerprint);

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
    internal const int MaximumModelTextLength = 200;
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
    internal bool IsInUse => Status is AcademicKnowledgeStatus.ModelProposed or AcademicKnowledgeStatus.UserWritten or
        AcademicKnowledgeStatus.UserConfirmed;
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
            AcademicKnowledgeText.ValidId(citation.MessageId) && AcademicKnowledgeText.ValidText(citation.Quote, 1600) &&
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

    /// <summary>Whether the normalized key appears in the normalized text.</summary>
    internal static bool Mentions(string? text, string? key)
    {
        var normalizedKey = Normalize(key);
        return normalizedKey.Length > 0 && Normalize(text).Contains(normalizedKey, StringComparison.Ordinal);
    }
}
