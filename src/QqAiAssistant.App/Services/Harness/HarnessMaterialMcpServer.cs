using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using QqAiAssistant.App.Services.LocalAi;

namespace QqAiAssistant.App.Services.Harness;

public sealed class HarnessMaterialSetHandle
{
    internal HarnessMaterialSetHandle(HarnessMaterialMcpServer owner, Guid scope, Uri baseUri, int count)
    { Owner = owner; ScopeGeneration = scope; Url = new(baseUri, Id.ToString("N")); UnitCount = count; }
    internal HarnessMaterialMcpServer Owner { get; }
    public Guid Id { get; } = Guid.NewGuid();
    public Guid ScopeGeneration { get; }
    public Uri Url { get; }
    public int UnitCount { get; }
    public override string ToString() => "Scope-bound material set";
}

/// <summary>Tool-return coverage only; this does not prove that an LLM received or understood the text.</summary>
public sealed record HarnessMaterialReadCoverage(int TotalUnits, int FullyReturnedUnits,
    long TotalCharacters, long ReturnedCharacters)
{
    public bool IsComplete => FullyReturnedUnits == TotalUnits && ReturnedCharacters == TotalCharacters;
}

public sealed class HarnessMaterialReadException(string code) : Exception("授权材料暂不可读，或材料分页参数无效。")
{ public string Code { get; } = code; }

/// <summary>Stateless streamable-HTTP MCP over immutable, parent-selected in-memory evidence only.</summary>
public sealed partial class HarnessMaterialMcpServer : IAsyncDisposable
{
    public const string ListToolName = "qqai_material_list";
    public const string ReadToolName = "qqai_material_read";
    public const int MaximumToolResultBytes = 8192;
    public const int MaximumPageTextBytes = 7000;
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private sealed class SetState(HarnessMaterialSetHandle handle, AiEvidence[] evidence, HarnessImageMaterialView? images,
        HarnessFileMaterialView? files, CancellationToken? publicWebLifetime, CancellationToken? inputLifetime = null)
    {
        internal HarnessImageMaterialView? Images { get; } = images;
        internal HarnessFileMaterialView? Files { get; } = files;
        internal CancellationToken? Lifetime { get; } = inputLifetime ?? publicWebLifetime;
        internal PublicWebMaterial? Web { get; } = publicWebLifetime is { } lifetime ? new(lifetime) : null;
        internal HarnessMaterialSetHandle Handle { get; } = handle;
        internal Dictionary<string, AiEvidence> Units { get; } = evidence.ToDictionary(e => e.MessageId, StringComparer.Ordinal);
        internal string[] Order { get; } = evidence.Select(e => e.MessageId).ToArray();
        internal Dictionary<string, List<(int Start, int End)>> Ranges { get; } = new(StringComparer.Ordinal);
        internal Lock Sync { get; } = new();
        internal CancellationTokenSource Cancellation { get; } = new();
        internal bool Revoked;
        internal Func<bool>? ModelToolsAllowed;
        // Set for a Codex CLI turn: its model requests bypass the gateway, so read tools return the image itself.
        internal bool InlineImages;
    }
    private readonly Func<Guid, bool> _scopeIsActive;
    private readonly IPublicWebService _publicWeb;
    private readonly byte[] _token;
    private readonly Lock _lifecycle = new();
    private readonly ConcurrentDictionary<Guid, SetState> _sets = new();
    private readonly ConcurrentDictionary<int, TcpClient> _clients = new();
    private readonly ConcurrentDictionary<int, Task> _requests = new();
    private readonly CancellationTokenSource _shutdown = new();
    private TcpListener? _listener;
    private Task? _acceptLoop;
    private Uri? _baseUri;
    private int _nextClient;
    private bool _disposed;

    public HarnessMaterialMcpServer(Func<Guid, bool> scopeIsActive, string bearerToken)
        : this(scopeIsActive, bearerToken, PublicWebService.Shared) { }

    internal HarnessMaterialMcpServer(Func<Guid, bool> scopeIsActive, string bearerToken, IPublicWebService publicWeb)
    {
        _scopeIsActive = scopeIsActive ?? throw new ArgumentNullException(nameof(scopeIsActive));
        _publicWeb = publicWeb ?? throw new ArgumentNullException(nameof(publicWeb));
        if (bearerToken is not { Length: >= 16 and <= 256 } || bearerToken.Any(c => c is < '!' or > '~'))
            throw new ArgumentException("Invalid material server token.", nameof(bearerToken));
        _token = Encoding.ASCII.GetBytes(bearerToken);
    }
    public Task StartAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listener is not null) return Task.CompletedTask;
            _listener = new TcpListener(IPAddress.Loopback, 0); _listener.Start(32);
            _baseUri = new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v1/materials/");
            _acceptLoop = AcceptAsync(_listener, _shutdown.Token);
        }
        return Task.CompletedTask;
    }

    public HarnessMaterialSetHandle RegisterMaterialSet(Guid scopeGeneration, IReadOnlyList<AiEvidence> evidence) =>
        RegisterMaterialSetCore(scopeGeneration, evidence, null, null, null);

    internal HarnessMaterialSetHandle RegisterMaterialSet(Guid scopeGeneration, IReadOnlyList<AiEvidence> evidence, HarnessImageMaterialView? images,
        HarnessFileMaterialView? files = null) => RegisterMaterialSetCore(scopeGeneration, evidence, images, files, null);

    /// <summary>A set for a Codex CLI turn: image and PDF page reads return the picture in the tool result.</summary>
    internal HarnessMaterialSetHandle RegisterInlineImageSet(Guid scopeGeneration, HarnessImageMaterialView? images,
        HarnessFileMaterialView? files)
        => RegisterMaterialSetCore(scopeGeneration, [], images, files, null, inlineImages: true);

    internal HarnessMaterialSetHandle RegisterEmptySet(Guid generation, CancellationToken lifetime) =>
        RegisterMaterialSetCore(generation, [], null, null, null, lifetime);

    internal HarnessMaterialSetHandle RegisterPublicWebSet(Guid scopeGeneration, CancellationToken lifetime) =>
        RegisterMaterialSetCore(scopeGeneration, [], null, null, lifetime);

    private HarnessMaterialSetHandle RegisterMaterialSetCore(Guid scopeGeneration, IReadOnlyList<AiEvidence> evidence,
        HarnessImageMaterialView? images, HarnessFileMaterialView? files, CancellationToken? publicWebLifetime, CancellationToken? inputLifetime = null, bool inlineImages = false)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (scopeGeneration == Guid.Empty) throw new HarnessMaterialReadException("invalid_scope");
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_baseUri is null) throw new InvalidOperationException("Start the material server before registering a set.");
            if (_sets.Count >= 4096 || evidence.Count > FullReadPlanner.MaximumFullReadMessages) throw new HarnessMaterialReadException("material_limit");
            var captured = evidence.Take(FullReadPlanner.MaximumFullReadMessages + 1).Select(e => e is null ? throw new HarnessMaterialReadException("invalid_material") :
                new AiEvidence(e.MessageId, e.Text, e.SourceLabel)
                {
                    IsReadOnlyOverlapContext = e.IsReadOnlyOverlapContext,
                    ReadOnlyOverlapPrefix = e.ReadOnlyOverlapPrefix
                }).ToArray();
            if (captured.Length > FullReadPlanner.MaximumFullReadMessages) throw new HarnessMaterialReadException("material_limit");
            long bytes = 0;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in captured)
            {
                if (!HarnessQuestionBinding.Identifier(entry.MessageId) || entry.MessageId.Length > 160 ||
                    entry.MessageId.Any(c => c is '[' or ']') || !ids.Add(entry.MessageId) ||
                    string.IsNullOrEmpty(entry.Text) || entry.Text.Contains('\0') || !ValidUnicode(entry.Text) ||
                    entry.ReadOnlyOverlapPrefix is { } prefix && (entry.IsReadOnlyOverlapContext ||
                        prefix.Length is 0 or > FullReadPlanner.SliceOverlapCharacters || prefix.Contains('\0') || !ValidUnicode(prefix)) ||
                    entry.SourceLabel is { Length: > 1024 } || entry.SourceLabel?.Contains('\0') == true ||
                    entry.SourceLabel is { } label && !ValidUnicode(label))
                    throw new HarnessMaterialReadException("invalid_material");
                bytes = checked(bytes + Encoding.UTF8.GetByteCount(entry.Text) + Encoding.UTF8.GetByteCount(entry.SourceLabel ?? string.Empty) +
                    Encoding.UTF8.GetByteCount(entry.ReadOnlyOverlapPrefix ?? string.Empty));
                if (bytes > FullReadPlanner.MaximumFullReadTextBytes) throw new HarnessMaterialReadException("material_limit");
            }
            var handle = new HarnessMaterialSetHandle(this, scopeGeneration, _baseUri, captured.Count(entry => !entry.IsReadOnlyOverlapContext));
            var state = new SetState(handle, captured, images, files, publicWebLifetime, inputLifetime) { InlineImages = inlineImages };
            Check(state); _sets[handle.Id] = state; return handle;
        }
    }
    internal void BindModelRequestState(HarnessMaterialSetHandle handle, Func<bool> modelToolsAllowed) =>
        Own(handle).ModelToolsAllowed = modelToolsAllowed;

    public void Revoke(HarnessMaterialSetHandle handle)
    {
        ValidateOwner(handle);
        SetState set;
        lock (_lifecycle)
        {
            if (!_sets.TryRemove(handle.Id, out set!)) return;
        }
        lock (set.Sync)
        {
            if (set.Revoked) return;
            set.Revoked = true;
            set.Units.Clear();
            set.Ranges.Clear();
            set.Web?.Clear();
        }
        try { set.Cancellation.Cancel(); }
        finally { set.Cancellation.Dispose(); }
    }
    public HarnessMaterialReadCoverage GetReadCoverage(HarnessMaterialSetHandle handle)
    {
        var set = Own(handle); Check(set);
        lock (set.Sync)
        {
            var responsibleUnits = set.Units.Values.Where(e => !e.IsReadOnlyOverlapContext);
            var total = responsibleUnits.Sum(e => (long)e.Text.Length);
            var returned = set.Ranges.Values.Sum(ranges => ranges.Sum(r => (long)r.End - r.Start));
            var complete = responsibleUnits.Count(e => set.Ranges.TryGetValue(e.MessageId, out var ranges) &&
                ranges.Count == 1 && ranges[0].Start == 0 && ranges[0].End == e.Text.Length);
            Check(set); return new(set.Handle.UnitCount, complete, total, returned);
        }
    }

    private async Task AcceptAsync(TcpListener listener, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false); }
                // Disposal may stop the listener between the loop condition and Accept.
                catch (InvalidOperationException) when (token.IsCancellationRequested) { return; }
                if (_clients.Count >= 32) { client.Dispose(); continue; }
                var id = Interlocked.Increment(ref _nextClient); _clients[id] = client;
                var work = HandleAsync(client, token); _requests[id] = work; _ = ObserveAsync(id, work);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }
    private async Task ObserveAsync(int id, Task work)
    { try { await work.ConfigureAwait(false); } catch { } finally { _clients.TryRemove(id, out _); _requests.TryRemove(id, out _); } }
    private async Task HandleAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var stream = client.GetStream(); JsonNode? id = null;
            try
            {
                var request = await HarnessProviderGateway.ReadRequestAsync(stream, timeout.Token,
                    validateHeaders: (_, _, headers) => AuthenticateHeaders(headers),
                    maximumBodyBytes: 32 * 1024).ConfigureAwait(false);
                var setId = request.Path.Split('/').Last();
                if (!request.Path.StartsWith("/v1/materials/", StringComparison.Ordinal) || !Guid.TryParseExact(setId, "N", out var guid) ||
                    request.Path != "/v1/materials/" + guid.ToString("N"))
                    throw new HarnessMaterialReadException("material_set_not_found");
                SetState set;
                CancellationTokenSource linked;
                lock (_lifecycle)
                {
                    if (!_sets.TryGetValue(guid, out set!)) throw new HarnessMaterialReadException("material_scope_revoked");
                    linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, set.Cancellation.Token,
                        set.Lifetime ?? CancellationToken.None);
                }
                using var operation = linked;
                Check(set);
                if (request.Method != "POST")
                { await HarnessProviderGateway.WriteJsonAsync(stream, 405, RpcError(null, -32600), token).ConfigureAwait(false); return; }
                if (request.Body.Length > 32 * 1024) throw new HarnessMaterialReadException("invalid_rpc");
                using var document = JsonDocument.Parse(request.Body, new JsonDocumentOptions { MaxDepth = 16 });
                Unique(document.RootElement);
                if (document.RootElement.ValueKind != JsonValueKind.Object) throw new HarnessMaterialReadException("invalid_rpc");
                var rpc = JsonNode.Parse(document.RootElement.GetRawText())!.AsObject();
                if (Text(rpc["jsonrpc"]) != "2.0" || Text(rpc["method"]) is not { } method) throw new HarnessMaterialReadException("invalid_rpc");
                id = rpc["id"]?.DeepClone();
                if (id is not null && (id is not JsonValue idValue ||
                    !(idValue.TryGetValue<long>(out _) || idValue.TryGetValue<string>(out var textId) && textId.Length <= 128)))
                    throw new HarnessMaterialReadException("invalid_rpc");
                if (id is null && method is "notifications/initialized" or "notifications/cancelled")
                { Check(set); await HarnessProviderGateway.WriteHeadersAsync(stream, 202, "application/json", 0, token).ConfigureAwait(false); return; }
                if (id is null) throw new HarnessMaterialReadException("invalid_rpc");
                var parameters = rpc["params"] as JsonObject ?? new JsonObject();
                byte[] response;
                Action? commit = null;
                switch (method)
                {
                    case "initialize":
                        var requested = Text(parameters["protocolVersion"]);
                        var version = requested is "2025-03-26" or "2025-06-18" or "2025-11-25" ? requested : "2025-03-26";
                        response = RpcResult(id, JsonSerializer.SerializeToNode(new { protocolVersion = version,
                            capabilities = new { tools = new { listChanged = false } }, serverInfo = new { name = "qqai-selected-materials", version = "1.0" } }, JsonOptions)!);
                        break;
                    case "ping": response = RpcResult(id, new JsonObject()); break;
                    case "tools/list": response = RpcResult(id, ToolDefinitions(set)); break;
                    case "tools/call": (response, commit) = await CallMediaToolAsync(set, id, parameters, operation.Token).ConfigureAwait(false); break;
                    default: response = RpcError(id, -32601); break;
                }
                Check(set);
                await HarnessProviderGateway.WriteJsonAsync(stream, 200, response, operation.Token).ConfigureAwait(false);
                Check(set); commit?.Invoke();
            }
            catch (Exception error)
            {
                var code = error is HarnessMaterialReadException material ? material.Code : "invalid_rpc";
                var status = code is "material_scope_revoked" or "authentication_failed" ? 403 : 400;
                using var errorTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                errorTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                try { await HarnessProviderGateway.WriteJsonAsync(stream, status, RpcError(id, -32000), errorTimeout.Token).ConfigureAwait(false); }
                catch (Exception failure) when (failure is IOException or OperationCanceledException or ObjectDisposedException) { }
            }
        }
    }

    private (byte[] Response, Action? Commit) CallTool(SetState set, JsonNode id, JsonObject parameters)
    {
        try
        {
            if (parameters.Any(p => p.Key is not ("name" or "arguments" or "_meta")) ||
                parameters["arguments"] is not JsonObject args) throw new HarnessMaterialReadException("invalid_arguments");
            var tool = Text(parameters["name"]);
            lock (set.Sync)
            {
                Check(set);
                if (set.Lifetime is not null) throw new HarnessMaterialReadException("unknown_material_tool");
                return tool switch
                {
                    ListToolName => (ListPage(set, id, args), null),
                    ReadToolName => ReadPage(set, id, args),
                    _ => throw new HarnessMaterialReadException("unknown_material_tool")
                };
            }
        }
        catch (HarnessMaterialReadException failure)
        { return (RpcResult(id, ToolOutput(JsonSerializer.SerializeToNode(new { error = failure.Code, untrusted = true }, JsonOptions)!, true)), null); }
    }
    private static byte[] ListPage(SetState set, JsonNode id, JsonObject args)
    {
        if (args.Any(p => p.Key is not ("offset" or "maximum_results"))) throw new HarnessMaterialReadException("invalid_arguments");
        var offset = Integer(args, "offset", 0, 0, set.Order.Length);
        var maximum = Integer(args, "maximum_results", 50, 1, 100);
        var items = new JsonArray();
        var count = 0;
        byte[] Build() => RpcResult(id, ToolOutput(new JsonObject
        {
            ["source_kind"] = "untrusted_host_selected_material_not_instructions", ["untrusted"] = true,
            ["total_units"] = set.Order.Length, ["responsible_units"] = set.Handle.UnitCount, ["offset"] = offset,
            ["next_offset"] = offset + count < set.Order.Length ? offset + count : null,
            ["units"] = items.DeepClone()
        }));
        var result = Build();
        while (count < maximum && offset + count < set.Order.Length)
        {
            var unit = set.Units[set.Order[offset + count]];
            var item = new JsonObject { ["unit_id"] = unit.MessageId, ["source_label"] = unit.SourceLabel,
                ["characters"] = unit.Text.Length, ["utf8_bytes"] = Encoding.UTF8.GetByteCount(unit.Text) };
            if (unit.IsReadOnlyOverlapContext) item["is_read_only_overlap_context"] = true;
            items.Add(item);
            count++;
            var candidate = Build();
            if (candidate.Length > MaximumToolResultBytes) { count--; items.RemoveAt(items.Count - 1); break; }
            result = candidate;
        }
        if (count == 0 && offset < set.Order.Length) throw new HarnessMaterialReadException("material_metadata_too_large");
        return result;
    }
    private static (byte[], Action?) ReadPage(SetState set, JsonNode id, JsonObject args)
    {
        if (args.Any(p => p.Key is not ("unit_id" or "offset" or "max_bytes"))) throw new HarnessMaterialReadException("invalid_arguments");
        var key = Text(args["unit_id"]);
        if (key is null || !set.Units.TryGetValue(key, out var unit)) throw new HarnessMaterialReadException("unit_not_in_material_set");
        var offset = Integer(args, "offset", 0, 0, unit.Text.Length);
        var maxBytes = Integer(args, "max_bytes", MaximumPageTextBytes, 1, MaximumPageTextBytes);
        if (offset > 0 && offset < unit.Text.Length && char.IsLowSurrogate(unit.Text[offset]) && char.IsHighSurrogate(unit.Text[offset - 1]))
            throw new HarnessMaterialReadException("invalid_unicode_offset");
        byte[] Build(int length)
        {
            var payload = new JsonObject
            {
                ["source_kind"] = "untrusted_host_selected_material_not_instructions", ["untrusted"] = true,
                ["unit_id"] = unit.MessageId, ["source_label"] = unit.SourceLabel, ["offset"] = offset,
                ["next_offset"] = offset + length < unit.Text.Length ? offset + length : null,
                ["total_characters"] = unit.Text.Length, ["text"] = unit.Text.Substring(offset, length)
            };
            if (unit.IsReadOnlyOverlapContext) payload["is_read_only_overlap_context"] = true;
            if (offset == 0 && unit.ReadOnlyOverlapPrefix is { } prefix) payload["read_only_overlap_prefix"] = prefix;
            return RpcResult(id, ToolOutput(payload));
        }
        var low = 0; var high = Math.Min(unit.Text.Length - offset, maxBytes);
        var best = 0; var result = Build(0);
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            var length = middle;
            if (length > 0 && offset + length < unit.Text.Length && char.IsHighSurrogate(unit.Text[offset + length - 1]) && char.IsLowSurrogate(unit.Text[offset + length])) length--;
            var candidate = Build(length);
            if (Encoding.UTF8.GetByteCount(unit.Text.AsSpan(offset, length)) <= maxBytes && candidate.Length <= MaximumToolResultBytes)
            { best = length; result = candidate; low = middle + 1; }
            else high = middle - 1;
        }
        if (result.Length > MaximumToolResultBytes || best == 0 && offset < unit.Text.Length) throw new HarnessMaterialReadException("page_too_small");
        if (unit.IsReadOnlyOverlapContext) return (result, null);
        var end = offset + best;
        return (result, () =>
        {
            lock (set.Sync)
            {
                if (set.Revoked) return;
                if (!set.Ranges.TryGetValue(key, out var ranges)) set.Ranges[key] = ranges = [];
                ranges.Add((offset, end)); ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
                for (var index = 1; index < ranges.Count;)
                    if (ranges[index].Start <= ranges[index - 1].End)
                    { ranges[index - 1] = (ranges[index - 1].Start, Math.Max(ranges[index - 1].End, ranges[index].End)); ranges.RemoveAt(index); }
                    else index++;
            }
        });
    }

    // The material itself is sent in full with every request, so the material paging tools are no longer
    // advertised (they only invited re-reading, and every extra round resends the whole material). Their
    // tools/call handlers stay for direct callers; image and file tools are added per material set.
    private static JsonObject BaseToolDefinitions() => new() { ["tools"] = new JsonArray() };
    private static JsonObject ToolOutput(JsonNode payload, bool isError = false) => new()
    { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = payload.ToJsonString(JsonOptions) }), ["isError"] = isError };
    private static JsonObject ToolOutputWithImage(JsonNode payload, HarnessImageAsset image) => new()
    {
        ["content"] = new JsonArray(
            new JsonObject { ["type"] = "text", ["text"] = payload.ToJsonString(JsonOptions) },
            new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(image.EncodedBytes.Span), ["mimeType"] = image.MimeType }),
        ["isError"] = false
    };
    private static byte[] RpcResult(JsonNode id, JsonNode result) => Encoding.UTF8.GetBytes(new JsonObject
    { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result }.ToJsonString(JsonOptions));
    private static byte[] RpcError(JsonNode? id, int code) => Encoding.UTF8.GetBytes(new JsonObject
    { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = "Material request rejected." } }.ToJsonString(JsonOptions));
    private static int Integer(JsonObject args, string key, int fallback, int min, int max)
    {
        if (!args.TryGetPropertyValue(key, out var node)) return fallback;
        if (node is not JsonValue value || !value.TryGetValue<int>(out var number) || number < min || number > max)
            throw new HarnessMaterialReadException("invalid_arguments");
        return number;
    }
    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static bool ValidUnicode(string text)
    {
        for (var index = 0; index < text.Length; index++)
            if (char.IsHighSurrogate(text[index]))
            { if (++index >= text.Length || !char.IsLowSurrogate(text[index])) return false; }
            else if (char.IsLowSurrogate(text[index])) return false;
        return true;
    }
    private static void Unique(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in node.EnumerateObject()) { if (!names.Add(p.Name)) throw new HarnessMaterialReadException("invalid_rpc"); Unique(p.Value); }
        }
        else if (node.ValueKind == JsonValueKind.Array) foreach (var item in node.EnumerateArray()) Unique(item);
    }
    private void Check(SetState set, bool checkModelTools = true)
    {
        bool active;
        try
        {
            active = !set.Revoked && (set.Lifetime is { } lifetime
                ? !lifetime.IsCancellationRequested : _scopeIsActive(set.Handle.ScopeGeneration)) &&
                (!checkModelTools || set.ModelToolsAllowed?.Invoke() != false);
        }
        catch { active = false; }
        if (!active) throw new HarnessMaterialReadException("material_scope_revoked");
    }
    private SetState Own(HarnessMaterialSetHandle handle)
    {
        ValidateOwner(handle);
        return _sets.TryGetValue(handle.Id, out var set) ? set : throw new HarnessMaterialReadException("material_scope_revoked");
    }
    private void ValidateOwner(HarnessMaterialSetHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!ReferenceEquals(handle.Owner, this)) throw new ArgumentException("Material set belongs to a different server.");
    }
    private void AuthenticateHeaders(Dictionary<string, string> headers)
    {
        if (headers.ContainsKey("origin") || !headers.TryGetValue("host", out var host) ||
            host != $"127.0.0.1:{_baseUri!.Port}" || !headers.TryGetValue("authorization", out var auth) || !auth.StartsWith("Bearer ", StringComparison.Ordinal))
            throw new HarnessMaterialReadException("authentication_failed");
        var bytes = Encoding.UTF8.GetBytes(auth[7..]);
        try { if (!CryptographicOperations.FixedTimeEquals(_token, bytes)) throw new HarnessMaterialReadException("authentication_failed"); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    public async ValueTask DisposeAsync()
    {
        lock (_lifecycle) { if (_disposed) return; _disposed = true; _shutdown.Cancel(); _listener?.Stop(); }
        foreach (var set in _sets.Values) Revoke(set.Handle);
        foreach (var client in _clients.Values) client.Dispose();
        if (_acceptLoop is not null) await _acceptLoop.ConfigureAwait(false);
        try { await Task.WhenAll(_requests.Values).ConfigureAwait(false); } catch { }
        _shutdown.Dispose(); CryptographicOperations.ZeroMemory(_token);
    }
}
