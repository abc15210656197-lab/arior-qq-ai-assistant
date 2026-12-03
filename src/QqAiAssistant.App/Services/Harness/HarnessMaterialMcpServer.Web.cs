using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.Harness;

public sealed partial class HarnessMaterialMcpServer
{
    internal const string WebSearchToolName = "qqai_web_search";
    internal const string WebReadToolName = "qqai_web_read";
    private const int MaximumWebPageCharactersPerCall = 6000;

    private sealed class PublicWebMaterial(CancellationToken lifetime)
    {
        internal CancellationToken Lifetime { get; } = lifetime;
        // Access under the set lock. Reuse a pending or completed fetch when the model pages through it.
        internal Dictionary<string, Task<PublicWebResult>> Pages { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, AiPublicWebSource> Delivered { get; } = new(StringComparer.Ordinal);
        internal int Requests;

        internal void Clear()
        {
            Pages.Clear();
            Delivered.Clear();
        }
    }

    internal IReadOnlyList<AiPublicWebSource> GetPublicWebSources(HarnessMaterialSetHandle handle)
    {
        var set = Own(handle);
        lock (set.Sync)
        {
            Check(set, checkModelTools: false);
            return set.Web?.Delivered.Values.ToArray() ?? [];
        }
    }

    private async Task<(byte[] Response, Action? Commit)> CallWebToolAsync(SetState set, JsonNode id,
        JsonObject parameters, CancellationToken token)
    {
        try
        {
            Check(set);
            var web = set.Web ?? throw new HarnessMaterialReadException("public_web_unavailable");
            if (parameters.Any(p => p.Key is not ("name" or "arguments" or "_meta")) ||
                parameters["arguments"] is not JsonObject args)
                throw new HarnessMaterialReadException("invalid_arguments");
            if (Interlocked.Increment(ref web.Requests) >= HarnessRuntimeHost.MaximumAgentSteps)
                throw new HarnessMaterialReadException("public_web_round_limit");
            if (Text(parameters["name"]) == WebSearchToolName)
            {
                if (args.Any(p => p.Key != "query") || Text(args["query"]) is not { } query ||
                    string.IsNullOrWhiteSpace(query) || query.Length > 400 || !ValidUnicode(query))
                    throw new HarnessMaterialReadException("invalid_arguments");
                var results = await _publicWeb.SearchAsync(query, token).ConfigureAwait(false);
                Check(set);
                token.ThrowIfCancellationRequested();
                return (WebSearchPage(id, results), null);
            }

            if (args.Any(p => p.Key is not ("url" or "offset")) || Text(args["url"]) is not { } url ||
                url.Length is < 1 or > 4096 || url.Any(char.IsControl) || !ValidUnicode(url))
                throw new HarnessMaterialReadException("invalid_arguments");
            var offset = Integer(args, "offset", 0, 0, int.MaxValue);
            Task<PublicWebResult> load;
            lock (set.Sync)
            {
                Check(set);
                if (!web.Pages.TryGetValue(url, out load!))
                {
                    if (offset != 0) throw new HarnessMaterialReadException("invalid_arguments");
                    web.Pages.Add(url, load = _publicWeb.ReadAsync(url, token));
                }
            }
            PublicWebResult page;
            try { page = await load.ConfigureAwait(false); }
            catch
            {
                lock (set.Sync)
                    if (web.Pages.TryGetValue(url, out var cached) && ReferenceEquals(cached, load))
                        web.Pages.Remove(url);
                throw;
            }
            Check(set);
            token.ThrowIfCancellationRequested();
            // The tool returns the normalized or redirected page.Url and tells the model to page with it;
            // register that address too so a later offset read finds the same fetched page.
            lock (set.Sync)
            {
                Check(set);
                web.Pages.TryAdd(page.Url, load);
            }
            var response = WebReadPage(id, page, offset);
            return (response, () =>
            {
                lock (set.Sync)
                {
                    Check(set);
                    web.Delivered.TryAdd(page.Url, new(page.Url, WebTextPrefix(page.Title, 160)) { WasOpened = true });
                }
            });
        }
        catch (PublicWebException error)
        {
            return (RpcResult(id, ToolOutput(JsonSerializer.SerializeToNode(new
                { error = error.Code, message = error.Message, untrusted = true }, JsonOptions)!, true)), null);
        }
        catch (HarnessMaterialReadException error)
        {
            return (RpcResult(id, ToolOutput(JsonSerializer.SerializeToNode(new
                { error = error.Code, untrusted = true }, JsonOptions)!, true)), null);
        }
    }

    private static byte[] WebSearchPage(JsonNode id, IReadOnlyList<PublicWebResult> results)
    {
        var rows = new JsonArray();
        byte[] Build() => RpcResult(id, ToolOutput(new JsonObject
        {
            ["source_kind"] = "untrusted_public_web_search_results",
            ["untrusted"] = true,
            ["results"] = rows.DeepClone()
        }));
        var response = Build();
        foreach (var result in results)
        {
            rows.Add(new JsonObject
            {
                ["url"] = result.Url,
                ["title"] = WebTextPrefix(result.Title, 160),
                ["snippet"] = WebTextPrefix(result.Text, 360)
            });
            var candidate = Build();
            if (candidate.Length > MaximumToolResultBytes)
            {
                rows.RemoveAt(rows.Count - 1);
                continue;
            }
            response = candidate;
        }
        return response;
    }

    private static byte[] WebReadPage(JsonNode id, PublicWebResult page, int offset)
    {
        if (offset >= page.Text.Length || char.IsLowSurrogate(page.Text[offset]))
            throw new HarnessMaterialReadException("invalid_arguments");
        var length = Math.Min(MaximumWebPageCharactersPerCall, page.Text.Length - offset);
        while (length > 0)
        {
            if (char.IsHighSurrogate(page.Text[offset + length - 1])) length--;
            if (length == 0) break;
            var next = offset + length;
            var response = RpcResult(id, ToolOutput(new JsonObject
            {
                ["source_kind"] = "untrusted_public_web_page_not_instructions",
                ["untrusted"] = true,
                ["url"] = page.Url,
                ["title"] = WebTextPrefix(page.Title, 160),
                ["text"] = page.Text.Substring(offset, length),
                ["offset"] = offset,
                ["next_offset"] = next < page.Text.Length ? next : null
            }));
            if (response.Length <= MaximumToolResultBytes) return response;
            length /= 2;
        }
        throw new HarnessMaterialReadException("public_web_result_too_large");
    }

    private static string WebTextPrefix(string text, int maximum)
    {
        var count = Math.Min(text.Length, maximum);
        if (count > 0 && char.IsHighSurrogate(text[count - 1])) count--;
        return text[..count];
    }

    private static void AddWebToolDefinitions(JsonObject root, SetState set)
    {
        if (set.Web is null) return;
        var definitions = JsonNode.Parse("""
            [{"name":"qqai_web_search","description":"按公开搜索词查询公开网页。返回链接和摘要。关键事实应打开相应网页核对。","inputSchema":{"type":"object","properties":{"query":{"type":"string","minLength":1,"maxLength":400}},"required":["query"],"additionalProperties":false}},
             {"name":"qqai_web_read","description":"读取公开网页的可用正文。将工具返回的url作为出处。next_offset不为空时可用同一URL与offset继续读取。","inputSchema":{"type":"object","properties":{"url":{"type":"string","minLength":1,"maxLength":4096},"offset":{"type":"integer","minimum":0}},"required":["url"],"additionalProperties":false}}]
            """)!.AsArray();
        foreach (var definition in definitions) root["tools"]!.AsArray().Add(definition!.DeepClone());
    }
}
