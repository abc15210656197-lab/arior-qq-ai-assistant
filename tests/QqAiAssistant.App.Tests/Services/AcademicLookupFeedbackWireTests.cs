using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicLookupFeedbackWireTests
{
    [Theory]
    [InlineData("official", false)]
    [InlineData("community", false)]
    [InlineData("chronological", false)]
    [InlineData("official", true)]
    [InlineData("community", true)]
    [InlineData("chronological", true)]
    public async Task OnlyAnAttemptedLookupAddsMetadataOutsideTheSourceText(string mode, bool attempted)
    {
        const string status = "所选范围没有新增消息。";
        var notice = new AcademicNotice(new("message", "group", "合成群", DateTimeOffset.UnixEpoch,
            IsCommunity: mode != "official"), "原始通知", "发布人") { LookupStatus = attempted ? status : null };
        var client = new CapturingClient();
        var extractor = new AcademicNoticeExtractor(client);
        await (mode switch
        {
            "official" => extractor.ExtractAsync([notice]),
            "community" => extractor.ExtractCommunityAsync([notice]),
            _ => extractor.ExtractCommunityChronologicalAsync([notice], [], default, null, null,
                LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort, (_, _) => { })
        });
        using var wire = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(Assert.IsType<AiRequest>(client.Request)));
        var row = Assert.Single(wire.RootElement.GetProperty("untrusted_evidence").EnumerateArray());
        var alias = row.GetProperty("message_id").GetString()!;
        Assert.Equal(attempted, wire.RootElement.TryGetProperty("lookup_status", out var feedback));
        if (attempted) Assert.Equal(status, feedback.GetProperty(alias).GetString());
        Assert.Equal(notice.Text, row.GetProperty("text").GetString());
        Assert.DoesNotContain(status, row.GetRawText());
    }

    [Theory]
    [InlineData("official")]
    [InlineData("community")]
    [InlineData("chronological")]
    public async Task LookupFeedbackCountsActualWireRowsBeyondTheOldEightMessageLimit(string mode)
    {
        var chronological = mode == "chronological";
        var community = mode != "official";
        var notices = Enumerable.Range(1, 10).Select(index => new AcademicNotice(
            new($"lookup-{index}", chronological ? "group" : "related", chronological ? "合成群" : "已授权相关群",
                DateTimeOffset.UnixEpoch.AddMinutes(index), IsCommunity: community), $"补查原文 {index}")
            { IsExcerpt = index == 1 }).ToArray();
        var notice = new AcademicNotice(new("message", "group", "合成群", DateTimeOffset.UnixEpoch,
            IsCommunity: community), "原始通知", Context: chronological ? notices : null,
            RelatedContext: chronological ? null : notices) { LookupStatus = "查得十条记录。" };
        var client = new CapturingClient();
        var extractor = new AcademicNoticeExtractor(client);
        // The chronological builder deliberately receives a transcript with one omitted row, as can happen at the input boundary.
        await (mode switch
        {
            "official" => extractor.ExtractAsync([notice]),
            "community" => extractor.ExtractCommunityAsync([notice]),
            _ => extractor.ExtractCommunityChronologicalAsync([notice], notices[..^1], default, null, null,
                LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort, (_, _) => { })
        });
        var request = Assert.IsType<AiRequest>(client.Request);
        var delivered = chronological ? 9 : 10;
        Assert.Equal(delivered + 1, request.Evidence.Count);
        Assert.All(request.Evidence.Skip(1), row => Assert.Equal(!chronological, row.AcademicBackgroundOnly));
        using var wire = JsonDocument.Parse(LocalAiRequestSizer.BuildUserContent(request));
        var feedback = wire.RootElement.GetProperty("lookup_status").GetProperty("m1").GetString();
        Assert.Contains($"实际随附 {delivered}/10 条", feedback, StringComparison.Ordinal);
        Assert.Contains("其中 1 条为节选", feedback, StringComparison.Ordinal);
        Assert.Equal("原始通知", request.Evidence[0].Text);
    }

    private sealed class CapturingClient : ILocalAiClient
    {
        internal AiRequest? Request { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new AiCompletion(
                """[{"source":"m1","disposition":"background","decision_reason":"仅背景","items":[]}]""",
                AiCompletionStatus.Completed, "stop"));
        }
    }
}
