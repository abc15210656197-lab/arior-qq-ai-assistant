using System.Text.Json;
using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed partial class AcademicNoticeExtractor
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 8
    };

    private sealed class Reply
    {
        public required string Source { get; init; }
        public string? Disposition { get; init; }
        public string? DecisionReason { get; init; }
        public string? RejectedRuleId { get; init; }
        public string? ExcludeEvidence { get; init; }
        public required ReplyItem[] Items { get; init; }
        public string[]? LookupTerms { get; init; }
        public JsonElement? Lookup { get; init; }
        public JsonElement? RequestRuleModules { get; init; }
        public JsonElement? Questions { get; init; }
        public JsonElement? Knowledge { get; init; }
        public FragmentReply? Fragment { get; init; }
        public string?[]? ResolvesFragments { get; init; }
    }

    /// <summary>{"quote":"verbatim part of the message","missing":"what is still unknown"}; both optional on the wire.</summary>
    private sealed class FragmentReply
    {
        public string? Quote { get; init; }
        public string? Missing { get; init; }
    }

    /// <summary>{"complete":false,"missing":["date"],"direction":"earlier","terms":["…"],"expand_items":["…"]}; every member is optional.</summary>
    private sealed class LookupReply
    {
        public bool? Complete { get; init; }
        public string?[]? Missing { get; init; }
        public int? WindowMinutes { get; init; }
        public int? MaxMessages { get; init; }
        public string? Direction { get; init; }
        public string?[]? Terms { get; init; }
        public string?[]? ExpandItems { get; init; }
    }

    private static bool ValidDisposition(Reply row) => row.Disposition switch
    {
        null => true, // Existing clients may still return the earlier JSON shape.
        "background" => row.Items.Length == 0,
        "actionable" => row.Items.Length > 0,
        _ => false
    };

    private static void ReadBackgroundEvidence(AcademicExtractionResult result, Reply row, AcademicNotice notice)
    {
        if (row.Disposition == "background" && IsText(row.DecisionReason, 160) &&
            IsText(row.ExcludeEvidence, 1200, multiline: true) &&
            notice.Text.Contains(row.ExcludeEvidence, StringComparison.Ordinal))
            result.BackgroundQuotes[notice.Source.MessageId] = row.ExcludeEvidence;
    }

    private sealed record ReplyItem
    {
        private string? _date;
        private string? _time;
        private string? _endTime;

        public required string Title { get; init; }
        public string? DisplayTitle { get; init; }
        public DisplayTitleSourceReply?[]? DisplayTitleSources { get; init; }
        public required string Kind { get; init; }
        public string? Summary { get; init; }
        public required string Evidence { get; init; }
        public required string Change { get; init; }
        public string? TargetItem { get; init; }
        public string? SameSavedItem { get; init; }
        public string? RequiredAfterDeclineQuote { get; init; }
        public bool SourceOnly { get; init; }
        [JsonIgnore]
        public bool ScheduleCorrection { get; init; }
        public bool ScheduleChangeAffectsPlans { get; init; }
        public bool NeedsReview { get; init; }
        public string? ReviewReason { get; init; }
        public string? Course { get; init; }
        public string? GroupCourse { get; init; }
        public string? Audience { get; init; }
        // Retired relevance marker. Still accepted on the wire so an answer in the earlier shape is not rejected; ignored.
        public JsonElement? Relevance { get; init; }
        public JsonElement? AudienceQuote { get; init; }
        public JsonElement? MemoryQuote { get; init; }
        public JsonElement? RelevanceReason { get; init; }
        public UnrelatedReply? Unrelated { get; init; }
        public LearnedRelevanceReply? LearnedRelevance { get; init; }
        public string? Location { get; init; }
        public string? LocationSource { get; init; }
        public string? LocationQuote { get; init; }
        public string? ConflictingSavedLocation { get; init; }
        public string? Details { get; init; }
        public JsonElement? CardText { get; init; }
        public string? DateRole { get; init; }
        public DateOptionReply?[]? DateOptions { get; init; }
        public string? Date { get => _date; init { _date = value; DateWasLeftBlank = value is null; } }
        internal bool DateWasLeftBlank { get; private set; }
        public string? DateQuote { get; init; }
        public string? Time { get => _time; init { _time = value; TimeWasLeftBlank = value is null; } }
        internal bool TimeWasLeftBlank { get; private set; }
        public string? TimeQuote { get; init; }
        public string? EndTime { get => _endTime; init { _endTime = value; EndTimeWasLeftBlank = value is null; } }
        internal bool EndTimeWasLeftBlank { get; private set; }
        public string? EndTimeQuote { get; init; }
        public string? ScheduleSource { get; init; }
        public string? ScheduleEvidence { get; init; }
        public JsonElement? Registration { get; init; }
    }

    private sealed class DateOptionReply
    {
        public string? Date { get; init; }
        public string? DateQuote { get; init; }
    }

    private sealed class DisplayTitleSourceReply
    {
        public required string Source { get; init; }
        public required string Quote { get; init; }
    }
}
