using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Only synthetic evidence, a fake native engine and a local metered provider gateway.</summary>
public sealed class HarnessLocalAiClientTests
{
    private const string Model = QwenAiDefaults.ModelId;
    private const string Dummy = "synthetic-harness-question-token";
    private static AiRequest Request(string question = "问题") => new(Model, question, [new("original-source-with-long-identity-001", "中文原文\\path\n完整原文😀")]);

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
        Assert.Equal("qq-compact-v1", material.GetProperty("untrusted_evidence_format").GetString());
        var row = material.GetProperty("untrusted_evidence")[0];
        Assert.Matches("^q[0-9a-f]{12}_1$", row[0].GetString());
        Assert.Equal(source.Text, row[1].GetString());
        Assert.Equal("合成群", material.GetProperty("groups")[0].GetString());
        Assert.Equal("合成同学", material.GetProperty("senders")[0].GetString());
        Assert.Contains("中文原文", fixture.Host.Texts[0]);
        Assert.DoesNotContain("\\u4E2D", fixture.Host.Texts[0], StringComparison.OrdinalIgnoreCase);
        Assert.True(question.GetInputUtf8ByteUpperBound(request) >= Encoding.UTF8.GetByteCount(fixture.Host.Texts[0]) + Encoding.UTF8.GetByteCount(fixture.Host.Instructions[0]));
        Assert.Equal(30, question.BudgetStatus.ActualTotalTokens);
        Assert.Equal(15, first.Usage!.TotalTokens);
        Assert.Equal(15, second.Usage!.TotalTokens);
        Assert.Single(fixture.Host.Configurations.Select(item => item.CheckpointId).Distinct());
        Assert.All(fixture.Host.Configurations, item => Assert.Equal(8192, item.MaximumOutputTokens));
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
        Assert.Matches("^d[0-9a-f]{12}_1$", evidence.GetProperty("message_id").GetString());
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
        internal Fixture()
        {
            Gateway = new(new(generation => Active && generation == Scope), (binding, kind) =>
                new(HarnessProviderGateway.GetApprovedEndpoint(binding.Provider, kind), binding.Provider == "qwen" ? "synthetic-upstream-key" : new string('A', 64)), Dummy, new Provider());
            Materials = new(generation => Active && generation == Scope, Dummy);
            Client = CreateClient("qwen");
        }
        internal HarnessLocalAiClient CreateClient(string provider) => new(provider, Catalog, Gateway, Materials, Host, Dummy, Dummy,
            generation => Active && generation == Scope, () => true);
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
        internal Exception? SaveFailure, ReadFailure; internal int MemorySaves; internal bool CancelGeneration;
        public Task<IHarnessEngineClient> StartAsync(HarnessRuntimeConfiguration configuration, CancellationToken token = default)
        { Configurations.Add(configuration); return Task.FromResult<IHarnessEngineClient>(new Engine(this, configuration)); }
        public Task SaveCheckpointAsync(string checkpointId, IHarnessEngineClient engine, CancellationToken token = default) => Save();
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
            await Charge(sessionId, messageId, provider, model, token);
            using var parsed = JsonDocument.Parse(text);
            var material = parsed.RootElement.GetProperty("current_authorized_material");
            var aliases = material.GetProperty("allowed_source_message_ids");
            var evidence = material.GetProperty("untrusted_evidence");
            var id = aliases.ValueKind == JsonValueKind.Array ? aliases[0].GetString() :
                evidence[0].ValueKind == JsonValueKind.Array ? evidence[0][0].GetString() : evidence[0].GetProperty("message_id").GetString();
            return new("合成结果 [message_id:" + id + "]", "stop");
        }
        public Task AdmitAsync(string sessionId, string messageId, string provider, string model, IReadOnlyList<object> parts,
            string instructions, string? variant = null, CancellationToken token = default)
        { host.AdmittedHistory.Add(JsonSerializer.SerializeToElement(parts)[0].GetProperty("text").GetString()!); return Task.CompletedTask; }
        public async Task<HarnessEngineAnswer> CompactAsync(string sessionId, string originMessageId, string provider, string model,
            IProgress<HarnessEngineProgress>? progress = null, CancellationToken token = default)
        { await Charge(sessionId, originMessageId, provider, model, token); return new("合成压缩记忆", "stop"); }
        private async Task Charge(string session, string message, string provider, string model, CancellationToken token)
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = configuration.GatewayBaseUri };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Dummy);
            object body = provider == "codex" ? new { model, input = "synthetic local engine accounting", stream = false } :
                new { model, messages = new[] { new { role = "user", content = "synthetic local engine accounting" } }, stream = false };
            using var request = new HttpRequestMessage(HttpMethod.Post, provider == "codex" ? "responses" : "chat/completions")
            { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
            request.Headers.Add("x-opencode-session-id", session); request.Headers.Add("x-qqai-user-message-id", message);
            using var response = await http.SendAsync(request, token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            _ = await response.Content.ReadAsStringAsync(token);
        }
        public Task AbortAsync(string sessionId, CancellationToken token = default) => Task.CompletedTask;
        public Task<byte[]> CheckpointAsync(CancellationToken token = default) => Task.FromResult(Array.Empty<byte>());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class Provider : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                request.RequestUri!.AbsolutePath.EndsWith("/responses", StringComparison.Ordinal) ?
                    "{\"status\":\"completed\",\"usage\":{\"input_tokens\":10,\"output_tokens\":5,\"total_tokens\":15}}" :
                    "{\"choices\":[{\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"total_tokens\":15}}", Encoding.UTF8, "application/json") });
    }
}
