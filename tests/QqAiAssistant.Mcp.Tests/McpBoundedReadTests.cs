using System.Text.Json;
using QqAiAssistant.Contracts.Messages;
using QqAiAssistant.Search.Authorization;
using QqAiAssistant.Search.Catalog;

namespace QqAiAssistant.Mcp.Tests;

/// <summary>All archive data is synthesized; no real QQ data or local service is used.</summary>
public sealed class McpBoundedReadTests
{
    [Fact]
    public void SearchWithoutSenderFilterUsesTheBoundedCandidateQueryNotAFullDecode()
    {
        var store = new BoundedStore();
        store.Add("1", "提交作业");
        var active = store.Authorize();

        var result = store.Tools.Call("qq_search_messages", McpTestData.Arguments(active.Generation, ("query", "作业")));

        Assert.Single(result["matches"]!.AsArray());
        Assert.Equal(1, store.CandidateReads);
        Assert.Equal(0, store.FullReads);
        Assert.Equal(0, store.UnboundedReads);
    }

    [Fact]
    public void SearchWithSenderFilterUsesTheGuardedFullReadBeforeLimiting()
    {
        var store = new BoundedStore();
        store.Add("1", "提交作业", sender: "fixture-other");
        store.Add("2", "提交作业");
        var active = store.Authorize();

        var result = store.Tools.Call("qq_search_messages", McpTestData.Arguments(active.Generation,
            ("query", "作业"), ("sender_ids", new[] { "fixture-teacher" }), ("maximum_results", 1)));

        // The other sender's earlier match is filtered out before the limit of one applies.
        Assert.Equal(store.Messages[1].MessageId, Assert.Single(result["matches"]!.AsArray())!["message_id"]!.GetValue<string>());
        Assert.Equal(1, store.FullReads);
        Assert.Equal(0, store.UnboundedReads);
        Assert.True(result["limit_reached"]!.GetValue<bool>());
        Assert.Equal("oldest_first", result["order"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("qq_search_messages")]
    [InlineData("qq_get_message_context")]
    [InlineData("qq_list_scope_groups")]
    public void OversizedScopeIsReportedAsScopeTooLargeNotAGenericReadError(string tool)
    {
        var store = new BoundedStore { RejectFullReads = true };
        store.Add("1", "提交作业");
        var active = store.Authorize(allowContext: true);
        var arguments = tool switch
        {
            "qq_search_messages" => McpTestData.Arguments(active.Generation, ("query", "作业"), ("sender_ids", new[] { "fixture-teacher" })),
            "qq_get_message_context" => McpTestData.Arguments(active.Generation, ("message_id", store.Messages[0].MessageId)),
            _ => McpTestData.Arguments(active.Generation)
        };

        var error = Assert.Throws<McpToolExecutionException>(() => store.Tools.Call(tool, arguments));

        Assert.Equal("scope_too_large", error.Code);
        Assert.Equal(0, store.UnboundedReads);
    }

    [Fact]
    public void CoverageReturnsNewestObservationsFirstAndCountsWhatWasLeftOut()
    {
        var store = new BoundedStore();
        var active = store.Authorize();
        store.Metadata = new McpArchiveMetadata(Enumerable.Range(0, 101).Select(index => new McpCoverageEvent(
            McpTestData.Group, McpTestData.Start.AddSeconds(index), "napcat-conversation-backfill", "observation-" + index,
            McpTestData.Start, McpTestData.End)).ToArray(), [], []);

        var result = store.Tools.Call("qq_get_coverage", McpTestData.Arguments(active.Generation));

        var observations = result["observations"]!.AsArray();
        Assert.Equal(100, observations.Count);
        Assert.Equal("observation-100", observations[0]!["status"]!.GetValue<string>());
        Assert.DoesNotContain(observations, item => item!["status"]!.GetValue<string>() == "observation-0");
        Assert.Equal(101, result["total_observations"]!.GetValue<int>());
        Assert.True(result["truncated"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ToolTextKeepsChineseReadableInsteadOfUnicodeEscapes()
    {
        var store = new BoundedStore();
        store.Add("1", "提交作业");
        var active = store.Authorize();
        var server = new McpJsonRpcServer(store.Tools);
        await server.ProcessMessageAsync("""{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""");
        await server.ProcessMessageAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");

        var response = await server.ProcessMessageAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 1, method = "tools/call",
            @params = new { name = "qq_search_messages", arguments = new { scope_generation = active.Generation.ToString("D"), query = "作业" } }
        }));

        using var document = JsonDocument.Parse(response!);
        var text = document.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.Contains("提交作业", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u", text, StringComparison.Ordinal);
    }

    private sealed class BoundedStore : IOptimizedMessageQueryStore, IFullScopeMessageQueryStore, IMcpArchiveMetadataStore
    {
        public ActiveQueryScopeManager Scopes { get; } = new();
        public List<CanonicalMessage> Messages { get; } = [];
        public McpArchiveMetadata Metadata { get; set; } = McpArchiveMetadata.Empty;
        public bool RejectFullReads { get; init; }
        public int CandidateReads { get; private set; }
        public int FullReads { get; private set; }
        public int UnboundedReads { get; private set; }
        public ScopedMcpToolService Tools => new(Scopes, this, this);

        public ActiveQueryScope Authorize(bool allowContext = false)
        {
            var proposal = Scopes.Propose(new QueryScope([McpTestData.Group], McpTestData.Start, McpTestData.End, allowContext));
            return Scopes.Apply(proposal, proposal.RequiresExplicitConsent ? Scopes.Confirm(proposal) : null);
        }

        public void Add(string id, string text, string sender = "fixture-teacher") =>
            Messages.Add(new CanonicalMessage(MessageIdentity.CreateStableNative(McpTestData.Group, id), McpTestData.Group,
                "虚构允许群", sender, "虚构发送人", McpTestData.Start.AddMinutes(Messages.Count), McpTestData.Start, McpTestData.Start,
                [new MessageElement(0, MessageElementKind.Text, text)]));

        public IReadOnlyList<CanonicalMessage> SnapshotMessages()
        {
            UnboundedReads++;
            return Messages.ToArray();
        }

        public IReadOnlyList<CanonicalMessage> SnapshotMessages(QueryScope scope)
        {
            UnboundedReads++;
            return Messages.Where(message => scope.Contains(message.GroupId, message.ServerTimestampUtc)).ToArray();
        }

        public IReadOnlyList<CanonicalMessage> SearchCandidates(QueryScope scope, string query, int maximumResults)
        {
            CandidateReads++;
            return Messages.Where(message => scope.Contains(message.GroupId, message.ServerTimestampUtc) &&
                message.VisibleText.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(maximumResults).ToArray();
        }

        public IReadOnlyList<CanonicalMessage> ReadFullScope(QueryScope scope, CancellationToken cancellationToken = default)
        {
            FullReads++;
            if (RejectFullReads) throw new FullScopeReadLimitException();
            return Messages.Where(message => scope.Contains(message.GroupId, message.ServerTimestampUtc)).ToArray();
        }

        public McpArchiveMetadata Snapshot() => Metadata;
    }
}
