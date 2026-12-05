using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadWithoutAutomaticReviewTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-05T00:00:00+08:00");
    private static readonly AiTokenUsage Usage = new(500, 35, 535);
    private const string Model = "gpt-6-luna";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LunaWithWrongAndRepeatedQuotesReturnsSupportedFindingsInOneRead(bool streaming)
    {
        var one = Message("one", "下午三点集合。", 1);
        var two = Message("two", "需带学生证。", 2);
        var client = new RecordingClient(request => request.IsEvidenceReview
            ? FullReadReviewTestReply.NoChanges(request, Usage)
            : Reply(
                Finding("下午集合", (one.MessageId, one.VisibleText), (one.MessageId, one.VisibleText),
                    (two.MessageId, "须出示身份证"), (one.MessageId, "下午三点集合。\u000B")),
                Finding("需学生证", (two.MessageId, two.VisibleText)),
                Finding("会后发礼物", (one.MessageId, "会后发礼物")),
                Finding("陌生来源", ("not-a-source-in-this-scope", "未获授权"))));
        var (scope, service) = Create(client, [one, two]);

        var result = streaming
            ? await service.AnswerStreamingAsync(scope.Generation, Model, "总结", null, CancellationToken.None,
                budgetSettings: new AiQuestionBudgetSettings())
            : await service.AnswerAsync(scope.Generation, Model, "总结", budgetSettings: new AiQuestionBudgetSettings());

        Assert.False(Assert.Single(client.Requests).IsQuoteRepair);
        Assert.Equal(2, result.PresentedFindingCount);
        Assert.Equal(535, result.TokenUsage!.TotalTokens);
        Assert.Equal(1, result.UsageReportedRequests);
        Assert.Equal(2, result.SourceEvidence.Count);
        Assert.Contains("下午集合", result.Completion.Answer);
        Assert.Contains("需学生证", result.Completion.Answer);
        Assert.Contains("部分引文", result.Completion.Answer);
        Assert.DoesNotContain("会后发礼物", result.Completion.Answer);
        Assert.DoesNotContain("陌生来源", result.Completion.Answer);
        Assert.Contains("有 2 项缺少可确认的出处或格式无效", result.Notice);

        var review = Assert.IsType<FullReadReviewSnapshot>(result.ReviewSnapshot);
        await review.ReviewAsync();
        var manual = Assert.Single(client.Requests, request => request.IsEvidenceReview);
        Assert.Equal(2, client.Requests.Count);
        Assert.All(manual.ReviewFindings, finding => Assert.Single(finding.Sources));
    }

    [Theory]
    [InlineData("总结")]
    [InlineData("有人通知要带身份证吗？")]
    public async Task AllOmittedFindingsProduceALocalExplanationWithoutASecondCall(string question)
    {
        var source = Message("one", "需带学生证。", 1);
        var client = new RecordingClient(_ => Reply(Finding("需带身份证", (source.MessageId, "需带身份证。"))));
        var (scope, service) = Create(client, [source]);

        var result = await service.AnswerAsync(scope.Generation, Model, question);

        Assert.Single(client.Requests);
        Assert.Equal(0, result.PresentedFindingCount);
        Assert.Contains("缺少可确认的原文依据", result.Completion.Answer);
        Assert.DoesNotContain("需带身份证", result.Completion.Answer);
        Assert.Empty(result.SourceEvidence);
        Assert.Null(result.ReviewSnapshot);
    }

    private static object Finding(string text, params (string MessageId, string Quote)[] sources) => new
    {
        text,
        sources = sources.Select(source => new { message_id = source.MessageId, quote = source.Quote }).ToArray()
    };

    private static AiCompletion Reply(params object[] findings) =>
        new(JsonSerializer.Serialize(new { findings }), AiCompletionStatus.Completed, "stop") { Usage = Usage };

    private static (ActiveQueryScope Scope, FullReadAiService Service) Create(ILocalAiClient client,
        IReadOnlyList<CanonicalMessage> messages)
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group-a"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        return (active, new FullReadAiService(client, new FullReadPlanner(manager, new SyntheticStore(messages))));
    }

    private static CanonicalMessage Message(string id, string text, int minute)
    {
        var at = Start.AddMinutes(minute);
        return new(MessageIdentity.CreateStableNative("group-a", id), "group-a", "合成课程群", "synthetic-student",
            "合成同学", at, at, at, [new MessageElement(0, MessageElementKind.Text, text)]);
    }

    private sealed class SyntheticStore(IReadOnlyList<CanonicalMessage> messages) : IFullScopeMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope, CancellationToken cancellationToken = default) => messages;
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException("Unscoped read.");
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => throw new InvalidOperationException("Use the full scoped read.");
    }

    private sealed class RecordingClient(Func<AiRequest, AiCompletion> complete) : ILocalAiClient
    {
        public List<AiRequest> Requests { get; } = [];
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new(Model)]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(complete(request));
        }
    }
}
