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
internal enum AcademicChatImportDetection { Automatic, ModelOnly, Off }

/// <summary>What "把群里说的……记下来" does.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicChatArchiveImport>))]
internal enum AcademicChatArchiveImport { SearchThenPreview, AnswerOnly }

/// <summary>Whether recording conversations stay in the chat context after the chat range changes.</summary>
[JsonConverter(typeof(TolerantEnumConverter<AcademicChatContextCarry>))]
internal enum AcademicChatContextCarry { Always, ClearOnScopeChange }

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
    public AcademicEveningClock EveningClock { get; init; } = AcademicEveningClock.Review;
    public AcademicNoonWording NoonWording { get; init; } = AcademicNoonWording.KeepWording;
    public AcademicPendingEndTime PendingEndTime { get; init; } = AcademicPendingEndTime.Review;
    public bool WeekDetailPictures { get; init; } = true;
    public AcademicOfficialCadence OfficialCadence { get; init; } = AcademicOfficialCadence.QuietWindowOnly;
    public AcademicBatchRerun BatchRerun { get; init; } = AcademicBatchRerun.ReplaceUntouched;
    public AcademicChatImportDetection ChatImportDetection { get; init; } = AcademicChatImportDetection.Automatic;
    public AcademicChatArchiveImport ChatArchiveImport { get; init; } = AcademicChatArchiveImport.SearchThenPreview;
    public AcademicChatContextCarry ChatContextCarry { get; init; } = AcademicChatContextCarry.Always;

    internal bool IsValid =>
        Enum.IsDefined(VerifiedDateReview) && Enum.IsDefined(ConflictResolution) && Enum.IsDefined(UnverifiedQuoteDisplay) &&
        Enum.IsDefined(Cancellation) && Enum.IsDefined(HeldItemChange) && Enum.IsDefined(ChangePublisher) &&
        Enum.IsDefined(CommunityOverOfficial) && Enum.IsDefined(EveningClock) && Enum.IsDefined(NoonWording) &&
        Enum.IsDefined(PendingEndTime) && Enum.IsDefined(OfficialCadence) && Enum.IsDefined(BatchRerun) &&
        Enum.IsDefined(ChatImportDetection) && Enum.IsDefined(ChatArchiveImport) && Enum.IsDefined(ChatContextCarry) &&
        Enum.IsDefined(ReviewModel) && (ReviewModelId is null ||
            ReviewModelId.Length is > 0 and <= 128 && ReviewModelId.Trim() == ReviewModelId && !ReviewModelId.Any(char.IsControl));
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
