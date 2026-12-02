using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class HarnessPrivateMaterialFactAttribute : FactAttribute
{
    public HarnessPrivateMaterialFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("QQAI_RUN_PRIVATE_ENGINE_SYNTHETIC") != "1")
            Skip = "Explicit local-only private engine integration; enable QQAI_RUN_PRIVATE_ENGINE_SYNTHETIC=1.";
    }
}

public sealed class HarnessPrivateMaterialIntegrationTests
{
    private const string InlineText = "SYNTHETIC_DIRECT_MESSAGE_46cf92";
    private const string FileText = "SYNTHETIC_CSHARP_MATERIAL_CANARY_6dbe9247";
    private static readonly string FileId = new('B', 64);

    [HarnessPrivateMaterialFact]
    public async Task PrivateExecutableUsesTheRealCSharpMaterialServerAndBudgetGatewayWithOnlyAMockProvider()
    {
        const string dummy = "synthetic-private-material-gateway-token";
        var scope = Guid.Parse("64744c0b-33bd-46ac-925f-3d947a674927");
        var profile = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "harness-csharp-material-" + Guid.NewGuid().ToString("N"));
        foreach (var name in new[] { "work", "temp", "config", "data", "cache", "state", "home" }) Directory.CreateDirectory(Path.Combine(profile, name));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var materials = new HarnessMaterialMcpServer(generation => generation == scope, dummy);
        await materials.StartAsync(timeout.Token);
        var files = new HarnessFileMaterialSource(scope,
            [new(FileId, "source_canary", "synthetic.txt", "合成群文件", DateTimeOffset.UnixEpoch, 0)], true,
            (item, unit, _, _, _) => Task.FromResult(new HarnessFileMaterialPage(item.Id, item.SourceMessageId,
                unit, "第 1 段", FileText, null, null, 1, false, "")));
        var material = materials.RegisterMaterialSet(scope, [], images: null, files: new(files, id => id));
        var upstream = new MockProvider();
        await using var gateway = new HarnessProviderGateway(new(generation => generation == scope), (binding, kind) =>
            new(HarnessProviderGateway.GetApprovedEndpoint(binding.Provider, kind), "sk-synthetic-never-a-real-provider-key"), dummy, upstream);
        await gateway.StartAsync(timeout.Token);
        var lease = gateway.BeginRootQuestion(new("ses_integration_root", "msg_integration_root", scope, "qwen", "qwen3.8-max", "none",
            [HarnessLocalAiClient.FileListTool, HarnessLocalAiClient.FileReadTool], maximumOutputTokens: 128), providerAllowed: true);
        var config = HarnessRuntimeHost.BuildConfiguration(new("qwen", "qwen3.8-max", "none", 128,
            gateway.QuestionBaseUri(lease), dummy, material.Url, dummy, false, new string('A', 64)) { EnableFileTools = true });
        await using var engine = new HarnessEngineClient(new(HarnessEngineArtifact.ExecutablePath, HarnessEngineArtifact.Sha256, profile, config,
            ["qwen/qwen3.8-max"], "synthetic-private-engine-password-00000000000000000"));
        await engine.StartAsync(token: timeout.Token);
        var session = await engine.CreateSessionAsync("Synthetic C# MCP integration", timeout.Token);
        var message = "msg_synthetic_material_" + Guid.NewGuid().ToString("N");
        gateway.RegisterAlias(lease, session, message);
        HarnessEngineAnswer answer;
        try
        {
            answer = await engine.PromptAsync(session, message, "qwen", "qwen3.8-max",
                [new { type = "text", text = $"Selected message: {InlineText}. Read file {FileId} and cite its source." }],
                "Only use the parent-selected material MCP. Never use files or network tools.", token: timeout.Token);
        }
        catch (LocalAiException error)
        {
            using var diagnosticTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            string nativeError;
            try
            {
                using var messages = await engine.ReadMessagesAsync(session, diagnosticTimeout.Token);
                nativeError = string.Join(", ", messages.RootElement.EnumerateArray()
                    .Where(item => item.GetProperty("info").TryGetProperty("error", out _))
                    .Select(item => item.GetProperty("info").GetProperty("error").GetRawText()));
            }
            catch (Exception diagnosticError) { nativeError = diagnosticError.GetType().Name; }
            throw new Xunit.Sdk.XunitException($"Synthetic material round failed on {HarnessEngineArtifact.Version}: {error.Code}, " +
                $"mock calls={upstream.Calls}, budget={gateway.GetStatus(lease)}, native error={nativeError}");
        }
        Assert.Contains("SYNTHETIC_MATERIAL_OK", answer.Text, StringComparison.Ordinal);
        Assert.Contains("[message_id:source_canary]", answer.Text, StringComparison.Ordinal);
        Assert.True(upstream.SawMaterialResult);
        Assert.Equal(2, upstream.Calls);
        Assert.Equal(220, gateway.GetStatus(lease).ActualTotalTokens);
        Assert.Equal(2, gateway.GetStatus(lease).UsageReportedRequests);
        Assert.Equal(1, files.ReadStatus.ReturnedPages);
        Assert.Contains("source_canary", files.ReturnedSourceMessageIds);
        gateway.CompleteQuestion(lease);
    }

    private sealed class MockProvider : HttpMessageHandler
    {
        internal int Calls; internal bool SawMaterialResult;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            var messages = body.RootElement.GetProperty("messages");
            Assert.Contains(InlineText, messages.GetRawText(), StringComparison.Ordinal);
            var hadTool = messages.EnumerateArray().Any(message => message.GetProperty("role").GetString() == "tool");
            object delta;
            if (!hadTool)
            {
                var names = body.RootElement.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("function").GetProperty("name").GetString()).ToArray();
                Assert.DoesNotContain(FileText, messages.GetRawText(), StringComparison.Ordinal);
                Assert.Contains(HarnessLocalAiClient.FileReadTool, names);
                delta = new { tool_calls = new[] { new { index = 0, id = "call_synthetic_material", type = "function",
                    function = new { name = HarnessLocalAiClient.FileReadTool, arguments = JsonSerializer.Serialize(new { file_id = FileId, unit = 1 }) } } } };
            }
            else
            {
                SawMaterialResult = messages.EnumerateArray().Any(message => message.GetProperty("role").GetString() == "tool" &&
                    message.GetRawText().Contains(FileText, StringComparison.Ordinal) &&
                    message.GetRawText().Contains("source_canary", StringComparison.Ordinal));
                Assert.True(SawMaterialResult);
                delta = new { content = "SYNTHETIC_MATERIAL_OK [message_id:source_canary]" };
            }
            string Chunk(object value) => "data: " + JsonSerializer.Serialize(value) + "\n\n";
            var text = Chunk(new { id = "chatcmpl_synthetic_material", @object = "chat.completion.chunk", created = 1, model = "qwen3.8-max",
                choices = new[] { new { index = 0, delta, finish_reason = (string?)null } } }) +
                Chunk(new { id = "chatcmpl_synthetic_material", @object = "chat.completion.chunk", created = 1, model = "qwen3.8-max",
                    choices = new[] { new { index = 0, delta = new { }, finish_reason = hadTool ? "stop" : "tool_calls" } } }) +
                Chunk(new { id = "chatcmpl_synthetic_material", @object = "chat.completion.chunk", created = 1, model = "qwen3.8-max",
                    choices = Array.Empty<object>(), usage = new { prompt_tokens = 100, completion_tokens = 10, total_tokens = 110 } }) + "data: [DONE]\n\n";
            return new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/event-stream") };
        }
    }
}
