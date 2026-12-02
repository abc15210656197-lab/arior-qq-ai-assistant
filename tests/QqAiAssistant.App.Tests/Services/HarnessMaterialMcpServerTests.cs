using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class HarnessMaterialMcpServerTests
{
    private const string Token = "synthetic-material-test-token";
    private static readonly Guid Scope = Guid.Parse("d771ffb3-0245-455c-bd18-eb0b4d1f822c");

    [Fact]
    public async Task CapacityCountsLiveSetsAndRevokedHandlesRemainClosed()
    {
        await using var server = new HarnessMaterialMcpServer(_ => true, Token);
        await server.StartAsync();
        var sets = Enumerable.Range(0, 4096).Select(_ => server.RegisterMaterialSet(Scope, [])).ToArray();
        Assert.Equal("material_limit", Assert.Throws<HarnessMaterialReadException>(() => server.RegisterMaterialSet(Scope, [])).Code);
        foreach (var set in sets) server.Revoke(set);
        var replacement = server.RegisterMaterialSet(Scope, []);
        server.Revoke(sets[0]);
        Assert.Equal("material_scope_revoked", Assert.Throws<HarnessMaterialReadException>(() => server.GetReadCoverage(sets[0])).Code);
        Assert.Equal(0, server.GetReadCoverage(replacement).TotalUnits);
    }

    [Fact]
    public async Task StreamableHttpInitializesAndAdvertisesNoMaterialPagingTools()
    {
        await using var server = new HarnessMaterialMcpServer(_ => true, Token);
        await server.StartAsync();
        var set = server.RegisterMaterialSet(Scope, [new("source_one", "原文", "文件 · 第1页")]);
        using var client = Client();
        using var initialized = await Rpc(client, set, "initialize", new { protocolVersion = "2025-03-26", capabilities = new { }, clientInfo = new { name = "synthetic", version = "1" } });
        Assert.Equal("2025-03-26", initialized.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
        using var tools = await Rpc(client, set, "tools/list", new { });
        var definitions = tools.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        // The material is sent in full with every request; advertising paging tools only invited
        // re-reading it, and each extra round resent the whole material.
        Assert.Empty(definitions);
        using var notification = new HttpRequestMessage(HttpMethod.Post, set.Url)
        { Content = JsonContent(new { jsonrpc = "2.0", method = "notifications/initialized" }) };
        using var accepted = await client.SendAsync(notification);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Empty(await accepted.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task ReadOnlyOverlapIsIdentifiableAndExcludedFromMaterialReadCoverage()
    {
        await using var server = new HarnessMaterialMcpServer(_ => true, Token);
        await server.StartAsync();
        var context = new AiEvidence("earlier", "前批只读语境") { IsReadOnlyOverlapContext = true };
        var responsible = new AiEvidence("sliced", "本批责任区") { ReadOnlyOverlapPrefix = "上一片末尾" };
        var set = server.RegisterMaterialSet(Scope, [context, responsible]);
        using var client = Client();
        using var list = await Rpc(client, set, "tools/call", new { name = "qqai_material_list", arguments = new { } });
        using var listing = Payload(list);
        Assert.Equal(2, listing.RootElement.GetProperty("total_units").GetInt32());
        Assert.Equal(1, listing.RootElement.GetProperty("responsible_units").GetInt32());
        Assert.True(listing.RootElement.GetProperty("units")[0].GetProperty("is_read_only_overlap_context").GetBoolean());

        using var overlap = await Rpc(client, set, "tools/call",
            new { name = "qqai_material_read", arguments = new { unit_id = context.MessageId } });
        using var overlapPayload = Payload(overlap);
        Assert.True(overlapPayload.RootElement.GetProperty("is_read_only_overlap_context").GetBoolean());
        Assert.Equal(context.Text, overlapPayload.RootElement.GetProperty("text").GetString());
        Assert.Equal(new HarnessMaterialReadCoverage(1, 0, responsible.Text.Length, 0), server.GetReadCoverage(set));

        using var read = await Rpc(client, set, "tools/call",
            new { name = "qqai_material_read", arguments = new { unit_id = responsible.MessageId } });
        using var payload = Payload(read);
        Assert.Equal(responsible.MessageId, payload.RootElement.GetProperty("unit_id").GetString());
        Assert.Equal(responsible.Text, payload.RootElement.GetProperty("text").GetString());
        Assert.Equal(responsible.ReadOnlyOverlapPrefix, payload.RootElement.GetProperty("read_only_overlap_prefix").GetString());
        await WaitCoverage(server, set);
        Assert.Equal(new HarnessMaterialReadCoverage(1, 1, responsible.Text.Length, responsible.Text.Length), server.GetReadCoverage(set));
    }

    [Fact]
    public async Task CjkEmojiAndQuotesRoundTripInUnicodeCompletePagesUnderTheEntireEightKiBEnvelope()
    {
        var original = string.Concat(Enumerable.Repeat("甲😀乙\"\\\n", 3500));
        var label = string.Concat(Enumerable.Repeat("文档\"\n", 120));
        await using var server = new HarnessMaterialMcpServer(_ => true, Token);
        await server.StartAsync();
        var set = server.RegisterMaterialSet(Scope, [new("attachment_unit_one", original, label)]);
        using var client = Client();
        var rebuilt = new StringBuilder();
        var offset = 0; var pages = 0;
        while (true)
        {
            using var request = Request(set, "tools/call", new { name = "qqai_material_read", arguments = new { unit_id = "attachment_unit_one", offset, max_bytes = 7000 } });
            using var response = await client.SendAsync(request);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Assert.InRange(bytes.Length, 1, HarnessMaterialMcpServer.MaximumToolResultBytes);
            using var rpc = JsonDocument.Parse(bytes);
            using var payload = Payload(rpc);
            var page = payload.RootElement.GetProperty("text").GetString()!;
            Assert.InRange(Encoding.UTF8.GetByteCount(page), 1, 7000);
            Assert.False(char.IsLowSurrogate(page[0]));
            Assert.False(char.IsHighSurrogate(page[^1]));
            Assert.Equal(label, payload.RootElement.GetProperty("source_label").GetString());
            Assert.Equal(offset, payload.RootElement.GetProperty("offset").GetInt32());
            Assert.True(payload.RootElement.GetProperty("untrusted").GetBoolean());
            Assert.Equal("attachment_unit_one", payload.RootElement.GetProperty("unit_id").GetString());
            rebuilt.Append(page); pages++;
            Assert.True(pages < 100);
            if (payload.RootElement.GetProperty("next_offset").ValueKind == JsonValueKind.Null) break;
            var next = payload.RootElement.GetProperty("next_offset").GetInt32();
            Assert.Equal(offset + page.Length, next); offset = next;
        }
        Assert.Equal(original, rebuilt.ToString());
        Assert.True(pages > 1);
        await WaitCoverage(server, set);
        Assert.True(server.GetReadCoverage(set).IsComplete);
    }

    [Fact]
    public async Task ListingPagesAreAlsoDynamicallyBoundedWithoutDroppingUnits()
    {
        var sources = Enumerable.Range(0, 40).Select(index => new AiEvidence("source_" + index, "资料", new string('界', 1000))).ToArray();
        await using var server = new HarnessMaterialMcpServer(_ => true, Token);
        await server.StartAsync(); var set = server.RegisterMaterialSet(Scope, sources);
        using var client = Client();
        var ids = new List<string>(); var offset = 0;
        while (true)
        {
            using var request = Request(set, "tools/call", new { name = "qqai_material_list", arguments = new { offset, maximum_results = 100 } });
            using var response = await client.SendAsync(request);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Assert.True(bytes.Length <= 8192);
            using var rpc = JsonDocument.Parse(bytes); using var payload = Payload(rpc);
            ids.AddRange(payload.RootElement.GetProperty("units").EnumerateArray().Select(unit => unit.GetProperty("unit_id").GetString()!));
            if (payload.RootElement.GetProperty("next_offset").ValueKind == JsonValueKind.Null) break;
            var next = payload.RootElement.GetProperty("next_offset").GetInt32(); Assert.True(next > offset); offset = next;
        }
        Assert.Equal(sources.Select(source => source.MessageId), ids);
        Assert.Equal(0, server.GetReadCoverage(set).ReturnedCharacters);
    }

    [Fact]
    public async Task EachSetFreezesItsOwnEvidenceAndCannotReadOtherSets()
    {
        await using var server = new HarnessMaterialMcpServer(_ => true, Token);
        await server.StartAsync();
        var input = new List<AiEvidence> { new("source_one", "捕获原文", "第1页") };
        var one = server.RegisterMaterialSet(Scope, input);
        input[0] = new("source_one", "修改后的正文", "其他页");
        var two = server.RegisterMaterialSet(Scope, [new("source_two", "另一批", "第2页")]);
        Assert.NotEqual(one.Url, two.Url);
        using var client = Client();
        using var read = await Rpc(client, one, "tools/call", new { name = "qqai_material_read", arguments = new { unit_id = "source_one" } });
        using var payload = Payload(read);
        Assert.Equal("捕获原文", payload.RootElement.GetProperty("text").GetString());
        using var denied = await Rpc(client, two, "tools/call", new { name = "qqai_material_read", arguments = new { unit_id = "source_one" } });
        Assert.True(denied.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.DoesNotContain("捕获原文", denied.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("qqai_material_read_extra", "{\"unit_id\":\"source_one\"}")]
    [InlineData("qqai_material_read", "{\"unit_id\":\"source_one\",\"path\":\"synthetic-private-path\"}")]
    [InlineData("qqai_material_read", "{\"unit_id\":\"source_one\",\"max_bytes\":7001}")]
    [InlineData("qqai_material_read", "{\"unit_id\":\"source_one\",\"offset\":-1}")]
    [InlineData("qqai_material_read", "{\"unit_id\":\"source_one\",\"offset\":2}")]
    public async Task ExactNamesClosedArgumentsAndUnicodeOffsetsAreEnforced(string name, string arguments)
    {
        await using var server = new HarnessMaterialMcpServer(_ => true, Token);
        await server.StartAsync(); var set = server.RegisterMaterialSet(Scope, [new("source_one", "甲😀乙", "原文")]);
        using var client = Client();
        using var result = await Rpc(client, set, "tools/call", new JsonObject { ["name"] = name, ["arguments"] = JsonNode.Parse(arguments) });
        Assert.True(result.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.DoesNotContain("synthetic-private-path", result.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0, server.GetReadCoverage(set).ReturnedCharacters);
    }

    [Fact]
    public async Task AuthorizationIsRecheckedAfterPreparingAResultBeforeAnyOriginalTextIsSent()
    {
        var checks = 0;
        await using var server = new HarnessMaterialMcpServer(_ => Interlocked.Increment(ref checks) < 4, Token);
        await server.StartAsync(); var set = server.RegisterMaterialSet(Scope, [new("source_one", "never-send-this-private-original", "原文")]);
        using var client = Client(); using var request = Request(set, "tools/call", new { name = "qqai_material_read", arguments = new { unit_id = "source_one" } });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain("never-send-this-private-original", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WrongTokensAndRevokedUrlsReturnNoMaterialAndNoFileOrNetworkTools()
    {
        await using var server = new HarnessMaterialMcpServer(_ => true, Token);
        await server.StartAsync(); var set = server.RegisterMaterialSet(Scope, [new("source_one", "private material", "原文")]);
        using var client = Client(); client.DefaultRequestHeaders.Authorization = new("Bearer", "wrong-synthetic-token");
        using var badRequest = Request(set, "tools/list", new { }); using var bad = await client.SendAsync(badRequest);
        Assert.Equal(HttpStatusCode.Forbidden, bad.StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        server.Revoke(set);
        using var revokedRequest = Request(set, "tools/call", new { name = "qqai_material_read", arguments = new { unit_id = "source_one" } });
        using var revoked = await client.SendAsync(revokedRequest);
        Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
        Assert.DoesNotContain("private material", await revoked.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublicWebToolsAreSeparateAndOnlyDeliveredBodiesBecomeSources()
    {
        var text = string.Concat(Enumerable.Repeat("甲😀乙\"\\\n", 875));
        var web = new PublicWebFixture(text);
        await using var server = new HarnessMaterialMcpServer(scope => scope == Scope, Token, web);
        await server.StartAsync();
        var privateSet = server.RegisterMaterialSet(Scope, [new("local", "synthetic private original")]);
        using var publicLifetime = new CancellationTokenSource();
        var publicSet = server.RegisterPublicWebSet(Guid.NewGuid(), publicLifetime.Token);
        using var client = Client();
        using var privateTools = await Rpc(client, privateSet, "tools/list", new { });
        Assert.Empty(privateTools.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray());
        using var deniedSearch = await Rpc(client, privateSet, "tools/call",
            new { name = "qqai_web_search", arguments = new { query = "local synthetic term" } });
        Assert.True(deniedSearch.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(0, web.Searches);

        using var publicTools = await Rpc(client, publicSet, "tools/list", new { });
        Assert.Equal(new[] { "qqai_web_search", "qqai_web_read" }, publicTools.RootElement
            .GetProperty("result").GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString()));
        using var deniedPrivate = await Rpc(client, publicSet, "tools/call",
            new { name = "qqai_material_read", arguments = new { unit_id = "local" } });
        Assert.True(deniedPrivate.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        using var search = await Rpc(client, publicSet, "tools/call",
            new { name = "qqai_web_search", arguments = new { query = "public synthetic term" } });
        using var results = Payload(search);
        Assert.Equal(PublicWebFixture.Url, results.RootElement.GetProperty("results")[0].GetProperty("url").GetString());
        Assert.Empty(server.GetPublicWebSources(publicSet));

        var recoveredText = new StringBuilder();
        var offset = 0;
        do
        {
            using var request = Request(publicSet, "tools/call",
                new { name = "qqai_web_read", arguments = new { url = PublicWebFixture.Url, offset } });
            using var response = await client.SendAsync(request);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            Assert.InRange(bytes.Length, 1, HarnessMaterialMcpServer.MaximumToolResultBytes);
            using var json = JsonDocument.Parse(bytes);
            using var page = Payload(json);
            recoveredText.Append(page.RootElement.GetProperty("text").GetString());
            var next = page.RootElement.GetProperty("next_offset");
            offset = next.ValueKind == JsonValueKind.Null ? 0 : next.GetInt32();
        } while (offset != 0);
        Assert.Equal(text, recoveredText.ToString());
        Assert.Equal(1, web.Reads);
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (server.GetPublicWebSources(publicSet).Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(5);
        Assert.Equal(new AiPublicWebSource(PublicWebFixture.Url, "Real synthetic title") { WasOpened = true },
            Assert.Single(server.GetPublicWebSources(publicSet)));
        await publicLifetime.CancelAsync();
        using var expiredRequest = Request(publicSet, "tools/list", new { });
        using var expired = await client.SendAsync(expiredRequest);
        Assert.Equal(HttpStatusCode.Forbidden, expired.StatusCode);
    }

    [Fact]
    public async Task OverlappingReadsDoNotInflateCoverageAndNewSetsHaveIndependentCoverage()
    {
        await using var server = new HarnessMaterialMcpServer(_ => true, Token);
        await server.StartAsync(); var set = server.RegisterMaterialSet(Scope, [new("source_one", "abcdefghij", "原文")]);
        using var client = Client();
        using var first = await Rpc(client, set, "tools/call", new { name = "qqai_material_read", arguments = new { unit_id = "source_one", offset = 0, max_bytes = 6 } });
        using var overlap = await Rpc(client, set, "tools/call", new { name = "qqai_material_read", arguments = new { unit_id = "source_one", offset = 3, max_bytes = 7 } });
        await WaitCoverage(server, set);
        Assert.Equal(10, server.GetReadCoverage(set).ReturnedCharacters);
        Assert.True(server.GetReadCoverage(set).IsComplete);
        var another = server.RegisterMaterialSet(Scope, [new("source_one", "abcdefghij", "原文")]);
        Assert.Equal(0, server.GetReadCoverage(another).ReturnedCharacters);
    }

    private static HttpClient Client()
    {
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token); return client;
    }
    private static StringContent JsonContent(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");
    private static HttpRequestMessage Request(HarnessMaterialSetHandle set, string method, object parameters) => new(HttpMethod.Post, set.Url)
    { Content = JsonContent(new { jsonrpc = "2.0", id = 1, method, @params = parameters }) };
    private static async Task<JsonDocument> Rpc(HttpClient client, HarnessMaterialSetHandle set, string method, object parameters)
    {
        using var request = Request(set, method, parameters); using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode(); return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
    }
    private static JsonDocument Payload(JsonDocument result)
    {
        Assert.False(result.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        return JsonDocument.Parse(result.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!);
    }
    private static async Task WaitCoverage(HarnessMaterialMcpServer server, HarnessMaterialSetHandle set)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!server.GetReadCoverage(set).IsComplete && DateTime.UtcNow < deadline) await Task.Delay(5);
    }

    private sealed class PublicWebFixture(string page) : IPublicWebService
    {
        internal const string Url = "https://example.com/article";
        internal int Searches;
        internal int Reads;
        public Task<IReadOnlyList<PublicWebResult>> SearchAsync(string query, CancellationToken token)
        {
            Interlocked.Increment(ref Searches);
            return Task.FromResult<IReadOnlyList<PublicWebResult>>([new(Url, "Synthetic search title", query)]);
        }
        public Task<PublicWebResult> ReadAsync(string url, CancellationToken token)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult(new PublicWebResult(url, "Real synthetic title", page));
        }
    }
}
