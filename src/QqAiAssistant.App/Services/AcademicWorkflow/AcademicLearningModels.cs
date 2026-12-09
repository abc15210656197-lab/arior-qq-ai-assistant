using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal enum AcademicLearningInterval { CommunitySummary, ReviewLearning, OfficialQuietWindow, OfficialQuietMaxAge, OfficialQuietSettle }

internal sealed record AcademicManualRejectRule(string Id, string Text, DateTimeOffset CreatedAtUtc);

internal sealed record AcademicLearningSettings(bool Enabled = true, bool LearnFromSummaries = true,
    bool LearnFromFeedback = true, bool UseLearnedMemory = true, string ModelId = "gpt-6-astra",
    string ReasoningEffort = "high")
{
    // Shared official buffer cadence: cooldown from first message, quiet settle after last message, and max span cap.
    internal const int DefaultOfficialGroupQuietWindowMinutes = 10;
    internal const int DefaultOfficialQuietSettleSeconds = 60;
    internal const int MaximumOfficialGroupQuietWindowMinutes = 60;
    internal const int DefaultOfficialGroupMaxAgeMinutes = 20;
    internal const int MinimumOfficialGroupMaxAgeMinutes = 1;
    internal const int MaximumOfficialGroupMaxAgeMinutes = 60;

    internal static readonly int[] OfficialCooldownMinuteChoices = [5, 10, 15, 20, 30];
    internal static readonly int[] OfficialQuietSettleSecondChoices = [30, 60, 120, 180, 300];
    internal static readonly int[] OfficialMaxSpanMinuteChoices = [5, 10, 15, 20, 30, 45, 60];

    public int OfficialGroupQuietWindowMinutes { get; init; } = DefaultOfficialGroupQuietWindowMinutes;
    public int OfficialQuietSettleSeconds { get; init; } = DefaultOfficialQuietSettleSeconds;
    public int OfficialGroupMaxAgeMinutes { get; init; } = DefaultOfficialGroupMaxAgeMinutes;
    public int CommunitySummaryIntervalMinutes { get; init; } = 180;
    public int LearningIntervalMinutes { get; init; }
    public string SummaryModelId { get; init; } = LocalAiDefaults.PreferredModelId;
    public string SummaryReasoningEffort { get; init; } = LocalAiDefaults.ReasoningEffort;
    public bool AutoApplyLearnedRules { get; init; } = true;
    /// <summary>Choices from the alignment review, shown under 高级选项; missing in an older state means the defaults.</summary>
    public AcademicAdvancedOptions Advanced { get; init; } = AcademicAdvancedOptions.Default;
    /// <summary>
    /// Upgrade only known revision-zero defaults. Saved revision-one choices, including 15 minutes, remain intact;
    /// a saved value cannot reveal whether it was the former default or an intentional choice.
    /// </summary>
    internal AcademicLearningSettings WithCurrentDefaultWaits() => this with
    {
        OfficialGroupQuietWindowMinutes = OfficialGroupQuietWindowMinutes == 3 ? DefaultOfficialGroupQuietWindowMinutes : OfficialGroupQuietWindowMinutes,
        OfficialGroupMaxAgeMinutes = OfficialGroupMaxAgeMinutes == 10 ? DefaultOfficialGroupMaxAgeMinutes : OfficialGroupMaxAgeMinutes
    };

    /// <summary>
    /// Resolves a max-span candidate onto the supported choices (falling back to the 20-minute default for unknown values)
    /// and ensures it is never shorter than the given cooldown by picking the first supported choice >= cooldown.
    /// </summary>
    internal static int ResolveOfficialMaxSpanMinutes(int maxSpanMinutes, int cooldownMinutes)
    {
        var resolved = Array.IndexOf(OfficialMaxSpanMinuteChoices, maxSpanMinutes) >= 0
            ? maxSpanMinutes
            : DefaultOfficialGroupMaxAgeMinutes;
        return resolved < cooldownMinutes
            ? OfficialMaxSpanMinuteChoices.FirstOrDefault(choice => choice >= cooldownMinutes, MaximumOfficialGroupMaxAgeMinutes)
            : resolved;
    }

    /// <summary>
    /// Maps saved official cadence settings onto the supported shared-buffer choices, falling back to defaults for
    /// unknown/retired values and ensuring max span is never shorter than cooldown.
    /// </summary>
    internal AcademicLearningSettings NormalizeOfficialCadence()
    {
        var cooldown = Array.IndexOf(OfficialCooldownMinuteChoices, OfficialGroupQuietWindowMinutes) >= 0
            ? OfficialGroupQuietWindowMinutes : DefaultOfficialGroupQuietWindowMinutes;
        var settle = Array.IndexOf(OfficialQuietSettleSecondChoices, OfficialQuietSettleSeconds) >= 0
            ? OfficialQuietSettleSeconds : DefaultOfficialQuietSettleSeconds;
        var maxSpan = ResolveOfficialMaxSpanMinutes(OfficialGroupMaxAgeMinutes, cooldown);
        return OfficialGroupQuietWindowMinutes == cooldown &&
            OfficialQuietSettleSeconds == settle &&
            OfficialGroupMaxAgeMinutes == maxSpan
            ? this
            : this with
            {
                OfficialGroupQuietWindowMinutes = cooldown,
                OfficialQuietSettleSeconds = settle,
                OfficialGroupMaxAgeMinutes = maxSpan
            };
    }

    internal AcademicLearningSettings WithInterval(AcademicLearningInterval interval, int value) => interval switch
    {
        AcademicLearningInterval.OfficialQuietWindow => this with
        {
            OfficialGroupQuietWindowMinutes = value,
            OfficialGroupMaxAgeMinutes = ResolveOfficialMaxSpanMinutes(OfficialGroupMaxAgeMinutes, value)
        },
        AcademicLearningInterval.OfficialQuietSettle => this with { OfficialQuietSettleSeconds = value },
        AcademicLearningInterval.OfficialQuietMaxAge => this with { OfficialGroupMaxAgeMinutes = value },
        AcademicLearningInterval.CommunitySummary => this with { CommunitySummaryIntervalMinutes = value },
        AcademicLearningInterval.ReviewLearning => this with { LearningIntervalMinutes = value },
        _ => throw new ArgumentOutOfRangeException(nameof(interval))
    };
}

internal sealed record AcademicLearningRecord(string Id, string Kind, DateTimeOffset RecordedAtUtc,
    AcademicSource[] Sources, string Text)
{
    // Derived summaries help interpretation; rule evidence comes from explicit user actions.
    public string EvidenceText { get; init; } = Text;
    public string? FeedbackItemId { get; init; }
    public AcademicFeedbackAction? ReviewAction { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool MarkedUnrelated { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicStandaloneReviewDecision? StandaloneReviewDecision { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AcademicStandaloneReviewDecision? InAppComparisonDecision { get; init; }

    internal AcademicStandaloneReviewDecision? ComparisonDecision =>
        Kind == "feedback" && ReviewAction is null && !MarkedUnrelated ? StandaloneReviewDecision ?? InAppComparisonDecision : null;
    internal bool IsComparison => ComparisonDecision is AcademicStandaloneReviewDecision.Read or AcademicStandaloneReviewDecision.Hold;
    internal bool IsStandaloneComparison => IsComparison && StandaloneReviewDecision is not null;
}

internal sealed record AcademicLearningCitation(string RecordId, string Quote);

// Learned rules guide future review or relevance decisions. Legacy background entries are readable on upgrade.
internal sealed record AcademicLearnedMemory(string Id, string Topic, string Summary, string Kind,
    AcademicLearningCitation[] Citations, string[] GroupIds, DateTimeOffset UpdatedAtUtc,
    string? ReplacesId = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsJointReviewRule { get; init; }
}

internal sealed record AcademicLearningBatch(long Version, long AuthorizationVersion,
    long CommunityAuthorizationVersion, AcademicLearningSettings Settings,
    IReadOnlyList<AcademicLearningRecord> Records, IReadOnlyList<AcademicLearnedMemory> ExistingMemory)
{
    public string? AccountKey { get; init; }
    public bool IsStandaloneReviewCorpus { get; init; }
    public IReadOnlyList<AcademicLearnedMemory> ExistingPendingProposals { get; init; } = [];
    // Includes processed explicit exclusions and read/hold context, never new queue work.
    public IReadOnlyList<AcademicLearningRecord> PriorFeedback { get; init; } = [];
}

internal sealed record AcademicLearningSnapshot(AcademicLearningSettings Settings,
    IReadOnlyList<AcademicLearnedMemory> Memories, IReadOnlyList<AcademicLearningRecord> RecentRecords,
    int Pending, string? Status, DateTimeOffset? LastLearnedAtUtc)
{
    public string? AccountKey { get; init; }
    public IReadOnlyList<AcademicLearnedMemory> PendingProposals { get; init; } = [];
    public IReadOnlyList<AcademicManualRejectRule> ManualRejectRules { get; init; } = [];
    public bool HasPendingStandaloneReplay { get; init; }
}
