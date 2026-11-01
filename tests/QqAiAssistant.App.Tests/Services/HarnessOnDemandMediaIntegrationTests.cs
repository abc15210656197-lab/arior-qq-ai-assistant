using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

/// <summary>Actual loopback MCP and metered provider gateway; synthetic engine/provider and material only.</summary>
public sealed class HarnessOnDemandMediaIntegrationTests
{
    private const string Model = "qwen3.8-flash", Token = "synthetic-on-demand-parent-token", PhotoSource = "original_selected_photo", FileSource = "original_selected_file";
    private static readonly string PhotoId = new('A', 64), FileId = new('B', 64);
    private static readonly DateTimeOffset At = new(2026, 8, 20, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ImageToolDemandInjectsExactPixelsThroughGatewayAndRestoresTheOriginalSourceCitation()
    {
        await using var fixture = new Fixture("image"); var loads = 0;
        var imageSource = fixture.Images((_, _) => { loads++; return Task.FromResult(Image()); });
        await fixture.Client.GetModelsAsync();
        await using var question = await fixture.Client.BeginQuestionAsync(new(fixture.Scope, Model, "none", MaximumOutputTokens: 128)
            { ImageMaterials = imageSource });
        var answer = await question.CompleteAsync(Request());

        Assert.Equal("synthetic result [message_id:" + PhotoSource + "]", answer.Answer);
        Assert.Equal(1, loads);
        Assert.Equal(Image().Sha256, fixture.Upstream.ImageHash);
        Assert.Equal(1, fixture.Upstream.Calls);
        Assert.Equal(1, question.ImageReadStatus.DeliveredImages);
        Assert.Equal(1, question.ImageReadStatus.CandidateImages);
        Assert.Equal(15, question.BudgetStatus.ActualTotalTokens);
        Assert.True(question.BudgetStatus.LastRequestedReservationTokens > HarnessProviderRequestPolicy.InputFramingReserve + 512);
        Assert.True(fixture.Host.Configuration!.EnableImageTools);
        Assert.True(fixture.Host.Configuration.EnableImages);
    }

    [Fact]
    public async Task OrdinaryTextQuestionDoesNotDownloadOrSendAnyCatalogImage()
    {
        await using var fixture = new Fixture("text"); var loads = 0;
        await fixture.Client.GetModelsAsync();
        await using var question = await fixture.Client.BeginQuestionAsync(new(fixture.Scope, Model, "none", MaximumOutputTokens: 128)
            { ImageMaterials = fixture.Images((_, _) => { loads++; return Task.FromResult(Image()); }) });
        var answer = await question.CompleteAsync(Request());

        Assert.Contains("source_text", answer.Answer, StringComparison.Ordinal);
        Assert.Equal(0, loads);
        Assert.Null(fixture.Upstream.ImageHash);
        Assert.Equal(0, question.ImageReadStatus.PreparedImages);
        Assert.Equal(0, question.ImageReadStatus.DeliveredImages);
        Assert.Contains("未发送", question.ImageReadStatus.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FileToolReturnsOnlyTheRequestedTextPageAndAddsItsOriginalCitation()
    {
        await using var fixture = new Fixture("file"); var pages = 0;
        var fileSource = new HarnessFileMaterialSource(fixture.Scope, [new(FileId, FileSource, "synthetic.txt", "synthetic file label", At, 0)], true,
            (item, unit, offset, _, _) => { pages++; return Task.FromResult(new HarnessFileMaterialPage(item.Id, item.SourceMessageId, unit,
                "synthetic paragraph 1", "SYNTHETIC_SELECTED_FILE_BODY", null, null, 1, false, "")); });
        await fixture.Client.GetModelsAsync();
        await using var question = await fixture.Client.BeginQuestionAsync(new(fixture.Scope, Model, "none", MaximumOutputTokens: 128)
            { FileMaterials = fileSource });
        var answer = await question.CompleteAsync(Request());

        Assert.Equal("synthetic result [message_id:" + FileSource + "]", answer.Answer);
        Assert.Contains("SYNTHETIC_SELECTED_FILE_BODY", fixture.Upstream.Text!, StringComparison.Ordinal);
        Assert.Equal(1, pages);
        for (var attempt = 0; attempt < 100 && question.FileReadStatus.ReturnedPages < 1; attempt++) await Task.Delay(10);
        Assert.Equal(1, question.FileReadStatus.PreparedFiles);
        Assert.Equal(1, question.FileReadStatus.ReturnedPages);
        Assert.True(fixture.Host.Configuration!.EnableFileTools);
        Assert.Null(fixture.Upstream.ImageHash);
    }

    [Fact]
    public async Task FileOnlyPdfQuestionInjectsPagePixelsAndKeepsTheCanonicalFileCitation()
    {
        await using var fixture = new Fixture("pdf"); var visualReads = 0;
        var fileSource = new HarnessFileMaterialSource(fixture.Scope, [new(FileId, FileSource, "synthetic.pdf", "synthetic", At, 2)], true,
            (_, _, _, _, _) => throw new InvalidOperationException("No text required for this synthetic page demand"),
            (_, page, _) => { Assert.Equal(2, page); visualReads++; return Task.FromResult(Image()); });
        await fixture.Client.GetModelsAsync();
        await using var question = await fixture.Client.BeginQuestionAsync(new(fixture.Scope, Model, "none", MaximumOutputTokens: 128)
            { FileMaterials = fileSource });
        var answer = await question.CompleteAsync(Request());
        Assert.Equal("synthetic result [message_id:" + FileSource + "]", answer.Answer);
        Assert.Equal(Image().Sha256, fixture.Upstream.ImageHash);
        Assert.Equal(1, visualReads);
        Assert.Equal(0, question.ImageReadStatus.CandidateImages);
        Assert.Equal(0, question.ImageReadStatus.DeliveredImages);
        Assert.Equal(1, question.ImageReadStatus.DeliveredFilePages);
        Assert.Contains(FileSource, question.ImageReadStatus.DeliveredSourceIds);
        Assert.True(fixture.Host.Configuration!.EnableImages);
        Assert.True(fixture.Host.Configuration.EnableFilePageImageTool);
        Assert.False(fixture.Host.Configuration.EnableImageTools);
    }

    [Fact]
    public async Task ModelWithoutVerifiedVisionIsNeverOfferedImageOrPdfPageTools()
    {
        // Offering them produced only failing reads; the prompt must also say no images were provided.
        await using var fixture = new Fixture("text", vision: false); var loads = 0;
        var pdf = new HarnessFileMaterialSource(fixture.Scope, [new(FileId, FileSource, "synthetic.pdf", "synthetic", At, 2)], true,
            (_, _, _, _, _) => throw new InvalidOperationException("not read"), (_, _, _) => throw new InvalidOperationException("not read"));
        await fixture.Client.GetModelsAsync();
        await using var question = await fixture.Client.BeginQuestionAsync(new(fixture.Scope, Model, "none", MaximumOutputTokens: 128)
            { ImageMaterials = fixture.Images((_, _) => { loads++; return Task.FromResult(Image()); }), FileMaterials = pdf });
        await question.CompleteAsync(Request());

        Assert.Equal(new HarnessMediaOffer(false, true, false), question.MediaOffer);
        Assert.False(fixture.Host.Configuration!.EnableImageTools);
        Assert.False(fixture.Host.Configuration.EnableFilePageImageTool);
        Assert.True(fixture.Host.Configuration.EnableFileTools);
        Assert.Contains("本题没有提供QQ图片", fixture.Host.Instructions, StringComparison.Ordinal);
        Assert.Contains("本题不能查看PDF页面画面", fixture.Host.Instructions, StringComparison.Ordinal);
        Assert.Equal(0, loads);
    }

    [Fact]
    public async Task ForeignScopeMediaCapabilityIsRejectedBeforeAnyEngineOrRead()
    {
        await using var fixture = new Fixture("image"); await fixture.Client.GetModelsAsync();
        var source = new HarnessImageMaterialSource(Guid.NewGuid(), [new(PhotoId, PhotoSource, "synthetic", At, 0)], true,
            (_, _) => throw new InvalidOperationException("must not read"));
        var error = await Assert.ThrowsAsync<LocalAiException>(() => fixture.Client.BeginQuestionAsync(new(fixture.Scope, Model, "none")
            { ImageMaterials = source }));
        Assert.Equal("invalid_input", error.Code);
        Assert.Null(fixture.Host.Configuration);
        Assert.Equal(0, fixture.Upstream.Calls);
    }

    private static AiRequest Request() => new(Model, "Read only requested synthetic material", [new("source_text", "synthetic selected text")])
    { ReasoningEffort = "none", MaximumOutputTokens = 128 };
    private static HarnessImageAsset Image()
    { var bytes = new byte[] { 137, 80, 78, 71, 4, 3, 2, 1 }; var hash = Convert.ToHexString(SHA256.HashData(bytes)); return new(hash, "attachment_" + hash + "_1", "image/png", bytes, 512); }

    private sealed class Fixture : IAsyncDisposable
    {
        internal Guid Scope { get; } = Guid.NewGuid();
        internal Provider Upstream { get; } = new(); internal Host Host { get; }
        internal HarnessProviderGateway Gateway { get; }
        internal HarnessMaterialMcpServer Materials { get; }
        internal HarnessLocalAiClient Client { get; }
        internal Fixture(string mode, bool vision = true)
        {
            Host = new(mode);
            Gateway = new(new(generation => generation == Scope), (binding, kind) =>
                new(HarnessProviderGateway.GetApprovedEndpoint(binding.Provider, kind), "synthetic-on-demand-upstream-key"), Token, Upstream);
            Materials = new(generation => generation == Scope, Token);
            Client = new("qwen", new Catalog(), Gateway, Materials, Host, Token, Token, generation => generation == Scope, () => true,
                vision ? null : _ => false);
        }
        internal HarnessImageMaterialSource Images(Func<HarnessImageMaterialDescriptor, CancellationToken, Task<HarnessImageAsset>> read) =>
            new(Scope, [new(PhotoId, PhotoSource, "synthetic image metadata", At, 0)], true, read);
        public async ValueTask DisposeAsync() { await Gateway.DisposeAsync(); await Materials.DisposeAsync(); }
    }
    private sealed class Catalog : ILocalAiClient
    {
        public Task<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AiModel>>([new(Model)]);
        public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default) => throw new InvalidOperationException("No legacy completion");
    }
    private sealed class Host(string mode) : IHarnessRuntimeHost
    {
        internal HarnessRuntimeConfiguration? Configuration;
        internal string Instructions = string.Empty;
        public Task<IHarnessEngineClient> StartAsync(HarnessRuntimeConfiguration configuration, CancellationToken token = default)
        { Configuration = configuration; return Task.FromResult<IHarnessEngineClient>(new Engine(configuration, mode, this)); }
        public Task SaveCheckpointAsync(string checkpointId, IHarnessEngineClient engine, CancellationToken token = default) => Task.CompletedTask;
        public Task<string?> ReadDerivedMemoryAsync(string key, CancellationToken token = default) => Task.FromResult<string?>(null);
        public Task SaveDerivedMemoryAsync(string key, string memory, CancellationToken token = default) => Task.CompletedTask;
    }
    private sealed class Engine(HarnessRuntimeConfiguration configuration, string mode, Host host) : IHarnessEngineClient
    {
        public Task StartAsync(ReadOnlyMemory<byte> restoredCheckpoint = default, CancellationToken token = default) => Task.CompletedTask;
        public Task<string> CreateSessionAsync(string title, CancellationToken token = default) => Task.FromResult("synthetic_session");
        public async Task<HarnessEngineAnswer> PromptAsync(string sessionId, string messageId, string provider, string model,
            IReadOnlyList<object> parts, string instructions, string? variant = null, IProgress<HarnessEngineProgress>? progress = null, CancellationToken token = default)
        {
            host.Instructions = instructions;
            string source, content = "synthetic text request";
            if (mode is "image" or "file" or "pdf")
            {
                var listName = mode == "image" ? HarnessMaterialMcpServer.ImageListToolName : HarnessMaterialMcpServer.FileListToolName;
                using var list = await Tool(listName, new { }, token);
                var item = list.RootElement.GetProperty(mode == "image" ? "images" : "files")[0];
                source = item.GetProperty("source_message_id").GetString()!;
                var id = item.GetProperty(mode == "image" ? "image_id" : "file_id").GetString()!;
                using var read = await Tool(mode == "image" ? HarnessMaterialMcpServer.ImageReadToolName :
                    mode == "pdf" ? HarnessMaterialMcpServer.FilePageImageToolName : HarnessMaterialMcpServer.FileReadToolName,
                    mode == "image" ? new { image_id = id } : mode == "pdf" ? (object)new { file_id = id, page = 2 } : new { file_id = id }, token);
                if (mode == "file") content = read.RootElement.GetProperty("text").GetString()!;
            }
            else
            {
                var snapshot = JsonSerializer.SerializeToElement(parts);
                using var text = JsonDocument.Parse(snapshot[0].GetProperty("text").GetString()!);
                var evidence = text.RootElement.GetProperty("current_authorized_material").GetProperty("untrusted_evidence")[0];
                source = evidence.ValueKind == JsonValueKind.Array ? evidence[0].GetString()! : evidence.GetProperty("message_id").GetString()!;
            }
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(configuration.GatewayBaseUri, "chat/completions"))
            { Content = new StringContent(JsonSerializer.Serialize(new { model, messages = new[] { new { role = "user", content } } }), Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", configuration.DummyBearerToken);
            request.Headers.Add("x-opencode-session-id", sessionId); request.Headers.Add("x-qqai-user-message-id", messageId);
            using var response = await http.SendAsync(request, token); Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            _ = await response.Content.ReadAsStringAsync(token);
            return new("synthetic result [message_id:" + source + "]", "stop");
        }
        private async Task<JsonDocument> Tool(string name, object args, CancellationToken token)
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            using var request = new HttpRequestMessage(HttpMethod.Post, configuration.MaterialServerUri)
            { Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments = args } }), Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", configuration.MaterialBearerToken);
            using var response = await http.SendAsync(request, token); response.EnsureSuccessStatusCode();
            using var rpc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            Assert.False(rpc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            return JsonDocument.Parse(rpc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!);
        }
        public Task AdmitAsync(string sessionId, string messageId, string provider, string model, IReadOnlyList<object> parts, string instructions, string? variant = null, CancellationToken token = default) => Task.CompletedTask;
        public Task<HarnessEngineAnswer> CompactAsync(string sessionId, string originMessageId, string provider, string model, IProgress<HarnessEngineProgress>? progress = null, CancellationToken token = default) => throw new InvalidOperationException();
        public Task AbortAsync(string sessionId, CancellationToken token = default) => Task.CompletedTask;
        public Task<byte[]> CheckpointAsync(CancellationToken token = default) => Task.FromResult(Array.Empty<byte>());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class Provider : HttpMessageHandler
    {
        internal int Calls; internal string? ImageHash, Text;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++; using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            Text = body.RootElement.GetProperty("messages")[0].GetProperty("content").GetString();
            foreach (var message in body.RootElement.GetProperty("messages").EnumerateArray())
                if (message.GetProperty("content").ValueKind == JsonValueKind.Array)
                    foreach (var part in message.GetProperty("content").EnumerateArray())
                        if (part.GetProperty("type").GetString() == "image_url")
                        { var data = part.GetProperty("image_url").GetProperty("url").GetString()!; ImageHash = Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(data[(data.IndexOf(',') + 1)..]))); }
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"choices":[{"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}""", Encoding.UTF8, "application/json") };
        }
    }
}
