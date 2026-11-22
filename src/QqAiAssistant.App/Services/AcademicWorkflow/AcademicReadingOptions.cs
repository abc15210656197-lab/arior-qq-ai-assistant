namespace QqAiAssistant.App.Services.AcademicWorkflow;

/// <summary>
/// What a rule group lets the summarizer read for a notice: which attached materials are opened, the first context
/// window around it and the most a lookup may add. No setting reaches before the authorized reading start; the
/// caller always clamps to it.
/// </summary>
internal sealed record AcademicReadingOptions(
    bool ReadWebLinks,
    bool ReadImages,
    bool ReadFiles,
    int MinutesBefore,
    int MinutesAfter,
    int MaxMessages,
    int MaxMinutesBefore,
    int MaxMinutesAfter,
    int MaxTotalMessages,
    int LookupRounds)
{
    internal const int MaximumWindowMinutes = 24 * 60;
    internal const int MaximumLookupBeforeMinutes = 30 * 24 * 60;
    internal const int MaximumLookupAfterMinutes = 7 * 24 * 60;
    internal const int MaximumMessages = AcademicNoticeExtractor.MaximumContextNotices;
    internal const int MaximumLookupRounds = 3;
    internal const int DefaultCommunityOverlapMessages = 20;
    internal const int MaximumCommunityOverlapMessages = 200;
    internal const int Unlimited = int.MaxValue;
    internal const int UnlimitedContextCap = 256;
    internal const int UnlimitedLookupRoundsCap = 32;

    /// <summary>Preceding already-summarized messages carried over at each community summary boundary for context only.</summary>
    public int CommunityOverlapMessages { get; init; } = DefaultCommunityOverlapMessages;

    /// <summary>
    /// Whether extraction runs strict local program verification (verbatim quote/date/clock/title checks) on this rule group's
    /// notices. Null follows the mode default (Official: true, Community: false) for backward-compatible saved rules.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? VerifyWithProgram { get; init; }

    /// <summary>
    /// Whether extraction runs the separate AI schedule review on disputed or unconfirmed items for this rule group.
    /// Null follows the mode default (Official: true, Community: false).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? VerifyWithAi { get; init; }

    /// <summary>
    /// This rule group's own checks (AI review rules and model, conflicts, colloquial times, unverified quotes). Null keeps
    /// the account-wide values saved before checks moved to rule groups.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicRuleChecks? Checks { get; init; }

    internal bool EffectiveVerifyWithProgram(AcademicReadingMode mode) =>
        VerifyWithProgram ?? mode == AcademicReadingMode.Official;

    internal bool EffectiveVerifyWithAi(AcademicReadingMode mode) =>
        VerifyWithAi ?? mode == AcademicReadingMode.Official;

    /// <summary>The values in use before these options existed, so a rule saved earlier reads exactly as before.</summary>
    internal static readonly AcademicReadingOptions OfficialDefaults = new(
        ReadWebLinks: true, ReadImages: true, ReadFiles: true,
        MinutesBefore: 15, MinutesAfter: 15, MaxMessages: 8,
        MaxMinutesBefore: 7 * 24 * 60, MaxMinutesAfter: 2 * 24 * 60, MaxTotalMessages: 24, LookupRounds: 2);

    internal static readonly AcademicReadingOptions CommunityDefaults = new(
        ReadWebLinks: true, ReadImages: false, ReadFiles: false,
        MinutesBefore: 15, MinutesAfter: 15, MaxMessages: 8,
        MaxMinutesBefore: 24 * 60, MaxMinutesAfter: 12 * 60, MaxTotalMessages: 16, LookupRounds: 1);

    internal static AcademicReadingOptions For(AcademicReadingMode mode) =>
        mode == AcademicReadingMode.Community ? CommunityDefaults : OfficialDefaults;

    internal TimeSpan Before => TimeSpan.FromMinutes(MinutesBefore);
    internal TimeSpan After => TimeSpan.FromMinutes(MinutesAfter);
    internal TimeSpan MaximumBefore => TimeSpan.FromMinutes(MaxMinutesBefore);
    internal TimeSpan MaximumAfter => TimeSpan.FromMinutes(MaxMinutesAfter);

    /// <summary>The initial window handed to the context selector.</summary>
    internal AcademicContextWindow Window => new(Before, After,
        MaxMessages == Unlimited ? UnlimitedContextCap : MaxMessages);

    internal bool IsValid =>
        MinutesBefore is >= 0 and <= MaximumWindowMinutes && MinutesAfter is >= 0 and <= MaximumWindowMinutes &&
        MaxMessages is (>= 1 and <= MaximumMessages) or Unlimited &&
        MaxMinutesBefore >= MinutesBefore && MaxMinutesBefore <= MaximumLookupBeforeMinutes &&
        MaxMinutesAfter >= MinutesAfter && MaxMinutesAfter <= MaximumLookupAfterMinutes &&
        MaxTotalMessages >= MaxMessages && (MaxTotalMessages <= MaximumMessages || MaxTotalMessages == Unlimited) &&
        LookupRounds is (>= 0 and <= MaximumLookupRounds) or Unlimited &&
        CommunityOverlapMessages is (>= 0 and <= MaximumCommunityOverlapMessages) or Unlimited &&
        Checks is null or { IsValid: true };

    /// <summary>Each value within its range, and every lookup limit at least the initial window.</summary>
    internal AcademicReadingOptions Normalized()
    {
        var before = Math.Clamp(MinutesBefore, 0, MaximumWindowMinutes);
        var after = Math.Clamp(MinutesAfter, 0, MaximumWindowMinutes);
        var messages = MaxMessages == Unlimited ? Unlimited : Math.Clamp(MaxMessages, 1, MaximumMessages);
        var totalMessages = MaxTotalMessages == Unlimited || messages == Unlimited
            ? Unlimited : Math.Clamp(MaxTotalMessages, messages, MaximumMessages);
        var rounds = LookupRounds == Unlimited ? Unlimited : Math.Clamp(LookupRounds, 0, MaximumLookupRounds);
        var overlap = CommunityOverlapMessages == Unlimited
            ? Unlimited : Math.Clamp(CommunityOverlapMessages, 0, MaximumCommunityOverlapMessages);
        return this with
        {
            MinutesBefore = before,
            MinutesAfter = after,
            MaxMessages = messages,
            MaxMinutesBefore = Math.Clamp(MaxMinutesBefore, before, MaximumLookupBeforeMinutes),
            MaxMinutesAfter = Math.Clamp(MaxMinutesAfter, after, MaximumLookupAfterMinutes),
            MaxTotalMessages = totalMessages,
            LookupRounds = rounds,
            CommunityOverlapMessages = overlap,
            // Damaged checks read as unset, which keeps the account-wide values.
            Checks = Checks is { IsValid: false } ? null : Checks
        };
    }

    /// <summary>The earliest instant a lookup may read: never before the authorized start.</summary>
    internal DateTimeOffset EarliestLookup(DateTimeOffset anchorUtc, DateTimeOffset authorizedStartUtc)
    {
        var limit = anchorUtc.UtcTicks - DateTimeOffset.MinValue.UtcTicks <= MaximumBefore.Ticks
            ? DateTimeOffset.MinValue : anchorUtc - MaximumBefore;
        return limit < authorizedStartUtc ? authorizedStartUtc : limit;
    }
}

/// <summary>The initial context window around one notice.</summary>
internal sealed record AcademicContextWindow(TimeSpan Before, TimeSpan After, int MaxMessages)
{
    internal static readonly AcademicContextWindow Default = AcademicReadingOptions.OfficialDefaults.Window;
}
