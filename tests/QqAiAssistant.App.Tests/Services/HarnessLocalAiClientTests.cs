using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Only synthetic evidence, a fake native engine and a local metered provider gateway.</summary>
public sealed partial class HarnessLocalAiClientTests
{
    private const string Model = QwenAiDefaults.ModelId;
    private const string Dummy = "synthetic-harness-question-token";
    private static AiRequest Request(string question = "问题") => new(Model, question, [new("original-source-with-long-identity-001", "中文原文\\path\n完整原文😀")]);

    [Fact]
    public async Task PendingFailedAndCancelledModelRefreshesKeepTheLastSuccessfulAllowlist()
    {
        await using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        var badModels = new TaskCompletionSource<IReadOnlyList<AiModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var client = fixture.CreateClient("qwen", readModels: token => Interlocked.Increment(ref attempts) switch
        {
            1 => Task.FromResult<IReadOnlyList<AiModel>>([new(Model)]),
            2 => badModels.Task,
            3 => new TaskCompletionSource<IReadOnlyList<AiModel>>().Task.WaitAsync(token),
            _ => Task.FromResult<IReadOnlyList<AiModel>>([new(QwenAiDefaults.FlashModelId)])
        });
        await client.GetModelsAsync();
        var failingRefresh = client.GetModelsAsync();
        try
        {
            await using var question = await client.BeginQuestionAsync(new(fixture.Scope, Model));
        }
        finally
        {
            badModels.SetResult([new(Model), new(Model)]);
        }
        Assert.Equal("invalid_models", (await Assert.ThrowsAsync<LocalAiException>(() => failingRefresh)).Code);

        var cancelledRefresh = client.GetModelsAsync(cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledRefresh);
        await using (await client.BeginQuestionAsync(new(fixture.Scope, Model))) { }

        await client.GetModelsAsync();
        var rejected = await Assert.ThrowsAsync<LocalAiException>(() => client.BeginQuestionAsync(new(fixture.Scope, Model)));
        Assert.Equal("model_not_listed", rejected.Code);
        await using var updated = await client.BeginQuestionAsync(new(fixture.Scope, QwenAiDefaults.FlashModelId));
    }

    [Theory]
    [InlineData("gpt-6.2-sol", true)]
    [InlineData("gpt-6.2-astra", true)]
    [InlineData("gpt-6.1-terra", true)]
    [InlineData("gpt-6.2-unverified", false)]
    public async Task DefaultCodexVisionAllowsOnlyVerifiedModelIds(string model, bool expected)
    {
        await using var fixture = new Fixture();
        var client = fixture.CreateClient("codex");
        Assert.Equal(expected, client.SupportsImages(model));
    }

    [Fact]
    public async Task AcademicScheduleReviewKeepsTheSameEvidenceIdsAsTheClaims()
    {
        await using var fixture = new Fixture();
        await using var question = await fixture.Begin();
        var request = new AiRequest(Model, AcademicNoticeExtractor.ReviewQuestion(AcademicAdvancedOptions.Default) +
            """[{"id":"r1","source":"m1"}]""",
            [
                new("m1", "请于周五前提交实验报告。", "通知 · 2026-11-23"),
                new("m2", "附件正文列出提交时间。") { AcademicContextFor = "m1" }
            ]) { IsAcademicExtraction = true, IsAcademicScheduleReview = true };

        var completion = await question.CompleteAsync(request);

        Assert.Equal(AiCompletionStatus.Completed, completion.Status);
        var instructions = Assert.Single(fixture.Host.Instructions);
        Assert.Equal(LocalAiRequestSizer.BuildMessages(request)[0].content, instructions);
        Assert.DoesNotContain("request_rule_modules", instructions, StringComparison.Ordinal);
        Assert.DoesNotContain("[message_id:", instructions, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(Assert.Single(fixture.Host.Texts));
        var body = document.RootElement;
        Assert.Equal(request.Question, body.GetProperty("question").GetString());
        var evidence = body.GetProperty("current_authorized_material").GetProperty("untrusted_evidence");
        Assert.Equal("m1", evidence[0].GetProperty("message_id").GetString());
        Assert.Equal(request.Evidence[0].Text, evidence[0].GetProperty("text").GetString());
        Assert.Equal("m1", evidence[1].GetProperty("notice_message_id").GetString());
        Assert.Equal(request.Evidence[1].Text, evidence[1].GetProperty("text").GetString());
    }

    [Fact]
    public async Task CatalogFacadeNeverFallsBackToLegacyCompletionAndModelsMustFirstBeListed()
    {
        await using var fixture = new Fixture();
        var error = await Assert.ThrowsAsync<LocalAiException>(() => fixture.Client.CompleteAsync(Request()));
        Assert.Equal("harness_question_required", error.Code);
        error = await Assert.ThrowsAsync<LocalAiException>(() => fixture.Client.CompleteStreamingAsync(Request()));
        Assert.Equal("harness_question_required", error.Code);
        error = await Assert.ThrowsAsync<LocalAiException>(() => fixture.Client.BeginQuestionAsync(new(fixture.Scope, Model)));
        Assert.Equal("model_not_listed", error.Code);
        Assert.Equal(0, fixture.Catalog.Completions);
        Assert.Empty(fixture.Host.Configurations);
    }

    [Fact]
    public async Task UnscopedRouteUsesItsLifetimeAndOnlyTheRouterWithNoArchiveOrWebReadTools()
    {
        await using var fixture = new Fixture { Active = false };
        await fixture.Client.GetModelsAsync();
        using var lifetime = new CancellationTokenSource();
        var options = new HarnessQuestionOptions(Guid.NewGuid(), Model) { ExplicitInputIds = new HashSet<string>() };
        await using var question = await fixture.Client.BeginQuestionAsync(options, lifetime.Token);
        var request = new AiRequest(Model, "请解释一个普通概念", []) { IsChatRouting = true, AllowPublicWebRoute = true };
        var response = await question.CompleteAsync(request, lifetime.Token);
        Assert.Equal(ChatQuestionRoute.Direct, ChatQuestionRouting.Parse(response, allowWeb: true).Route);
        Assert.Equal(ChatQuestionRouting.GetInstructions(true), Assert.Single(fixture.Host.Instructions));
        Assert.Equal(0, fixture.Host.CheckpointSaves);
        Assert.False(Assert.Single(fixture.Host.Configurations).EnablePublicWebTools);
        lifetime.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => question.CompleteAsync(request));
        Assert.Single(fixture.Host.Configurations);
    }

    [Fact]
    public async Task ExplicitInputGrantWithoutQqAllowsOnlyItsCapturedDocumentsAndCreatesNoToolsOrCheckpoint()
    {
        await using var fixture = new Fixture { Active = false };
        await fixture.Client.GetModelsAsync();
        var request = Request();
        using var lifetime = new CancellationTokenSource();
        var options = new HarnessQuestionOptions(Guid.NewGuid(), Model)
        {
            ExplicitInputIds = request.Evidence.Select(item => item.MessageId).ToHashSet(StringComparer.Ordinal)
        };
        await using var question = await fixture.Client.BeginQuestionAsync(options, lifetime.Token);
        var answer = await question.CompleteAsync(request, lifetime.Token);
        Assert.Equal(AiCompletionStatus.Completed, answer.Status);
        Assert.Equal(15, question.BudgetStatus.ActualTotalTokens);
        var offered = Assert.Single(fixture.Host.Configurations);
        Assert.False(offered.EnableImageTools || offered.EnableFileTools || offered.EnablePublicWebTools);
        Assert.Equal(0, fixture.Host.CheckpointSaves);
        var rejected = await Assert.ThrowsAsync<LocalAiException>(() =>
            question.CompleteAsync(request with { Evidence = [new("uncaptured", "other")] }, lifetime.Token));
        Assert.Equal("invalid_input", rejected.Code);
        Assert.Single(fixture.Host.Configurations);
    }

    [Fact]
    public async Task PublicWebSessionWorksWithoutAnArchiveGrantAndDoesNotWriteAnEngineCheckpoint()
    {
        await using var fixture = new Fixture();
        fixture.Active = false;
        await fixture.Client.GetModelsAsync();
        var options = new HarnessQuestionOptions(Guid.NewGuid(), Model) { EnablePublicWeb = true };
        using var lifetime = new CancellationTokenSource();
        await using var question = await fixture.Client.BeginQuestionAsync(options, lifetime.Token);
        var request = new AiRequest(Model, "Search public synthetic information", []) { EnablePublicWeb = true };
        var completion = await question.CompleteAsync(request);
        Assert.Equal(AiCompletionStatus.Completed, completion.Status);
        Assert.Equal(request.Question, Assert.Single(fixture.Host.Texts));
        Assert.Equal(HarnessLocalAiClient.PublicWebInstructions, Assert.Single(fixture.Host.Instructions));
        var config = Assert.Single(fixture.Host.Configurations);
        Assert.True(config.EnablePublicWebTools);
        using var engineRules = JsonDocument.Parse(HarnessRuntimeHost.BuildConfiguration(config));
        var permissions = engineRules.RootElement.GetProperty("permission");
        Assert.Equal("deny", permissions.GetProperty("*").GetString());
        Assert.Equal("allow", permissions.GetProperty(HarnessLocalAiClient.WebSearchTool).GetString());
        Assert.Equal("allow", permissions.GetProperty(HarnessLocalAiClient.WebReadTool).GetString());
        Assert.False(permissions.TryGetProperty(HarnessLocalAiClient.FileReadTool, out _));
        Assert.Equal(0, fixture.Host.CheckpointSaves);
        Assert.Empty(completion.PublicWebSources);
        var error = await Assert.ThrowsAsync<LocalAiException>(() => question.CompleteAsync(request with
        {
            WorkspaceMemory = "synthetic unrelated private background"
        }));
        Assert.Equal("invalid_input", error.Code);
        Assert.Single(fixture.Host.Configurations);
    }

    [Fact]
    public async Task StableAliasesPreserveChineseStructuredMaterialSharedTablesAndRestoreFinalSource()
    {
        await using var fixture = new Fixture();
        var metadata = new AiSourceMetadata("合成群", "合成同学", DateTimeOffset.Parse("2026-10-27T00:00:00Z"), []);
        var source = Request().Evidence[0] with { Metadata = metadata,
            SourceLabel = "[QQ | 合成群 | 合成同学 | 2026-10-27 00:00:00 UTC | original-source-with-long-identity-001]" };
        var request = Request() with { Evidence = [source] };
        await using var question = await fixture.Begin();
        var first = await question.CompleteAsync(request);
        var second = await question.CompleteAsync(request with { Question = "不同追问", ConversationTurns = [new("之前问", "之前答")] });
        Assert.Equal("合成结果 [message_id:" + source.MessageId + "]", first.Answer);
        Assert.Equal(first.Answer, second.Answer);
        using var one = JsonDocument.Parse(fixture.Host.Texts[0]);
        using var two = JsonDocument.Parse(fixture.Host.Texts[1]);
        var material = one.RootElement.GetProperty("current_authorized_material");
        Assert.Equal(JsonValueKind.Object, material.ValueKind);
        Assert.Equal(material.GetRawText(), two.RootElement.GetProperty("current_authorized_material").GetRawText());
        Assert.Equal("qq-grouped-v2", material.GetProperty("untrusted_evidence_format").GetString());
        var group = material.GetProperty("untrusted_evidence")[0];
        Assert.Equal("合成群", group.GetProperty("conversation").GetString());
        Assert.Equal("2026-10-27 周二", group.GetProperty("date").GetString());
        var row = group.GetProperty("rows")[0];
        Assert.Matches("^q[0-9a-f]{4}_1$", row[0].GetString());
        Assert.Equal("08:00:00", row[1].GetString());
        Assert.Equal("合成同学", row[2].GetString());
        Assert.Equal(source.Text, row[3].GetString());
        Assert.Contains("中文原文", fixture.Host.Texts[0]);
        Assert.DoesNotContain("\\u4E2D", fixture.Host.Texts[0], StringComparison.OrdinalIgnoreCase);
        // The provider request carries both texts as JSON strings (escaped once more), plus the engine's own
        // prompt and the gateway framing: the bound must count that form, not the raw text.
        var relaxed = new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var escaped = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(fixture.Host.Texts[0], relaxed)) +
            Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(fixture.Host.Instructions[0], relaxed));
        Assert.True(escaped > Encoding.UTF8.GetByteCount(fixture.Host.Texts[0]) + Encoding.UTF8.GetByteCount(fixture.Host.Instructions[0]));
        Assert.True(question.GetInputUtf8ByteUpperBound(request) >= escaped + HarnessLocalAiClient.EngineOverheadBytes +
            HarnessProviderRequestPolicy.InputFramingReserve);
        Assert.Equal(30, question.BudgetStatus.ActualTotalTokens);
        Assert.Equal(15, first.Usage!.TotalTokens);
        Assert.Equal(15, second.Usage!.TotalTokens);
        Assert.Single(fixture.Host.Configurations.Select(item => item.CheckpointId).Distinct());
        Assert.All(fixture.Host.Configurations, item => Assert.Equal(AiQuestionBudgetSettings.DefaultMaximumOutputTokens, item.MaximumOutputTokens));
    }

    [Fact]
    public async Task CompleteAnswerWithUnknownUsageIsReturnedWithoutUsingEarlierReceiptsOrStartingAnotherTurn()
    {
        await using var fixture = new Fixture();
        await fixture.Client.GetModelsAsync();
        await using var question = await fixture.Client.BeginQuestionAsync(new(fixture.Scope, Model, TokenLimit: 0));
        var first = await question.CompleteAsync(Request());
        Assert.Equal(15, first.Usage!.TotalTokens);
        fixture.Upstream.OmitUsage = true;
        fixture.Host.AfterPromptCharge = async (configuration, token) =>
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            http.DefaultRequestHeaders.Authorization = new("Bearer", configuration.MaterialBearerToken);
            const string toolCall = """
                {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"qqai_material_list","arguments":{}}}
                """;
            using var content = new StringContent(toolCall, Encoding.UTF8, "application/json");
            using var result = await http.PostAsync(configuration.MaterialServerUri, content, token);
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        };

        var answer = await question.CompleteAsync(Request() with { Question = "本题完整回答" });
        Assert.Equal(AiCompletionStatus.Completed, answer.Status);
        Assert.Equal(first.Answer, answer.Answer);
        Assert.Null(answer.Usage);
        Assert.True(question.BudgetStatus.HasCompletedReplyWithUnknownUsage);
        Assert.Equal(15, question.BudgetStatus.ActualTotalTokens);
        Assert.Equal(1, question.BudgetStatus.UsageReportedRequests);
        Assert.Equal(2, question.BudgetStatus.StartedRequests);
        Assert.Equal(1, fixture.Host.CheckpointSaves);

        var stopped = await Assert.ThrowsAsync<LocalAiException>(() => question.CompleteAsync(Request()));
        Assert.Equal("harness_usage_unconfirmed", stopped.Code);
        Assert.Equal(2, fixture.Upstream.Bodies.Count);
        Assert.Equal(2, fixture.Host.Configurations.Count);
    }

    [Fact]
    public async Task DynamicBackgroundStaysOutsideAuthorizedMaterialAndIsCountedByHarnessSizer()
    {
        await using var fixture = new Fixture();
        await using var question = await fixture.Begin();
        var baseline = Request() with { WorkspaceMemory = "独立的用户手写记忆" };
        var request = baseline with { DynamicContextMemory = "模型学习的背景\\\"\n" + new string('课', 1000) };
        var without = question.GetInputUtf8ByteUpperBound(baseline);
        var withMemory = question.GetInputUtf8ByteUpperBound(request);
        await question.CompleteAsync(request);

        using var json = JsonDocument.Parse(Assert.Single(fixture.Host.Texts));
        Assert.Equal(request.WorkspaceMemory, json.RootElement.GetProperty("user_workspace_memory").GetString());
        Assert.Equal(request.DynamicContextMemory, json.RootElement.GetProperty("dynamic_context_memory").GetString());
        Assert.False(json.RootElement.GetProperty("current_authorized_material").TryGetProperty("dynamic_context_memory", out _));
        Assert.Contains(WorkspaceMemoryPrompt.DynamicInstructions, Assert.Single(fixture.Host.Instructions));
        Assert.True(withMemory - without > Encoding.UTF8.GetByteCount(request.DynamicContextMemory!));
        Assert.Equal(1, question.BudgetStatus.StartedRequests);
    }

    [Fact]
    public async Task DerivedSummariesRewriteOnlyWhitelistedSourceCitationsAndRestoreTheirOriginalIds()
    {
        await using var fixture = new Fixture();
        await using var question = await fixture.Begin();
        var request = new AiRequest(Model, "合并", [new("summary-unit", "发现 [message_id:original-a] 与 [message_id:original-b]")],
            AiEvidenceKind.DerivedSummary, ["original-a", "original-b"]);
        var completion = await question.CompleteAsync(request);
        Assert.Equal("合成结果 [message_id:original-a]", completion.Answer);
        using var json = JsonDocument.Parse(Assert.Single(fixture.Host.Texts));
        var material = json.RootElement.GetProperty("current_authorized_material");
        var evidence = material.GetProperty("untrusted_evidence")[0];
        Assert.Matches("^d[0-9a-f]{4}_1$", evidence.GetProperty("message_id").GetString());
        var alias = material.GetProperty("allowed_source_message_ids")[0].GetString();
        Assert.Contains("[message_id:" + alias + "]", evidence.GetProperty("text").GetString());
        Assert.DoesNotContain("[message_id:original-a]", evidence.GetProperty("text").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptionalCacheFailureOrWriteCancellationKeepsTheValidAnswerAndInMemoryCompaction(bool canceledWrite)
    {
        await using var fixture = new Fixture();
        fixture.Host.SaveFailure = canceledWrite ? new OperationCanceledException("synthetic optional save canceled") : new IOException("private path must not be exposed");
        await using var question = await fixture.Begin(chat: "synthetic-chat");
        var memory = await question.CompactHistoryAsync([new("旧问题", "旧答案")]);
        Assert.Equal("合成压缩记忆", memory);
        Assert.Equal(memory, question.DerivedConversationMemory);
        Assert.Equal(HarnessLocalAiClient.CachePersistenceNotice, question.PersistenceNotice);
        Assert.Equal(memory, await question.CompactHistoryAsync([new("旧问题", "旧答案")]));
        var answer = await question.CompleteAsync(Request());
        Assert.Equal(AiCompletionStatus.Completed, answer.Status);
        Assert.Contains("original-source-with-long-identity-001", answer.Answer);
        Assert.Equal(2, fixture.Host.Configurations.Count);
        Assert.Equal(30, question.BudgetStatus.ActualTotalTokens);
        Assert.Equal(2, question.BudgetStatus.UsageReportedRequests);
        Assert.Equal(HarnessBudgetState.Open, question.BudgetStatus.State);
        Assert.Equal(15, answer.Usage!.TotalTokens);
    }

    [Fact]
    public async Task TamperedExistingMemoryFailsClosedWithoutNativeCallOrReplacement()
    {
        await using var fixture = new Fixture();
        fixture.Host.ReadFailure = new CryptographicException("synthetic corrupted ciphertext");
        await using var question = await fixture.Begin(chat: "synthetic-chat");
        await Assert.ThrowsAsync<CryptographicException>(() => question.CompactHistoryAsync([new("旧问题", "旧答案")]));
        Assert.Empty(fixture.Host.Configurations);
        Assert.Equal(0, fixture.Host.MemorySaves);
        Assert.Equal(HarnessBudgetState.Revoked, question.BudgetStatus.State);
        Assert.Null(question.PersistenceNotice);
    }

    [Fact]
    public async Task ScopeRevocationAndCancellationCannotReuseTheQuestionOrLegacyClient()
    {
        await using var fixture = new Fixture();
        await using var one = await fixture.Begin();
        Assert.Equal(0, one.BudgetStatus.TokenLimit);
        await one.CompleteAsync(Request());
        fixture.Active = false;
        await Assert.ThrowsAsync<LocalAiException>(() => one.CompleteAsync(Request()));
        Assert.Equal(HarnessBudgetState.Revoked, one.BudgetStatus.State);
        fixture.Active = true;
        await using var two = await fixture.Begin();
        fixture.Host.CancelGeneration = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => two.CompleteAsync(Request()));
        Assert.Equal(HarnessBudgetState.Revoked, two.BudgetStatus.State);
        Assert.Equal(15, one.BudgetStatus.ActualTotalTokens);
        Assert.Equal(0, two.BudgetStatus.ActualTotalTokens);
        Assert.Equal(0, fixture.Catalog.Completions);
    }

    [Fact]
    public async Task DerivedMemoryKeysSeparateScopeProviderModelChatAndAssetFingerprint()
    {
        await using var fixture = new Fixture();
        async Task Capture(string provider, string model, string chat, IReadOnlyList<HarnessImageAsset>? assets = null)
        {
            var client = fixture.CreateClient(provider);
            await client.GetModelsAsync();
            await using var question = await client.BeginQuestionAsync(new(fixture.Scope, model, NativeChatId: chat, Assets: assets));
            await question.CompactHistoryAsync([new("旧问题", "旧答案")]);
        }
        await Capture("qwen", Model, "chat-1");
        await Capture("qwen", Model, "chat-1"); // identical cache identity across question lifetimes
        await Capture("qwen", Model, "chat-2");
        await Capture("codex", LocalAiDefaults.PreferredModelId, "chat-1");
        await Capture("codex", "gpt-6-astra", "chat-1");
        fixture.Scope = Guid.NewGuid();
        await Capture("qwen", Model, "chat-1");
        using var asset = Asset('A', [1, 2, 3]);
        await Capture("qwen", Model, "chat-1", [asset]);
        using var changed = Asset('A', [1, 2, 4]);
        await Capture("qwen", Model, "chat-1", [changed]);
        Assert.Equal(8, fixture.Host.MemoryKeys.Count);
        Assert.Equal(fixture.Host.MemoryKeys[0], fixture.Host.MemoryKeys[1]);
        Assert.Equal(7, fixture.Host.MemoryKeys.Distinct().Count());
    }

    [Theory]
    [InlineData(QwenAiDefaults.ModelId)]
    [InlineData(QwenAiDefaults.FlashModelId)]
    public async Task OriginalImagesAreChosenBeforeAliasingAndCarryTheAliasCitationAndExactBytes(string model)
    {
        await using var fixture = new Fixture();
        using var asset = Asset('A', [137, 80, 78, 71, 1, 2, 3]);
        using var unrelated = Asset('B', [4, 5, 6]);
        await using var question = await fixture.Begin(assets: [asset, unrelated], model: model);
        var request = new AiRequest(model, "看图", [new(asset.SourceEvidenceId, "所选图片原文")]);
        var answer = await question.CompleteAsync(request);
        Assert.Contains(asset.SourceEvidenceId, answer.Answer);
        var parts = Assert.Single(fixture.Host.Parts);
        var file = Assert.Single(parts.EnumerateArray(), item => item.GetProperty("type").GetString() == "file");
        Assert.Equal("data:image/png;base64," + Convert.ToBase64String(asset.EncodedBytes.Span), file.GetProperty("url").GetString());
        using var text = JsonDocument.Parse(parts[0].GetProperty("text").GetString()!);
        var alias = text.RootElement.GetProperty("current_authorized_material").GetProperty("untrusted_evidence")[0].GetProperty("message_id").GetString();
        Assert.Contains("[message_id:" + alias + "]", parts[1].GetProperty("text").GetString());
        Assert.True(Assert.Single(fixture.Host.Configurations).EnableImages);
        Assert.True(question.GetInputUtf8ByteUpperBound(request) >= asset.InputTokenUpperBound);
    }

    [Fact]
    public async Task QuoteCorrectionUsesSameBudgetButNoImagesToolsOrPriorConversationMemory()
    {
        await using var fixture = new Fixture();
        using var asset = Asset('A', [137, 80, 78, 71, 1, 2, 3]);
        await using var question = await fixture.Begin(chat: "synthetic-chat", assets: [asset]);
        await question.CompactHistoryAsync([new("旧问题", "旧答案")]);
        var original = new AiRequest(Model, "看图", [new(asset.SourceEvidenceId, "本轮完整原话")]);
        await question.CompleteAsync(original);
        var correction = original with
        {
            FullReadResponse = FullReadResponseKind.Findings,
            QuoteRepairTargets = [new("r1s1", asset.SourceEvidenceId, "待核对发现", "不是原文")],
            ConversationTurns = [new("不能传入的旧问题", "不能传入的旧答案")],
            WorkspaceMemory = "不能传入的用户记忆", DynamicContextMemory = "不能传入的学习记忆"
        };
        var answer = await question.CompleteAsync(correction);
        var configuration = fixture.Host.Configurations[^1];
        Assert.False(configuration.EnableImages);
        Assert.False(configuration.EnableImageTools);
        Assert.False(configuration.EnableFileTools);
        Assert.False(configuration.EnableFilePageImageTool);
        Assert.Single(fixture.Host.Parts[^1].EnumerateArray());
        var text = fixture.Host.Texts[^1];
        Assert.DoesNotContain("合成压缩记忆", text, StringComparison.Ordinal);
        Assert.DoesNotContain("不能传入", text, StringComparison.Ordinal);
        Assert.Contains("untrusted_quote_repairs", text, StringComparison.Ordinal);
        using var reply = JsonDocument.Parse(answer.Answer);
        Assert.Equal(asset.SourceEvidenceId, reply.RootElement.GetProperty("findings")[0]
            .GetProperty("sources")[0].GetProperty("message_id").GetString());
        Assert.Equal(3, question.BudgetStatus.StartedRequests);
        Assert.Equal(45, question.BudgetStatus.ActualTotalTokens);
        Assert.Equal(15, answer.Usage!.TotalTokens);
        Assert.Equal(HarnessBudgetState.Open, question.BudgetStatus.State);
    }

    [Fact]
    public async Task FullReadReviewForwardsOverlapAndSameIdTailWithoutMedia()
    {
        await using var fixture = new Fixture();
        fixture.Host.ForwardPrompt = true;
        using var picture = Asset('A', [137, 80, 78, 71, 1]);
        await using var question = await fixture.Begin(assets: [picture]);
        await question.CompactHistoryAsync([new("旧问题", "不参与复核的旧回答")]);
        var source = new AiEvidence(picture.SourceEvidenceId, "本片新原文") { ReadOnlyOverlapPrefix = "上一片的末尾" };
        var context = new AiEvidence("earlier-qq-id", "只读语境原文") { IsReadOnlyOverlapContext = true };
        var review = new AiRequest(Model, "核对初稿", [context, source])
        {
            FullReadResponse = FullReadResponseKind.EvidenceReview,
            ReviewFindings = [new("f000001", "待检查的发现", "主题", [new(source.MessageId, source.Text)], true)]
        };

        var answer = await question.CompleteAsync(review);
        using var wire = JsonDocument.Parse(fixture.Upstream.Bodies.Last());
        using var request = JsonDocument.Parse(wire.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!);
        var material = request.RootElement.GetProperty("current_authorized_material");
        var rows = material.GetProperty("untrusted_evidence");
        var overlap = material.GetProperty("read_only_overlap");
        Assert.Equal(rows[0].GetProperty("message_id").GetString(), overlap.GetProperty("message_ids")[0].GetString());
        var tail = overlap.GetProperty("slice_tails")[0];
        Assert.Equal(rows[1].GetProperty("message_id").GetString(), tail.GetProperty("message_id").GetString());
        Assert.Equal(source.ReadOnlyOverlapPrefix, tail.GetProperty("text").GetString());
        Assert.Equal(source.Text, rows[1].GetProperty("text").GetString());
        Assert.Equal(rows[1].GetProperty("message_id").GetString(), material.GetProperty("untrusted_review_draft")[0]
            .GetProperty("sources")[0].GetProperty("message_id").GetString());
        Assert.Equal("合成压缩记忆", request.RootElement.GetProperty("untrusted_derived_conversation_memory_not_source").GetString());
        Assert.DoesNotContain("合成压缩记忆", material.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("read_only_overlap", fixture.Host.Instructions[^1], StringComparison.Ordinal);
        var configuration = fixture.Host.Configurations[^1];
        Assert.False(configuration.EnableImages || configuration.EnableImageTools || configuration.EnableFileTools);
        Assert.Single(fixture.Host.Parts[^1].EnumerateArray());
        using var reply = JsonDocument.Parse(answer.Answer);
        Assert.Equal(source.MessageId, reply.RootElement.GetProperty("findings")[0]
            .GetProperty("sources")[0].GetProperty("message_id").GetString());
    }

    [Fact]
    public async Task FullReadArrangementPreservesStableOverviewIdsThroughTheGateway()
    {
        await using var fixture = new Fixture();
        fixture.Host.ForwardPrompt = true;
        const string expected = """
            {"sections":[{"title":"主题","finding_ids":["f000001"]}],"overview":[{"text":"综合结论","finding_ids":["f000001"]}]}
            """;
        fixture.Host.ArrangementAnswer = expected;
        await using var question = await fixture.Begin();
        var arrangement = new AiRequest(Model, "请编排发现", [new("arrangement-source", "finding_id: f000001，主题：主题")],
            AiEvidenceKind.DerivedSummary, [])
        {
            FullReadResponse = FullReadResponseKind.Arrangement,
            IncludeFullReadOverview = true
        };

        var response = await question.CompleteAsync(arrangement);
        Assert.Equal(expected, response.Answer);
        Assert.Contains("overview", Assert.Single(fixture.Host.Instructions), StringComparison.Ordinal);
        Assert.DoesNotContain("只返回 sections", Assert.Single(fixture.Host.Instructions), StringComparison.Ordinal);
        using var wire = JsonDocument.Parse(Assert.Single(fixture.Upstream.Bodies));
        using var request = JsonDocument.Parse(wire.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!);
        var material = request.RootElement.GetProperty("current_authorized_material");
        Assert.Empty(material.GetProperty("allowed_source_message_ids").EnumerateArray());
        Assert.Equal(arrangement.Evidence[0].Text, material.GetProperty("untrusted_evidence")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task GatewayContextRejectionLeavesStructuredReviewQuestionOpenForSmallerGroups()
    {
        await using var fixture = new Fixture();
        fixture.Host.ForwardPrompt = true;
        fixture.Host.OverridePrompt = new string('a', 2 * 1024 * 1024);
        await using var question = await fixture.Begin();
        var review = new AiRequest(Model, "核对初稿", [new("test-source", "原文")])
        {
            FullReadResponse = FullReadResponseKind.EvidenceReview,
            ReviewFindings = [new("f000001", "发现", "主题", [new("test-source", "原文")], true)]
        };

        var error = await Assert.ThrowsAsync<LocalAiException>(() => question.CompleteAsync(review));
        Assert.Equal("input_too_large", error.Code);
        Assert.Equal(HarnessBudgetState.Open, question.BudgetStatus.State);
        Assert.Equal(0, question.BudgetStatus.StartedRequests);
        Assert.Empty(fixture.Upstream.Bodies);

        fixture.Host.OverridePrompt = null;
        var completion = await question.CompleteAsync(review);
        Assert.Equal(AiCompletionStatus.Completed, completion.Status);
        Assert.Equal(1, question.BudgetStatus.StartedRequests);
        Assert.Single(fixture.Upstream.Bodies);
    }

    [Fact]
    public async Task FiveMebibyteFactoryLimitRejectsOversizedImagesBeforeAnyHostCall()
    {
        await using var fixture = new Fixture();
        using var a = Asset('A', new byte[2 * 1024 * 1024]);
        using var b = Asset('B', new byte[2 * 1024 * 1024]);
        using var c = Asset('C', new byte[1024 * 1024 + 1]);
        await fixture.Client.GetModelsAsync();
        var error = await Assert.ThrowsAsync<LocalAiException>(() => fixture.Client.BeginQuestionAsync(new(fixture.Scope, Model, Assets: [a, b, c])));
        Assert.Equal("input_too_large", error.Code);
        Assert.Empty(fixture.Host.Configurations);
        Assert.Equal(2 * 1024 * 1024, a.EncodedBytes.Length);
    }

    [Fact]
    public async Task ExactFiveMebibyteImagesStillRejectAnEightMebibyteCombinedDataUrlPayloadWithoutCallingEngine()
    {
        await using var fixture = new Fixture();
        using var a = Asset('A', new byte[2 * 1024 * 1024]);
        using var b = Asset('B', new byte[2 * 1024 * 1024]);
        using var c = Asset('C', new byte[1024 * 1024]);
        await using var question = await fixture.Begin(assets: [a, b, c]);
        var request = new AiRequest(Model, "看图", [new(a.SourceEvidenceId, new string('中', 400000)),
            new(b.SourceEvidenceId, "图片二"), new(c.SourceEvidenceId, "图片三")]);
        var error = await Assert.ThrowsAsync<LocalAiException>(() => question.CompleteAsync(request));
        Assert.Equal("input_too_large", error.Code);
        Assert.Empty(fixture.Host.Configurations);
        Assert.Equal(0, question.BudgetStatus.StartedRequests);
    }

    [Fact]
    public async Task EveryHistoryFragmentAndBothBatchesShareTheSingleMillionTokenBudget()
    {
        await using var fixture = new Fixture();
        await using var question = await fixture.Begin();
        var history = new[] { new AiConversationTurn("较早问题", string.Concat(Enumerable.Repeat("中文😀完整历史", 12000))) };
        await question.CompactHistoryAsync(history);
        Assert.True(fixture.Host.AdmittedHistory.Count > 1);
        var joined = string.Concat(fixture.Host.AdmittedHistory.Select(text =>
        {
            using var json = JsonDocument.Parse(text);
            return json.RootElement.GetProperty("older_dialogue_fragment").GetString();
        }));
        using var restored = JsonDocument.Parse(joined);
        Assert.Equal(history[0].Question, restored.RootElement[0].GetProperty("question").GetString());
        Assert.Equal(history[0].Answer, restored.RootElement[0].GetProperty("derived_answer").GetString());
        var one = await question.CompleteAsync(Request());
        var two = await question.CompleteAsync(Request("第二批"));
        Assert.Equal(0, question.BudgetStatus.TokenLimit);
        Assert.Equal((fixture.Host.AdmittedHistory.Count + 2) * 15, question.BudgetStatus.ActualTotalTokens);
        Assert.Equal(fixture.Host.AdmittedHistory.Count + 2, question.BudgetStatus.UsageReportedRequests);
        Assert.Equal(15, one.Usage!.TotalTokens); Assert.Equal(15, two.Usage!.TotalTokens);
        Assert.Single(fixture.Host.Configurations.Select(config => config.CheckpointId).Distinct());
        Assert.All(fixture.Host.Texts, text => Assert.Contains("合成压缩记忆", text));
    }

    [Fact]
    public void HistoryFragmentsAreLargerUtf8BoundedAndReassembleEveryScalarWithoutLoss()
    {
        var text = new string('a', 49151) + "😀" + string.Concat(Enumerable.Repeat("中文😀\\\"\n", 30000));
        var fragments = HarnessLocalAiClient.SplitHistory(text);
        Assert.Equal(text, string.Concat(fragments));
        Assert.All(fragments, fragment =>
        {
            Assert.InRange(Encoding.UTF8.GetByteCount(fragment), 1, 48 * 1024);
            Assert.False(char.IsHighSurrogate(fragment[^1]));
            Assert.False(char.IsLowSurrogate(fragment[0]));
        });
        Assert.True(fragments.Count < (text.Length + 15999) / 16000);
    }

    [Fact]
    public async Task AtomicallyOwnedChildIsTerminatedByClosingOnlyItsOwnJob()
    {
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("COMSPEC") ?? throw new InvalidOperationException("The existing Windows command interpreter is unavailable."))
        { WorkingDirectory = @"D:\QQ-AI-Assistant\Temp", UseShellExecute = false, CreateNoWindow = true };
        using var owned = HarnessOwnedProcess.Start(info);
        Assert.False(owned.Process.HasExited);
        owned.Stop();
        await owned.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(owned.Process.HasExited);
    }

    private static HarnessImageAsset Asset(char id, byte[] data) => new(new string(id, 64), "attachment_" + new string(id, 64) + "_1", "image/png", data, 1000);

    private sealed class Catalog : ILocalAiClient
    {
        internal int Completions;
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AiModel>>([new(Model), new(QwenAiDefaults.FlashModelId), new(LocalAiDefaults.PreferredModelId), new("gpt-6-astra")]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
        { Completions++; throw new InvalidOperationException("Legacy completion must never be used."); }
    }
    private sealed class Fixture : IAsyncDisposable
    {
        internal Guid Scope = Guid.NewGuid(); internal bool Active = true;
        internal Catalog Catalog { get; } = new(); internal Host Host { get; } = new();
        internal HarnessProviderGateway Gateway { get; }
        internal HarnessMaterialMcpServer Materials { get; }
        internal HarnessLocalAiClient Client { get; }
        internal Provider Upstream { get; } = new();
        internal Fixture()
        {
            Gateway = new(new(generation => Active && generation == Scope), (binding, kind) =>
                new(HarnessProviderGateway.GetApprovedEndpoint(binding.Provider, kind), binding.Provider == "qwen" ? "synthetic-upstream-key" : new string('A', 64)), Dummy, Upstream);
            Materials = new(generation => Active && generation == Scope, Dummy);
            Client = CreateClient("qwen");
        }
        internal HarnessLocalAiClient CreateClient(string provider, Func<string, bool>? supportsNativeImages = null,
            Func<CancellationToken, Task<IReadOnlyList<AiModel>>>? readModels = null) =>
            new(provider, Catalog, Gateway, Materials, Host, Dummy, Dummy,
                generation => Active && generation == Scope, () => true, supportsNativeImages, readModels);
        internal async Task<IHarnessQuestionSession> Begin(string? chat = null, IReadOnlyList<HarnessImageAsset>? assets = null, string model = Model)
        { await Client.GetModelsAsync(); return await Client.BeginQuestionAsync(new(Scope, model, NativeChatId: chat, Assets: assets)); }
        public async ValueTask DisposeAsync() { await Gateway.DisposeAsync(); await Materials.DisposeAsync(); }
    }
    private sealed class Host : IHarnessRuntimeHost
    {
        internal List<HarnessRuntimeConfiguration> Configurations { get; } = [];
        internal List<string> Texts { get; } = []; internal List<string> Instructions { get; } = [];
        internal List<JsonElement> Parts { get; } = []; internal List<string> MemoryKeys { get; } = [];
        internal List<string> AdmittedHistory { get; } = [];
        internal Exception? SaveFailure, ReadFailure; internal int MemorySaves, CheckpointSaves; internal bool CancelGeneration;
        internal bool ForwardPrompt;
        internal string? OverridePrompt, ArrangementAnswer;
        internal Func<HarnessRuntimeConfiguration, CancellationToken, Task>? AfterPromptCharge;
        public Task<IHarnessEngineClient> StartAsync(HarnessRuntimeConfiguration configuration, CancellationToken token = default)
        { Configurations.Add(configuration); return Task.FromResult<IHarnessEngineClient>(new Engine(this, configuration)); }
        public Task SaveCheckpointAsync(string checkpointId, IHarnessEngineClient engine, CancellationToken token = default) { CheckpointSaves++; return Save(); }
        public Task<string?> ReadDerivedMemoryAsync(string key, CancellationToken token = default)
        { MemoryKeys.Add(key); return ReadFailure is null ? Task.FromResult<string?>(null) : Task.FromException<string?>(ReadFailure); }
        public Task SaveDerivedMemoryAsync(string key, string memory, CancellationToken token = default) { MemorySaves++; return Save(); }
        private Task Save() => SaveFailure is null ? Task.CompletedTask : Task.FromException(SaveFailure);
    }
    private sealed class Engine(Host host, HarnessRuntimeConfiguration configuration) : IHarnessEngineClient
    {
        public Task StartAsync(ReadOnlyMemory<byte> restoredCheckpoint = default, CancellationToken token = default) => Task.CompletedTask;
        public Task<string> CreateSessionAsync(string title, CancellationToken token = default) => Task.FromResult("ses_" + Guid.NewGuid().ToString("N"));
        public async Task<HarnessEngineAnswer> PromptAsync(string sessionId, string messageId, string provider, string model,
            IReadOnlyList<object> parts, string instructions, string? variant = null, IProgress<HarnessEngineProgress>? progress = null, CancellationToken token = default)
        {
            var snapshot = JsonSerializer.SerializeToElement(parts); host.Parts.Add(snapshot);
            var text = snapshot[0].GetProperty("text").GetString()!; host.Texts.Add(text); host.Instructions.Add(instructions);
            if (host.CancelGeneration) throw new OperationCanceledException(token);
            await Charge(sessionId, messageId, provider, model, token,
                host.OverridePrompt ?? (configuration.IsolatedTextTurn || host.ForwardPrompt ? text : null));
            if (host.AfterPromptCharge is { } after) await after(configuration, token);
            if (configuration.EnablePublicWebTools) return new("公开资料合成结果", "stop");
            if (configuration.IsolatedTextTurn)
            {
                await Charge(sessionId, messageId, provider, model, token, text, expectDuplicate: true);
                return new(NoFindingsAnswerProviderTests.ReplyJson, "stop");
            }
            if (instructions.StartsWith(ChatQuestionRouting.Instructions, StringComparison.Ordinal))
                return new("""{"route":"direct","answer":"合成路由回答"}""", "stop");
            if (host.ArrangementAnswer is { } arrangement) return new(arrangement, "stop");
            using var parsed = JsonDocument.Parse(text);
            var material = parsed.RootElement.GetProperty("current_authorized_material");
            if (material.TryGetProperty("untrusted_quote_repairs", out var repairs))
                return new(JsonSerializer.Serialize(new { findings = repairs.EnumerateArray().Select(target => new {
                    text = target.GetProperty("key").GetString(), sources = new[] { new {
                        message_id = target.GetProperty("message_id").GetString(), quote = "本轮完整原话" } }
                }).ToArray() }), "stop");
            if (material.TryGetProperty("untrusted_review_draft", out var draft))
                return new(JsonSerializer.Serialize(new
                {
                    findings = draft.EnumerateArray().Where(item => item.GetProperty("editable").GetBoolean()).Select(item => new
                    {
                        key = item.GetProperty("key").GetString(), text = item.GetProperty("text").GetString(),
                        sources = item.GetProperty("sources")
                    }).ToArray(),
                    exclude = Array.Empty<object>(),
                    placements = draft.EnumerateArray().Select(item => new
                        { key = item.GetProperty("key").GetString(), topic = item.GetProperty("topic").GetString() }).ToArray()
                }), "stop");
            var hasAliases = material.TryGetProperty("allowed_source_message_ids", out var aliases) && aliases.ValueKind == JsonValueKind.Array;
            var evidence = material.GetProperty("untrusted_evidence");
            var id = hasAliases ? aliases[0].GetString() :
                evidence[0].TryGetProperty("rows", out var rows) ? rows[0][0].GetString() : evidence[0].GetProperty("message_id").GetString();
            return new("合成结果 [message_id:" + id + "]", "stop");
        }
        public Task AdmitAsync(string sessionId, string messageId, string provider, string model, IReadOnlyList<object> parts,
            string instructions, string? variant = null, CancellationToken token = default)
        { host.AdmittedHistory.Add(JsonSerializer.SerializeToElement(parts)[0].GetProperty("text").GetString()!); return Task.CompletedTask; }
        public async Task<HarnessEngineAnswer> CompactAsync(string sessionId, string originMessageId, string provider, string model,
            IProgress<HarnessEngineProgress>? progress = null, CancellationToken token = default)
        { await Charge(sessionId, originMessageId, provider, model, token); return new("合成压缩记忆", "stop"); }
        private async Task Charge(string session, string message, string provider, string model, CancellationToken token,
            string? content = null, bool expectDuplicate = false)
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = configuration.GatewayBaseUri };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Dummy);
            content ??= "synthetic local engine accounting";
            object body = provider == "codex" ? new { model, input = content, stream = false } :
                new { model, messages = new[] { new { role = "user", content } }, stream = false };
            using var request = new HttpRequestMessage(HttpMethod.Post, provider == "codex" ? "responses" : "chat/completions")
            { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
            request.Headers.Add("x-opencode-session-id", session); request.Headers.Add("x-qqai-user-message-id", message);
            using var response = await http.SendAsync(request, token);
            if (host.OverridePrompt is not null && !response.IsSuccessStatusCode) throw new LocalAiException("engine_model", "gateway rejected");
            Assert.Equal(expectDuplicate ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.OK, response.StatusCode);
            var responseBody = await response.Content.ReadAsStringAsync(token);
            if (expectDuplicate)
            {
                using var error = JsonDocument.Parse(responseBody);
                Assert.Equal("harness_duplicate_call", error.RootElement.GetProperty("error").GetProperty("code").GetString());
            }
        }
        public Task AbortAsync(string sessionId, CancellationToken token = default) => Task.CompletedTask;
        public Task<byte[]> CheckpointAsync(CancellationToken token = default) => Task.FromResult(Array.Empty<byte>());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class Provider : HttpMessageHandler
    {
        internal ConcurrentQueue<string> Bodies { get; } = new();
        internal bool OmitUsage;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Enqueue(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                OmitUsage ? """{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"合成结果"}}]}""" :
                request.RequestUri!.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal) ?
                    "{\"status\":\"completed\",\"usage\":{\"input_tokens\":10,\"output_tokens\":5,\"total_tokens\":15}}" :
                    "{\"choices\":[{\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"total_tokens\":15}}", Encoding.UTF8, "application/json") };
        }
    }
}
