using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Search.Authorization;
using System.Text.Json.Nodes;

namespace QqAiAssistant.App.Tests.Services;

public sealed class ChatHistoryCodecTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 23, 0, 0, 0, TimeSpan.Zero);
    internal static ChatHistoryTurn Turn(string account = "10001", int number = 0) => new(Guid.NewGuid().ToString("N"),
        $"合成问题{number}", $"合成回答{number}", "合成出处", "归档可能不完整", "synthetic-model", [],
        ChatHistoryScope.Capture(account, new QueryScope(["synthetic-group"], Start, Start.AddDays(1))),
        Start.AddSeconds(number), Start.AddSeconds(number + 1), TimeSpan.FromSeconds(1).Ticks,
        new AiTokenUsage(10, 5, 15), 1, 1, ChatHistoryTurnStatus.Completed);

    [Fact]
    public void CompletedTurnRoundTripPreservesQuestionAnswerScopeTokenTimeAndSources()
    {
        var turn = Turn();
        var read = ChatHistoryCodec.Decode(ChatHistoryCodec.Encode(turn, "10001"), "10001");
        Assert.Equal(turn.Question, read.Question); Assert.Equal(turn.Answer, read.Answer);
        Assert.Equal(turn.CompletedAtUtc, read.CompletedAtUtc); Assert.Equal(turn.ElapsedTicks, read.ElapsedTicks);
        Assert.Equal(turn.TokenUsage, read.TokenUsage); Assert.Equal(turn.Citations, read.Citations);
        Assert.True(turn.Scope!.ToQueryScope().HasSameCoverage(read.Scope!.ToQueryScope()));
    }

    [Fact]
    public void CrossAccountAndInvalidTokenUsageAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => ChatHistoryCodec.Encode(Turn("20002"), "10001"));
        Assert.Throws<InvalidDataException>(() => ChatHistoryCodec.Encode(Turn() with { TokenUsage = new(10, 5, 16) }, "10001"));
        Assert.Throws<InvalidDataException>(() => ChatHistoryCodec.Encode(Turn() with { CompletedAtUtc = null }, "10001"));
    }

    [Fact]
    public void PendingQuestionHasNoAnswerAndMalformedOrOversizedHistoryDoesNotSilentlyLoad()
    {
        var pending = Turn() with { Answer = string.Empty, CompletedAtUtc = null, Status = ChatHistoryTurnStatus.Pending };
        Assert.Equal(ChatHistoryTurnStatus.Pending, ChatHistoryCodec.Decode(ChatHistoryCodec.Encode(pending, "10001"), "10001").Status);
        Assert.ThrowsAny<Exception>(() => ChatHistoryCodec.Decode("{\"unexpected\":true}", "10001"));
        Assert.Throws<InvalidDataException>(() => ChatHistoryCodec.Encode(Turn() with { Answer = new string('x', 4 * 1024 * 1024) }, "10001"));
    }

    [Fact]
    public void Cache_usage_round_trips_and_legacy_history_without_cache_fields_still_loads()
    {
        var cached = Turn() with
        {
            TokenUsage = new AiTokenUsage(10, 5, 15) { CachedInputTokens = 7, CachedInputReportedRequests = 1 }
        };
        Assert.Equal(cached.TokenUsage, ChatHistoryCodec.Decode(ChatHistoryCodec.Encode(cached, "10001"), "10001").TokenUsage);
        var legacy = JsonNode.Parse(ChatHistoryCodec.Encode(Turn(), "10001"))!;
        var usage = legacy["turn"]!["tokenUsage"]!.AsObject();
        usage.Remove("cachedInputTokens");
        usage.Remove("cachedInputReportedRequests");
        var restored = ChatHistoryCodec.Decode(legacy.ToJsonString(), "10001");
        Assert.Null(restored.TokenUsage!.CachedInputTokens);
        Assert.Equal(0, restored.TokenUsage.CachedInputReportedRequests);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(11, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 2)]
    public void Inconsistent_cache_usage_is_rejected(long cached, int requests)
    {
        var turn = Turn() with
        {
            TokenUsage = new AiTokenUsage(10, 5, 15) { CachedInputTokens = cached, CachedInputReportedRequests = requests }
        };
        Assert.Throws<InvalidDataException>(() => ChatHistoryCodec.Encode(turn, "10001"));
    }
}
