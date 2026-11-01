using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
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
    [HarnessPrivateMaterialFact]
    public async Task PrivateExecutableUsesTheRealCSharpMaterialServerAndBudgetGatewayWithOnlyAMockProvider()
    {
        const string exe = @"D:\QQ-AI-Assistant\Toolchain\OpenCode\1.19.4-qqai.1\qqai-opencode.exe";
        const string dummy = "synthetic-private-material-gateway-token";
        const string canary = "SYNTHETIC_CSHARP_MATERIAL_CANARY_6dbe9247";
        var scope = Guid.Parse("64744c0b-33bd-46ac-925f-3d947a674927");
        var profile = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "harness-csharp-material-" + Guid.NewGuid().ToString("N"));
        foreach (var name in new[] { "work", "temp", "config", "data", "cache", "state", "home" }) Directory.CreateDirectory(Path.Combine(profile, name));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var materials = new HarnessMaterialMcpServer(generation => generation == scope, dummy);
        await materials.StartAsync(timeout.Token);
        var material = materials.RegisterMaterialSet(scope, [new("source_canary", canary, "本机合成材料 · 第1段")]);
        var upstream = new MockProvider(canary);
        await using var gateway = new HarnessProviderGateway(new(generation => generation == scope), (binding, kind) =>
            new(HarnessProviderGateway.GetApprovedEndpoint(binding.Provider, kind), "sk-synthetic-never-a-real-provider-key"), dummy, upstream);
        await gateway.StartAsync(timeout.Token);
        var config = JsonSerializer.Serialize(new
        {
            model = "synthetic/qwen3.8-max", small_model = "synthetic/qwen3.8-max", default_agent = "qqai",
            enabled_providers = new[] { "synthetic" },
            provider = new Dictionary<string, object>
            {
                ["synthetic"] = new
                {
                    npm = "@ai-sdk/openai-compatible", name = "Synthetic local gateway only",
                    options = new { baseURL = gateway.BaseUri.AbsoluteUri.TrimEnd('/'), apiKey = dummy },
                    models = new Dictionary<string, object> { ["qwen3.8-max"] = new
                    { name = "Synthetic", tool_call = true, limit = new { context = 32_000, output = 128 } } }
                }
            },
            permission = new Dictionary<string, string> { ["*"] = "deny", ["materials_*"] = "allow" },
            agent = new { qqai = new { mode = "primary", permission = new Dictionary<string, string> { ["*"] = "deny", ["materials_*"] = "allow" } } },
            mcp = new { materials = new
            { type = "remote", url = material.Url.AbsoluteUri, enabled = true, oauth = false,
                headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + dummy } } },
            compaction = new { auto = true, prune = false }
        });
        await using var file = File.OpenRead(exe);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, timeout.Token));
        await file.DisposeAsync();
        await using var engine = new HarnessEngineClient(new(exe, hash, profile, config,
            ["synthetic/qwen3.8-max"], "synthetic-private-engine-password-00000000000000000"));
        await engine.StartAsync(token: timeout.Token);
        var session = await engine.CreateSessionAsync("Synthetic C# MCP integration", timeout.Token);
        var message = "msg_synthetic_material_" + Guid.NewGuid().ToString("N");
        var lease = gateway.BeginRootQuestion(new(session, message, scope, "qwen", "qwen3.8-max", "none",
            ["materials_qqai_material_list", "materials_qqai_material_read"], maximumOutputTokens: 128), providerAllowed: true);
        var answer = await engine.PromptAsync(session, message, "synthetic", "qwen3.8-max",
            [new { type = "text", text = "Read source_canary through materials_qqai_material_read, then answer with its source ID." }],
            "Only use the parent-selected material MCP. Never use files or network tools.", token: timeout.Token);
        Assert.Contains("SYNTHETIC_MATERIAL_OK", answer.Text, StringComparison.Ordinal);
        Assert.Contains("[message_id:source_canary]", answer.Text, StringComparison.Ordinal);
        Assert.True(upstream.SawMaterialResult);
        Assert.Equal(2, upstream.Calls);
        Assert.Equal(220, gateway.GetStatus(lease).ActualTotalTokens);
        Assert.Equal(2, gateway.GetStatus(lease).UsageReportedRequests);
        Assert.True(materials.GetReadCoverage(material).IsComplete);
        gateway.CompleteQuestion(lease);
    }

    private sealed class MockProvider(string canary) : HttpMessageHandler
    {
        internal int Calls; internal bool SawMaterialResult;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            var messages = body.RootElement.GetProperty("messages");
            var hadTool = messages.EnumerateArray().Any(message => message.GetProperty("role").GetString() == "tool");
            object delta;
            if (!hadTool)
            {
                var names = body.RootElement.GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("function").GetProperty("name").GetString()).ToArray();
                Assert.Contains("materials_qqai_material_read", names);
                delta = new { tool_calls = new[] { new { index = 0, id = "call_synthetic_material", type = "function",
                    function = new { name = "materials_qqai_material_read", arguments = "{\"unit_id\":\"source_canary\",\"offset\":0,\"max_bytes\":7000}" } } } };
            }
            else
            {
                SawMaterialResult = messages.GetRawText().Contains(canary, StringComparison.Ordinal);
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
