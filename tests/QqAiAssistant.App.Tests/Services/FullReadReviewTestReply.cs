using System.Text.Json;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

internal static class FullReadReviewTestReply
{
    public static bool IsExtraction(AiRequest request) =>
        request.FullReadResponse == FullReadResponseKind.Findings && !request.IsQuoteRepair;

    public static void AssertSameOriginals(IReadOnlyList<AiEvidence> original, IReadOnlyList<AiEvidence> review)
    {
        Assert.Equal(original.Count, review.Count);
        foreach (var (expected, actual) in original.Zip(review))
        {
            Assert.Equal(expected.ReplyToMessageIds.ToArray(), actual.ReplyToMessageIds.ToArray());
            Assert.Equal(expected, actual with { ReplyToMessageIds = expected.ReplyToMessageIds });
        }
    }

    // Existing extraction/arrangement fixtures explicitly accept every draft finding at review.
    // Review behavior itself is covered separately; these requests still count and settle usage.
    public static AiCompletion NoChanges(AiRequest request, AiTokenUsage? usage = null)
    {
        Assert.True(request.IsEvidenceReview);
        return new AiCompletion(JsonSerializer.Serialize(new
        {
            findings = Array.Empty<object>(),
            exclude = Array.Empty<object>(),
            placements = request.ReviewFindings.Select(item => new { key = item.Key, topic = item.Topic }).ToArray()
        }), AiCompletionStatus.Completed, "stop") { Usage = usage };
    }
}
