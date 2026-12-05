using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>When a date the local check already confirmed is still sent to the independent review.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicVerifiedDateReview>))]
internal enum AcademicVerifiedDateReview { WhenSeveralDates, UnsettledOnly, All }

/// <summary>Which model the independent review uses.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicReviewModel>))]
internal enum AcademicReviewModel { SameAsSummary, LowerEffort, Separate }

/// <summary>What happens when the local reading of a date, clock or start/cutoff differs from the model's.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicConflictResolution>))]
internal enum AcademicConflictResolution { AdoptWhenReviewAgrees, SuggestOnly }

/// <summary>What the evidence shows when program verification is off and the model's quote is not in the message.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicUnverifiedQuoteDisplay>))]
internal enum AcademicUnverifiedQuoteDisplay { ModelQuote, WholeMessage, MarkUnverified }

/// <summary>How a cancellation of a saved item is judged.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicCancellationJudgement>))]
internal enum AcademicCancellationJudgement { ModelThenReview, RequireCancelWords }

/// <summary>What a confirmed change does to an item already held in the week calendar.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicHeldItemChange>))]
internal enum AcademicHeldItemChange { MoveAutomatically, SuggestOnly }

/// <summary>
/// Whose later message may change a saved item without the user: by group type (any official notice group, but only the
/// publisher in another group chat), only the publisher, or anyone in the item's own group.
/// </summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicChangePublisher>))]
internal enum AcademicChangePublisher { AnyoneInOfficialGroup, SamePublisher, AnyoneInSameGroup }

/// <summary>Whether a message of another group chat may move an official item.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicCommunityOverOfficial>))]
internal enum AcademicCommunityOverOfficial { SuggestOnly, ApplyWhenReviewAgrees }

/// <summary>How "晚7点" is read.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicEveningClock>))]
internal enum AcademicEveningClock { Review, ReadLocally }

/// <summary>How "中午前" is kept.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicNoonWording>))]
internal enum AcademicNoonWording { KeepWording, Noon }

/// <summary>What becomes of the end time of a date that waits for the review.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicPendingEndTime>))]
internal enum AcademicPendingEndTime { Review, Drop }

/// <summary>Whether the organizing interval still applies while the quiet window is on.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicOfficialCadence>))]
internal enum AcademicOfficialCadence { QuietWindowOnly, Both }

/// <summary>What re-running a batch does to the items the previous run of it produced.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicBatchRerun>))]
internal enum AcademicBatchRerun { ReplaceUntouched, AddOnly, AskEachTime }

/// <summary>How an ordinary chat message is recognized as recording or changing an item.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicChatImportDetection>))]
internal enum AcademicChatImportDetection
{
    ModelOnly = 0,
    // Preserve the old numeric Off value. Legacy Automatic and numeric 1 both read as the default.
    Off = 2
}

/// <summary>What "把群里说的……记下来" does.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicChatArchiveImport>))]
internal enum AcademicChatArchiveImport { SearchThenPreview, AnswerOnly }

/// <summary>Whether recording conversations stay in the chat context after the chat range changes.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicChatContextCarry>))]
internal enum AcademicChatContextCarry { Always, ClearOnScopeChange }

/// <summary>How many days past its latest date a saved item stays in the catalog the summarizing model compares against.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicExpiredCatalogWindow>))]
internal enum AcademicExpiredCatalogWindow { Days30, Days60, Days90, Days180 }

/// <summary>
/// The user's choices from the alignment review, kept under the advanced options of the academic settings. Every
/// default is the choice the user made; a saved state without these values reads as the defaults.
/// </summary>
internal sealed record AcademicAdvancedOptions
{
    internal static AcademicAdvancedOptions Default { get; } = new();

    public AcademicVerifiedDateReview VerifiedDateReview { get; init; } = AcademicVerifiedDateReview.WhenSeveralDates;
    public bool ReviewTentativeDates { get; init; } = true;
    public bool ReviewSingleChosenOption { get; init; } = true;
    public bool ReviewSeparateOccurrences { get; init; } = true;
    public bool ReviewNoGuessedMinutes { get; init; } = true;
    public AcademicReviewModel ReviewModel { get; init; } = AcademicReviewModel.SameAsSummary;
    /// <summary>The model the review uses when <see cref="ReviewModel"/> is Separate; otherwise null.</summary>
    public string? ReviewModelId { get; init; }
    public AcademicConflictResolution ConflictResolution { get; init; } = AcademicConflictResolution.AdoptWhenReviewAgrees;
    public AcademicUnverifiedQuoteDisplay UnverifiedQuoteDisplay { get; init; } = AcademicUnverifiedQuoteDisplay.ModelQuote;
    public AcademicCancellationJudgement Cancellation { get; init; } = AcademicCancellationJudgement.ModelThenReview;
    public AcademicHeldItemChange HeldItemChange { get; init; } = AcademicHeldItemChange.MoveAutomatically;
    public AcademicChangePublisher ChangePublisher { get; init; } = AcademicChangePublisher.AnyoneInOfficialGroup;
    public AcademicCommunityOverOfficial CommunityOverOfficial { get; init; } = AcademicCommunityOverOfficial.SuggestOnly;
    public AcademicEveningClock EveningClock { get; init; } = AcademicEveningClock.ReadLocally;
    public AcademicNoonWording NoonWording { get; init; } = AcademicNoonWording.KeepWording;
    public AcademicPendingEndTime PendingEndTime { get; init; } = AcademicPendingEndTime.Review;
    public bool WeekDetailPictures { get; init; } = true;
    public AcademicOfficialCadence OfficialCadence { get; init; } = AcademicOfficialCadence.QuietWindowOnly;
    public AcademicBatchRerun BatchRerun { get; init; } = AcademicBatchRerun.ReplaceUntouched;
    public AcademicChatImportDetection ChatImportDetection { get; init; } = AcademicChatImportDetection.ModelOnly;
    public AcademicChatArchiveImport ChatArchiveImport { get; init; } = AcademicChatArchiveImport.SearchThenPreview;
    public AcademicChatContextCarry ChatContextCarry { get; init; } = AcademicChatContextCarry.Always;
    public AcademicExpiredCatalogWindow ExpiredCatalogWindow { get; init; } = AcademicExpiredCatalogWindow.Days30;

    /// <summary>The days of <see cref="ExpiredCatalogWindow"/>: items whose latest date is older are left out of the catalog.</summary>
    internal int ExpiredCatalogDays => ExpiredCatalogWindow switch
    {
        AcademicExpiredCatalogWindow.Days60 => 60,
        AcademicExpiredCatalogWindow.Days90 => 90,
        AcademicExpiredCatalogWindow.Days180 => 180,
        _ => 30
    };

    internal bool IsValid =>
        Enum.IsDefined(VerifiedDateReview) && Enum.IsDefined(ConflictResolution) && Enum.IsDefined(UnverifiedQuoteDisplay) &&
        Enum.IsDefined(Cancellation) && Enum.IsDefined(HeldItemChange) && Enum.IsDefined(ChangePublisher) &&
        Enum.IsDefined(CommunityOverOfficial) && Enum.IsDefined(EveningClock) && Enum.IsDefined(NoonWording) &&
        Enum.IsDefined(PendingEndTime) && Enum.IsDefined(OfficialCadence) && Enum.IsDefined(BatchRerun) &&
        Enum.IsDefined(ChatImportDetection) && Enum.IsDefined(ChatArchiveImport) && Enum.IsDefined(ChatContextCarry) &&
        Enum.IsDefined(ExpiredCatalogWindow) && Enum.IsDefined(ReviewModel) && AcademicRuleChecks.ValidModelId(ReviewModelId);

    /// <summary>
    /// These options with the checks of one rule group in place of the account-wide ones, as one batch of that group is
    /// read and reviewed.
    /// </summary>
    internal AcademicAdvancedOptions WithChecks(AcademicRuleChecks checks) => this with
    {
        VerifiedDateReview = checks.VerifiedDateReview,
        ReviewTentativeDates = checks.ReviewTentativeDates,
        ReviewSingleChosenOption = checks.ReviewSingleChosenOption,
        ReviewSeparateOccurrences = checks.ReviewSeparateOccurrences,
        ReviewNoGuessedMinutes = checks.ReviewNoGuessedMinutes,
        ReviewModel = checks.ReviewModel,
        ReviewModelId = checks.ReviewModelId,
        ConflictResolution = checks.ConflictResolution,
        UnverifiedQuoteDisplay = checks.UnverifiedQuoteDisplay,
        EveningClock = checks.EveningClock,
        NoonWording = checks.NoonWording,
        PendingEndTime = checks.PendingEndTime
    };
}

/// <summary>Which of a rule group's two switches a check needs before it has any effect.</summary>
internal enum AcademicRuleCheckScope { ProgramAndAi, Ai, Program, ProgramOff }

/// <summary>
/// One rule group's choices for checking what the model read: which dates go to the AI review and by what rules, which
/// model reviews, conflicts, colloquial times and unverified quotes. They live with the group's 程序核对 and AI 复核
/// switches, so the official groups and the other group chats can differ. Every default is the user's choice in the
/// alignment review; a group without its own checks keeps the account-wide values saved before checks moved here.
/// </summary>
internal sealed record AcademicRuleChecks
{
    internal static AcademicRuleChecks Default { get; } = new();

    public AcademicVerifiedDateReview VerifiedDateReview { get; init; } = AcademicVerifiedDateReview.WhenSeveralDates;
    public bool ReviewTentativeDates { get; init; } = true;
    public bool ReviewSingleChosenOption { get; init; } = true;
    public bool ReviewSeparateOccurrences { get; init; } = true;
    public bool ReviewNoGuessedMinutes { get; init; } = true;
    public AcademicReviewModel ReviewModel { get; init; } = AcademicReviewModel.SameAsSummary;
    /// <summary>The model the review uses when <see cref="ReviewModel"/> is Separate; otherwise null.</summary>
    public string? ReviewModelId { get; init; }
    public AcademicConflictResolution ConflictResolution { get; init; } = AcademicConflictResolution.AdoptWhenReviewAgrees;
    public AcademicUnverifiedQuoteDisplay UnverifiedQuoteDisplay { get; init; } = AcademicUnverifiedQuoteDisplay.ModelQuote;
    public AcademicEveningClock EveningClock { get; init; } = AcademicEveningClock.ReadLocally;
    public AcademicNoonWording NoonWording { get; init; } = AcademicNoonWording.KeepWording;
    public AcademicPendingEndTime PendingEndTime { get; init; } = AcademicPendingEndTime.Review;

    internal bool IsValid =>
        Enum.IsDefined(VerifiedDateReview) && Enum.IsDefined(ReviewModel) && Enum.IsDefined(ConflictResolution) &&
        Enum.IsDefined(UnverifiedQuoteDisplay) && Enum.IsDefined(EveningClock) && Enum.IsDefined(NoonWording) &&
        Enum.IsDefined(PendingEndTime) && ValidModelId(ReviewModelId);

    internal static bool ValidModelId(string? id) => id is null ||
        id.Length is > 0 and <= 128 && id.Trim() == id && !id.Any(char.IsControl);

    /// <summary>The checks the account-wide advanced options hold (the values in use before checks moved to rule groups).</summary>
    internal static AcademicRuleChecks From(AcademicAdvancedOptions options) => new()
    {
        VerifiedDateReview = options.VerifiedDateReview,
        ReviewTentativeDates = options.ReviewTentativeDates,
        ReviewSingleChosenOption = options.ReviewSingleChosenOption,
        ReviewSeparateOccurrences = options.ReviewSeparateOccurrences,
        ReviewNoGuessedMinutes = options.ReviewNoGuessedMinutes,
        ReviewModel = options.ReviewModel,
        ReviewModelId = options.ReviewModelId,
        ConflictResolution = options.ConflictResolution,
        UnverifiedQuoteDisplay = options.UnverifiedQuoteDisplay,
        EveningClock = options.EveningClock,
        NoonWording = options.NoonWording,
        PendingEndTime = options.PendingEndTime
    };
}

/// <summary>
/// Stores an option by name. A name this version does not know (written by a newer version, or damaged) reads as the
/// first member, which is always the default choice, so the saved workflow state still loads.
/// </summary>
internal sealed class TolerantEnumConverter<T> : JsonConverter<T> where T : struct, Enum
{
    public override T Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        if (reader.TokenType == System.Text.Json.JsonTokenType.String)
        {
            // Names only: Enum.TryParse would also accept "1" or "1,2".
            var text = reader.GetString();
            return !string.IsNullOrEmpty(text) && char.IsLetter(text[0]) && !text.Contains(',') &&
                Enum.TryParse<T>(text, ignoreCase: false, out var named) && Enum.IsDefined(named) ? named : default;
        }
        if (reader.TokenType == System.Text.Json.JsonTokenType.Number && reader.TryGetInt32(out var number) &&
            Enum.IsDefined(typeof(T), number))
            return (T)Enum.ToObject(typeof(T), number);
        if (reader.TokenType is System.Text.Json.JsonTokenType.StartObject or System.Text.Json.JsonTokenType.StartArray) reader.Skip();
        return default;
    }

    public override void Write(System.Text.Json.Utf8JsonWriter writer, T value, System.Text.Json.JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
