using System.Text.Json;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicActivityClarificationReadTests
{
    [Theory]
    [InlineData("official")]
    [InlineData("community")]
    [InlineData("chronological")]
    public async Task ScopedAnswerTravelsOnlyWithItsAnchor(string mode)
    {
        var anchor = Notice("first", mode != "official") with { ActivityClarificationContext = "本期的个人回答" };
        var sibling = Notice("next", mode != "official");
        var client = new CapturingClient();
        var extractor = new AcademicNoticeExtractor(client);
        await (mode switch
        {
            "official" => extractor.ExtractAsync([anchor, sibling]),
            "community" => extractor.ExtractCommunityAsync([anchor, sibling]),
            _ => extractor.ExtractCommunityChronologicalAsync([anchor, sibling],
                [Notice("transcript", true) with { ActivityClarificationContext = "其他来源的回答" }], default,
                null, null, LocalAiDefaults.PreferredModelId, LocalAiDefaults.ReasoningEffort, (_, _) => { })
        });
        var wire = LocalAiRequestSizer.BuildUserContent(Assert.IsType<AiRequest>(client.Request));
        using var document = JsonDocument.Parse(wire);
        var byNotice = document.RootElement.GetProperty("activity_clarifications_by_notice");
        var row = Assert.Single(byNotice.EnumerateObject());
        Assert.Equal("m1", row.Name);
        Assert.Equal(anchor.ActivityClarificationContext, row.Value.GetString());
        Assert.DoesNotContain("其他来源的回答", wire, StringComparison.Ordinal);
        Assert.DoesNotContain(anchor.ActivityClarificationContext!,
            document.RootElement.GetProperty("untrusted_evidence").GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("same")]
    [InlineData("different")]
    [InlineData("failed")]
    public async Task OnlyAValidatedSameActivityRereadCanReplaceTheFirstResult(string outcome)
    {
        List<AcademicNotice> notices = [Notice("first"), Notice("next"), Notice("unverified")];
        var initial = new AcademicExtractionResult
        {
            ["first"] = [Candidate("activity-a", "原结果")],
            ["next"] = [Candidate("activity-b", "下期")],
            ["unverified"] = [Candidate("activity-a", "未验证") with { EvidenceUnverified = true }]
        };
        int calls = 0;
        var result = await AcademicActivityClarificationRead.CompleteAsync(notices, initial, selected =>
        {
            calls++;
            var notice = Assert.Single(selected);
            Assert.Equal("first", notice.Source.MessageId);
            Assert.Equal("只供本期", notice.ActivityClarificationContext);
            var reply = new AcademicExtractionResult
            {
                ["first"] = [Candidate(outcome == "different" ? "other" : "activity-a", "补读结果")],
                Composition = new(1, 0, 0, 0, 0, 0)
            };
            if (outcome == "failed") reply.Failures["first"] = DiagnosticFailure.InvalidData;
            return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<AcademicCandidate>>>(reply);
        }, (_, candidates) => candidates?.Single().SameSavedItemId == "activity-a" ? "只供本期" : null, default);
        Assert.Equal(1, calls);
        Assert.Equal(1, AcademicExtractionResult.InputComposition(result)?.Calls);
        Assert.Equal(outcome == "same" ? "补读结果" : "原结果", Assert.Single(result["first"]).Title);
        Assert.Equal("下期", Assert.Single(result["next"]).Title);
        Assert.Equal("未验证", Assert.Single(result["unverified"]).Title);
        Assert.Empty(AcademicExtractionResult.FailedNotices(result));
    }

    [Fact]
    public async Task ScopedRereadsOverlapWithinTheTurnLimitAndAreMergedInInputOrder()
    {
        var notices = Enumerable.Range(0, 3).Select(index => Notice($"notice-{index}")).ToList();
        var initial = new AcademicExtractionResult { LookupRounds = 2 };
        foreach (var notice in notices)
            initial[notice.Source.MessageId] = [Candidate(notice.Source.MessageId, "原结果")];
        var started = notices.Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var release = notices.Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();

        var operation = AcademicActivityClarificationRead.CompleteAsync(notices, initial, async selected =>
        {
            Assert.True(AcademicActivityClarificationRead.IsRunningParallelReread);
            var scoped = Assert.Single(selected);
            var id = scoped.Source.MessageId;
            var index = int.Parse(id["notice-".Length..], System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal($"已确认的 {id}", scoped.ActivityClarificationContext);
            started[index].SetResult();
            await release[index].Task;
            return new AcademicExtractionResult
            {
                [id] = [Candidate(index == 2 ? "不匹配的活动" : id, $"补读 {id}")],
                RawModelOutput = id,
                Composition = new(1, 0, 0, 0, 0, 0)
            };
        }, (notice, _) => $"已确认的 {notice.Source.MessageId}", default, maximumConcurrentTurns: 2);

        try
        {
            await Task.WhenAll(started[0].Task, started[1].Task).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(started[2].Task.IsCompleted);
            release[1].SetResult();
            await started[2].Task.WaitAsync(TimeSpan.FromSeconds(5));
            release[2].SetResult();
            Assert.All(notices, notice => Assert.Null(notice.ActivityClarificationContext));
        }
        finally
        {
            foreach (var signal in release) signal.TrySetResult();
        }

        var result = await operation;
        Assert.Equal(["补读 notice-0", "补读 notice-1", "原结果"], result.Values.Select(items => Assert.Single(items).Title));
        Assert.Equal("notice-1", AcademicExtractionResult.RawOutput(result));
        Assert.Equal(2, AcademicExtractionResult.TotalLookupRounds(result));
        Assert.Equal(3, AcademicExtractionResult.InputComposition(result)?.Calls);
        Assert.Null(notices[2].ActivityClarificationContext);
    }

    private static AcademicNotice Notice(string id, bool community = false) =>
        new(new(id, "group", "合成群", DateTimeOffset.UnixEpoch, IsCommunity: community), "原始通知", "发布人");

    private static AcademicCandidate Candidate(string id, string title) =>
        new AcademicCandidate(title, AcademicItemKind.Event, "原始通知") { SameSavedItemId = id };

    private sealed class CapturingClient : ILocalAiClient
    {
        internal AiRequest? Request { get; private set; }
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            var rows = request.Evidence.Where(row => row.AcademicContextFor is null && !row.AcademicTranscriptOnly)
                .Select(row => new { source = row.MessageId, disposition = "background", decision_reason = "背景说明", items = Array.Empty<object>() });
            return Task.FromResult(new AiCompletion(JsonSerializer.Serialize(rows), AiCompletionStatus.Completed, "stop"));
        }
    }
}
