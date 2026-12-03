using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using QqAiAssistant.App.Services.Harness;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Tests.Services;

public sealed class CodexCliFullReadMaterialIsolationTests
{
    [Fact]
    public async Task ConcurrentScopesListOnlyTheirOwnMediaAndCanBeRevokedIndependently()
    {
        const string token = "synthetic-codex-full-read-material-token";
        var generation = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var firstId = new string('1', 64);
        var secondId = new string('2', 64);
        var imageSource = new HarnessImageMaterialSource(generation,
            [
                new(firstId, "message-a", "first image", now, 0) { GroupId = "group-a" },
                new(secondId, "message-b", "second image", now, 0) { GroupId = "group-b" }
            ],
            true, (_, _) => throw new InvalidOperationException("A catalog-only test cannot decode an image."));
        var fileSource = new HarnessFileMaterialSource(generation,
            [
                new(firstId, "message-a", "first.pdf", "first file", now, 1) { GroupId = "group-a" },
                new(secondId, "message-b", "second.pdf", "second file", now, 1) { GroupId = "group-b" }
            ],
            true, (_, _, _, _, _) => throw new InvalidOperationException("A catalog-only test cannot read a file."));

        await using var server = new HarnessMaterialMcpServer(_ => true, token);
        using var question = await CodexCliMaterialSession.OpenAsync(server, token, generation,
            imageSource, fileSource, () => true, CancellationToken.None);
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var codex = new CodexCliAiClient().WithMaterialTools(question.Tools);
        var first = Evidence("message-a", "group-a");
        var second = Evidence("message-b", "group-b");
        Assert.True(codex.FullReadMaterialOffer([first, second with { IsReadOnlyOverlapContext = true }]).Any);
        Assert.False(codex.FullReadMaterialOffer([Evidence("unrelated", "group-c"), second with { IsReadOnlyOverlapContext = true }]).Any);

        var open = question.Tools.OpenScope!;
        Assert.Null(open(new HashSet<string>(["group-c"], StringComparer.Ordinal)));
        using var firstScope = open(new HashSet<string>(["group-a"], StringComparer.Ordinal))!;
        using var secondScope = open(new HashSet<string>(["group-b"], StringComparer.Ordinal))!;
        Assert.NotEqual(firstScope.Tools.Url, secondScope.Tools.Url);
        var firstList = ReadListAsync(firstScope, HarnessMaterialMcpServer.ImageListToolName, "images", "image_id");
        var secondList = ReadListAsync(secondScope, HarnessMaterialMcpServer.ImageListToolName, "images", "image_id");
        var lists = await Task.WhenAll(firstList, secondList);
        Assert.Equal(firstId, lists[0]);
        Assert.Equal(secondId, lists[1]);
        Assert.Equal(firstId, await ReadListAsync(firstScope, HarnessMaterialMcpServer.FileListToolName, "files", "file_id"));
        Assert.Equal(secondId, await ReadListAsync(secondScope, HarnessMaterialMcpServer.FileListToolName, "files", "file_id"));

        using var stopFirst = new CancellationTokenSource();
        using var revokeFirst = firstScope.RevokeOnCancellation(stopFirst.Token);
        stopFirst.Cancel();
        using var denied = await CallAsync(firstScope, HarnessMaterialMcpServer.ImageListToolName);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(secondId, await ReadListAsync(secondScope, HarnessMaterialMcpServer.ImageListToolName, "images", "image_id"));

        question.Dispose();
        using var questionClosed = await CallAsync(secondScope, HarnessMaterialMcpServer.ImageListToolName);
        Assert.Equal(HttpStatusCode.Forbidden, questionClosed.StatusCode);

        AiEvidence Evidence(string id, string group) => new(id, "source", Metadata: new(group, "sender", now, []) { GroupId = group });

        async Task<string?> ReadListAsync(ScopedCodexCliMaterialTools scope, string tool, string items, string id)
        {
            using var response = await CallAsync(scope, tool);
            response.EnsureSuccessStatusCode();
            using var envelope = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            var result = envelope.RootElement.GetProperty("result");
            Assert.False(result.GetProperty("isError").GetBoolean());
            using var payload = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
            return Assert.Single(payload.RootElement.GetProperty(items).EnumerateArray()).GetProperty(id).GetString();
        }

        Task<HttpResponseMessage> CallAsync(ScopedCodexCliMaterialTools scope, string tool) =>
            client.PostAsync(scope.Tools.Url, new StringContent(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments = new { } }
            }), Encoding.UTF8, "application/json"));
    }
}
