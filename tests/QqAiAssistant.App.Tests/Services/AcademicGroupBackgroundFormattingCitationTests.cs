using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicGroupBackgroundFormattingCitationTests
{
    private static readonly DateTimeOffset Sent = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private const string Original = "活动地点：科学楼\n报告厅。";
    private const string Reply = """
        [{"topic":"用途","summary":"本群发布活动地点","kind":"context",
          "citations":[{"record_id":"r1","quote":"活动地点:科学楼报告厅。"}],"replaces":null}]
        """;

    [Theory]
    [InlineData("read")]
    [InlineData("synthesize")]
    [InlineData("incremental")]
    public async Task EveryGroupMemoryStageSavesTheOriginalFormattingWithoutCorrectiveModelRequest(string stage)
    {
        var client = new FixedClient();
        var reader = new AcademicGroupBackgroundReader(client, "gpt-6.1-sol", "low");
        var input = new AcademicGroupBackgroundBatch("更新活动地点", [], [new("original", Original, Sent)], 1);
        var previous = new AcademicGroupBackground("g1", "活动群", "各队在群里交流。 [message_id:old]", [],
            [new("old", "各队在群里交流。", Sent.AddDays(-1))], 1, 1, Sent.AddDays(-1), Sent.AddDays(-1), Sent.AddDays(-1), true);

        var result = stage switch
        {
            "read" => await reader.ReadBatchAsync("g1", [new(new("original", "g1", "活动群", Sent), Original)], null),
            "synthesize" => await reader.SynthesizeAsync("g1", "活动群", [input], null),
            _ => await reader.SynthesizeIncrementalAsync("g1", "活动群", previous, [input], null)
        };

        Assert.Equal(1, client.Calls);
        Assert.Contains("本群发布活动地点", result.Summary, StringComparison.Ordinal);
        Assert.Equal(Original, Assert.Single(result.Citations, citation => citation.MessageId == "original").Quote);
    }

    private sealed class FixedClient : ILocalAiClient
    {
        internal int Calls { get; private set; }

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new AiCompletion(Reply, AiCompletionStatus.Completed, "stop"));
        }
    }
}
