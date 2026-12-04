using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.LocalAi;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.App.Tests.Services;

public sealed class FullReadArrangementTests
{
    private const string Model = "gpt-6.1-sol";
    private const string LectureDetails = "讲座改到周五 14:30，在南楼 203，只有已报名同学能进场。";
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-12T00:00:00Z");
    private static readonly FullReadFinding[] ExampleFindings =
    [
        new("f000001", "第一条通知", [new("original-a", "原文甲"), new("original-b", "原文乙")]),
        new("f000002", "第二条通知", [new("original-b", "原文乙"), new("original-c", "原文丙")]),
        new("f000003", "第三条通知", [new("original-d", "原文丁")])
    ];

    [Fact]
    public void SameTitleMergesInFirstSeenOrderAndEveryFindingStays()
    {
        var sections = FullReadFindings.NormalizeSections(ExampleFindings,
        [
            new("课程安排 ", ["unknown"]),
            new("课外活动", ["f000002"]),
            new("课程安排", ["f000001", "f000002"]),
            new("其他信息", ["unknown"])
        ]);

        Assert.Collection(sections,
            section =>
            {
                Assert.Equal("课程安排", section.Title);
                Assert.Equal(["f000001"], section.FindingIds);
            },
            section => Assert.Equal(["f000002"], section.FindingIds),
            section =>
            {
                Assert.Equal("其他信息", section.Title);
                Assert.Equal(["f000003"], section.FindingIds);
            });
    }

    [Fact]
    public void OverviewUsesOnlyTheOriginalIdsOfItsReferencedFindingsInOrder()
    {
        const string json = """
            {"sections":[{"title":"通知","finding_ids":["f000001","f000002","f000003"]}],
             "overview":[{"text":"课程通知汇总。","finding_ids":["f000002","f000001"]}]}
            """;
        var result = FullReadFindings.ParseArrangement(json, ExampleFindings, includeOverview: true);
        Assert.Empty(result.DuplicateGroups);
        var item = Assert.Single(result.Overview);
        Assert.Equal("课程通知汇总。 [message_id:original-b] [message_id:original-c] [message_id:original-a]",
            FullReadFindings.RenderOverviewItem(item, ExampleFindings.ToDictionary(finding => finding.Id)));
    }

    [Theory]
    [InlineData("[]", "[]")]
    [InlineData("[{\"text\":\"无出处\",\"finding_ids\":[]}]", "[]")]
    [InlineData("[{\"text\":\"伪造\",\"finding_ids\":[\"f000001\",\"unknown\"]}]", "[]")]
    [InlineData("[{\"text\":\"伪造 [message_id:original-a]\",\"finding_ids\":[\"f000001\"]}]", "[]")]
    [InlineData("[{\"text\":\"伪造 [1]\",\"finding_ids\":[\"f000001\"]}]", "[]")]
    [InlineData("[{\"text\":\"\\uD800\",\"finding_ids\":[\"f000001\"]}]", "[]")]
    [InlineData("[{\"text\":\"有效结论\",\"finding_ids\":[\"f000001\"]}]", "{}")]
    [InlineData("[{\"text\":\"有效结论\",\"finding_ids\":[\"f000001\"]}]", "[{\"primary_id\":\"f000001\",\"duplicate_ids\":[\"missing\"]}]")]
    [InlineData("[{\"text\":\"有效结论\",\"finding_ids\":[\"f000001\"]}]", "[{\"primary_id\":\"f000001\",\"duplicate_ids\":[\"f000001\"]}]")]
    [InlineData("[{\"text\":\"有效结论\",\"finding_ids\":[\"f000001\"]}]", "[{\"primary_id\":\"f000001\",\"duplicate_ids\":[\"f000002\"]},{\"primary_id\":\"f000002\",\"duplicate_ids\":[\"f000003\"]}]")]
    public void InvalidOptionalFieldsRemoveBothOverviewAndGroupsAndKeepMergedSections(string overview, string duplicateGroups)
    {
        var json = $$"""
            {"sections":[{"title":"课程","finding_ids":["f000002"]},{"title":"课程","finding_ids":["f000003","f000001"]}],
             "overview":{{overview}},"duplicate_groups":{{duplicateGroups}}}
            """;
        var result = FullReadFindings.ParseArrangement(json, ExampleFindings, includeOverview: true);
        Assert.Empty(result.Overview);
        Assert.Empty(result.DuplicateGroups);
        Assert.Equal(["f000002", "f000003", "f000001"], Assert.Single(result.Sections).FindingIds);
    }

    [Fact]
    public void ClusteringKeepsStableOrderWithinTopicsAndKeywordsAcrossA256FindingBoundary()
    {
        var findings = Enumerable.Range(0, 258).Select(index => new FullReadFinding($"f{index:D6}",
            index % 2 == 0 ? "微积分安排" : "交响乐排练", [new("source", "原文")])).ToArray();
        FullReadFindingSection[] hints = [new("课程", [findings[1].Id, findings[257].Id])];
        var ordered = FullReadFindings.ClusterForArrangement(findings, hints, new Dictionary<string, AiEvidence>()).ToArray();

        AssertCluster(findings.Where((_, index) => index % 2 == 0).ToArray());
        AssertCluster(findings.Where((_, index) => index is > 1 and < 257 && index % 2 != 0).ToArray());
        AssertCluster([findings[1], findings[257]]);
        Assert.Equal(findings.Select(finding => finding.Id).Order(), ordered.Select(finding => finding.Id).Order());

        void AssertCluster(FullReadFinding[] expected)
        {
            var start = Array.IndexOf(ordered, expected[0]);
            Assert.True(start >= 0);
            Assert.Equal(expected, ordered.Skip(start).Take(expected.Length));
        }
    }

    [Fact]
    public void ClusteringUsesGroupMetadataWhenFindingsHaveNoTopicHint()
    {
        FullReadFinding[] findings =
        [
            new("f1", "数学考试", [new("a", "原文甲")]),
            new("f2", "物理课程", [new("b", "原文乙")]),
            new("f3", "复习指南", [new("c", "原文丙")]),
            new("f4", "补充资料", [new("d", "原文丁")])
        ];
        var sources = new Dictionary<string, AiEvidence>
        {
            ["a"] = Source("a", "群甲"),
            ["b"] = Source("b", "群乙"),
            ["c"] = Source("c", "群甲"),
            ["d"] = Source("d", "群乙")
        };

        var ordered = FullReadFindings.ClusterForArrangement(findings, [], sources);

        Assert.Equal(["f1", "f3", "f2", "f4"], ordered.Select(finding => finding.Id));

        static AiEvidence Source(string id, string group) => new(id, "逐字原话", Metadata: new(group, "发布者", Start, []));
    }

    [Theory]
    [InlineData(false, 12, "valid", 0, false)]
    [InlineData(true, 11, "valid", 1, false)]
    [InlineData(true, 12, "valid", 1, true)]
    [InlineData(true, 12, "bad-id", 1, false)]
    [InlineData(true, 12, "length", 1, false)]
    public async Task EligibleServiceAnswerUsesTheExistingArrangementCallAndSilentlyFallsBack(
        bool multiBatch, int findingCount, string reply, int arrangementCount, bool expectDraft)
    {
        var manager = new ActiveQueryScopeManager();
        var proposal = manager.Propose(new QueryScope(["group"], Start, Start.AddDays(1)));
        var active = manager.Apply(proposal, manager.Confirm(proposal));
        var messages = Enumerable.Range(0, findingCount).Select(index =>
        {
            var at = Start.AddSeconds(index);
            return new CanonicalMessage(MessageIdentity.CreateStableNative("group", index.ToString()), "group", "测试群",
                "sender", "测试同学", at, at, at,
                [new MessageElement(0, MessageElementKind.Text, (index == 0 ? LectureDetails : "逐字原话") + new string('a', 3_500))]);
        }).ToArray();
        var planner = new FullReadPlanner(manager, new Store(messages), multiBatch ? 42_000 : 760_000,
            timeProvider: new FixedTestClock(Start.AddDays(2)));
        var client = new ArrangementClient(reply);
        var service = new FullReadAiService(client, planner);
        var prepared = await service.PrepareAsync(active.Generation, Model, "总结", reasoningEffort: "high");
        Assert.Equal(multiBatch, prepared.Plan.Batches.Count > 1);
        var plannedOriginals = prepared.Plan.Batches.SelectMany(batch => batch.Evidence)
            .Where(evidence => !evidence.IsReadOnlyOverlapContext);
        Assert.Equal(messages.Select(message => message.VisibleText), plannedOriginals.Select(evidence => evidence.Text));

        var result = await service.ExecutePreparedAsync(prepared);

        Assert.Equal(prepared.Plan.Batches.Count, result.OriginalReadParts);
        Assert.Equal(findingCount, result.FindingCount);
        Assert.Equal(findingCount, result.ProcessedMessages);
        Assert.Equal(result.OriginalReadParts + arrangementCount, result.RequestCount);
        Assert.Equal(arrangementCount, client.Arrangements.Count);
        Assert.All(client.Arrangements, request =>
        {
            Assert.Equal("low", request.ReasoningEffort);
            Assert.Equal(findingCount >= 12, request.IncludeFullReadOverview);
            var codexPrompt = CodexCliAiClient.Prepare(request).Prompt;
            Assert.Equal(findingCount >= 12, codexPrompt.Contains("每个实质主题写清具体发生了什么", StringComparison.Ordinal));
            if (request.IncludeFullReadOverview) Assert.Contains("用户明确要求简短", codexPrompt);
            Assert.Contains("14:30", codexPrompt);
            using var detailedFinding = JsonDocument.Parse(request.Evidence[0].Text);
            Assert.Equal(LectureDetails, detailedFinding.RootElement.GetProperty("text").GetString());
            var captured = AiRequestPolicy.ValidateAndCapture(request, _ => true, code => new LocalAiException(code, code));
            var spec = StructuredOutputPolicy.SpecFor(captured);
            Assert.NotNull(spec);
            Assert.Equal(findingCount >= 12, spec.ParseSchemaElement().GetProperty("properties").TryGetProperty("overview", out _));
        });
        Assert.Equal(expectDraft, result.AnswerDraft is not null);
        Assert.Equal(expectDraft, result.Completion.Answer.Contains("综合总览", StringComparison.Ordinal));
        Assert.Contains(LectureDetails, result.Completion.Answer);
        Assert.All(messages, message => Assert.Contains("[message_id:" + message.MessageId + "]", result.Completion.Answer));
        if (expectDraft)
        {
            Assert.Equal(findingCount, result.AnswerDraft!.Findings.Count);
            Assert.Equal(LectureDetails, Assert.Single(result.AnswerDraft.Overview).Text);
            Assert.Equal(LectureDetails, Assert.Single(result.AnswerDraft.Findings[0].Sources).Quote);
            Assert.All(result.AnswerDraft.Findings.Skip(1), finding => Assert.Equal("逐字原话", Assert.Single(finding.Sources).Quote));
            Assert.Single(result.AnswerDraft.DuplicateGroups);
        }
    }

    [Fact]
    public void RegularChatDoesNotReceiveFullReadSummaryInstructions()
    {
        var prompt = CodexCliAiClient.Prepare(new AiRequest(Model, "总结", [])).Prompt;

        Assert.DoesNotContain("让发现正文保留", prompt);
        Assert.DoesNotContain("每个实质主题写清具体发生了什么", prompt);
    }

    private sealed class Store(IReadOnlyList<CanonicalMessage> messages) : IMessageQueryStore
    {
        public IReadOnlyList<CanonicalMessage> SnapshotMessages() => throw new InvalidOperationException();
        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope) => messages;
    }

    private sealed class ArrangementClient(string reply) : ILocalAiClient
    {
        public List<AiRequest> Arrangements { get; } = [];

        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new(Model)]);

        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        {
            if (request.FullReadResponse == FullReadResponseKind.Arrangement)
            {
                Arrangements.Add(request);
                if (reply == "length")
                    return Task.FromResult(new AiCompletion(string.Empty, AiCompletionStatus.Incomplete, "length"));
                var ids = request.Evidence.Select(evidence =>
                {
                    using var document = JsonDocument.Parse(evidence.Text);
                    return document.RootElement.GetProperty("finding_id").GetString()!;
                }).ToArray();
                var sections = new[] { new { title = "课程", finding_ids = ids } };
                if (!request.IncludeFullReadOverview) return Complete(new { sections });
                return Complete(new
                {
                    sections,
                    overview = new[] { new { text = LectureDetails, finding_ids = reply == "bad-id" ? ["f999999"] : ids[..1] } },
                    duplicate_groups = new[] { new { primary_id = ids[1], duplicate_ids = new[] { ids[2] } } }
                });
            }
            Assert.Equal(FullReadResponseKind.Findings, request.FullReadResponse);
            Assert.Contains("让发现正文保留", CodexCliAiClient.Prepare(request).Prompt);
            return Complete(new
            {
                findings = request.Evidence.Where(evidence => !evidence.IsReadOnlyOverlapContext).Select(evidence =>
                {
                    var hasDetails = evidence.Text.Contains(LectureDetails, StringComparison.Ordinal);
                    return new
                    {
                        text = hasDetails ? LectureDetails : "这是一条课程通知",
                        sources = new[] { new { message_id = evidence.MessageId, quote = hasDetails ? LectureDetails : "逐字原话" } }
                    };
                }),
                sections = Array.Empty<object>()
            });
        }

        private static Task<AiCompletion> Complete(object reply) =>
            Task.FromResult(new AiCompletion(JsonSerializer.Serialize(reply), AiCompletionStatus.Completed, "stop"));
    }
}
