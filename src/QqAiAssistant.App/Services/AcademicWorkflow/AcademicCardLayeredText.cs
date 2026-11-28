using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace QqAiAssistant.App.Services.AcademicWorkflow;

public sealed record AcademicCardKeyDate(string Label, DateOnly Date, AcademicScheduleEvidence Evidence);

public sealed record AcademicCardLayeredText(
    string? Headline, ImmutableArray<string> KeyPoints, ImmutableArray<AcademicCardKeyDate> KeyDates)
{
    public bool Equals(AcademicCardLayeredText? other) => other is not null &&
        Headline == other.Headline && KeyPoints.AsSpan().SequenceEqual(other.KeyPoints.AsSpan()) &&
        KeyDates.AsSpan().SequenceEqual(other.KeyDates.AsSpan());

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Headline);
        foreach (var point in KeyPoints.AsSpan()) hash.Add(point);
        foreach (var date in KeyDates.AsSpan()) hash.Add(date);
        return hash.ToHashCode();
    }
}

public sealed partial record AcademicCandidate
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AcademicCardLayeredText? LayeredText { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalDetails { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AcademicScheduleEvidence? LayeredTextEvidence { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ChangeDescription { get; init; }

    [JsonIgnore]
    internal bool HasLayeredModelOutput => LayeredText is not null || OriginalDetails is not null || ChangeDescription is not null;
}

public sealed partial record AcademicRevision
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ChangeDescription { get; init; }
}

internal sealed record AcademicLayeredReply(
    [property: JsonPropertyName("headline")] string? Headline,
    [property: JsonPropertyName("key_points")] string?[]? KeyPoints,
    [property: JsonPropertyName("key_dates")] AcademicKeyDateReply?[]? KeyDates,
    [property: JsonPropertyName("change")] string? Change);

internal sealed record AcademicKeyDateReply(
    [property: JsonPropertyName("label")] string? Label,
    [property: JsonPropertyName("date")] string? Date,
    [property: JsonPropertyName("quote")] string? Quote,
    [property: JsonPropertyName("source_message_id")] string? SourceMessageId = null);
