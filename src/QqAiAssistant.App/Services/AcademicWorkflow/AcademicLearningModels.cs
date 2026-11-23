using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

internal enum AcademicLearningInterval { OfficialSummary, CommunitySummary, ReviewLearning, OfficialQuietWindow, OfficialQuietMaxAge }

internal sealed record AcademicManualRejectRule(string Id, string Text, DateTimeOffset CreatedAtUtc);

internal sealed record AcademicLearningSettings(bool Enabled = true, bool LearnFromSummaries = true,
    bool LearnFromFeedback = true, bool UseLearnedMemory = true, string ModelId = "gpt-6-astra",
    string ReasoningEffort = "high")
{
    // Each batch also sends the organizing instructions, the background and the saved items, so a longer wait groups
    // a trickle of messages into fewer, fuller batches. Before revision 1 the defaults were 3 and 10 minutes.
    internal const int DefaultOfficialGroupQuietWindowMinutes = 15;
    internal const int MaximumOfficialGroupQuietWindowMinutes = 60;
    internal const int DefaultOfficialGroupMaxAgeMinutes = 20;
    internal const int MinimumOfficialGroupMaxAgeMinutes = 1;
    internal const int MaximumOfficialGroupMaxAgeMinutes = 60;

    public int OfficialSummaryDelayMinutes { get; init; }
    public int OfficialGroupQuietWindowMinutes { get; init; } = DefaultOfficialGroupQuietWindowMinutes;
    public int OfficialGroupMaxAgeMinutes { get; init; } = DefaultOfficialGroupMaxAgeMinutes;
    public int CommunitySummaryIntervalMinutes { get; init; } = 180;
    public int LearningIntervalMinutes { get; init; }
    public string SummaryModelId { get; init; } = LocalAiDefaults.PreferredModelId;
    public string SummaryReasoningEffort { get; init; } = LocalAiDefaults.ReasoningEffort;
    public bool AutoApplyLearnedRules { get; init; } = true;
    /// <summary>Choices from the alignment review, shown under 高级选项; missing in an older state means the defaults.</summary>
    public AcademicAdvancedOptions Advanced { get; init; } = AcademicAdvancedOptions.Default;
    /// <summary>
    /// The earlier default waits (3 and 10 minutes) moved to the current ones; any other value the user chose stays.
    /// The store applies this once, to settings saved before the defaults changed.
    /// </summary>
    internal AcademicLearningSettings WithCurrentDefaultWaits() => this with
    {
        OfficialGroupQuietWindowMinutes = OfficialGroupQuietWindowMinutes == 3 ? DefaultOfficialGroupQuietWindowMinutes : OfficialGroupQuietWindowMinutes,
        OfficialGroupMaxAgeMinutes = OfficialGroupMaxAgeMinutes == 10 ? DefaultOfficialGroupMaxAgeMinutes : OfficialGroupMaxAgeMinutes
    };

    internal AcademicLearningSettings WithInterval(AcademicLearningInterval interval, int minutes) => interval switch
    {
        AcademicLearningInterval.OfficialSummary => this with { OfficialSummaryDelayMinutes = minutes },
        AcademicLearningInterval.OfficialQuietWindow => this with { OfficialGroupQuietWindowMinutes = minutes },
        AcademicLearningInterval.OfficialQuietMaxAge => this with { OfficialGroupMaxAgeMinutes = minutes },
        AcademicLearningInterval.CommunitySummary => this with { CommunitySummaryIntervalMinutes = minutes },
        AcademicLearningInterval.ReviewLearning => this with { LearningIntervalMinutes = minutes },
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
