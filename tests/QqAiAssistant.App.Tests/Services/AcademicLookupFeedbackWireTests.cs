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
